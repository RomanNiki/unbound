//! Compact IMGUI + UI Toolkit widget command stream for rendering C# `[CustomEditor]`,
//! `[CustomPropertyDrawer]`, and custom `EditorWindow` subclasses natively in `egui`
//! with the active Unbound Editor theme.

use crate::{
    theme::{FIELD_FONT, FIELD_HEIGHT, LABEL_FONT, PROPERTY_PITCH, Theme},
    widgets::{self, IconKind},
};
use egui::{
    Color32, CornerRadius, FontId, Pos2, Rect, RichText, Sense, Stroke, StrokeKind, Ui, Vec2,
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::HashMap;

/// Key into the native GPU custom-GUI texture pool: `(native_handle, channel_mask, mip_level)`.
pub type CustomGuiTextureKey = (u64, u8, u8);

/// Native GPU texture reference attached to a `GuiCmd` (zero CPU pixel readback, zero JSON).
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GuiTextureRef {
    pub handle: u64,
    pub width: u32,
    pub height: u32,
    /// Normalized UV rect `[u0, v0, u1, v1]` in top-left UV coordinates (`0..1`).
    pub uv: [f32; 4],
    /// Multiplicative RGBA tint (`0..1`).
    pub tint: [f32; 4],
    /// Channel blit mode (`0` = RGBA checker, `1` = RGB, `5` = Alpha, `6` = premultiplied RGBA).
    pub channel_mask: u8,
    pub mip_level: u8,
}

impl GuiTextureRef {
    #[inline]
    pub fn key(&self) -> CustomGuiTextureKey {
        (self.handle, self.channel_mask, self.mip_level)
    }
}

/// A single recorded widget command emitted by managed `EditorGUI` / `EditorGUILayout` /
/// `GUI` / `GUILayout` or UI Toolkit `VisualElement` traversal.
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GuiCmd {
    pub id: String,
    pub kind: String,
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub tooltip: String,
    #[serde(default)]
    pub value: Value,
    #[serde(default)]
    pub min: Option<f64>,
    #[serde(default)]
    pub max: Option<f64>,
    #[serde(default)]
    pub options: Vec<String>,
    #[serde(default)]
    pub message_type: Option<String>,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default)]
    pub bold: bool,
    #[serde(default)]
    pub indent: i32,
    #[serde(default)]
    pub object_type: String,
    #[serde(default)]
    pub rect: Option<[f32; 4]>,
    #[serde(default)]
    pub texture: Option<GuiTextureRef>,
    #[serde(default)]
    pub color: Option<[f32; 4]>,
    #[serde(default)]
    pub stroke_color: Option<[f32; 4]>,
    #[serde(default = "default_thickness")]
    pub thickness: f32,
    #[serde(default)]
    pub points: Vec<[f32; 2]>,
}

fn default_true() -> bool {
    true
}

fn default_thickness() -> f32 {
    1.0
}

/// Interactive event sent back to managed code when the user clicks or edits a custom GUI control.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GuiEvent {
    pub control_id: String,
    pub kind: String,
    pub value: Value,
}

/// Cached output of evaluating one custom Inspector or custom `EditorWindow` pass.
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GuiStreamSnapshot {
    #[serde(default)]
    pub has_custom_editor: bool,
    #[serde(default)]
    pub editor_type: Option<String>,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub commands: Vec<GuiCmd>,
    #[serde(default)]
    pub error: Option<String>,
}

/// Renders a flat `GuiCmd` stream natively in `egui` using `theme` (no custom GPU textures).
pub fn render_gui_stream(
    ui: &mut Ui,
    theme: &Theme,
    id_prefix: &str,
    cmds: &[GuiCmd],
    foldouts: &mut HashMap<String, bool>,
) -> Vec<GuiEvent> {
    let empty: HashMap<CustomGuiTextureKey, egui::TextureId> = HashMap::new();
    render_gui_stream_with_textures(ui, theme, id_prefix, cmds, foldouts, &empty)
}

/// Renders a flat `GuiCmd` stream natively in `egui` using `theme` and resolves native GPU
/// texture handles from `textures`, returning any user interaction events to replay on the
/// managed side.
pub fn render_gui_stream_with_textures(
    ui: &mut Ui,
    theme: &Theme,
    id_prefix: &str,
    cmds: &[GuiCmd],
    foldouts: &mut HashMap<String, bool>,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
) -> Vec<GuiEvent> {
    let mut events = Vec::new();
    let mut idx = 0usize;
    ui.push_id(id_prefix, |ui| {
        ui.spacing_mut().item_spacing.y = PROPERTY_PITCH - FIELD_HEIGHT;
        render_slice(
            ui,
            theme,
            id_prefix,
            cmds,
            &mut idx,
            None,
            foldouts,
            textures,
            &mut events,
        );
    });
    events
}

#[allow(clippy::too_many_arguments)]
fn render_slice(
    ui: &mut Ui,
    theme: &Theme,
    id_prefix: &str,
    cmds: &[GuiCmd],
    idx: &mut usize,
    stop_kind: Option<&str>,
    foldouts: &mut HashMap<String, bool>,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
    events: &mut Vec<GuiEvent>,
) {
    while *idx < cmds.len() {
        let cmd = &cmds[*idx];
        if let Some(stop) = stop_kind
            && cmd.kind == stop
        {
            *idx += 1;
            return;
        }
        *idx += 1;

        match cmd.kind.as_str() {
            "horizontal_begin" => {
                ui.horizontal(|ui| {
                    render_slice(
                        ui,
                        theme,
                        id_prefix,
                        cmds,
                        idx,
                        Some("horizontal_end"),
                        foldouts,
                        textures,
                        events,
                    );
                });
            }
            "toolbar_begin" => {
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border))
                    .corner_radius(CornerRadius::same(4))
                    .inner_margin(egui::Margin::symmetric(6, 3))
                    .show(ui, |ui| {
                        ui.horizontal_wrapped(|ui| {
                            ui.spacing_mut().item_spacing.x = 4.0;
                            render_slice(
                                ui,
                                theme,
                                id_prefix,
                                cmds,
                                idx,
                                Some("toolbar_end"),
                                foldouts,
                                textures,
                                events,
                            );
                        });
                    });
            }
            "popup_card_begin" => {
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border))
                    .corner_radius(CornerRadius::same(6))
                    .inner_margin(egui::Margin::same(8))
                    .show(ui, |ui| {
                        if !cmd.label.is_empty() {
                            ui.label(
                                RichText::new(&cmd.label)
                                    .size(LABEL_FONT)
                                    .strong()
                                    .color(theme.text),
                            );
                            ui.separator();
                        }
                        render_slice(
                            ui,
                            theme,
                            id_prefix,
                            cmds,
                            idx,
                            Some("popup_card_end"),
                            foldouts,
                            textures,
                            events,
                        );
                    });
            }
            "split_begin" => {
                let vertical = cmd.value.as_bool().unwrap_or(true);
                let start = *idx;
                let end = find_matching_end(cmds, start, "split_begin", "split_end");
                let mut pane_ranges: Vec<(usize, usize)> = Vec::new();
                let mut cur = start;
                let mut depth = 0usize;
                for i in start..end {
                    match cmds[i].kind.as_str() {
                        "split_begin" => depth += 1,
                        "split_end" => depth = depth.saturating_sub(1),
                        "split_pane" if depth == 0 => {
                            pane_ranges.push((cur, i));
                            cur = i + 1;
                        }
                        _ => {}
                    }
                }
                pane_ranges.push((cur, end));
                if vertical || pane_ranges.len() <= 1 {
                    for (pi, (p_start, p_end)) in pane_ranges.iter().enumerate() {
                        if pi > 0 {
                            ui.separator();
                        }
                        let mut sub_idx = *p_start;
                        render_slice(
                            ui,
                            theme,
                            id_prefix,
                            &cmds[..*p_end],
                            &mut sub_idx,
                            None,
                            foldouts,
                            textures,
                            events,
                        );
                    }
                } else {
                    let count = pane_ranges.len();
                    ui.columns(count, |cols| {
                        for (pi, (p_start, p_end)) in pane_ranges.iter().enumerate() {
                            let mut sub_idx = *p_start;
                            render_slice(
                                &mut cols[pi],
                                theme,
                                id_prefix,
                                &cmds[..*p_end],
                                &mut sub_idx,
                                None,
                                foldouts,
                                textures,
                                events,
                            );
                        }
                    });
                }
                *idx = if end < cmds.len() && cmds[end].kind == "split_end" {
                    end + 1
                } else {
                    end
                };
            }
            "canvas_begin" => {
                render_canvas(ui, theme, id_prefix, cmd, cmds, idx, textures, events);
            }
            "vertical_begin" => {
                ui.vertical(|ui| {
                    render_slice(
                        ui,
                        theme,
                        id_prefix,
                        cmds,
                        idx,
                        Some("vertical_end"),
                        foldouts,
                        textures,
                        events,
                    );
                });
            }
            "scroll_begin" => {
                let scroll_id = format!("{id_prefix}::scroll::{}", cmd.id);
                let max_h = cmd
                    .rect
                    .map(|r| r[3])
                    .filter(|h| h.is_finite())
                    .map(|h| h.clamp(80.0, 640.0))
                    .unwrap_or(260.0);
                egui::ScrollArea::vertical()
                    .id_salt(scroll_id)
                    .max_height(max_h)
                    .show(ui, |ui| {
                        render_slice(
                            ui,
                            theme,
                            id_prefix,
                            cmds,
                            idx,
                            Some("scroll_end"),
                            foldouts,
                            textures,
                            events,
                        );
                    });
            }
            "disabled_begin" => {
                let disabled = cmd.value.as_bool().unwrap_or(true);
                ui.add_enabled_ui(!disabled, |ui| {
                    render_slice(
                        ui,
                        theme,
                        id_prefix,
                        cmds,
                        idx,
                        Some("disabled_end"),
                        foldouts,
                        textures,
                        events,
                    );
                });
            }
            "foldout_begin" => {
                let key = format!("{id_prefix}::{}", cmd.id);
                let mut open = *foldouts
                    .entry(key.clone())
                    .or_insert_with(|| cmd.value.as_bool().unwrap_or(true));
                let header = ui.horizontal(|ui| {
                    let ico = if open {
                        IconKind::ChevronDown
                    } else {
                        IconKind::ChevronRight
                    };
                    widgets::icon_widget(ui, 12.0, ico, theme.text_3);
                    ui.add(
                        egui::Label::new(
                            RichText::new(&cmd.label)
                                .size(LABEL_FONT)
                                .strong()
                                .color(theme.text),
                        )
                        .sense(Sense::click()),
                    )
                });
                if header.inner.clicked() {
                    open = !open;
                    foldouts.insert(key, open);
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: Value::Bool(open),
                    });
                }
                if open {
                    ui.indent(&cmd.id, |ui| {
                        render_slice(
                            ui,
                            theme,
                            id_prefix,
                            cmds,
                            idx,
                            Some("foldout_end"),
                            foldouts,
                            textures,
                            events,
                        );
                    });
                } else {
                    skip_until(cmds, idx, "foldout_begin", "foldout_end");
                }
            }
            "horizontal_end" | "vertical_end" | "scroll_end" | "disabled_end" | "foldout_end"
            | "toolbar_end" | "popup_card_end" | "split_pane" | "split_end" | "canvas_end"
            | "clip_begin" | "clip_end" => {}
            _ => {
                let row = ui.push_id((&cmd.id, *idx), |ui| {
                    if !cmd.enabled {
                        ui.disable();
                    }
                    render_leaf(ui, theme, id_prefix, cmd, textures, events);
                });
                if !cmd.tooltip.is_empty() {
                    row.response.on_hover_text(&cmd.tooltip);
                }
            }
        }
    }
}

fn find_matching_end(cmds: &[GuiCmd], start: usize, open_kind: &str, close_kind: &str) -> usize {
    let mut depth = 1usize;
    let mut i = start;
    while i < cmds.len() {
        let k = cmds[i].kind.as_str();
        if k == open_kind {
            depth += 1;
        } else if k == close_kind {
            depth -= 1;
            if depth == 0 {
                return i;
            }
        }
        i += 1;
    }
    cmds.len()
}

fn skip_until(cmds: &[GuiCmd], idx: &mut usize, open_kind: &str, close_kind: &str) {
    let mut depth = 1usize;
    while *idx < cmds.len() && depth > 0 {
        let k = cmds[*idx].kind.as_str();
        *idx += 1;
        if k == open_kind {
            depth += 1;
        } else if k == close_kind {
            depth -= 1;
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn render_canvas(
    ui: &mut Ui,
    theme: &Theme,
    id_prefix: &str,
    begin_cmd: &GuiCmd,
    cmds: &[GuiCmd],
    idx: &mut usize,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
    events: &mut Vec<GuiEvent>,
) {
    let avail = ui.available_size();
    let avail_w = if avail.x.is_finite() {
        avail.x.clamp(200.0, 4096.0)
    } else {
        800.0
    };
    let avail_h = if avail.y.is_finite() {
        avail.y.clamp(160.0, 520.0)
    } else {
        320.0
    };
    let req_w = begin_cmd
        .rect
        .map(|r| r[2])
        .filter(|w| w.is_finite() && *w > 16.0)
        .map(|w| w.clamp(16.0, 4096.0))
        .unwrap_or(avail_w);
    let req_h = begin_cmd
        .rect
        .map(|r| r[3])
        .filter(|h| h.is_finite() && *h > 16.0)
        .map(|h| h.clamp(16.0, 2048.0))
        .unwrap_or(avail_h);
    let canvas_size = Vec2::new(req_w, req_h);
    let (canvas_rect, _canvas_resp) = ui.allocate_exact_size(canvas_size, Sense::hover());

    // Subtle canvas surface backdrop.
    let bg = begin_cmd
        .color
        .map(rgba_f32_to_color32)
        .unwrap_or(theme.panel);
    let base_painter = ui.painter().with_clip_rect(canvas_rect);
    base_painter.rect_filled(canvas_rect, CornerRadius::same(4), bg);
    base_painter.rect_stroke(
        canvas_rect,
        CornerRadius::same(4),
        Stroke::new(1.0, theme.border),
        StrokeKind::Inside,
    );

    let origin = canvas_rect.min;
    let mut clip_stack: Vec<Rect> = vec![canvas_rect];

    while *idx < cmds.len() {
        let cmd = &cmds[*idx];
        *idx += 1;
        if cmd.kind == "canvas_end" {
            break;
        }
        let current_clip = *clip_stack.last().unwrap_or(&canvas_rect);
        let painter = ui.painter().with_clip_rect(current_clip);

        match cmd.kind.as_str() {
            "clip_begin" => {
                if let Some(r) = cmd.rect {
                    let next = Rect::from_min_size(
                        origin + Vec2::new(r[0], r[1]),
                        Vec2::new(r[2].max(0.0), r[3].max(0.0)),
                    )
                    .intersect(current_clip);
                    clip_stack.push(next);
                } else {
                    clip_stack.push(current_clip);
                }
            }
            "clip_end" => {
                if clip_stack.len() > 1 {
                    clip_stack.pop();
                }
            }
            "texture" => {
                if let (Some(r), Some(tex)) = (cmd.rect, cmd.texture.as_ref()) {
                    let dst = Rect::from_min_size(
                        origin + Vec2::new(r[0], r[1]),
                        Vec2::new(r[2].max(0.0), r[3].max(0.0)),
                    );
                    if dst.width() > 0.5 && dst.height() > 0.5 {
                        paint_texture_in_rect(&painter, theme, dst, tex, textures);
                    }
                }
            }
            "rect_fill" | "box" => {
                if let Some(r) = cmd.rect {
                    let dst = Rect::from_min_size(
                        origin + Vec2::new(r[0], r[1]),
                        Vec2::new(r[2].max(0.0), r[3].max(0.0)),
                    );
                    let fill = cmd
                        .color
                        .map(rgba_f32_to_color32)
                        .unwrap_or(theme.panel_alt);
                    if fill.a() > 0 {
                        painter.rect_filled(dst, CornerRadius::same(2), fill);
                    }
                    if let Some(sc) = cmd.stroke_color {
                        let stroke_c = rgba_f32_to_color32(sc);
                        if stroke_c.a() > 0 && cmd.thickness.is_finite() && cmd.thickness > 0.0 {
                            painter.rect_stroke(
                                dst,
                                CornerRadius::same(2),
                                Stroke::new(cmd.thickness.clamp(0.5, 6.0), stroke_c),
                                StrokeKind::Inside,
                            );
                        }
                    }
                    if !cmd.text.is_empty() {
                        painter.text(
                            dst.center(),
                            egui::Align2::CENTER_CENTER,
                            &cmd.text,
                            FontId::proportional(LABEL_FONT),
                            theme.text,
                        );
                    }
                }
            }
            "lines" => {
                let col = cmd.color.map(rgba_f32_to_color32).unwrap_or(Color32::WHITE);
                let thick = if cmd.thickness.is_finite() {
                    cmd.thickness.clamp(1.0, 6.0)
                } else {
                    1.0
                };
                let stroke = Stroke::new(thick, col);
                for pair in cmd.points.chunks_exact(2) {
                    let p0 = origin + Vec2::new(pair[0][0], pair[0][1]);
                    let p1 = origin + Vec2::new(pair[1][0], pair[1][1]);
                    painter.line_segment([p0, p1], stroke);
                }
            }
            "polyline" => {
                if cmd.points.len() >= 2 {
                    let col = cmd.color.map(rgba_f32_to_color32).unwrap_or(Color32::WHITE);
                    let thick = if cmd.thickness.is_finite() {
                        cmd.thickness.clamp(1.0, 6.0)
                    } else {
                        1.0
                    };
                    let stroke = Stroke::new(thick, col);
                    let pts: Vec<Pos2> = cmd
                        .points
                        .iter()
                        .map(|p| origin + Vec2::new(p[0], p[1]))
                        .collect();
                    painter.add(egui::Shape::line(pts, stroke));
                }
            }
            "label" => {
                if let Some(r) = cmd.rect {
                    let dst = Rect::from_min_size(
                        origin + Vec2::new(r[0], r[1]),
                        Vec2::new(r[2].max(0.0), r[3].max(0.0)),
                    );
                    let text = if cmd.text.is_empty() {
                        &cmd.label
                    } else {
                        &cmd.text
                    };
                    if !text.is_empty() {
                        let col = cmd.color.map(rgba_f32_to_color32).unwrap_or(if cmd.bold {
                            theme.text
                        } else {
                            theme.text_2
                        });
                        let clipped = ui.painter().with_clip_rect(dst.intersect(current_clip));
                        clipped.text(
                            Pos2::new(dst.min.x + 2.0, dst.center().y),
                            egui::Align2::LEFT_CENTER,
                            text,
                            FontId::proportional(11.0),
                            col,
                        );
                    }
                }
            }
            "button" | "toolbar_button" | "dropdown_button" => {
                if let Some(r) = cmd.rect {
                    let dst = Rect::from_min_size(
                        origin + Vec2::new(r[0], r[1]),
                        Vec2::new(r[2].max(16.0), r[3].max(16.0)),
                    );
                    if dst.intersects(current_clip) {
                        let title = if cmd.text.is_empty() {
                            &cmd.label
                        } else {
                            &cmd.text
                        };
                        let id = ui.make_persistent_id((id_prefix, "cbtn", &cmd.id, *idx));
                        let sense = if cmd.enabled {
                            Sense::click()
                        } else {
                            Sense::hover()
                        };
                        let resp = ui.interact(dst.intersect(current_clip), id, sense);
                        let fill = if cmd.enabled && resp.hovered() {
                            theme.hover
                        } else {
                            theme.panel_alt
                        };
                        painter.rect_filled(dst, CornerRadius::same(3), fill);
                        painter.rect_stroke(
                            dst,
                            CornerRadius::same(3),
                            Stroke::new(1.0, theme.border),
                            StrokeKind::Inside,
                        );
                        if let Some(tex) = cmd.texture.as_ref() {
                            let icon_sz = (dst.height() - 4.0).clamp(10.0, 16.0);
                            let icon_rect = Rect::from_center_size(
                                if title.is_empty() {
                                    dst.center()
                                } else {
                                    Pos2::new(dst.min.x + icon_sz * 0.5 + 4.0, dst.center().y)
                                },
                                Vec2::splat(icon_sz),
                            );
                            paint_texture_in_rect(&painter, theme, icon_rect, tex, textures);
                        }
                        if !title.is_empty() {
                            let label_str = if cmd.kind == "dropdown_button" {
                                format!("{title} v")
                            } else {
                                title.to_string()
                            };
                            painter.text(
                                dst.center(),
                                egui::Align2::CENTER_CENTER,
                                label_str,
                                FontId::proportional(11.0),
                                if cmd.enabled {
                                    theme.text
                                } else {
                                    theme.text_3
                                },
                            );
                        }
                        if cmd.enabled && resp.clicked() {
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "click".into(),
                                value: Value::Bool(true),
                            });
                        }
                        if !cmd.tooltip.is_empty() {
                            resp.on_hover_text(&cmd.tooltip);
                        }
                    }
                }
            }
            "toggle" | "toolbar_toggle" => {
                if let Some(r) = cmd.rect {
                    let dst = Rect::from_min_size(
                        origin + Vec2::new(r[0], r[1]),
                        Vec2::new(r[2].max(14.0), r[3].max(14.0)),
                    );
                    if dst.intersects(current_clip) {
                        let cur = cmd.value.as_bool().unwrap_or(false);
                        let id = ui.make_persistent_id((id_prefix, "ctog", &cmd.id, *idx));
                        let sense = if cmd.enabled {
                            Sense::click()
                        } else {
                            Sense::hover()
                        };
                        let resp = ui.interact(dst.intersect(current_clip), id, sense);
                        let fill = if cur {
                            theme.selected
                        } else if cmd.enabled && resp.hovered() {
                            theme.hover
                        } else {
                            theme.panel_alt
                        };
                        painter.rect_filled(dst, CornerRadius::same(3), fill);
                        painter.rect_stroke(
                            dst,
                            CornerRadius::same(3),
                            Stroke::new(
                                1.0,
                                if cur {
                                    theme.selected_strong
                                } else {
                                    theme.border
                                },
                            ),
                            StrokeKind::Inside,
                        );
                        if let Some(tex) = cmd.texture.as_ref() {
                            let icon_sz = (dst.height() - 4.0).clamp(10.0, 16.0);
                            let icon_rect =
                                Rect::from_center_size(dst.center(), Vec2::splat(icon_sz));
                            paint_texture_in_rect(&painter, theme, icon_rect, tex, textures);
                        } else {
                            let label = if !cmd.text.is_empty() {
                                &cmd.text
                            } else if !cmd.label.is_empty() {
                                &cmd.label
                            } else if cur {
                                "v"
                            } else {
                                ""
                            };
                            if !label.is_empty() {
                                painter.text(
                                    dst.center(),
                                    egui::Align2::CENTER_CENTER,
                                    label,
                                    FontId::proportional(11.0),
                                    theme.text,
                                );
                            }
                        }
                        if cmd.enabled && resp.clicked() {
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "change".into(),
                                value: Value::Bool(!cur),
                            });
                        }
                        if !cmd.tooltip.is_empty() {
                            resp.on_hover_text(&cmd.tooltip);
                        }
                    }
                }
            }
            _ => {}
        }
    }
}

fn paint_texture_in_rect(
    painter: &egui::Painter,
    theme: &Theme,
    dst: Rect,
    tex: &GuiTextureRef,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
) {
    let uv = Rect::from_min_max(
        Pos2::new(tex.uv[0], tex.uv[1]),
        Pos2::new(tex.uv[2], tex.uv[3]),
    );
    let tint = rgba_f32_to_color32(tex.tint);
    if let Some(&egui_id) = textures.get(&tex.key()) {
        painter.image(egui_id, dst, uv, tint);
    } else if let Some(&egui_id) = textures.get(&(tex.handle, 0, tex.mip_level)) {
        painter.image(egui_id, dst, uv, tint);
    } else {
        // Subtle placeholder while the GPU blit completes on the next frame (never magenta).
        painter.rect_filled(dst, CornerRadius::same(2), theme.panel_alt);
        painter.rect_stroke(
            dst,
            CornerRadius::same(2),
            Stroke::new(1.0, theme.border),
            StrokeKind::Inside,
        );
    }
}

fn render_leaf(
    ui: &mut Ui,
    theme: &Theme,
    id_prefix: &str,
    cmd: &GuiCmd,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
    events: &mut Vec<GuiEvent>,
) {
    match cmd.kind.as_str() {
        "header" => {
            ui.add_space(4.0);
            ui.label(
                RichText::new(&cmd.text)
                    .size(LABEL_FONT)
                    .strong()
                    .color(theme.text),
            );
        }
        "label" => {
            if !cmd.label.is_empty() && !cmd.text.is_empty() {
                widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                    let mut rt = RichText::new(&cmd.text).size(LABEL_FONT).color(theme.text);
                    if cmd.bold {
                        rt = rt.strong();
                    }
                    ui.label(rt);
                });
            } else {
                let text = if cmd.text.is_empty() {
                    &cmd.label
                } else {
                    &cmd.text
                };
                if !text.is_empty() {
                    let mut rt = RichText::new(text).size(LABEL_FONT).color(if cmd.bold {
                        theme.text
                    } else {
                        theme.text_2
                    });
                    if cmd.bold {
                        rt = rt.strong();
                    }
                    ui.label(rt);
                }
            }
        }
        "space" => {
            let px = cmd.value.as_f64().unwrap_or(6.0).clamp(1.0, 64.0) as f32;
            ui.add_space(px);
        }
        "separator" => {
            ui.separator();
        }
        "toolbar" => {
            let selected = cmd.value.as_i64().unwrap_or(0).max(0) as usize;
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 2.0;
                for (i, opt) in cmd.options.iter().enumerate() {
                    let active = i == selected;
                    let btn = egui::Button::new(RichText::new(opt).size(11.5).color(if active {
                        theme.text
                    } else {
                        theme.text_2
                    }))
                    .fill(if active {
                        theme.selected
                    } else {
                        theme.panel_alt
                    })
                    .stroke(Stroke::new(
                        1.0,
                        if active {
                            theme.selected_strong
                        } else {
                            theme.border
                        },
                    ))
                    .corner_radius(CornerRadius::same(4));
                    if ui.add(btn).clicked() && i != selected {
                        events.push(GuiEvent {
                            control_id: cmd.id.clone(),
                            kind: "change".into(),
                            value: json!(i),
                        });
                    }
                }
            });
        }
        "toolbar_button" | "dropdown_button" => {
            let raw_title = if !cmd.text.is_empty() {
                cmd.text.as_str()
            } else if !cmd.label.is_empty() {
                cmd.label.as_str()
            } else {
                short_tooltip_label(&cmd.tooltip)
            };
            let title = if cmd.kind == "dropdown_button" && !raw_title.is_empty() {
                format!("{raw_title} v")
            } else {
                raw_title.to_string()
            };
            let resp = render_icon_or_text_button(
                ui,
                theme,
                &title,
                cmd.texture.as_ref(),
                false,
                textures,
            );
            if resp.clicked() {
                events.push(GuiEvent {
                    control_id: cmd.id.clone(),
                    kind: "click".into(),
                    value: Value::Bool(true),
                });
            }
        }
        "toolbar_toggle" => {
            let cur = cmd.value.as_bool().unwrap_or(false);
            let title = if !cmd.text.is_empty() {
                cmd.text.as_str()
            } else if !cmd.label.is_empty() {
                cmd.label.as_str()
            } else {
                short_tooltip_label(&cmd.tooltip)
            };
            let resp =
                render_icon_or_text_button(ui, theme, title, cmd.texture.as_ref(), cur, textures);
            if resp.clicked() {
                events.push(GuiEvent {
                    control_id: cmd.id.clone(),
                    kind: "change".into(),
                    value: Value::Bool(!cur),
                });
            }
        }
        "search_field" => {
            let mut val = cmd.value.as_str().unwrap_or("").to_string();
            ui.horizontal(|ui| {
                widgets::icon_widget(ui, 13.0, IconKind::Search, theme.text_3);
                let resp = ui.add(
                    egui::TextEdit::singleline(&mut val)
                        .hint_text(if cmd.label.is_empty() {
                            "Search..."
                        } else {
                            &cmd.label
                        })
                        .desired_width(180.0)
                        .font(FontId::proportional(FIELD_FONT)),
                );
                if resp.changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: Value::String(val.clone()),
                    });
                }
                if !val.is_empty() && ui.small_button("x").on_hover_text("Clear search").clicked() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: Value::String(String::new()),
                    });
                }
            });
        }
        "texture" => {
            if let Some(tex) = cmd.texture.as_ref() {
                let avail_w = ui.available_width().max(32.0);
                let (w, h) = if let Some(r) = cmd.rect {
                    (r[2].clamp(12.0, avail_w), r[3].clamp(12.0, 480.0))
                } else {
                    let aspect = (tex.width.max(1) as f32) / (tex.height.max(1) as f32);
                    let w = (tex.width as f32).clamp(16.0, avail_w.min(480.0));
                    (w, (w / aspect).clamp(16.0, 420.0))
                };
                let (dst, _) = ui.allocate_exact_size(Vec2::new(w, h), Sense::hover());
                paint_texture_in_rect(ui.painter(), theme, dst, tex, textures);
            }
        }
        "help_box" => {
            let (bg, fg, icon) = match cmd.message_type.as_deref().unwrap_or("info") {
                "warning" | "Warning" => (theme.sem_warn_bg, theme.sem_warn, IconKind::Warning),
                "error" | "Error" => (theme.sem_err_bg, theme.sem_err, IconKind::Error),
                _ => (theme.panel_alt, theme.text_2, IconKind::Info),
            };
            egui::Frame::NONE
                .fill(bg)
                .stroke(Stroke::new(1.0, fg.linear_multiply(0.45)))
                .corner_radius(CornerRadius::same(5))
                .inner_margin(egui::Margin::symmetric(8, 6))
                .show(ui, |ui| {
                    ui.horizontal_wrapped(|ui| {
                        widgets::icon_widget(ui, 14.0, icon, fg);
                        ui.label(RichText::new(&cmd.text).size(11.0).color(theme.text));
                    });
                });
        }
        "button" => {
            let title = if !cmd.text.is_empty() {
                cmd.text.as_str()
            } else if !cmd.label.is_empty() {
                cmd.label.as_str()
            } else {
                short_tooltip_label(&cmd.tooltip)
            };
            if cmd.texture.is_some() {
                let resp = render_icon_or_text_button(
                    ui,
                    theme,
                    title,
                    cmd.texture.as_ref(),
                    false,
                    textures,
                );
                if resp.clicked() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "click".into(),
                        value: Value::Bool(true),
                    });
                }
            } else if ui.add(widgets::action_button(theme, title)).clicked() {
                events.push(GuiEvent {
                    control_id: cmd.id.clone(),
                    kind: "click".into(),
                    value: Value::Bool(true),
                });
            }
        }
        "toggle" => {
            let mut val = cmd.value.as_bool().unwrap_or(false);
            if cmd.label.is_empty() && (!cmd.text.is_empty() || cmd.texture.is_some()) {
                let title = if !cmd.text.is_empty() {
                    cmd.text.as_str()
                } else {
                    short_tooltip_label(&cmd.tooltip)
                };
                let resp = render_icon_or_text_button(
                    ui,
                    theme,
                    title,
                    cmd.texture.as_ref(),
                    val,
                    textures,
                );
                if resp.clicked() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: Value::Bool(!val),
                    });
                }
            } else {
                widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                    if ui.checkbox(&mut val, &cmd.text).changed() {
                        events.push(GuiEvent {
                            control_id: cmd.id.clone(),
                            kind: "change".into(),
                            value: Value::Bool(val),
                        });
                    }
                });
            }
        }
        "int" => {
            let mut val = cmd.value.as_i64().unwrap_or(0);
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if widgets::scalar_drag_i64(ui, theme, &mut val, 1.).changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!(val),
                    });
                }
            });
        }
        "float" => {
            let mut val = cmd.value.as_f64().unwrap_or(0.0) as f32;
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if widgets::scalar_drag_f32(ui, theme, &mut val, 0.05, 4).changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!(val),
                    });
                }
            });
        }
        "slider" => {
            let mut val = cmd.value.as_f64().unwrap_or(0.0) as f32;
            let min = cmd.min.unwrap_or(0.0) as f32;
            let max = cmd.max.unwrap_or(1.0).max(min as f64 + 1e-4) as f32;
            if cmd.label.is_empty() {
                if ui.add(egui::Slider::new(&mut val, min..=max)).changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!(val),
                    });
                }
            } else {
                widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                    if ui.add(egui::Slider::new(&mut val, min..=max)).changed() {
                        events.push(GuiEvent {
                            control_id: cmd.id.clone(),
                            kind: "change".into(),
                            value: json!(val),
                        });
                    }
                });
            }
        }
        "int_slider" => {
            let mut val = cmd.value.as_i64().unwrap_or(0);
            let min = cmd.min.unwrap_or(0.0) as i64;
            let max = (cmd.max.unwrap_or(10.0) as i64).max(min.saturating_add(1));
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if ui.add(egui::Slider::new(&mut val, min..=max)).changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!(val),
                    });
                }
            });
        }
        "text" | "text_area" => {
            let mut val = cmd.value.as_str().unwrap_or("").to_string();
            let multiline = cmd.kind == "text_area";
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                let edit = if multiline {
                    egui::TextEdit::multiline(&mut val)
                        .desired_rows(3)
                        .desired_width(f32::INFINITY)
                        .font(FontId::proportional(FIELD_FONT))
                } else {
                    widgets::field_edit(&mut val)
                };
                if ui.add(edit).changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: Value::String(val),
                    });
                }
            });
        }
        "vector2" => {
            let mut v = json_to_vec2(&cmd.value);
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if widgets::vec2_editor(ui, theme, &mut v, 0.05) {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!({ "x": v[0], "y": v[1] }),
                    });
                }
            });
        }
        "vector3" => {
            let mut v = json_to_vec3(&cmd.value);
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if widgets::vec3_editor(ui, theme, &mut v, 0.05) {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!({ "x": v[0], "y": v[1], "z": v[2] }),
                    });
                }
            });
        }
        "vector4" => {
            let mut v = json_to_vec4(&cmd.value);
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if widgets::vec4_editor(ui, theme, &mut v, 0.05) {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!({ "x": v[0], "y": v[1], "z": v[2], "w": v[3] }),
                    });
                }
            });
        }
        "color" => {
            let mut rgba = json_to_rgba(&cmd.value);
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                if ui.color_edit_button_rgba_unmultiplied(&mut rgba).changed() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!({ "r": rgba[0], "g": rgba[1], "b": rgba[2], "a": rgba[3] }),
                    });
                }
            });
        }
        "popup" | "enum_popup" => {
            let mut selected = cmd.value.as_i64().unwrap_or(0).max(0) as usize;
            let current_text = cmd
                .options
                .get(selected)
                .map(|s| s.as_str())
                .unwrap_or("<None>");
            if cmd.label.is_empty() {
                widgets::field_combo(ui, theme, (id_prefix, "popup", &cmd.id), current_text)
                    .show_ui(ui, |ui| {
                        for (i, opt) in cmd.options.iter().enumerate() {
                            if ui.selectable_value(&mut selected, i, opt).clicked() {
                                events.push(GuiEvent {
                                    control_id: cmd.id.clone(),
                                    kind: "change".into(),
                                    value: json!(i),
                                });
                            }
                        }
                    });
            } else {
                widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                    widgets::field_combo(ui, theme, (id_prefix, "popup", &cmd.id), current_text)
                        .show_ui(ui, |ui| {
                            for (i, opt) in cmd.options.iter().enumerate() {
                                if ui.selectable_value(&mut selected, i, opt).clicked() {
                                    events.push(GuiEvent {
                                        control_id: cmd.id.clone(),
                                        kind: "change".into(),
                                        value: json!(i),
                                    });
                                }
                            }
                        });
                });
            }
        }
        "mask" => {
            let mut mask = cmd.value.as_i64().unwrap_or(0) as i32;
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                let summary = if mask == 0 {
                    "Nothing".to_string()
                } else if mask == -1 {
                    "Everything".to_string()
                } else {
                    let names: Vec<&str> = cmd
                        .options
                        .iter()
                        .enumerate()
                        .take(32)
                        .filter(|(i, _)| (mask & (1 << i)) != 0)
                        .map(|(_, s)| s.as_str())
                        .take(3)
                        .collect();
                    if names.is_empty() {
                        format!("0x{mask:X}")
                    } else {
                        names.join(", ")
                    }
                };
                widgets::field_combo(ui, theme, (id_prefix, "mask", &cmd.id), summary).show_ui(
                    ui,
                    |ui| {
                        for (i, opt) in cmd.options.iter().enumerate() {
                            if i >= 32 {
                                break;
                            }
                            let bit = 1i32 << i;
                            let mut set = (mask & bit) != 0;
                            if ui.checkbox(&mut set, opt).changed() {
                                if set {
                                    mask |= bit;
                                } else {
                                    mask &= !bit;
                                }
                                events.push(GuiEvent {
                                    control_id: cmd.id.clone(),
                                    kind: "change".into(),
                                    value: json!(mask),
                                });
                            }
                        }
                    },
                );
            });
        }
        "object_field" => {
            let display = cmd
                .value
                .get("name")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .map(|s| s.to_string())
                .unwrap_or_else(|| {
                    format!(
                        "None ({})",
                        if cmd.object_type.is_empty() {
                            "Object"
                        } else {
                            &cmd.object_type
                        }
                    )
                });
            let is_missing = cmd
                .value
                .get("missing")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                let assigned = cmd
                    .value
                    .get("instanceId")
                    .and_then(Value::as_i64)
                    .unwrap_or(0)
                    != 0;
                let field = widgets::object_field(
                    ui,
                    theme,
                    ui.available_width(),
                    if is_missing { "Missing" } else { &display },
                    is_missing,
                    assigned,
                );
                if field.clicked() {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "pick".into(),
                        value: json!(cmd.object_type),
                    });
                }
            });
        }
        _ => {
            if !cmd.label.is_empty() || !cmd.text.is_empty() {
                ui.label(
                    RichText::new(if cmd.text.is_empty() {
                        &cmd.label
                    } else {
                        &cmd.text
                    })
                    .size(11.0)
                    .color(theme.text_2),
                );
            }
        }
    }
}

fn render_icon_or_text_button(
    ui: &mut Ui,
    theme: &Theme,
    title: &str,
    tex: Option<&GuiTextureRef>,
    active: bool,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
) -> egui::Response {
    let resolved_tex = tex.and_then(|t| {
        textures
            .get(&t.key())
            .or_else(|| textures.get(&(t.handle, 0, t.mip_level)))
            .copied()
    });
    let fill = if active { theme.selected } else { theme.panel };
    let stroke = Stroke::new(
        1.0,
        if active {
            theme.selected_strong
        } else {
            theme.border
        },
    );
    if let Some(egui_id) = resolved_tex {
        let img = egui::Image::new(egui::load::SizedTexture::new(egui_id, Vec2::splat(14.0)));
        if title.is_empty() {
            ui.add(
                egui::Button::image(img)
                    .fill(fill)
                    .stroke(stroke)
                    .corner_radius(CornerRadius::same(3)),
            )
        } else {
            ui.add(
                egui::Button::image_and_text(
                    img,
                    RichText::new(title).size(11.0).color(theme.text),
                )
                .fill(fill)
                .stroke(stroke)
                .corner_radius(CornerRadius::same(3)),
            )
        }
    } else {
        let label = if title.is_empty() { "•" } else { title };
        ui.add(
            egui::Button::new(RichText::new(label).size(11.0).color(theme.text))
                .fill(fill)
                .stroke(stroke)
                .corner_radius(CornerRadius::same(3)),
        )
    }
}

fn short_tooltip_label(tooltip: &str) -> &str {
    let trimmed = tooltip.trim();
    if trimmed.is_empty() {
        return "";
    }
    let first = trimmed.split(['\n', '(']).next().unwrap_or(trimmed).trim();
    if first.len() <= 18 {
        first
    } else {
        first.split_whitespace().next().unwrap_or("")
    }
}

fn rgba_f32_to_color32(c: [f32; 4]) -> Color32 {
    Color32::from_rgba_unmultiplied(
        (c[0].clamp(0.0, 1.0) * 255.0).round() as u8,
        (c[1].clamp(0.0, 1.0) * 255.0).round() as u8,
        (c[2].clamp(0.0, 1.0) * 255.0).round() as u8,
        (c[3].clamp(0.0, 1.0) * 255.0).round() as u8,
    )
}

fn json_to_vec2(v: &Value) -> [f32; 2] {
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_vec3(v: &Value) -> [f32; 3] {
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
        v.get("z").and_then(|z| z.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_vec4(v: &Value) -> [f32; 4] {
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
        v.get("z").and_then(|z| z.as_f64()).unwrap_or(0.0) as f32,
        v.get("w").and_then(|w| w.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_rgba(v: &Value) -> [f32; 4] {
    [
        v.get("r").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
        v.get("g").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
        v.get("b").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
        v.get("a").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
    ]
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        bridge::{EditorBridge, NativeGuiCommand},
        panels::asset_inspectors::show_specialized_asset_inspector,
        state::EditorState,
        theme::ThemePreset,
    };
    use std::sync::Arc;
    use unbound_mcp::SharedState;
    use unbound_runtime::editor_gui_ubi1::{
        NativeImporterData, NativeImporterPayload, TextureImporterData,
    };

    #[test]
    fn renders_canvas_toolbar_split_and_search_primitives_without_panicking() {
        let ctx = egui::Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        let mut foldouts = HashMap::new();
        let mut textures = HashMap::new();
        textures.insert((7u64, 6u8, 0u8), egui::TextureId::Managed(0));

        let cmds = vec![
            GuiCmd {
                id: "tb".into(),
                kind: "toolbar".into(),
                value: json!(0),
                options: vec!["EditMode".into(), "PlayMode".into()],
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "sf".into(),
                kind: "search_field".into(),
                label: "Search...".into(),
                value: json!(""),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "cv".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 320.0, 200.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "c0".into(),
                kind: "clip_begin".into(),
                rect: Some([0.0, 0.0, 320.0, 200.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "t0".into(),
                kind: "texture".into(),
                rect: Some([16.0, 16.0, 128.0, 128.0]),
                texture: Some(GuiTextureRef {
                    handle: 7,
                    width: 128,
                    height: 128,
                    uv: [0.0, 0.0, 1.0, 1.0],
                    tint: [1.0, 1.0, 1.0, 1.0],
                    channel_mask: 6,
                    mip_level: 0,
                }),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "r0".into(),
                kind: "rect_fill".into(),
                rect: Some([16.0, 16.0, 64.0, 64.0]),
                color: Some([0.0, 0.5, 0.2, 0.2]),
                stroke_color: Some([0.0, 1.0, 0.4, 1.0]),
                thickness: 1.5,
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "l0".into(),
                kind: "lines".into(),
                color: Some([1.0, 1.0, 1.0, 0.8]),
                thickness: 1.0,
                points: vec![[0.0, 0.0], [100.0, 100.0]],
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "c1".into(),
                kind: "clip_end".into(),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "cv_end".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];

        let mut events = Vec::new();
        let _ = ctx.run_ui(egui::RawInput::default(), |ui| {
            ui.set_width(640.0);
            events = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:1",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });
        assert!(events.is_empty());
    }

    #[test]
    fn clicking_open_sprite_editor_in_texture_importer_sends_native_command() {
        let ctx = egui::Context::default();
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        let theme = Theme::from_preset(ThemePreset::Noir);
        let mut state = EditorState::new(ThemePreset::Noir);
        let tex = TextureImporterData {
            texture_type: 8, // Sprite (2D and UI)
            ..Default::default()
        };
        let importer = NativeImporterData {
            asset_path: "Assets/Sprites/HeroSheet.png".into(),
            importer_type: "UnityEditor.TextureImporter".into(),
            guid: "g1".into(),
            main_asset_instance_id: 101,
            payload: NativeImporterPayload::Texture(tex),
        };
        state.inspected_importer_clean = Some(importer.clone());
        state.inspected_importer_draft = Some(importer);

        // Warm layout and locate "Open Sprite Editor" button center.
        let mut btn_center = None;
        for _ in 0..2 {
            let out = ctx.run_ui(egui::RawInput::default(), |ui| {
                ui.set_width(420.0);
                assert!(show_specialized_asset_inspector(
                    ui,
                    &mut state,
                    &bridge,
                    &theme,
                    "Assets/Sprites/HeroSheet.png",
                ));
            });
            for clipped in &out.shapes {
                if let egui::Shape::Text(t) = &clipped.shape
                    && t.galley.text().contains("Open Sprite Editor")
                {
                    btn_center = Some(t.pos + egui::vec2(20.0, 6.0));
                    break;
                }
            }
        }
        let pos = btn_center
            .expect("Open Sprite Editor button should be visible for Sprite TextureImporter");
        let mut down = egui::RawInput::default();
        down.events.push(egui::Event::PointerMoved(pos));
        down.events.push(egui::Event::PointerButton {
            pos,
            button: egui::PointerButton::Primary,
            pressed: true,
            modifiers: egui::Modifiers::NONE,
        });
        let _ = ctx.run_ui(down, |ui| {
            ui.set_width(420.0);
            show_specialized_asset_inspector(
                ui,
                &mut state,
                &bridge,
                &theme,
                "Assets/Sprites/HeroSheet.png",
            );
        });
        let mut up = egui::RawInput::default();
        up.events.push(egui::Event::PointerMoved(pos));
        up.events.push(egui::Event::PointerButton {
            pos,
            button: egui::PointerButton::Primary,
            pressed: false,
            modifiers: egui::Modifiers::NONE,
        });
        let _ = ctx.run_ui(up, |ui| {
            ui.set_width(420.0);
            show_specialized_asset_inspector(
                ui,
                &mut state,
                &bridge,
                &theme,
                "Assets/Sprites/HeroSheet.png",
            );
        });

        let mut queued = Vec::new();
        while let Some(cmd) = bridge.pop_native_command() {
            queued.push(cmd);
        }
        assert!(
            queued.iter().any(|q| matches!(
                &q.command,
                NativeGuiCommand::OpenSpriteEditor { asset_path } if asset_path == "Assets/Sprites/HeroSheet.png"
            )),
            "expected NativeGuiCommand::OpenSpriteEditor for HeroSheet.png, got {queued:?}"
        );
    }
}
