//! Unity-style Console panel with Clear/Collapse/Clear-on-Play/Clear-on-Recompile/Clear-on-Build/
//! Error-Pause controls, live semantic severity count pills, cached zero-alloc Collapse grouping
//! with count badges, virtualized scrollable log list, and a resizable stack trace detail pane
//! with single-click & double-click external IDE navigation (`file.cs:line`).

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, RefreshFlags},
    state::EditorState,
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{Align2, Color32, CornerRadius, FontId, Margin, Rect, Sense, Stroke, Ui, pos2, vec2};
use std::{
    collections::HashMap,
    path::{Path, PathBuf},
};
use unbound_mcp::{ConsoleEntry, ConsoleLevel};

const LOG_ROW_H: f32 = 24.0;

#[derive(Clone, Debug, PartialEq, Eq)]
struct ConsoleCacheKey {
    last_seq: u64,
    entries_len: usize,
    collapse: bool,
    show_info: bool,
    show_warn: bool,
    show_err: bool,
    query: String,
}

#[derive(Clone, Copy, Debug)]
struct CachedLogRow {
    entry_idx: usize,
    count: usize,
}

/// Cached filtered/collapsed Console row index table so steady frames perform zero heap
/// allocations or O(N) scans during Console rendering.
#[derive(Default)]
pub(crate) struct ConsoleDisplayCache {
    key: Option<ConsoleCacheKey>,
    rows: Vec<CachedLogRow>,
}

impl ConsoleDisplayCache {
    fn ensure_fresh(&mut self, state: &EditorState) {
        let query_trimmed = state.console_search.trim();
        let matches_key = self.key.as_ref().is_some_and(|k| {
            k.last_seq == state.console_last_seq
                && k.entries_len == state.console_entries.len()
                && k.collapse == state.console_collapse
                && k.show_info == state.console_show_info
                && k.show_warn == state.console_show_warn
                && k.show_err == state.console_show_err
                && k.query.eq_ignore_ascii_case(query_trimmed)
        });
        if matches_key {
            return;
        }

        let query = query_trimmed.to_ascii_lowercase();
        self.rows.clear();
        let mut collapse_index: HashMap<(ConsoleLevel, &str), usize> = if state.console_collapse {
            HashMap::with_capacity(state.console_entries.len().min(256))
        } else {
            HashMap::new()
        };

        for (entry_idx, entry) in state.console_entries.iter().enumerate() {
            if !level_visible(entry.level, state) {
                continue;
            }
            if !query.is_empty() {
                let msg_match = contains_ascii_case_insensitive(&entry.message, &query);
                let trace_match = entry
                    .stack_trace
                    .as_deref()
                    .is_some_and(|st| contains_ascii_case_insensitive(st, &query));
                if !msg_match && !trace_match {
                    continue;
                }
            }

            if state.console_collapse {
                let key = (entry.level, entry.message.as_str());
                if let Some(&existing_idx) = collapse_index.get(&key) {
                    self.rows[existing_idx].count += 1;
                    self.rows[existing_idx].entry_idx = entry_idx;
                } else {
                    collapse_index.insert(key, self.rows.len());
                    self.rows.push(CachedLogRow {
                        entry_idx,
                        count: 1,
                    });
                }
            } else {
                self.rows.push(CachedLogRow {
                    entry_idx,
                    count: 1,
                });
            }
        }

        self.key = Some(ConsoleCacheKey {
            last_seq: state.console_last_seq,
            entries_len: state.console_entries.len(),
            collapse: state.console_collapse,
            show_info: state.console_show_info,
            show_warn: state.console_show_warn,
            show_err: state.console_show_err,
            query,
        });
    }
}

fn contains_ascii_case_insensitive(haystack: &str, needle_lower: &str) -> bool {
    let h = haystack.as_bytes();
    let n = needle_lower.as_bytes();
    if n.is_empty() {
        return true;
    }
    if n.len() > h.len() {
        return false;
    }
    h.windows(n.len()).any(|w| {
        w.iter()
            .zip(n.iter())
            .all(|(&a, &b)| a.to_ascii_lowercase() == b)
    })
}

struct DisplayLogRow<'a> {
    entry: &'a ConsoleEntry,
    count: usize,
}

pub fn show(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // 1. Top subbar: Clear (+ Clear options dropdown), Collapse, Clear on Play, Error Pause,
    //    Search, and right-aligned semantic count pills.
    egui::Panel::top(ui.scope_id().with("console_subbar"))
        .exact_size(28.0)
        .frame(
            egui::Frame::NONE
                .fill(theme.chrome)
                .stroke(Stroke::new(1.0, theme.border))
                .inner_margin(Margin::symmetric(6, 3)),
        )
        .show(ui, |ui| {
            let subbar_w = ui.available_width().max(1.0);
            ui.set_max_width(subbar_w);
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 4.0;

                if subbar_toggle_btn(ui, &theme, false, "Clear")
                    .on_hover_text("Clear Console")
                    .clicked()
                {
                    let _ = bridge.shared().console_clear();
                    state.console_entries.clear();
                    state.console_selected_seq = None;
                    state.console_counts = bridge.shared().console_counts();
                }

                widgets::icon_menu(
                    ui,
                    &theme,
                    IconKind::ChevronDown,
                    "Clear options",
                    false,
                    |ui| {
                        ui.set_min_width(155.0);
                        ui.checkbox(&mut state.console_clear_on_play, "Clear on Play");
                        ui.checkbox(&mut state.console_clear_on_build, "Clear on Build");
                        ui.checkbox(&mut state.console_clear_on_recompile, "Clear on Recompile");
                    },
                );

                if subbar_toggle_btn(ui, &theme, state.console_collapse, "Collapse")
                    .on_hover_text("Collapse identical log messages")
                    .clicked()
                {
                    state.console_collapse = !state.console_collapse;
                }

                if subbar_toggle_btn(ui, &theme, state.console_clear_on_play, "Clear on Play")
                    .on_hover_text("Clear Console when entering Play Mode")
                    .clicked()
                {
                    state.console_clear_on_play = !state.console_clear_on_play;
                }

                if subbar_toggle_btn(ui, &theme, state.console_error_pause, "Error Pause")
                    .on_hover_text(
                        "Pause Play Mode automatically when an Error, Assert, or Exception logs",
                    )
                    .clicked()
                {
                    state.console_error_pause = !state.console_error_pause;
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                console_error_pause: Some(state.console_error_pause),
                                ..Default::default()
                            }),
                        },
                        "Toggle Error Pause",
                        RefreshFlags::NONE,
                    );
                }

                // Right-aligned toggleable Unity semantic pills + search field filling center.
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.spacing_mut().item_spacing.x = 4.0;

                    let err_total = state.console_counts.errors + state.console_counts.exceptions;
                    let mut err_buf = [0u8; 16];
                    let err_text = format_prefixed_count("Err ", err_total, &mut err_buf);
                    if widgets::pill_badge(
                        ui,
                        theme.sem_err_bg,
                        theme.sem_err,
                        theme.sem_err,
                        err_text,
                        state.console_show_err,
                    )
                    .on_hover_text("Toggle Errors & Exceptions")
                    .clicked()
                    {
                        state.console_show_err = !state.console_show_err;
                    }

                    let mut warn_buf = [0u8; 16];
                    let warn_text = format_prefixed_count(
                        "Warn ",
                        state.console_counts.warnings,
                        &mut warn_buf,
                    );
                    if widgets::pill_badge(
                        ui,
                        theme.sem_warn_bg,
                        theme.sem_warn,
                        theme.sem_warn,
                        warn_text,
                        state.console_show_warn,
                    )
                    .on_hover_text("Toggle Warnings")
                    .clicked()
                    {
                        state.console_show_warn = !state.console_show_warn;
                    }

                    let mut info_buf = [0u8; 16];
                    let info_text =
                        format_prefixed_count("Info ", state.console_counts.logs, &mut info_buf);
                    if widgets::pill_badge(
                        ui,
                        theme.selected,
                        theme.text_2,
                        theme.border_strong,
                        info_text,
                        state.console_show_info,
                    )
                    .on_hover_text("Toggle Info Logs")
                    .clicked()
                    {
                        state.console_show_info = !state.console_show_info;
                    }

                    // Search box fills remaining width cleanly without widening the pane.
                    let rem_w = ui.available_width();
                    if rem_w >= 72.0 {
                        ui.allocate_ui_with_layout(
                            vec2(rem_w, 20.0),
                            egui::Layout::left_to_right(egui::Align::Center),
                            |ui| {
                                ui.set_max_width(rem_w);
                                widgets::search_field(
                                    ui,
                                    &theme,
                                    &mut state.console_search,
                                    "Search",
                                );
                            },
                        );
                    }
                });
            });
        });

    // 2. Bottom resizable selectable stack trace detail pane with Click-to-IDE links.
    let selected_entry = state
        .console_selected_seq
        .and_then(|seq| state.console_entries.iter().find(|e| e.seq == seq))
        .cloned();

    let mut copy_toast = false;
    let mut open_ide_frame: Option<StackFrameLocation> = None;
    let mut locate_in_project: Option<StackFrameLocation> = None;
    egui::Panel::bottom(ui.scope_id().with("console_detail_pane"))
        .resizable(true)
        .default_size(112.0)
        .min_size(60.0)
        .max_size(340.0)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .stroke(Stroke::new(1.0, theme.border))
                .inner_margin(Margin::same(6)),
        )
        .show(ui, |ui| {
            if let Some(entry) = selected_entry.as_ref() {
                let (icon, color, level_label) = level_visuals(entry.level, &theme);
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.0;
                    widgets::icon_widget(ui, 13.0, icon, color);
                    ui.label(
                        egui::RichText::new(level_label)
                            .size(11.0)
                            .strong()
                            .color(color),
                    );
                    let mut ts_buf = [0u8; 16];
                    ui.label(
                        egui::RichText::new(format_timestamp_buf(entry.timestamp_ms, &mut ts_buf))
                            .font(FontId::monospace(10.5))
                            .color(theme.text_3),
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui
                            .add(
                                egui::Button::new(
                                    egui::RichText::new("Copy").size(10.5).color(theme.text),
                                )
                                .fill(theme.elevated)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            let mut full = entry.message.clone();
                            if let Some(st) = entry.stack_trace.as_deref()
                                && !st.trim().is_empty()
                            {
                                full.push('\n');
                                full.push_str(st);
                            }
                            ui.ctx().copy_text(full);
                            copy_toast = true;
                        }
                        if let Some(first_frame) = first_stack_frame_location(entry)
                            && ui
                                .add(
                                    egui::Button::new(
                                        egui::RichText::new("Open in IDE")
                                            .size(10.5)
                                            .color(theme.sem_prefab),
                                    )
                                    .fill(theme.elevated)
                                    .stroke(Stroke::new(1.0, theme.border))
                                    .corner_radius(theme.small_radius()),
                                )
                                .on_hover_text(format!(
                                    "Open {}:{} in external code editor",
                                    first_frame.path,
                                    first_frame.line.unwrap_or(1)
                                ))
                                .clicked()
                        {
                            open_ide_frame = Some(first_frame);
                        }
                    });
                });

                ui.add_space(4.0);
                egui::ScrollArea::vertical()
                    .id_salt("console_detail_scroll")
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        let detail_w = ui.available_width().max(80.0);
                        ui.set_max_width(detail_w);
                        if let Some(msg_frame) = parse_stack_frame_location(&entry.message) {
                            let alt_held = ui.input(|i| i.modifiers.alt);
                            let resp = ui
                                .add(
                                    egui::Label::new(
                                        egui::RichText::new(&entry.message)
                                            .font(FontId::monospace(11.0))
                                            .color(theme.sem_prefab)
                                            .underline(),
                                    )
                                    .wrap()
                                    .sense(Sense::click()),
                                )
                                .on_hover_cursor(egui::CursorIcon::PointingHand)
                                .on_hover_text(format!(
                                    "Click to open {}:{} in IDE\nAlt+Click to locate in Project Browser",
                                    msg_frame.path,
                                    msg_frame.line.unwrap_or(1)
                                ));
                            if resp.clicked() {
                                if alt_held {
                                    locate_in_project = Some(msg_frame);
                                } else {
                                    open_ide_frame = Some(msg_frame);
                                }
                            }
                        } else {
                            let mut msg_text = entry.message.clone();
                            ui.add(
                                egui::TextEdit::multiline(&mut msg_text)
                                    .font(FontId::monospace(11.0))
                                    .frame(egui::Frame::NONE)
                                    .desired_width(detail_w)
                                    .desired_rows(1)
                                    .interactive(true),
                            );
                        }
                        if let Some(st) = entry.stack_trace.as_deref()
                            && !st.trim().is_empty()
                        {
                            ui.add_space(4.0);
                            ui.separator();
                            ui.add_space(2.0);
                            let alt_held = ui.input(|i| i.modifiers.alt);
                            for line in st.lines() {
                                let trimmed = line.trim();
                                if trimmed.is_empty() {
                                    continue;
                                }
                                if let Some(frame) = parse_stack_frame_location(trimmed) {
                                    let resp = ui
                                        .add(
                                            egui::Label::new(
                                                egui::RichText::new(trimmed)
                                                    .font(FontId::monospace(10.5))
                                                    .color(theme.sem_prefab)
                                                    .underline(),
                                            )
                                            .wrap()
                                            .sense(Sense::click()),
                                        )
                                        .on_hover_cursor(egui::CursorIcon::PointingHand)
                                        .on_hover_text(format!(
                                            "Click to open {}:{} in external IDE\nAlt+Click to locate in Project Browser",
                                            frame.path,
                                            frame.line.unwrap_or(1)
                                        ));
                                    if resp.clicked() {
                                        if alt_held {
                                            locate_in_project = Some(frame.clone());
                                        } else {
                                            open_ide_frame = Some(frame.clone());
                                        }
                                    }
                                    resp.context_menu(|ui| {
                                        if ui.button("Open in External Editor").clicked() {
                                            open_ide_frame = Some(frame.clone());
                                            ui.close();
                                        }
                                        if ui.button("Locate in Project Browser").clicked() {
                                            locate_in_project = Some(frame.clone());
                                            ui.close();
                                        }
                                    });
                                } else {
                                    ui.add(
                                        egui::Label::new(
                                            egui::RichText::new(trimmed)
                                                .font(FontId::monospace(10.5))
                                                .color(theme.text_2),
                                        )
                                        .wrap(),
                                    );
                                }
                            }
                        }
                    });
            } else {
                ui.centered_and_justified(|ui| {
                    ui.add(
                        egui::Label::new(
                            egui::RichText::new(
                                "Select a console entry to inspect details and stack trace",
                            )
                            .size(11.0)
                            .color(theme.text_3),
                        )
                        .wrap(),
                    );
                });
            }
        });

    if copy_toast {
        state.toast("Copied log entry to clipboard");
    }

    // 3. Refresh cached filtered/collapsed view of console entries (zero per-frame allocs).
    let mut cache = std::mem::take(&mut state.console_display_cache);
    cache.ensure_fresh(state);

    // 4. Scrollable virtualized log list.
    let mut newly_selected: Option<u64> = None;
    let mut copied_row_text: Option<String> = None;
    let mut double_click_frame: Option<StackFrameLocation> = None;

    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::ZERO),
        )
        .show(ui, |ui| {
            if cache.rows.is_empty() {
                ui.centered_and_justified(|ui| {
                    let hint = if state.console_entries.is_empty() {
                        "Console is empty"
                    } else {
                        "No entries match current filters"
                    };
                    ui.label(egui::RichText::new(hint).size(11.5).color(theme.text_3));
                });
                return;
            }

            egui::ScrollArea::vertical()
                .id_salt("console_log_scroll")
                .auto_shrink([false, false])
                .stick_to_bottom(true)
                .show_rows(ui, LOG_ROW_H, cache.rows.len(), |ui, range| {
                    let list_w = ui.available_width().max(1.0);
                    ui.set_max_width(list_w);
                    ui.spacing_mut().item_spacing.y = 0.0;
                    for idx in range {
                        let cached = cache.rows[idx];
                        let Some(entry) = state.console_entries.get(cached.entry_idx) else {
                            continue;
                        };
                        let row = DisplayLogRow {
                            entry,
                            count: cached.count,
                        };
                        let is_selected = state.console_selected_seq == Some(row.entry.seq);
                        let resp = paint_log_row(
                            ui,
                            &theme,
                            &row,
                            idx,
                            is_selected,
                            state.console_collapse,
                        );
                        if resp.clicked() {
                            newly_selected = Some(row.entry.seq);
                        }
                        if resp.double_clicked() {
                            newly_selected = Some(row.entry.seq);
                            if let Some(frame) = first_stack_frame_location(row.entry) {
                                double_click_frame = Some(frame);
                            } else {
                                let mut text = row.entry.message.clone();
                                if let Some(st) = row.entry.stack_trace.as_deref()
                                    && !st.trim().is_empty()
                                {
                                    text.push('\n');
                                    text.push_str(st);
                                }
                                copied_row_text = Some(text);
                            }
                        }
                    }
                });
        });

    state.console_display_cache = cache;

    if let Some(seq) = newly_selected {
        state.console_selected_seq = Some(seq);
    }
    if let Some(frame) = open_ide_frame.or(double_click_frame) {
        let project_root = Path::new(&state.status.project_path);
        match open_in_external_ide_with_args(
            project_root,
            &frame.path,
            frame.line,
            state.external_script_editor.as_deref(),
            state.external_script_editor_args.as_deref(),
        ) {
            Ok(editor_name) => {
                let loc = match frame.line {
                    Some(l) => format!("{}:{l}", frame.path),
                    None => frame.path,
                };
                state.toast(format!("Opened {loc} in {editor_name}"));
            }
            Err(err) => {
                // Fall back to locating in Project Browser and reporting the error cleanly.
                locate_frame_in_project(state, &frame);
                state.toast(format!("IDE launch failed ({err}); located in Project"));
            }
        }
    } else if let Some(frame) = locate_in_project {
        locate_frame_in_project(state, &frame);
    }
    if let Some(text) = copied_row_text {
        ui.ctx().copy_text(text);
        state.toast("Copied log entry to clipboard");
    }
}

fn locate_frame_in_project(state: &mut EditorState, frame: &StackFrameLocation) {
    if let Some((parent, _)) = frame.path.rsplit_once('/') {
        state.project_current_folder = parent.to_string();
        let mut cur = String::new();
        for seg in parent.split('/') {
            if !cur.is_empty() {
                cur.push('/');
            }
            cur.push_str(seg);
            if state.project_expanded_folders.insert(cur.clone()) {
                state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
            }
        }
    }
    state.selected_asset_path = Some(frame.path.clone());
    state.inspector_dirty = true;
    state.open_tab(crate::layout::EditorTab::Project);
    let loc = match frame.line {
        Some(l) => format!("{}:{l}", frame.path),
        None => frame.path.clone(),
    };
    state.toast(format!("Located {loc}"));
}

fn paint_log_row(
    ui: &mut Ui,
    theme: &Theme,
    row: &DisplayLogRow<'_>,
    idx: usize,
    is_selected: bool,
    collapse_mode: bool,
) -> egui::Response {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(avail_w, LOG_ROW_H), Sense::click());
    if ui.is_rect_visible(rect) {
        let row_clip = rect.intersect(ui.clip_rect());
        let painter = ui.painter().with_clip_rect(row_clip);
        if is_selected {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.selected_strong);
        } else if resp.hovered() {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.hover);
        } else if idx % 2 == 1 {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.panel_alt);
        }

        let (icon, icon_col, _) = level_visuals(row.entry.level, theme);
        let icon_rect =
            Rect::from_center_size(pos2(rect.left() + 14.0, rect.center().y), vec2(13.0, 13.0));
        widgets::paint_icon(&painter, icon_rect, icon, icon_col);

        // Timestamp
        let mut ts_buf = [0u8; 16];
        let ts = format_timestamp_buf(row.entry.timestamp_ms, &mut ts_buf);
        let ts_galley =
            painter.layout_no_wrap(ts.to_owned(), FontId::monospace(10.5), theme.text_3);
        let ts_x = icon_rect.right() + 7.0;
        painter.galley(
            pos2(ts_x, rect.center().y - ts_galley.size().y * 0.5),
            ts_galley.clone(),
            theme.text_3,
        );

        // Optional Collapse count pill badge on the right
        let mut right_edge = rect.right() - 8.0;
        if collapse_mode {
            let mut cnt_buf = [0u8; 8];
            let count_str = format_count_buf(row.count, &mut cnt_buf);
            let pill_galley =
                painter.layout_no_wrap(count_str.to_owned(), FontId::monospace(10.0), theme.text);
            let pill_w = (pill_galley.size().x + 12.0).max(24.0);
            let pill_rect = Rect::from_center_size(
                pos2(right_edge - pill_w * 0.5, rect.center().y),
                vec2(pill_w, 16.0),
            );
            painter.rect(
                pill_rect,
                CornerRadius::same(8),
                theme.elevated,
                Stroke::new(1.0, theme.border_strong),
                egui::StrokeKind::Inside,
            );
            painter.galley(
                pos2(
                    pill_rect.center().x - pill_galley.size().x * 0.5,
                    pill_rect.center().y - pill_galley.size().y * 0.5,
                ),
                pill_galley,
                theme.text,
            );
            right_edge = pill_rect.left() - 6.0;
        }

        // First line of message, strictly truncated with ellipsis to available row width.
        let msg_left = ts_x + ts_galley.size().x + 7.0;
        let msg_w = (right_edge - msg_left).max(0.0);
        if msg_w >= 8.0 {
            let msg_rect = Rect::from_min_max(
                pos2(msg_left, rect.top()),
                pos2(msg_left + msg_w, rect.bottom()),
            );
            let first_line = row
                .entry
                .message
                .lines()
                .next()
                .unwrap_or(row.entry.message.as_str());
            let capped = truncate_str_bytes(first_line, 512);
            let msg_col = match row.entry.level {
                ConsoleLevel::Error | ConsoleLevel::Assert | ConsoleLevel::Exception => {
                    theme.sem_err
                }
                ConsoleLevel::Warning => theme.sem_warn,
                ConsoleLevel::Log => theme.text,
            };
            let mut job = egui::text::LayoutJob::single_section(
                capped.to_owned(),
                egui::TextFormat::simple(FontId::proportional(11.5), msg_col),
            );
            job.wrap = egui::text::TextWrapping {
                max_width: msg_w,
                max_rows: 1,
                break_anywhere: true,
                overflow_character: Some('…'),
            };
            let msg_galley = painter.layout_job(job);
            painter.with_clip_rect(msg_rect.intersect(row_clip)).galley(
                pos2(msg_rect.left(), rect.center().y - msg_galley.size().y * 0.5),
                msg_galley,
                msg_col,
            );
        }
    }
    resp
}

fn subbar_toggle_btn(ui: &mut Ui, theme: &Theme, active: bool, label: &str) -> egui::Response {
    let galley = ui.painter().layout_no_wrap(
        label.to_string(),
        FontId::proportional(11.0),
        if active { theme.text } else { theme.text_2 },
    );
    let (rect, resp) = ui.allocate_exact_size(vec2(galley.size().x + 14.0, 20.0), Sense::click());
    if ui.is_rect_visible(rect) {
        let fill = if active {
            theme.selected_strong
        } else if resp.hovered() {
            theme.hover
        } else {
            Color32::TRANSPARENT
        };
        let stroke = if active {
            Stroke::new(1.0, theme.border_strong)
        } else {
            Stroke::NONE
        };
        ui.painter().rect(
            rect,
            theme.small_radius(),
            fill,
            stroke,
            egui::StrokeKind::Inside,
        );
        ui.painter().text(
            rect.center(),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(11.0),
            if active || resp.hovered() {
                theme.text
            } else {
                theme.text_2
            },
        );
    }
    resp
}

fn level_visible(level: ConsoleLevel, state: &EditorState) -> bool {
    match level {
        ConsoleLevel::Log => state.console_show_info,
        ConsoleLevel::Warning => state.console_show_warn,
        ConsoleLevel::Error | ConsoleLevel::Assert | ConsoleLevel::Exception => {
            state.console_show_err
        }
    }
}

fn level_visuals(level: ConsoleLevel, theme: &Theme) -> (IconKind, Color32, &'static str) {
    match level {
        ConsoleLevel::Log => (IconKind::Info, theme.text_2, "Log"),
        ConsoleLevel::Warning => (IconKind::Warning, theme.sem_warn, "Warning"),
        ConsoleLevel::Error => (IconKind::Error, theme.sem_err, "Error"),
        ConsoleLevel::Assert => (IconKind::Error, theme.sem_err, "Assert"),
        ConsoleLevel::Exception => (IconKind::Error, theme.sem_err, "Exception"),
    }
}

fn format_count_buf(n: usize, buf: &mut [u8; 8]) -> &str {
    use std::io::Write as _;
    let mut cur = std::io::Cursor::new(&mut buf[..]);
    if n > 999 {
        let _ = cur.write_all(b"999+");
    } else {
        let _ = write!(cur, "{n}");
    }
    let len = cur.position() as usize;
    std::str::from_utf8(&buf[..len]).unwrap_or("0")
}

fn format_prefixed_count<'a>(prefix: &'a str, n: usize, buf: &'a mut [u8; 16]) -> &'a str {
    use std::io::Write as _;
    let mut cur = std::io::Cursor::new(&mut buf[..]);
    let _ = cur.write_all(prefix.as_bytes());
    if n > 999 {
        let _ = cur.write_all(b"999+");
    } else {
        let _ = write!(cur, "{n}");
    }
    let len = cur.position() as usize;
    std::str::from_utf8(&buf[..len]).unwrap_or(prefix)
}

fn truncate_str_bytes(s: &str, max_bytes: usize) -> &str {
    if s.len() <= max_bytes {
        return s;
    }
    let mut end = max_bytes;
    while end > 0 && !s.is_char_boundary(end) {
        end -= 1;
    }
    &s[..end]
}

fn format_timestamp_buf(timestamp_ms: u64, buf: &mut [u8; 16]) -> &str {
    use std::io::Write as _;
    let total_secs = timestamp_ms / 1000;
    let hours = (total_secs / 3600) % 24;
    let mins = (total_secs / 60) % 60;
    let secs = total_secs % 60;
    let mut cur = std::io::Cursor::new(&mut buf[..]);
    let _ = write!(cur, "[{hours:02}:{mins:02}:{secs:02}]");
    let len = cur.position() as usize;
    std::str::from_utf8(&buf[..len]).unwrap_or("[00:00:00]")
}

// ── Stack Frame Parsing & External IDE Launcher ──────────────────────────────────────────────────

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct StackFrameLocation {
    pub path: String,
    pub line: Option<u32>,
}

/// Returns the first clickable project source location in a console entry's stack trace (falling
/// back to its message line for C# compiler diagnostics).
pub fn first_stack_frame_location(entry: &ConsoleEntry) -> Option<StackFrameLocation> {
    if let Some(st) = entry.stack_trace.as_deref() {
        for line in st.lines() {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            if let Some(loc) = parse_stack_frame_location(trimmed) {
                return Some(loc);
            }
        }
    }
    for line in entry.message.lines() {
        if let Some(loc) = parse_stack_frame_location(line.trim()) {
            return Some(loc);
        }
    }
    None
}

/// Parses Unity / Mono / CoreCLR stack trace lines and C# compiler diagnostics containing
/// `Assets/...` or `Packages/...` source paths and optional line numbers:
/// - `PlayerController:Update () (at Assets/Scripts/PlayerController.cs:42)`
/// - `at Namespace.Type:Method () [0x00001] in Assets/Path/File.cs:42`
/// - `at Game.Enemy.Tick() in /abs/path/Assets/Scripts/Enemy.cs:line 108`
/// - `Assets/Scripts/Foo.cs(42,10): error CS1002: ; expected`
pub fn parse_stack_frame_location(line: &str) -> Option<StackFrameLocation> {
    let normalized = line.replace('\\', "/");
    let start = normalized
        .find("Assets/")
        .or_else(|| normalized.find("Packages/"))?;
    let tail = &normalized[start..];

    // Compiler diagnostic format: `Assets/Scripts/Foo.cs(42,10): ...`
    if let Some(open_paren) = tail.find('(') {
        let before = tail[..open_paren].trim();
        let after = &tail[open_paren + 1..];
        if let Some(close_paren) = after.find(')')
            && is_supported_source_path(before)
        {
            let inside = after[..close_paren].trim();
            let line_str = inside.split(',').next().unwrap_or("").trim();
            if let Ok(num) = line_str.parse::<u32>() {
                return Some(StackFrameLocation {
                    path: before.to_string(),
                    line: Some(num),
                });
            }
        }
    }

    let end = tail
        .find(|c: char| c == ')' || c == ']' || c == '"' || c == '\'')
        .unwrap_or(tail.len());
    let slice = tail[..end].trim();
    if let Some((path_part, rest)) = slice.rsplit_once(':') {
        let candidate_path = path_part.trim();
        let trimmed_rest = rest.trim();
        let line_digits = trimmed_rest
            .strip_prefix("line ")
            .unwrap_or(trimmed_rest)
            .split(|c: char| !c.is_ascii_digit())
            .next()
            .unwrap_or("");
        if !line_digits.is_empty()
            && is_supported_source_path(candidate_path)
            && let Ok(num) = line_digits.parse::<u32>()
        {
            return Some(StackFrameLocation {
                path: candidate_path.to_string(),
                line: Some(num),
            });
        }
    }
    if is_supported_source_path(slice) {
        return Some(StackFrameLocation {
            path: slice.to_string(),
            line: None,
        });
    }
    None
}

fn is_supported_source_path(path: &str) -> bool {
    let lower = path.to_ascii_lowercase();
    lower.ends_with(".cs")
        || lower.ends_with(".shader")
        || lower.ends_with(".hlsl")
        || lower.ends_with(".cginc")
        || lower.ends_with(".compute")
        || lower.ends_with(".uss")
        || lower.ends_with(".uxml")
}

/// Safe, shell-free external IDE launch specification (direct `program` + `args` array).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct IdeLaunchSpec {
    pub display_name: String,
    pub program: String,
    pub args: Vec<String>,
}

/// Builds a safe, shell-free command specification to open `abs_path` at optional `line` in the
/// user's configured or auto-detected external IDE.
///
/// Detection priority:
/// 1. Explicit `editor_prefs_app` (e.g. Unity `EditorPrefs` `kScriptsDefaultApp` or GUI override)
/// 2. `$VISUAL` / `$EDITOR` environment variables
/// 3. Installed GUI code editors on `PATH` (`code`, `cursor`, `rider`, `codium`, `subl`)
/// 4. Platform file-opener fallback (`xdg-open` / `open` / `explorer`)
pub fn build_ide_launch_spec(
    abs_path: &Path,
    line: Option<u32>,
    editor_prefs_app: Option<&str>,
    env_visual: Option<&str>,
    env_editor: Option<&str>,
    available_on_path: impl FnMut(&str) -> bool,
) -> IdeLaunchSpec {
    build_ide_launch_spec_with_args(
        abs_path,
        None,
        line,
        editor_prefs_app,
        None,
        env_visual,
        env_editor,
        available_on_path,
    )
}

/// Extended IDE launch builder supporting an optional custom argument template
/// (`$(File)`, `$(Line)`, `$(Column)`, `$(ProjectPath)`) configured in `Preferences -> External Tools`.
#[allow(clippy::too_many_arguments)]
pub fn build_ide_launch_spec_with_args(
    abs_path: &Path,
    project_root: Option<&Path>,
    line: Option<u32>,
    editor_prefs_app: Option<&str>,
    custom_args_template: Option<&str>,
    env_visual: Option<&str>,
    env_editor: Option<&str>,
    mut available_on_path: impl FnMut(&str) -> bool,
) -> IdeLaunchSpec {
    let path_str = abs_path.to_string_lossy().into_owned();

    // 1. Explicit EditorPrefs / user-configured editor
    if let Some(raw) = editor_prefs_app.map(str::trim).filter(|s| !s.is_empty())
        && !raw.eq_ignore_ascii_case("internal")
        && !raw.eq_ignore_ascii_case("open by file extension")
    {
        if let Some(tmpl) = custom_args_template
            .map(str::trim)
            .filter(|s| !s.is_empty())
            && let Some(spec) = spec_for_custom_template(raw, tmpl, &path_str, project_root, line)
        {
            return spec;
        }
        if let Some(spec) = spec_for_editor_binary(raw, &path_str, line) {
            return spec;
        }
    }

    // 2. $VISUAL then $EDITOR
    for env_val in [env_visual, env_editor].into_iter().flatten() {
        let trimmed = env_val.trim();
        if !trimmed.is_empty()
            && let Some(spec) = spec_for_editor_binary(trimmed, &path_str, line)
        {
            return spec;
        }
    }

    // 3. Auto-detect installed GUI code editors on PATH
    for candidate in [
        "code", "cursor", "rider", "rider.sh", "zed", "codium", "subl",
    ] {
        if available_on_path(candidate)
            && let Some(spec) = spec_for_editor_binary(candidate, &path_str, line)
        {
            return spec;
        }
    }

    // 4. Safe OS opener fallback (never uses `sh -c` or `cmd /C`)
    #[cfg(target_os = "macos")]
    {
        IdeLaunchSpec {
            display_name: "Default App".into(),
            program: "open".into(),
            args: vec![path_str],
        }
    }
    #[cfg(target_os = "windows")]
    {
        IdeLaunchSpec {
            display_name: "Default App".into(),
            program: "explorer".into(),
            args: vec![path_str],
        }
    }
    #[cfg(not(any(target_os = "macos", target_os = "windows")))]
    {
        IdeLaunchSpec {
            display_name: "Default App".into(),
            program: "xdg-open".into(),
            args: vec![path_str],
        }
    }
}

fn spec_for_editor_binary(
    raw_cmd: &str,
    path_str: &str,
    line: Option<u32>,
) -> Option<IdeLaunchSpec> {
    spec_for_editor_binary_for_platform(raw_cmd, path_str, line, cfg!(target_os = "macos"))
}

fn spec_for_editor_binary_for_platform(
    raw_cmd: &str,
    path_str: &str,
    line: Option<u32>,
    is_macos: bool,
) -> Option<IdeLaunchSpec> {
    // Reject obvious shell metacharacters so untrusted env/prefs never become shell scripts.
    if raw_cmd
        .chars()
        .any(|c| matches!(c, '\0' | '\n' | '\r' | ';' | '|' | '&' | '`' | '$'))
    {
        return None;
    }

    // Allow either a path with spaces (when it looks like an existing/absolute path with no flags)
    // or `program [extra_flag...]` split by ASCII whitespace.
    let (program, extra_args): (String, Vec<String>) =
        if Path::new(raw_cmd).is_absolute() && !raw_cmd.contains(" -") {
            (raw_cmd.to_string(), Vec::new())
        } else {
            let mut parts = raw_cmd.split_whitespace();
            let prog = parts.next()?.to_string();
            let rest: Vec<String> = parts.map(str::to_string).collect();
            (prog, rest)
        };

    let base_name = Path::new(&program)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(&program)
        .to_ascii_lowercase();
    let stem = base_name
        .strip_suffix(".exe")
        .or_else(|| base_name.strip_suffix(".cmd"))
        .or_else(|| base_name.strip_suffix(".bat"))
        .or_else(|| base_name.strip_suffix(".sh"))
        .or_else(|| base_name.strip_suffix(".app"))
        .unwrap_or(&base_name);

    let mut args = extra_args;
    let display_name = match stem {
        "code"
        | "code-insiders"
        | "codium"
        | "vscodium"
        | "visual studio code"
        | "visual studio code - insiders" => {
            args.push("--goto".into());
            args.push(format_path_line(path_str, line));
            "VS Code".into()
        }
        "cursor" => {
            args.push("--goto".into());
            args.push(format_path_line(path_str, line));
            "Cursor".into()
        }
        "windsurf" => {
            args.push("--goto".into());
            args.push(format_path_line(path_str, line));
            "Windsurf".into()
        }
        "zed" => {
            args.push(format_path_line(path_str, line));
            "Zed".into()
        }
        "rider" | "rider64" | "jetbrains rider" => {
            if let Some(l) = line {
                args.push("--line".into());
                args.push(l.to_string());
            }
            args.push(path_str.to_string());
            "Rider".into()
        }
        "subl" | "sublime_text" | "sublime text" => {
            args.push(format_path_line(path_str, line));
            "Sublime Text".into()
        }
        "vim" | "nvim" | "gvim" | "hx" | "helix" | "nano" | "emacs" | "emacsclient" => {
            if let Some(l) = line {
                args.push(format!("+{l}"));
            }
            args.push(path_str.to_string());
            stem.to_string()
        }
        "kate" => {
            if let Some(l) = line {
                args.push("-l".into());
                args.push(l.to_string());
            }
            args.push(path_str.to_string());
            "Kate".into()
        }
        "devenv" => {
            args.push("/Edit".into());
            args.push(path_str.to_string());
            "Visual Studio".into()
        }
        _ => {
            args.push(path_str.to_string());
            stem.to_string()
        }
    };

    // On macOS, `.app` paths are directories (application bundles) and cannot be exec'd directly.
    if is_macos && base_name.ends_with(".app") {
        let mut open_args = Vec::with_capacity(args.len() + 3);
        open_args.push("-a".into());
        open_args.push(program);
        open_args.push("--args".into());
        open_args.extend(args);
        return Some(IdeLaunchSpec {
            display_name,
            program: "open".into(),
            args: open_args,
        });
    }

    Some(IdeLaunchSpec {
        display_name,
        program,
        args,
    })
}

fn format_path_line(path_str: &str, line: Option<u32>) -> String {
    match line {
        Some(l) if l > 0 => format!("{path_str}:{l}"),
        _ => path_str.to_string(),
    }
}

/// Reads `kScriptsDefaultApp` from Unity / Unbound `EditorPrefs` XML files without external crates.
pub fn read_editor_prefs_script_editor(paths: &[PathBuf]) -> Option<String> {
    for path in paths {
        let Ok(xml) = std::fs::read_to_string(path) else {
            continue;
        };
        if let Some(val) = parse_unity_prefs_xml_string(&xml, "kScriptsDefaultApp")
            && !val.trim().is_empty()
        {
            return Some(val);
        }
    }
    None
}

fn parse_unity_prefs_xml_string(xml: &str, key: &str) -> Option<String> {
    let needle = format!("name=\"{key}\"");
    for line in xml.lines() {
        if !line.contains(&needle) || !line.contains("type=\"string\"") {
            continue;
        }
        let open_end = line.find('>')?;
        let close_start = line[open_end + 1..].find("</pref>")?;
        let b64 = line[open_end + 1..open_end + 1 + close_start].trim();
        let bytes = decode_base64(b64)?;
        return String::from_utf8(bytes).ok();
    }
    None
}

fn decode_base64(input: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(input.len() * 3 / 4);
    let mut buf = 0u32;
    let mut bits = 0u8;
    for &b in input.as_bytes() {
        let val = match b {
            b'A'..=b'Z' => b - b'A',
            b'a'..=b'z' => b - b'a' + 26,
            b'0'..=b'9' => b - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' | b' ' | b'\t' | b'\r' | b'\n' => continue,
            _ => return None,
        };
        buf = (buf << 6) | u32::from(val);
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push(((buf >> bits) & 0xFF) as u8);
        }
    }
    Some(out)
}

fn default_editor_prefs_paths() -> Vec<PathBuf> {
    let mut out = Vec::new();
    if let Ok(override_dir) = std::env::var("UNBOUND_EDITOR_PREFS")
        && !override_dir.is_empty()
    {
        let dir = PathBuf::from(override_dir);
        out.push(dir.join("EditorPrefs"));
        out.push(dir.join("prefs"));
        return out;
    }
    let cache_root = std::env::var("XDG_CACHE_HOME")
        .ok()
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .or_else(|| {
            std::env::var("HOME")
                .ok()
                .map(|h| PathBuf::from(h).join(".cache"))
        });
    if let Some(cache) = cache_root {
        out.push(cache.join("unbound").join("EditorPrefs"));
    }
    if let Ok(home) = std::env::var("HOME") {
        out.push(
            PathBuf::from(home)
                .join(".local")
                .join("share")
                .join("unity3d")
                .join("prefs"),
        );
    }
    out
}

fn spec_for_custom_template(
    raw_program: &str,
    template: &str,
    path_str: &str,
    project_root: Option<&Path>,
    line: Option<u32>,
) -> Option<IdeLaunchSpec> {
    if raw_program
        .chars()
        .any(|c| matches!(c, '\0' | '\n' | '\r' | ';' | '|' | '&' | '`' | '$'))
        || template
            .chars()
            .any(|c| matches!(c, '\0' | '\n' | '\r' | ';' | '|' | '&' | '`'))
    {
        return None;
    }
    let line_str = line.unwrap_or(1).to_string();
    let project_str = project_root
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();
    let mut args = Vec::new();
    for raw_token in template.split_whitespace() {
        let token = raw_token
            .strip_prefix('"')
            .and_then(|s| s.strip_suffix('"'))
            .unwrap_or(raw_token);
        let expanded = token
            .replace("$(File)", path_str)
            .replace("$(Line)", &line_str)
            .replace("$(Column)", "1")
            .replace("$(ProjectPath)", &project_str);
        if !expanded.is_empty() {
            args.push(expanded);
        }
    }
    let display_name = Path::new(raw_program)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or(raw_program)
        .to_string();
    if cfg!(target_os = "macos") && raw_program.to_ascii_lowercase().ends_with(".app") {
        let mut open_args = Vec::with_capacity(args.len() + 3);
        open_args.push("-a".into());
        open_args.push(raw_program.to_string());
        open_args.push("--args".into());
        open_args.extend(args);
        return Some(IdeLaunchSpec {
            display_name,
            program: "open".into(),
            args: open_args,
        });
    }
    Some(IdeLaunchSpec {
        display_name,
        program: raw_program.to_string(),
        args,
    })
}

pub(crate) fn is_executable_on_path(binary: &str) -> bool {
    let Some(path_var) = std::env::var_os("PATH") else {
        return false;
    };
    for dir in std::env::split_paths(&path_var) {
        let candidate = dir.join(binary);
        if candidate.is_file() {
            return true;
        }
        #[cfg(target_os = "windows")]
        {
            for ext in [".exe", ".cmd", ".bat"] {
                if dir.join(format!("{binary}{ext}")).is_file() {
                    return true;
                }
            }
        }
    }
    false
}

/// Launches the configured or auto-detected external code editor directly at `rel_path:line`
/// using safe argument arrays (zero shell invocation).
pub fn open_in_external_ide(
    project_root: &Path,
    rel_path: &str,
    line: Option<u32>,
    editor_override: Option<&str>,
) -> Result<String, String> {
    open_in_external_ide_with_args(project_root, rel_path, line, editor_override, None)
}

pub fn open_in_external_ide_with_args(
    project_root: &Path,
    rel_path: &str,
    line: Option<u32>,
    editor_override: Option<&str>,
    custom_args_template: Option<&str>,
) -> Result<String, String> {
    let abs_path = if Path::new(rel_path).is_absolute() {
        PathBuf::from(rel_path)
    } else {
        project_root.join(rel_path)
    };
    let prefs_editor = editor_override
        .map(str::to_string)
        .or_else(|| read_editor_prefs_script_editor(&default_editor_prefs_paths()));
    let visual = std::env::var("VISUAL").ok();
    let editor = std::env::var("EDITOR").ok();
    let spec = build_ide_launch_spec_with_args(
        &abs_path,
        Some(project_root),
        line,
        prefs_editor.as_deref(),
        custom_args_template,
        visual.as_deref(),
        editor.as_deref(),
        is_executable_on_path,
    );
    std::process::Command::new(&spec.program)
        .args(&spec.args)
        .spawn()
        .map_err(|e| format!("{}: {e}", spec.program))?;
    Ok(spec.display_name)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_unity_mono_dotnet_and_compiler_stack_frames() {
        assert_eq!(
            parse_stack_frame_location(
                "PlayerController:Update () (at Assets/Scripts/PlayerController.cs:42)"
            ),
            Some(StackFrameLocation {
                path: "Assets/Scripts/PlayerController.cs".into(),
                line: Some(42),
            })
        );
        assert_eq!(
            parse_stack_frame_location(
                "at Game.Combat:ApplyDamage () [0x0001a] in Assets/Scripts/Combat/Health.cs:87"
            ),
            Some(StackFrameLocation {
                path: "Assets/Scripts/Combat/Health.cs".into(),
                line: Some(87),
            })
        );
        assert_eq!(
            parse_stack_frame_location(
                "   at Game.Enemy.Tick() in /home/dev/proj/Assets/Scripts/Enemy.cs:line 108"
            ),
            Some(StackFrameLocation {
                path: "Assets/Scripts/Enemy.cs".into(),
                line: Some(108),
            })
        );
        assert_eq!(
            parse_stack_frame_location("Assets/Scripts/Broken.cs(19,5): error CS1002: ; expected"),
            Some(StackFrameLocation {
                path: "Assets/Scripts/Broken.cs".into(),
                line: Some(19),
            })
        );
        assert_eq!(
            parse_stack_frame_location(
                "at Foo.Bar() in C:\\work\\proj\\Packages\\com.game.core\\Runtime\\Util.cs:line 14"
            ),
            Some(StackFrameLocation {
                path: "Packages/com.game.core/Runtime/Util.cs".into(),
                line: Some(14),
            })
        );
        assert_eq!(
            parse_stack_frame_location("UnityEngine.Debug:Log (object)"),
            None
        );
        // Non-source asset paths followed by `: <number>` must NOT be misparsed as source links.
        assert_eq!(
            parse_stack_frame_location("Loaded Assets/Prefabs/Hero.prefab: 3 components"),
            None
        );
        assert_eq!(
            parse_stack_frame_location("Imported Assets/Textures/UI.png: 2048x2048"),
            None
        );
    }

    #[test]
    fn ide_command_builder_formats_code_rider_cursor_env_and_rejects_shell_injection() {
        let file = Path::new("/proj/Assets/Scripts/Player.cs");

        let code = build_ide_launch_spec(file, Some(42), None, None, None, |b| b == "code");
        assert_eq!(code.program, "code");
        assert_eq!(
            code.args,
            vec!["--goto", "/proj/Assets/Scripts/Player.cs:42"]
        );

        let cursor = build_ide_launch_spec(file, Some(9), None, None, None, |b| b == "cursor");
        assert_eq!(cursor.program, "cursor");
        assert_eq!(
            cursor.args,
            vec!["--goto", "/proj/Assets/Scripts/Player.cs:9"]
        );

        let rider = build_ide_launch_spec(file, Some(77), None, None, None, |b| b == "rider");
        assert_eq!(rider.program, "rider");
        assert_eq!(
            rider.args,
            vec!["--line", "77", "/proj/Assets/Scripts/Player.cs"]
        );

        // EditorPrefs kScriptsDefaultApp takes priority over $VISUAL / PATH.
        let prefs_rider = build_ide_launch_spec(
            file,
            Some(12),
            Some("/opt/jetbrains/bin/rider.sh"),
            Some("code"),
            Some("vim"),
            |_| true,
        );
        assert_eq!(prefs_rider.program, "/opt/jetbrains/bin/rider.sh");
        assert_eq!(
            prefs_rider.args,
            vec!["--line", "12", "/proj/Assets/Scripts/Player.cs"]
        );

        // $VISUAL / $EDITOR used when EditorPrefs is empty.
        let visual_nvim =
            build_ide_launch_spec(file, Some(55), None, Some("nvim"), None, |_| false);
        assert_eq!(visual_nvim.program, "nvim");
        assert_eq!(
            visual_nvim.args,
            vec!["+55", "/proj/Assets/Scripts/Player.cs"]
        );

        // Shell injection payloads are rejected cleanly and fall back safely.
        let injected = build_ide_launch_spec(
            file,
            Some(1),
            Some("code; rm -rf /"),
            Some("$(whoami)"),
            None,
            |b| b == "code",
        );
        assert_eq!(injected.program, "code");
        assert_eq!(
            injected.args,
            vec!["--goto", "/proj/Assets/Scripts/Player.cs:1"]
        );

        // macOS `.app` bundles must launch via `open -a <bundle> --args ...`
        let mac_vscode = spec_for_editor_binary_for_platform(
            "/Applications/Visual Studio Code.app",
            "/proj/Assets/Scripts/Player.cs",
            Some(42),
            true,
        )
        .expect("macOS VS Code bundle spec");
        assert_eq!(mac_vscode.program, "open");
        assert_eq!(
            mac_vscode.args,
            vec![
                "-a",
                "/Applications/Visual Studio Code.app",
                "--args",
                "--goto",
                "/proj/Assets/Scripts/Player.cs:42",
            ]
        );

        let mac_rider = spec_for_editor_binary_for_platform(
            "/Applications/Rider.app",
            "/proj/Assets/Scripts/Player.cs",
            Some(17),
            true,
        )
        .expect("macOS Rider bundle spec");
        assert_eq!(mac_rider.program, "open");
        assert_eq!(
            mac_rider.args,
            vec![
                "-a",
                "/Applications/Rider.app",
                "--args",
                "--line",
                "17",
                "/proj/Assets/Scripts/Player.cs",
            ]
        );
    }

    #[test]
    fn reads_unity_editor_prefs_xml_script_editor() {
        // Base64("/usr/bin/code") = "L3Vzci9iaW4vY29kZQ=="
        let xml = "<unity_prefs version_major=\"1\" version_minor=\"1\">\n\
                   \t<pref name=\"kScriptsDefaultApp\" type=\"string\">L3Vzci9iaW4vY29kZQ==</pref>\n\
                   </unity_prefs>\n";
        assert_eq!(
            parse_unity_prefs_xml_string(xml, "kScriptsDefaultApp").as_deref(),
            Some("/usr/bin/code")
        );
    }
}
