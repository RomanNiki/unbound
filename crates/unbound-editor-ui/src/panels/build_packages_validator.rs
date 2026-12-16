//! Package Manager and Scene Validator.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::EditorState,
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{Color32, Margin, RichText, Sense, Stroke, Ui, vec2};
use serde_json::Value;

// ── Package Manager ──────────────────────────────────────────────────────────────────────────────

#[derive(Clone, Copy, Default, PartialEq, Eq)]
enum Category {
    #[default]
    Project,
    Direct,
    Indirect,
    Local,
    Git,
}

impl Category {
    const ALL: [Self; 5] = [
        Self::Project,
        Self::Direct,
        Self::Indirect,
        Self::Local,
        Self::Git,
    ];
    fn label(self) -> &'static str {
        match self {
            Self::Project => "In Project",
            Self::Direct => "Direct",
            Self::Indirect => "Indirect",
            Self::Local => "Local",
            Self::Git => "Git",
        }
    }
    fn matches(self, row: &PackageRow) -> bool {
        match self {
            Self::Project => true,
            Self::Direct => row.direct,
            Self::Indirect => !row.direct,
            Self::Local => matches!(row.source.as_str(), "embedded" | "local" | "local-tarball"),
            Self::Git => row.source == "git",
        }
    }
}

#[derive(Default)]
pub(crate) struct PackageBrowser {
    rows: Vec<PackageRow>,
    filtered: Vec<usize>,
    selected: Option<usize>,
    category: Category,
    counts: [usize; 5],
    search: String,
    descending: bool,
}

impl PackageBrowser {
    pub(crate) fn update(&mut self, data: &Value) {
        let rows: Vec<_> = data["packages"]
            .as_array()
            .into_iter()
            .flatten()
            .filter(|r| {
                r["isBuiltInModule"] != true && r["name"].as_str().is_some_and(|s| !s.is_empty())
            })
            .map(parse_package_row)
            .collect();
        self.selected = self
            .selected
            .and_then(|i| rows.iter().position(|row| row.name == self.rows[i].name));
        self.rows = rows;
        self.counts =
            Category::ALL.map(|cat| self.rows.iter().filter(|row| cat.matches(row)).count());
        if self.counts[self.category as usize] == 0 {
            self.category = Category::Project;
        }
        self.filter();
    }

    fn filter(&mut self) {
        let query = self.search.trim().to_lowercase();
        self.filtered.clear();
        self.filtered
            .extend(self.rows.iter().enumerate().filter_map(|(i, r)| {
                (self.category.matches(r) && r.keywords.contains(&query)).then_some(i)
            }));
        self.filtered.sort_unstable_by(|&a, &b| {
            let cmp = self.rows[a]
                .display_name
                .cmp(&self.rows[b].display_name)
                .then_with(|| self.rows[a].name.cmp(&self.rows[b].name));
            if self.descending { cmp.reverse() } else { cmp }
        });
        if !self.selected.is_some_and(|i| self.filtered.contains(&i)) {
            self.selected = self.filtered.first().copied();
        }
    }

    fn categories(&mut self, ui: &mut Ui, theme: &Theme, rail: bool) {
        for cat in Category::ALL {
            let n = self.counts[cat as usize];
            if rail && cat == Category::Direct && !self.rows.is_empty() {
                ui.add_space(10.);
                ui.weak("Dependencies");
            }
            if n == 0 && cat != Category::Project {
                continue;
            }
            let label = format!("{}   {n}", cat.label());
            let icon = match cat {
                Category::Project => IconKind::Package,
                Category::Direct => IconKind::Cube,
                Category::Indirect => IconKind::Layers,
                Category::Local => IconKind::Folder,
                Category::Git => IconKind::Hierarchy,
            };
            if if rail {
                super::build_profiles::nav_item(ui, theme, icon, &label, self.category == cat)
            } else {
                ui.selectable_label(self.category == cat, label).clicked()
            } {
                self.category = cat;
                self.filter();
            }
        }
    }

    fn details(&self, ui: &mut Ui, theme: &Theme) {
        let Some(i) = self.selected else { return };
        let row = &self.rows[i];
        egui::ScrollArea::vertical()
            .id_salt("package_details")
            .show(ui, |ui| {
                ui.horizontal_wrapped(|ui| {
                    widgets::icon_widget(ui, 24., IconKind::Package, theme.sem_prefab);
                    ui.heading(&row.display_name);
                });
                ui.add(egui::Label::new(RichText::new(&row.name).monospace()).wrap());
                ui.add_space(8.);
                super::unity_windows::section_heading(ui, theme, "Package details");
                for (label, value) in [
                    ("Version", row.version.as_str()),
                    ("Source", row.source.as_str()),
                    ("Dependency", if row.direct { "Direct" } else { "Indirect" }),
                ] {
                    ui.horizontal_top(|ui| {
                        ui.allocate_ui_with_layout(
                            vec2(96., 24.),
                            egui::Layout::left_to_right(egui::Align::Center),
                            |ui| {
                                ui.set_width(96.);
                                ui.label(RichText::new(label).color(theme.text_3));
                            },
                        );
                        ui.add(egui::Label::new(RichText::new(value).monospace()).wrap());
                    });
                }
                ui.add_space(8.);
                super::unity_windows::section_heading(ui, theme, "Description");
                ui.label(&row.description);
                ui.add_space(10.);
                if ui
                    .add(widgets::action_button(theme, "Copy package ID"))
                    .clicked()
                {
                    ui.ctx().copy_text(row.name.clone());
                }
            });
    }
}

pub fn show_package_manager(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = &state.theme;
    let model = &mut state.package_browser;
    let rail = ui.available_width() >= 750.;
    let split = ui.available_width() >= 540.;
    egui::Frame::NONE
        .fill(theme.chrome)
        .inner_margin(Margin::symmetric(8, 5))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                if widgets::toolbar_label(
                    ui,
                    theme,
                    false,
                    Some(IconKind::Refresh),
                    "Refresh",
                    "Refresh project packages",
                )
                .clicked()
                {
                    bridge.request_native(NativeGuiRequest::PackagesList);
                }
                if split
                    && widgets::toolbar_label(
                        ui,
                        theme,
                        false,
                        Some(if model.descending {
                            IconKind::ArrowDown
                        } else {
                            IconKind::ArrowUp
                        }),
                        "Name",
                        "Reverse package name order",
                    )
                    .clicked()
                {
                    model.descending = !model.descending;
                    model.filter();
                }
                if widgets::search_field(ui, theme, &mut model.search, "Search in project") {
                    model.filter();
                }
            });
            if !rail {
                ui.horizontal_wrapped(|ui| model.categories(ui, theme, false));
            }
        });
    if rail {
        egui::Panel::left("package_sources")
            .exact_size(210.)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .inner_margin(Margin::same(8)),
            )
            .show(ui, |ui| {
                ui.with_layout(egui::Layout::top_down_justified(egui::Align::Min), |ui| {
                    model.categories(ui, theme, true)
                });
            });
    }
    if model.filtered.is_empty() {
        ui.add_space(16.);
        ui.vertical_centered(|ui| {
            ui.weak(if model.rows.is_empty() {
                "No project packages loaded. Choose Refresh to check the project."
            } else {
                "No packages match this filter."
            });
        });
        return;
    }
    let list = |ui: &mut Ui, model: &mut PackageBrowser| {
        ui.spacing_mut().item_spacing.y = 0.;
        let full = ui.available_width() >= 350.;
        let (head, _) = ui.allocate_exact_size(vec2(ui.available_width(), 30.), Sense::hover());
        let p = ui.painter();
        p.rect_filled(head, 0, theme.chrome);
        p.text(
            head.left_center() + vec2(12., 0.),
            egui::Align2::LEFT_CENTER,
            "Package",
            egui::FontId::proportional(12.),
            theme.text_2,
        );
        p.text(
            head.right_center() - vec2(if full { 110. } else { 10. }, 0.),
            egui::Align2::RIGHT_CENTER,
            "Version",
            egui::FontId::proportional(12.),
            theme.text_2,
        );
        if full {
            p.text(
                head.right_center() - vec2(15., 0.),
                egui::Align2::RIGHT_CENTER,
                "Source",
                egui::FontId::proportional(12.),
                theme.text_2,
            );
        }
        egui::ScrollArea::vertical()
            .auto_shrink([false, false])
            .id_salt("package_list")
            .show_rows(ui, 32., model.filtered.len(), |ui, range| {
                for &i in &model.filtered[range] {
                    let row = &model.rows[i];
                    let (rect, response) =
                        ui.allocate_exact_size(vec2(ui.available_width(), 32.), Sense::click());
                    if response.clicked() {
                        model.selected = Some(i);
                    }
                    if model.selected == Some(i) || response.hovered() {
                        ui.painter().rect_filled(
                            rect,
                            0,
                            if model.selected == Some(i) {
                                theme.selected
                            } else {
                                theme.hover
                            },
                        );
                    }
                    let mut content = rect.shrink2(vec2(10., 3.));
                    let p = ui.painter();
                    if model.selected == Some(i) {
                        p.rect_filled(rect.with_max_x(rect.left() + 3.), 0, theme.sem_prefab);
                    }
                    p.hline(
                        rect.x_range(),
                        rect.bottom() - 0.5,
                        Stroke::new(1., theme.border_subtle),
                    );
                    widgets::paint_icon(
                        p,
                        egui::Rect::from_center_size(
                            content.left_center() + vec2(8., 0.),
                            vec2(15., 15.),
                        ),
                        IconKind::Package,
                        if model.selected == Some(i) {
                            theme.sem_prefab
                        } else {
                            theme.text_3
                        },
                    );
                    content.min.x += 23.;
                    if full {
                        let badge = egui::Rect::from_min_size(
                            content.right_center() - vec2(88., 10.),
                            vec2(88., 20.),
                        );
                        p.rect_filled(badge, 3, theme.chrome);
                        p.with_clip_rect(badge).text(
                            badge.center(),
                            egui::Align2::CENTER_CENTER,
                            &row.source,
                            egui::FontId::proportional(12.),
                            theme.text_2,
                        );
                        content.max.x -= 100.;
                    }
                    if content.width() > 160. && row.version.len() <= 12 {
                        ui.painter().text(
                            content.right_center(),
                            egui::Align2::RIGHT_CENTER,
                            &row.version,
                            egui::FontId::monospace(11.),
                            theme.text_3,
                        );
                        content.max.x -= 88.;
                    }
                    ui.painter().with_clip_rect(content).text(
                        content.left_center(),
                        egui::Align2::LEFT_CENTER,
                        &row.display_name,
                        egui::FontId::proportional(13.),
                        theme.text,
                    );
                    response.on_hover_text(&row.name);
                }
            });
    };
    if split {
        egui::Panel::left("packages")
            .exact_size((ui.available_width() * 0.43).clamp(230., 540.))
            .resizable(false)
            .frame(egui::Frame::NONE.fill(theme.panel))
            .show(ui, |ui| list(ui, model));
    } else {
        ui.allocate_ui(
            vec2(ui.available_width(), (ui.available_height() * 0.5).max(72.)),
            |ui| list(ui, model),
        );
        ui.separator();
    }
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .inner_margin(Margin::same(16))
        .show(ui, |ui| {
            ui.set_min_size(ui.available_size());
            model.details(ui, theme)
        });
}

// ── Scene Validator ──────────────────────────────────────────────────────────────────────────────

pub fn show_scene_validator(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let report = &state.validation_report_raw;

    let has_report = !report.is_null();
    let error_count = report
        .get("errorCount")
        .and_then(|v| v.as_u64())
        .unwrap_or(0);
    let warn_count = report
        .get("warningCount")
        .and_then(|v| v.as_u64())
        .unwrap_or(0);
    let issues = &state.validation_issues;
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
            ui.set_width(ui.available_width());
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

    let mut select_target_path = None;
    let filter = &state.validator_severity_filter;
    let matches = |issue: &&ValidationIssue| {
        filter.eq_ignore_ascii_case("all") || issue.severity.eq_ignore_ascii_case(filter)
    };
    egui::ScrollArea::vertical()
        .id_salt("scene_validator_scroll")
        .show(ui, |ui| {
            ui.add_space(8.);
            if !has_report {
                ui.weak(
                    "Run Validation to check open scenes for missing scripts and broken references.",
                );
                return;
            }
            if issues.is_empty() {
                ui.colored_label(theme.sem_ok, "Scene Valid — 0 issues found.");
                return;
            }
            let wide = ui.available_width() >= 640.;
            let mut visible = issues.iter().filter(matches).peekable();
            if visible.peek().is_none() {
                ui.weak("No issues match the selected severity filter.");
                return;
            }
            let selected_path = state
                .active_selection_id
                .as_deref()
                .and_then(|id| state.find_gameobject(id))
                .map(|go| go.path.trim_start_matches('/'));
            if wide {
                validation_columns(ui, &theme, None, false);
            }
            for issue in visible {
                let selected = selected_path.is_some_and(|path| {
                    !issue.game_object_path.is_empty()
                        && path == issue.game_object_path.trim_start_matches('/')
                });
                if issue_row(ui, &theme, issue, wide, selected) {
                    select_target_path = Some(issue.game_object_path.clone());
                }
                ui.separator();
            }
        });

    if let Some(go_path) = select_target_path {
        let trimmed = go_path.trim_start_matches('/');
        let nodes = state.all_gameobjects_flat();
        let found_id = nodes
            .iter()
            .find(|n| n.path.trim_start_matches('/') == trimmed)
            .or_else(|| {
                let mut possible = nodes.iter().filter(|n| {
                    n.name == trimmed
                        || n.path
                            .strip_suffix(trimmed)
                            .is_some_and(|s| s.ends_with('/'))
                });
                let first = possible.next()?;
                possible.next().is_none().then_some(first)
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

fn severity_style(theme: &Theme, issue: &ValidationIssue) -> (Color32, IconKind) {
    if issue.severity.eq_ignore_ascii_case("error") {
        (theme.sem_err, IconKind::Error)
    } else if issue.severity.eq_ignore_ascii_case("warning") {
        (theme.sem_warn, IconKind::Warning)
    } else {
        (theme.sem_prefab, IconKind::Info)
    }
}
fn validation_columns(
    ui: &mut Ui,
    theme: &Theme,
    issue: Option<&ValidationIssue>,
    selected: bool,
) -> egui::Response {
    let fill = if issue.is_none() {
        theme.chrome
    } else if selected {
        theme.selected
    } else {
        Color32::TRANSPARENT
    };
    egui::Frame::NONE
        .fill(fill)
        .inner_margin(Margin::symmetric(10, 5))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            let w = (ui.available_width() - 152.).max(0.);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 8.;
                let fields = if let Some(row) = issue {
                    let (ink, icon) = severity_style(theme, row);
                    widgets::icon_widget(ui, 16., icon, ink);
                    ui.add_sized(
                        [92., 26.],
                        egui::Label::new(RichText::new(&row.severity).color(ink)).truncate(),
                    );
                    [&row.message[..], &row.game_object_path, &row.component]
                } else {
                    ui.add_sized(
                        [116., 26.],
                        egui::Label::new(crate::theme::heading("Severity")),
                    );
                    ["Issue", "Object", "Component"]
                };
                for (name, ratio) in fields.into_iter().zip([0.4, 0.32, 0.28]) {
                    let text = if issue.is_some() {
                        RichText::new(name).color(theme.text)
                    } else {
                        crate::theme::heading(name)
                    };
                    ui.allocate_ui_with_layout(
                        vec2(w * ratio, 26.),
                        egui::Layout::left_to_right(egui::Align::Center),
                        |ui| {
                            ui.set_width(w * ratio);
                            ui.add(egui::Label::new(text).truncate())
                                .on_hover_text(name);
                        },
                    );
                }
            });
        })
        .response
}

fn issue_row(
    ui: &mut Ui,
    theme: &Theme,
    issue: &ValidationIssue,
    wide: bool,
    selected: bool,
) -> bool {
    let (ink, icon) = severity_style(theme, issue);
    let has_go = !issue.game_object_path.is_empty();
    let body = if wide {
        validation_columns(ui, theme, Some(issue), selected).on_hover_ui(|ui| {
            ui.monospace(&issue.code);
            if !issue.field.is_empty() {
                ui.monospace(&issue.field);
            }
            ui.label(&issue.message);
        })
    } else {
        egui::Frame::NONE
            .fill(if selected {
                theme.selected
            } else {
                Color32::TRANSPARENT
            })
            .inner_margin(Margin::symmetric(10, 5))
            .show(ui, |ui| {
                ui.set_width(ui.available_width());
                ui.horizontal_wrapped(|ui| {
                    widgets::icon_widget(ui, 16., icon, ink);
                    ui.label(RichText::new(&issue.code).monospace().color(ink));
                    ui.label(&issue.component);
                });
                if has_go {
                    ui.weak(&issue.game_object_path);
                }
                if !issue.field.is_empty() {
                    ui.monospace(&issue.field);
                }
                ui.label(&issue.message);
            })
            .response
    };
    if !has_go {
        return false;
    }
    let resp = body
        .interact(Sense::click())
        .on_hover_text("Select and frame object");
    if resp.hovered() {
        ui.painter().rect_filled(resp.rect, 0, theme.hover);
    }
    resp.clicked()
}

// ── Parsers & Helpers ────────────────────────────────────────────────────────────────────────────

struct PackageRow {
    direct: bool,
    keywords: String,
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
        direct,
        keywords: format!("{name} {display_name} {source} {description} {version}").to_lowercase(),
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

pub(crate) struct ValidationIssue {
    severity: String,
    code: String,
    game_object_path: String,
    component: String,
    field: String,
    message: String,
}

pub(crate) fn parse_validation_issue(v: &Value) -> ValidationIssue {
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
            .get("objectPath")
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
