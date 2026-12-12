//! Package Manager and Scene Validator.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::EditorState,
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{Color32, CornerRadius, Margin, RichText, Sense, Stroke, Ui, pos2, vec2};
use serde_json::Value;

// ── Package Manager ──────────────────────────────────────────────────────────────────────────────

pub fn show_package_manager(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let pkg_root = state.packages_raw.clone();

    let packages: Vec<PackageRow> = pkg_root
        .get("packages")
        .and_then(|v| v.as_array())
        .map(|arr| arr.iter().map(parse_package_row).collect())
        .unwrap_or_default();

    let query = state.package_search.trim().to_ascii_lowercase();
    let filtered: Vec<&PackageRow> = packages
        .iter()
        .filter(|p| {
            query.is_empty()
                || p.name.to_ascii_lowercase().contains(&query)
                || p.display_name.to_ascii_lowercase().contains(&query)
                || p.source.to_ascii_lowercase().contains(&query)
                || p.description.to_ascii_lowercase().contains(&query)
        })
        .collect();

    // Header Bar
    egui::Frame::NONE
        .fill(theme.chrome)
        .stroke(Stroke::new(1.0, theme.border))
        .inner_margin(Margin::symmetric(10, 6))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                widgets::icon_widget(ui, 14.0, IconKind::Cube, theme.text_2);
                ui.label(
                    RichText::new("Package Manager")
                        .size(12.5)
                        .strong()
                        .color(theme.text),
                );
                widgets::pill_badge(
                    ui,
                    theme.panel_alt,
                    theme.text_2,
                    theme.border,
                    &format!("{} / {}", filtered.len(), packages.len()),
                    true,
                );
                ui.add_space(6.0);
                let search_w = (ui.available_width() - 80.0).clamp(110.0, 260.0);
                ui.allocate_ui(vec2(search_w, 22.0), |ui| {
                    widgets::search_field(
                        ui,
                        &theme,
                        &mut state.package_search,
                        "Filter packages...",
                    );
                });
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui
                        .add(
                            egui::Button::new(
                                RichText::new("Refresh").size(11.0).color(theme.text),
                            )
                            .fill(theme.elevated)
                            .stroke(Stroke::new(1.0, theme.border_strong))
                            .corner_radius(theme.small_radius()),
                        )
                        .clicked()
                    {
                        bridge.request_native(NativeGuiRequest::PackagesList);
                    }
                });
            });
        });

    egui::ScrollArea::vertical()
        .id_salt("package_manager_scroll")
        .auto_shrink([false, false])
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;
                    if filtered.is_empty() {
                        ui.add_space(24.0);
                        ui.vertical_centered(|ui| {
                            ui.label(
                                RichText::new(if packages.is_empty() {
                                    "No packages loaded yet. Click Refresh to query Packages/manifest.json."
                                } else {
                                    "No packages match your search."
                                })
                                .size(11.5)
                                .color(theme.text_3),
                            );
                        });
                        return;
                    }

                    for pkg in filtered {
                        let (badge_bg, badge_fg) = source_badge_colors(&pkg.source, &theme);
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::symmetric(10, 7))
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.horizontal(|ui| {
                                    ui.label(
                                        RichText::new(&pkg.display_name)
                                            .size(12.0)
                                            .strong()
                                            .color(theme.text),
                                    );
                                    if !pkg.version.is_empty() {
                                        ui.label(
                                            RichText::new(format!("v{}", pkg.version))
                                                .size(10.5)
                                                .monospace()
                                                .color(theme.text_2),
                                        );
                                    }
                                    ui.with_layout(
                                        egui::Layout::right_to_left(egui::Align::Center),
                                        |ui| {
                                            widgets::pill_badge(
                                                ui,
                                                badge_bg,
                                                badge_fg,
                                                badge_fg.linear_multiply(0.55),
                                                &pkg.source,
                                                true,
                                            );
                                        },
                                    );
                                });
                                ui.label(
                                    RichText::new(&pkg.name)
                                        .size(10.5)
                                        .monospace()
                                        .color(theme.text_3),
                                );
                                if !pkg.description.is_empty() {
                                    ui.add_space(2.0);
                                    ui.label(
                                        RichText::new(&pkg.description)
                                            .size(11.0)
                                            .color(theme.text_2),
                                    );
                                }
                            });
                    }
                });
        });
}

// ── Scene Validator ──────────────────────────────────────────────────────────────────────────────

pub fn show_scene_validator(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let report = state.validation_report_raw.clone();

    let has_report = !report.is_null();
    let error_count = report
        .get("errorCount")
        .and_then(|v| v.as_u64())
        .unwrap_or(0);
    let warn_count = report
        .get("warningCount")
        .and_then(|v| v.as_u64())
        .unwrap_or(0);
    let issues: Vec<ValidationIssue> = report
        .get("issues")
        .and_then(|v| v.as_array())
        .map(|arr| arr.iter().map(parse_validation_issue).collect())
        .unwrap_or_default();
    let info_count = issues
        .iter()
        .filter(|i| i.severity.eq_ignore_ascii_case("info"))
        .count();

    // Header Toolbar
    egui::Frame::NONE
        .fill(theme.chrome)
        .stroke(Stroke::new(1.0, theme.border))
        .inner_margin(Margin::symmetric(10, 6))
        .show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;
                if ui
                    .add(
                        egui::Button::new(
                            RichText::new("Run Validation")
                                .size(11.5)
                                .strong()
                                .color(Color32::WHITE),
                        )
                        .fill(theme.sem_play)
                        .stroke(Stroke::NONE)
                        .corner_radius(theme.small_radius()),
                    )
                    .clicked()
                {
                    bridge.request_native(NativeGuiRequest::SceneValidate);
                    state.toast("Running scene validation...");
                }

                ui.separator();

                for (filter_key, label, bg, fg) in [
                    (
                        "All",
                        format!("All ({})", issues.len()),
                        theme.selected_strong,
                        theme.text,
                    ),
                    (
                        "Error",
                        format!("Errors ({error_count})"),
                        theme.sem_err_bg,
                        theme.sem_err,
                    ),
                    (
                        "Warning",
                        format!("Warnings ({warn_count})"),
                        theme.sem_warn_bg,
                        theme.sem_warn,
                    ),
                    (
                        "Info",
                        format!("Info ({info_count})"),
                        theme.sem_prefab_bg,
                        theme.sem_prefab,
                    ),
                ] {
                    let active = state
                        .validator_severity_filter
                        .eq_ignore_ascii_case(filter_key);
                    if widgets::pill_badge(ui, bg, fg, fg.linear_multiply(0.55), &label, active)
                        .clicked()
                    {
                        state.validator_severity_filter = filter_key.to_string();
                    }
                }
            });
        });

    let filter_lower = state.validator_severity_filter.to_ascii_lowercase();
    let visible_issues: Vec<&ValidationIssue> = issues
        .iter()
        .filter(|issue| filter_lower == "all" || issue.severity.eq_ignore_ascii_case(&filter_lower))
        .collect();

    let mut select_target_path: Option<String> = None;

    egui::ScrollArea::vertical()
        .id_salt("scene_validator_scroll")
        .auto_shrink([false, false])
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;
                    if !has_report {
                        ui.add_space(28.0);
                        ui.vertical_centered(|ui| {
                            widgets::icon_widget(ui, 26.0, IconKind::Info, theme.text_3);
                            ui.add_space(6.0);
                            ui.label(
                                RichText::new("No Validation Report Yet")
                                    .size(12.5)
                                    .strong()
                                    .color(theme.text_2),
                            );
                            ui.label(
                                RichText::new(
                                    "Click \"Run Validation\" to scan open scenes for missing scripts, broken references, and configuration issues.",
                                )
                                .size(11.0)
                                .color(theme.text_3),
                            );
                        });
                        return;
                    }

                    if visible_issues.is_empty() {
                        egui::Frame::NONE
                            .fill(theme.sem_ok_bg)
                            .stroke(Stroke::new(1.0, theme.sem_ok.linear_multiply(0.55)))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(12))
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.horizontal(|ui| {
                                    widgets::icon_widget(ui, 16.0, IconKind::Info, theme.sem_ok);
                                    ui.label(
                                        RichText::new(if issues.is_empty() {
                                            "Scene Valid — 0 issues found."
                                        } else {
                                            "No issues match the selected severity filter."
                                        })
                                        .size(12.0)
                                        .strong()
                                        .color(theme.sem_ok),
                                    );
                                });
                            });
                        return;
                    }

                    for issue in visible_issues {
                        let (stripe_col, bg_col, icon) =
                            match issue.severity.to_ascii_lowercase().as_str() {
                                "error" => (theme.sem_err, theme.sem_err_bg, IconKind::Error),
                                "warning" => (theme.sem_warn, theme.sem_warn_bg, IconKind::Warning),
                                _ => (theme.sem_prefab, theme.sem_prefab_bg, IconKind::Info),
                            };
                        let has_go = !issue.game_object_path.is_empty();

                        let resp = egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin {
                                left: 12,
                                right: 10,
                                top: 7,
                                bottom: 7,
                            })
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.horizontal(|ui| {
                                    widgets::icon_widget(ui, 14.0, icon, stripe_col);
                                    widgets::pill_badge(
                                        ui,
                                        bg_col,
                                        stripe_col,
                                        stripe_col.linear_multiply(0.5),
                                        &issue.code,
                                        true,
                                    );
                                    if has_go {
                                        ui.with_layout(
                                            egui::Layout::right_to_left(egui::Align::Center),
                                            |ui| {
                                                ui.label(
                                                    RichText::new("Click to Select")
                                                        .size(10.0)
                                                        .color(theme.text_3),
                                                );
                                            },
                                        );
                                    }
                                });
                                ui.add_space(3.0);
                                ui.label(
                                    RichText::new(&issue.message)
                                        .size(11.5)
                                        .color(theme.text),
                                );
                                if has_go || !issue.component.is_empty() || !issue.field.is_empty() {
                                    ui.add_space(2.0);
                                    let mut meta = Vec::new();
                                    if has_go {
                                        meta.push(issue.game_object_path.as_str());
                                    }
                                    if !issue.component.is_empty() {
                                        meta.push(issue.component.as_str());
                                    }
                                    if !issue.field.is_empty() {
                                        meta.push(issue.field.as_str());
                                    }
                                    ui.label(
                                        RichText::new(meta.join(" · "))
                                            .size(10.0)
                                            .monospace()
                                            .color(theme.text_3),
                                    );
                                }
                            })
                            .response
                            .interact(if has_go { Sense::click() } else { Sense::hover() });

                        // Left severity accent stripe
                        let stripe = egui::Rect::from_min_max(
                            pos2(resp.rect.left() + 1.0, resp.rect.top() + 2.0),
                            pos2(resp.rect.left() + 4.5, resp.rect.bottom() - 2.0),
                        );
                        ui.painter()
                            .rect_filled(stripe, CornerRadius::same(2), stripe_col);

                        if has_go && resp.hovered() {
                            ui.painter().rect_stroke(
                                resp.rect,
                                theme.small_radius(),
                                Stroke::new(1.0, stripe_col.linear_multiply(0.7)),
                                egui::StrokeKind::Inside,
                            );
                        }
                        if has_go && resp.clicked() {
                            select_target_path = Some(issue.game_object_path.clone());
                        }
                    }
                });
        });

    if let Some(go_path) = select_target_path {
        let trimmed = go_path.trim_start_matches('/');
        let found_id = state
            .all_gameobjects_flat()
            .into_iter()
            .find(|n| {
                let np = n.path.trim_start_matches('/');
                np == trimmed || np.ends_with(&format!("/{trimmed}")) || n.name == trimmed
            })
            .map(|n| n.id.clone());

        if let Some(id) = found_id {
            state.active_selection_id = Some(id.clone());
            state.selected_ids = vec![id.clone()];
            state.selected_asset_path = None;
            state.inspector_dirty = true;
            bridge.send_command(
                NativeGuiCommand::EditorSelectionSet {
                    clear: false,
                    ids: vec![id.clone()],
                    active_id: None,
                },
                "Select Validation Target",
                RefreshFlags::new(false, true, false),
            );
            bridge.send_command(
                NativeGuiCommand::EditorCameraFocus {
                    target_id: Some(id),
                },
                "Focus Validation Target",
                RefreshFlags::NONE,
            );
        } else {
            state.toast(format!(
                "Could not locate GameObject \"{go_path}\" in open scenes"
            ));
        }
    }
}

// ── Parsers & Helpers ────────────────────────────────────────────────────────────────────────────

struct PackageRow {
    name: String,
    display_name: String,
    version: String,
    source: String,
    description: String,
}

fn parse_package_row(v: &Value) -> PackageRow {
    let name = v
        .get("name")
        .and_then(|x| x.as_str())
        .unwrap_or("")
        .to_string();
    let display_name = v
        .get("displayName")
        .and_then(|x| x.as_str())
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .unwrap_or_else(|| format_package_display_name(&name));
    let version = v
        .get("version")
        .and_then(|x| x.as_str())
        .unwrap_or("")
        .to_string();
    let source = v
        .get("source")
        .and_then(|x| x.as_str())
        .unwrap_or("registry")
        .to_string();
    let direct = v.get("direct").and_then(|x| x.as_bool()).unwrap_or(false);
    let dep_count = v
        .get("dependencies")
        .and_then(|x| x.as_object())
        .map(|m| m.len())
        .unwrap_or(0);
    let description = v
        .get("description")
        .and_then(|x| x.as_str())
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .unwrap_or_else(|| {
            let mut parts = Vec::new();
            parts.push(if direct {
                "Direct dependency".to_string()
            } else {
                "Transitive dependency".to_string()
            });
            if let Some(emb) = v.get("embeddedPath").and_then(|x| x.as_str()) {
                parts.push(emb.to_string());
            } else if let Some(url) = v.get("url").and_then(|x| x.as_str()) {
                parts.push(url.to_string());
            }
            if dep_count > 0 {
                parts.push(format!("{dep_count} sub-dependencies"));
            }
            parts.join(" · ")
        });

    PackageRow {
        name,
        display_name,
        version,
        source,
        description,
    }
}

fn format_package_display_name(pkg_id: &str) -> String {
    let tail = pkg_id
        .strip_prefix("com.unity.modules.")
        .map(|s| format!("{s} module"))
        .or_else(|| pkg_id.strip_prefix("com.unity.").map(str::to_string))
        .unwrap_or_else(|| pkg_id.to_string());
    tail.split(['.', '-', '_'])
        .filter(|s| !s.is_empty())
        .map(|word| {
            let mut chars = word.chars();
            match chars.next() {
                Some(first) => first.to_uppercase().collect::<String>() + chars.as_str(),
                None => String::new(),
            }
        })
        .collect::<Vec<_>>()
        .join(" ")
}

fn source_badge_colors(source: &str, theme: &Theme) -> (Color32, Color32) {
    match source.to_ascii_lowercase().as_str() {
        "builtin" => (theme.panel, theme.text_2),
        "embedded" | "local" | "local-tarball" => (theme.sem_ok_bg, theme.sem_ok),
        "git" => (theme.sem_warn_bg, theme.sem_warn),
        _ => (theme.sem_prefab_bg, theme.sem_prefab),
    }
}

struct ValidationIssue {
    severity: String,
    code: String,
    game_object_path: String,
    component: String,
    field: String,
    message: String,
}

fn parse_validation_issue(v: &Value) -> ValidationIssue {
    ValidationIssue {
        severity: v
            .get("severity")
            .and_then(|x| x.as_str())
            .unwrap_or("warning")
            .to_string(),
        code: v
            .get("code")
            .and_then(|x| x.as_str())
            .unwrap_or("issue")
            .to_string(),
        game_object_path: v
            .get("gameObjectPath")
            .and_then(|x| x.as_str())
            .unwrap_or("")
            .to_string(),
        component: v
            .get("component")
            .and_then(|x| x.as_str())
            .unwrap_or("")
            .to_string(),
        field: v
            .get("field")
            .and_then(|x| x.as_str())
            .unwrap_or("")
            .to_string(),
        message: v
            .get("message")
            .and_then(|x| x.as_str())
            .unwrap_or("")
            .to_string(),
    }
}
