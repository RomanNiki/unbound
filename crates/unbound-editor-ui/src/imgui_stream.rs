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

/// Triangulated 2D vector mesh emitted by UI Toolkit `Painter2D` / `MeshGenerationContext` / `VectorImage`.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GuiMesh {
    pub positions: Vec<[f32; 2]>,
    pub colors: Vec<[u8; 4]>,
    pub indices: Vec<u32>,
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
    #[serde(default)]
    pub corner_radii: [f32; 4],
    #[serde(default)]
    pub font_size: f32,
    #[serde(default = "default_text_align")]
    pub text_align: u8,
    #[serde(default)]
    pub italic: bool,
    #[serde(default)]
    pub wrap: bool,
    #[serde(default)]
    pub border_widths: Option<[f32; 4]>,
    #[serde(default)]
    pub border_colors: Option<[[f32; 4]; 4]>,
    #[serde(default)]
    pub mesh: Option<GuiMesh>,
}

fn default_text_align() -> u8 {
    3 // MiddleLeft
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
                render_canvas(
                    ui, theme, id_prefix, cmd, cmds, idx, foldouts, textures, events,
                );
            }
            "box_begin" => {
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border))
                    .corner_radius(CornerRadius::same(4))
                    .inner_margin(egui::Margin::symmetric(6, 5))
                    .show(ui, |ui| {
                        ui.set_min_width(ui.available_width().max(64.0));
                        render_slice(
                            ui,
                            theme,
                            id_prefix,
                            cmds,
                            idx,
                            Some("box_end"),
                            foldouts,
                            textures,
                            events,
                        );
                    });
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
            "horizontal_end" | "vertical_end" | "box_end" | "scroll_end" | "disabled_end"
            | "foldout_end" | "toolbar_end" | "popup_card_end" | "split_pane" | "split_end"
            | "canvas_end" | "clip_begin" | "clip_end" => {}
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
    foldouts: &mut HashMap<String, bool>,
    textures: &HashMap<CustomGuiTextureKey, egui::TextureId>,
    events: &mut Vec<GuiEvent>,
) {
    let is_uitk_root = begin_cmd.id == "__uitk_root__";
    let is_uitk_inspector = begin_cmd.id == "__uitk_inspector__";
    let is_uitk = is_uitk_root || is_uitk_inspector;
    let avail = ui.available_size();
    let avail_w = if avail.x.is_finite() {
        let min_w = if is_uitk { 120.0 } else { 16.0 };
        avail.x.clamp(min_w, 4096.0)
    } else {
        800.0
    };
    let avail_h = if avail.y.is_finite() {
        let max_h = if is_uitk { 8192.0 } else { 2048.0 };
        avail.y.clamp(24.0, max_h)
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
        .filter(|h| h.is_finite() && *h > 12.0)
        .map(|h| h.clamp(12.0, 8192.0))
        .unwrap_or(avail_h);
    let canvas_size = if is_uitk_root {
        Vec2::new(avail_w.max(req_w), avail_h.max(req_h))
    } else if is_uitk_inspector {
        Vec2::new(avail_w, req_h)
    } else {
        Vec2::new(req_w.min(avail_w), req_h)
    };
    let (canvas_rect, canvas_resp) = ui.allocate_exact_size(
        canvas_size,
        if is_uitk {
            Sense::click_and_drag()
        } else {
            Sense::hover()
        },
    );

    // Subtle canvas surface backdrop. An explicit transparent bg (alpha == 0) marks a promoted
    // mixed-layout IMGUI block that draws its own borders/fills directly over the Inspector card.
    let bg = begin_cmd.color.map(rgba_f32_to_color32);
    let base_painter = ui.painter().with_clip_rect(canvas_rect);
    let outer_radius = if is_uitk {
        CornerRadius::ZERO
    } else {
        CornerRadius::same(4)
    };
    if let Some(bg_col) = bg {
        if bg_col.a() > 0 {
            base_painter.rect_filled(canvas_rect, outer_radius, bg_col);
        }
    } else if !is_uitk_inspector {
        base_painter.rect_filled(canvas_rect, outer_radius, theme.panel);
    }
    let draw_outer_border = !is_uitk && bg.is_none_or(|c| c.a() > 0);
    if draw_outer_border {
        base_painter.rect_stroke(
            canvas_rect,
            outer_radius,
            Stroke::new(1.0, theme.border),
            StrokeKind::Inside,
        );
    }

    let origin = canvas_rect.min;
    let mut clip_stack: Vec<Rect> = vec![canvas_rect];
    let mut widget_consumed_pointer = false;
    let mut text_widget_focused = false;
    let events_before = events.len();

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
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 0.0, 0.0)) {
                    clip_stack.push(dst.intersect(current_clip));
                } else {
                    clip_stack.push(current_clip);
                }
            }
            "clip_end" => {
                if clip_stack.len() > 1 {
                    clip_stack.pop();
                }
            }
            "mesh" => {
                if let Some(gmesh) = cmd.mesh.as_ref()
                    && !gmesh.positions.is_empty()
                    && gmesh.indices.len() >= 3
                {
                    let vcount = gmesh.positions.len();
                    let mut emesh = egui::Mesh::default();
                    let mut valid_vert = vec![false; vcount];
                    emesh.vertices.reserve(vcount);
                    for i in 0..vcount {
                        let p = gmesh.positions[i];
                        let ok = p[0].is_finite() && p[1].is_finite();
                        valid_vert[i] = ok;
                        let pos = if ok {
                            origin + Vec2::new(p[0], p[1])
                        } else {
                            origin
                        };
                        let c = gmesh.colors.get(i).copied().unwrap_or([255, 255, 255, 255]);
                        emesh.vertices.push(egui::epaint::Vertex {
                            pos,
                            uv: egui::epaint::WHITE_UV,
                            color: Color32::from_rgba_unmultiplied(c[0], c[1], c[2], c[3]),
                        });
                    }
                    emesh.indices.reserve(gmesh.indices.len());
                    for tri in gmesh.indices.chunks_exact(3) {
                        let (i0, i1, i2) = (tri[0] as usize, tri[1] as usize, tri[2] as usize);
                        if i0 < vcount
                            && i1 < vcount
                            && i2 < vcount
                            && valid_vert[i0]
                            && valid_vert[i1]
                            && valid_vert[i2]
                        {
                            emesh.indices.push(tri[0]);
                            emesh.indices.push(tri[1]);
                            emesh.indices.push(tri[2]);
                        }
                    }
                    if !emesh.indices.is_empty() {
                        painter.add(egui::Shape::mesh(emesh));
                    }
                }
            }
            "texture" => {
                if let (Some(dst), Some(tex)) = (
                    cmd.rect.and_then(|r| finite_rect(origin, r, 0.0, 0.0)),
                    cmd.texture.as_ref(),
                ) && dst.width() > 0.5
                    && dst.height() > 0.5
                    && dst.intersects(current_clip)
                {
                    paint_texture_in_rect(&painter, theme, dst, tex, textures);
                }
            }
            "rect_fill" | "box" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 0.0, 0.0))
                    && dst.width() > 0.0
                    && dst.height() > 0.0
                    && dst.intersects(current_clip)
                {
                    let radius = corner_radii_to_egui(cmd.corner_radii, is_uitk);
                    if let Some(c) = cmd.color {
                        let fill = rgba_f32_to_color32(c);
                        if fill.a() > 0 {
                            painter.rect_filled(dst, radius, fill);
                        }
                    } else if !is_uitk {
                        painter.rect_filled(dst, radius, theme.panel_alt);
                    }
                    paint_borders(&painter, dst, radius, cmd);
                    if !cmd.text.is_empty() {
                        painter.text(
                            dst.center(),
                            egui::Align2::CENTER_CENTER,
                            &cmd.text,
                            FontId::proportional(effective_font_size(cmd.font_size, LABEL_FONT)),
                            theme.text,
                        );
                    }
                }
            }
            "lines" => {
                let col = cmd.color.map(rgba_f32_to_color32).unwrap_or(Color32::WHITE);
                let thick = if cmd.thickness.is_finite() {
                    cmd.thickness.clamp(0.5, 16.0)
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
                        cmd.thickness.clamp(0.5, 16.0)
                    } else {
                        1.0
                    };
                    let stroke = Stroke::new(thick, col);
                    let pts: Vec<Pos2> = cmd
                        .points
                        .iter()
                        .filter(|p| p[0].is_finite() && p[1].is_finite())
                        .map(|p| origin + Vec2::new(p[0], p[1]))
                        .collect();
                    if pts.len() >= 2 {
                        painter.add(egui::Shape::line(pts, stroke));
                    }
                }
            }
            "label" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 0.0, 0.0)) {
                    let text = if cmd.text.is_empty() {
                        &cmd.label
                    } else {
                        &cmd.text
                    };
                    if !text.is_empty()
                        && dst.width() > 0.5
                        && dst.height() > 0.5
                        && dst.intersects(current_clip)
                    {
                        let col = cmd.color.map(rgba_f32_to_color32).unwrap_or(if cmd.bold {
                            theme.text
                        } else {
                            theme.text_2
                        });
                        if col.a() > 0 {
                            let fsize = effective_font_size(
                                cmd.font_size,
                                if is_uitk { 12.0 } else { 11.0 },
                            );
                            let font = FontId::proportional(fsize);
                            let clip = if cmd.wrap {
                                dst.intersect(current_clip)
                            } else {
                                dst.expand2(Vec2::new(2.0, 1.0)).intersect(current_clip)
                            };
                            let clipped = ui.painter().with_clip_rect(clip);
                            let text_display = normalize_ui_glyphs(text);
                            if cmd.wrap
                                || (dst.width() > 36.0
                                    && dst.height() >= fsize * 2.1
                                    && text_display.len() > 16)
                            {
                                let galley = ui.fonts_mut(|f| {
                                    f.layout(
                                        text_display.into_owned(),
                                        font,
                                        col,
                                        (dst.width() - 4.0).max(16.0),
                                    )
                                });
                                let pos = align_galley_in_rect(dst, galley.size(), cmd.text_align);
                                clipped.galley(pos, galley, col);
                            } else {
                                let (pos, align) = text_anchor_in_rect(dst, cmd.text_align);
                                clipped.text(pos, align, text_display.as_ref(), font, col);
                            }
                        }
                    }
                }
            }
            "button" | "toolbar_button" | "dropdown_button" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 14.0, 14.0)) {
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
                        let radius = corner_radii_to_egui(cmd.corner_radii, false);
                        let base_fill = cmd
                            .color
                            .map(rgba_f32_to_color32)
                            .filter(|c| c.a() > 0)
                            .unwrap_or(theme.panel_alt);
                        let fill = if cmd.enabled && resp.hovered() {
                            brighten_color32(base_fill, 14)
                        } else {
                            base_fill
                        };
                        painter.rect_filled(dst, radius, fill);
                        if cmd.border_widths.is_some() || cmd.stroke_color.is_some() {
                            paint_borders(&painter, dst, radius, cmd);
                        } else {
                            painter.rect_stroke(
                                dst,
                                radius,
                                Stroke::new(1.0, theme.border),
                                StrokeKind::Inside,
                            );
                        }
                        if let Some(tex) = cmd.texture.as_ref() {
                            let icon_sz = (dst.height() - 4.0).clamp(10.0, 16.0);
                            let icon_rect = Rect::from_center_size(
                                if title.is_empty() {
                                    dst.center()
                                } else {
                                    Pos2::new(dst.min.x + icon_sz * 0.5 + 5.0, dst.center().y)
                                },
                                Vec2::splat(icon_sz),
                            );
                            paint_texture_in_rect(&painter, theme, icon_rect, tex, textures);
                        }
                        if !title.is_empty() {
                            let norm = normalize_ui_glyphs(title);
                            let label_str: std::borrow::Cow<'_, str> =
                                if cmd.kind == "dropdown_button" {
                                    std::borrow::Cow::Owned(format!("{norm} v"))
                                } else {
                                    norm
                                };
                            let fsize = effective_font_size(cmd.font_size, 11.5);
                            let text_col = if cmd.enabled {
                                theme.text
                            } else {
                                theme.text_3
                            };
                            let clipped = ui.painter().with_clip_rect(dst.intersect(current_clip));
                            clipped.text(
                                dst.center(),
                                egui::Align2::CENTER_CENTER,
                                label_str.as_ref(),
                                FontId::proportional(fsize),
                                text_col,
                            );
                        }
                        if resp.hovered() || resp.is_pointer_button_down_on() || resp.clicked() {
                            widget_consumed_pointer = true;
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
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 14.0, 14.0)) {
                    if dst.intersects(current_clip) {
                        let cur = cmd.value.as_bool().unwrap_or(false);
                        let id = ui.make_persistent_id((id_prefix, "ctog", &cmd.id, *idx));
                        let sense = if cmd.enabled {
                            Sense::click()
                        } else {
                            Sense::hover()
                        };
                        let resp = ui.interact(dst.intersect(current_clip), id, sense);
                        if cmd.kind == "toggle" && cmd.texture.is_none() {
                            // Standard checkbox toggle (with optional left prefix label and/or right text)
                            let clipped = ui.painter().with_clip_rect(dst.intersect(current_clip));
                            let box_sz = 14.0f32.min(dst.height() - 2.0).max(10.0);
                            let box_x = if !cmd.label.is_empty() {
                                let label_w = if dst.width() < 120.0 {
                                    (dst.width() * 0.42).clamp(28.0, 64.0)
                                } else {
                                    (dst.width() * 0.42).clamp(52.0, 180.0)
                                };
                                let label_rect = Rect::from_min_size(
                                    dst.min,
                                    Vec2::new((label_w - 4.0).max(0.0), dst.height()),
                                );
                                let lbl_clip = ui
                                    .painter()
                                    .with_clip_rect(label_rect.intersect(current_clip));
                                lbl_clip.text(
                                    Pos2::new(label_rect.min.x + 2.0, dst.center().y),
                                    egui::Align2::LEFT_CENTER,
                                    &cmd.label,
                                    FontId::proportional(effective_font_size(cmd.font_size, 11.5)),
                                    if cmd.enabled {
                                        theme.text
                                    } else {
                                        theme.text_3
                                    },
                                );
                                dst.min.x + label_w + 4.0
                            } else {
                                dst.min.x + 1.0
                            };
                            let box_rect = Rect::from_min_size(
                                Pos2::new(box_x, dst.center().y - box_sz * 0.5),
                                Vec2::splat(box_sz),
                            );
                            let box_fill = if cur {
                                theme.selected_strong
                            } else if cmd.enabled && resp.hovered() {
                                theme.hover
                            } else {
                                theme.input
                            };
                            painter.rect_filled(box_rect, CornerRadius::same(2), box_fill);
                            painter.rect_stroke(
                                box_rect,
                                CornerRadius::same(2),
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
                            if cur {
                                let p0 = Pos2::new(box_rect.min.x + 3.0, box_rect.center().y);
                                let p1 = Pos2::new(box_rect.center().x - 1.0, box_rect.max.y - 3.0);
                                let p2 = Pos2::new(box_rect.max.x - 3.0, box_rect.min.y + 3.0);
                                painter.line_segment([p0, p1], Stroke::new(1.8, Color32::WHITE));
                                painter.line_segment([p1, p2], Stroke::new(1.8, Color32::WHITE));
                            }
                            if !cmd.text.is_empty() {
                                clipped.text(
                                    Pos2::new(box_rect.max.x + 5.0, dst.center().y),
                                    egui::Align2::LEFT_CENTER,
                                    &cmd.text,
                                    FontId::proportional(effective_font_size(cmd.font_size, 11.5)),
                                    if cmd.enabled {
                                        theme.text
                                    } else {
                                        theme.text_3
                                    },
                                );
                            }
                        } else {
                            let radius = corner_radii_to_egui(cmd.corner_radii, false);
                            let fill = if cur {
                                theme.selected
                            } else if cmd.enabled && resp.hovered() {
                                theme.hover
                            } else {
                                cmd.color
                                    .map(rgba_f32_to_color32)
                                    .filter(|c| c.a() > 0)
                                    .unwrap_or(theme.panel_alt)
                            };
                            painter.rect_filled(dst, radius, fill);
                            painter.rect_stroke(
                                dst,
                                radius,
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
                                } else {
                                    ""
                                };
                                if !label.is_empty() {
                                    painter.text(
                                        dst.center(),
                                        egui::Align2::CENTER_CENTER,
                                        label,
                                        FontId::proportional(effective_font_size(
                                            cmd.font_size,
                                            11.0,
                                        )),
                                        theme.text,
                                    );
                                } else if cur {
                                    let c = dst.center();
                                    let p0 = Pos2::new(c.x - 4.0, c.y);
                                    let p1 = Pos2::new(c.x - 1.0, c.y + 3.0);
                                    let p2 = Pos2::new(c.x + 4.5, c.y - 3.5);
                                    painter.line_segment([p0, p1], Stroke::new(1.6, theme.text));
                                    painter.line_segment([p1, p2], Stroke::new(1.6, theme.text));
                                }
                            }
                        }
                        if resp.hovered() || resp.is_pointer_button_down_on() || resp.clicked() {
                            widget_consumed_pointer = true;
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
            "foldout" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 20.0, 16.0)) {
                    if dst.intersects(current_clip) {
                        let open = cmd.value.as_bool().unwrap_or(true);
                        let id = ui.make_persistent_id((id_prefix, "cfold", &cmd.id, *idx));
                        let resp = ui.interact(
                            dst.intersect(current_clip),
                            id,
                            if cmd.enabled {
                                Sense::click()
                            } else {
                                Sense::hover()
                            },
                        );
                        if resp.hovered() && cmd.enabled {
                            painter.rect_filled(dst, CornerRadius::same(2), theme.hover);
                        }
                        let clipped = ui.painter().with_clip_rect(dst.intersect(current_clip));
                        let chev_col = if cmd.enabled {
                            theme.text_2
                        } else {
                            theme.text_3
                        };
                        let cx = dst.min.x + 7.0;
                        let cy = dst.center().y;
                        let tri = if open {
                            vec![
                                Pos2::new(cx - 3.5, cy - 2.0),
                                Pos2::new(cx + 3.5, cy - 2.0),
                                Pos2::new(cx, cy + 3.0),
                            ]
                        } else {
                            vec![
                                Pos2::new(cx - 2.0, cy - 3.5),
                                Pos2::new(cx + 3.0, cy),
                                Pos2::new(cx - 2.0, cy + 3.5),
                            ]
                        };
                        clipped.add(egui::Shape::convex_polygon(tri, chev_col, Stroke::NONE));
                        clipped.text(
                            Pos2::new(dst.min.x + 15.0, dst.center().y),
                            egui::Align2::LEFT_CENTER,
                            &cmd.label,
                            FontId::proportional(effective_font_size(cmd.font_size, 12.0)),
                            if cmd.enabled {
                                theme.text
                            } else {
                                theme.text_3
                            },
                        );
                        if resp.hovered() || resp.is_pointer_button_down_on() || resp.clicked() {
                            widget_consumed_pointer = true;
                        }
                        if cmd.enabled && resp.clicked() {
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "change".into(),
                                value: Value::Bool(!open),
                            });
                        }
                    }
                }
            }
            "text" | "text_area" | "search_field" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 24.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let mut val = cmd.value.as_str().unwrap_or("").to_string();
                        let is_search = cmd.kind == "search_field";
                        let multiline = cmd.kind == "text_area";
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            if is_search { "" } else { &cmd.label },
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(input_rect)
                                .layout(egui::Layout::left_to_right(egui::Align::Center)),
                        );
                        child.set_clip_rect(input_rect.intersect(current_clip));
                        if !cmd.enabled {
                            child.disable();
                        }
                        let hint = if is_search {
                            if cmd.label.is_empty() {
                                "Search..."
                            } else {
                                &cmd.label
                            }
                        } else {
                            ""
                        };
                        let edit = if multiline {
                            egui::TextEdit::multiline(&mut val)
                                .id_salt((id_prefix, "ctxt", &cmd.id, *idx))
                                .desired_width(input_rect.width().max(16.0))
                                .font(FontId::proportional(effective_font_size(
                                    cmd.font_size,
                                    FIELD_FONT,
                                )))
                        } else {
                            egui::TextEdit::singleline(&mut val)
                                .id_salt((id_prefix, "ctxt", &cmd.id, *idx))
                                .hint_text(hint)
                                .desired_width(input_rect.width().max(16.0))
                                .font(FontId::proportional(effective_font_size(
                                    cmd.font_size,
                                    FIELD_FONT,
                                )))
                        };
                        if let Some(tint) = cmd.color {
                            child.visuals_mut().extreme_bg_color = rgba_f32_to_color32(tint);
                        }
                        let resp = child.add_sized(input_rect.size(), edit);
                        if resp.has_focus() {
                            text_widget_focused = true;
                        }
                        if resp.hovered()
                            || resp.is_pointer_button_down_on()
                            || resp.has_focus()
                            || resp.clicked()
                        {
                            widget_consumed_pointer = true;
                        }
                        if resp.changed() {
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "change".into(),
                                value: Value::String(val),
                            });
                        }
                    }
                }
            }
            "float" | "double" | "int" | "long" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 28.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(input_rect)
                                .layout(egui::Layout::left_to_right(egui::Align::Center)),
                        );
                        child.set_clip_rect(input_rect.intersect(current_clip));
                        if !cmd.enabled {
                            child.disable();
                        }
                        if let Some(tint) = cmd.color {
                            let c = rgba_f32_to_color32(tint);
                            child.visuals_mut().widgets.inactive.weak_bg_fill = c;
                            child.visuals_mut().widgets.hovered.weak_bg_fill = c;
                            child.visuals_mut().extreme_bg_color = c;
                        }
                        let resp = if cmd.kind == "int" || cmd.kind == "long" {
                            let mut v = cmd.value.as_i64().unwrap_or(0);
                            let r = child.add_sized(
                                input_rect.size(),
                                egui::DragValue::new(&mut v).speed(1.0),
                            );
                            if r.changed() {
                                events.push(GuiEvent {
                                    control_id: cmd.id.clone(),
                                    kind: "change".into(),
                                    value: json!(v),
                                });
                            }
                            r
                        } else {
                            let mut v = cmd.value.as_f64().unwrap_or(0.0);
                            let r = child.add_sized(
                                input_rect.size(),
                                egui::DragValue::new(&mut v).speed(0.05),
                            );
                            if r.changed() {
                                events.push(GuiEvent {
                                    control_id: cmd.id.clone(),
                                    kind: "change".into(),
                                    value: json!(v),
                                });
                            }
                            r
                        };
                        if resp.has_focus() {
                            text_widget_focused = true;
                        }
                        if resp.hovered()
                            || resp.is_pointer_button_down_on()
                            || resp.has_focus()
                            || resp.clicked()
                            || resp.dragged()
                        {
                            widget_consumed_pointer = true;
                        }
                    }
                }
            }
            "slider" | "int_slider" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 48.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let value_w = 42.0f32.min(input_rect.width() * 0.35);
                        let track_area = Rect::from_min_max(
                            input_rect.min,
                            Pos2::new(
                                (input_rect.max.x - value_w - 4.0).max(input_rect.min.x + 16.0),
                                input_rect.max.y,
                            ),
                        );
                        let val_rect = Rect::from_min_max(
                            Pos2::new(track_area.max.x + 4.0, input_rect.min.y),
                            input_rect.max,
                        );
                        let id = ui.make_persistent_id((id_prefix, "csld", &cmd.id, *idx));
                        let resp = ui.interact(
                            track_area.intersect(current_clip),
                            id,
                            if cmd.enabled {
                                Sense::click_and_drag()
                            } else {
                                Sense::hover()
                            },
                        );
                        let (mut t, value_text) = if cmd.kind == "int_slider" {
                            let val = cmd.value.as_i64().unwrap_or(0);
                            let min_f = cmd.min.filter(|v| v.is_finite()).unwrap_or(0.0);
                            let max_f = cmd.max.filter(|v| v.is_finite()).unwrap_or(100.0);
                            let min = min_f.clamp(i64::MIN as f64, i64::MAX as f64) as i64;
                            let max = (max_f.clamp(i64::MIN as f64, i64::MAX as f64) as i64)
                                .max(min.saturating_add(1));
                            let span = (max as f64 - min as f64).max(1.0);
                            let frac = ((val as f64 - min as f64) / span).clamp(0.0, 1.0) as f32;
                            (frac, val.to_string())
                        } else {
                            let min = cmd
                                .min
                                .filter(|v| v.is_finite())
                                .map(|v| v as f32)
                                .filter(|v| v.is_finite())
                                .unwrap_or(0.0);
                            let max = cmd
                                .max
                                .filter(|v| v.is_finite())
                                .map(|v| v as f32)
                                .filter(|v| v.is_finite())
                                .unwrap_or(1.0)
                                .max(min + 1e-4);
                            let val = cmd
                                .value
                                .as_f64()
                                .filter(|v| v.is_finite())
                                .map(|v| v as f32)
                                .filter(|v| v.is_finite())
                                .unwrap_or(min);
                            let span = (max - min).max(1e-4);
                            let frac = ((val - min) / span).clamp(0.0, 1.0);
                            let frac = if frac.is_finite() { frac } else { 0.0 };
                            (frac, format!("{val:.2}"))
                        };
                        if cmd.enabled
                            && (resp.clicked() || resp.dragged())
                            && let Some(pos) = resp.interact_pointer_pos()
                            && track_area.width() > 4.0
                        {
                            widget_consumed_pointer = true;
                            t = ((pos.x - track_area.min.x) / track_area.width()).clamp(0.0, 1.0);
                            if cmd.kind == "int_slider" {
                                let min_f = cmd.min.filter(|v| v.is_finite()).unwrap_or(0.0);
                                let max_f = cmd.max.filter(|v| v.is_finite()).unwrap_or(100.0);
                                let min = min_f.clamp(i64::MIN as f64, i64::MAX as f64) as i64;
                                let max = (max_f.clamp(i64::MIN as f64, i64::MAX as f64) as i64)
                                    .max(min.saturating_add(1));
                                let span = (max as f64 - min as f64).max(1.0);
                                let next = (min as f64 + span * (t as f64))
                                    .round()
                                    .clamp(min as f64, max as f64)
                                    as i64;
                                events.push(GuiEvent {
                                    control_id: cmd.id.clone(),
                                    kind: "change".into(),
                                    value: json!(next),
                                });
                            } else {
                                let min = cmd
                                    .min
                                    .filter(|v| v.is_finite())
                                    .map(|v| v as f32)
                                    .filter(|v| v.is_finite())
                                    .unwrap_or(0.0);
                                let max = cmd
                                    .max
                                    .filter(|v| v.is_finite())
                                    .map(|v| v as f32)
                                    .filter(|v| v.is_finite())
                                    .unwrap_or(1.0)
                                    .max(min + 1e-4);
                                let next = min + (max - min) * t;
                                events.push(GuiEvent {
                                    control_id: cmd.id.clone(),
                                    kind: "change".into(),
                                    value: json!(next),
                                });
                            }
                        } else if resp.hovered() || resp.is_pointer_button_down_on() {
                            widget_consumed_pointer = true;
                        }
                        let rail_h = 4.0;
                        let rail = Rect::from_min_size(
                            Pos2::new(track_area.min.x + 4.0, track_area.center().y - rail_h * 0.5),
                            Vec2::new((track_area.width() - 8.0).max(4.0), rail_h),
                        );
                        painter.rect_filled(rail, CornerRadius::same(2), theme.input);
                        painter.rect_stroke(
                            rail,
                            CornerRadius::same(2),
                            Stroke::new(1.0, theme.border),
                            StrokeKind::Inside,
                        );
                        let fill_w = rail.width() * t;
                        if fill_w > 0.5 {
                            let fill_rail =
                                Rect::from_min_size(rail.min, Vec2::new(fill_w, rail_h));
                            painter.rect_filled(
                                fill_rail,
                                CornerRadius::same(2),
                                theme.selected_strong,
                            );
                        }
                        let knob = Pos2::new(rail.min.x + fill_w, rail.center().y);
                        painter.circle_filled(
                            knob,
                            5.0,
                            if resp.hovered() || resp.dragged() {
                                theme.text
                            } else {
                                theme.text_2
                            },
                        );
                        painter.circle_stroke(knob, 5.0, Stroke::new(1.0, theme.border));
                        painter.rect_filled(val_rect, CornerRadius::same(2), theme.input);
                        painter.rect_stroke(
                            val_rect,
                            CornerRadius::same(2),
                            Stroke::new(1.0, theme.border),
                            StrokeKind::Inside,
                        );
                        painter.text(
                            val_rect.center(),
                            egui::Align2::CENTER_CENTER,
                            value_text,
                            FontId::proportional(effective_font_size(cmd.font_size, 11.0)),
                            if cmd.enabled {
                                theme.text
                            } else {
                                theme.text_3
                            },
                        );
                    }
                }
            }
            "color" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 32.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let mut rgba = json_to_rgba(&cmd.value);
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(input_rect)
                                .layout(egui::Layout::left_to_right(egui::Align::Center)),
                        );
                        child.set_clip_rect(input_rect.intersect(current_clip));
                        if !cmd.enabled {
                            child.disable();
                        }
                        let resp = child.color_edit_button_rgba_unmultiplied(&mut rgba);
                        if resp.hovered() || resp.clicked() {
                            widget_consumed_pointer = true;
                        }
                        if resp.changed() {
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "change".into(),
                                value: json!({ "r": rgba[0], "g": rgba[1], "b": rgba[2], "a": rgba[3] }),
                            });
                        }
                    }
                }
            }
            "popup" | "enum_popup" | "mask" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 36.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(input_rect)
                                .layout(egui::Layout::left_to_right(egui::Align::Center)),
                        );
                        child.set_clip_rect(input_rect.intersect(current_clip));
                        if !cmd.enabled {
                            child.disable();
                        }
                        if cmd.kind == "mask" {
                            let mut mask = cmd.value.as_i64().unwrap_or(0) as i32;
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
                            let cb = widgets::field_combo(
                                &mut child,
                                theme,
                                (id_prefix, "cmask", &cmd.id, *idx),
                                summary,
                            )
                            .width(input_rect.width().max(32.0))
                            .show_ui(&mut child, |ui| {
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
                            });
                            if cb.response.hovered() || cb.response.clicked() {
                                widget_consumed_pointer = true;
                            }
                        } else {
                            let raw_sel = cmd.value.as_i64().unwrap_or(0);
                            let mut selected = raw_sel.max(0) as usize;
                            let current_text = if raw_sel < 0 && !cmd.text.is_empty() {
                                cmd.text.as_str()
                            } else {
                                cmd.options
                                    .get(selected)
                                    .map(|s| s.as_str())
                                    .filter(|s| !s.is_empty())
                                    .unwrap_or(if cmd.text.is_empty() {
                                        "<None>"
                                    } else {
                                        &cmd.text
                                    })
                            };
                            let cb = widgets::field_combo(
                                &mut child,
                                theme,
                                (id_prefix, "cpop", &cmd.id, *idx),
                                current_text,
                            )
                            .width(input_rect.width().max(32.0))
                            .show_ui(&mut child, |ui| {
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
                            if cb.response.hovered() || cb.response.clicked() {
                                widget_consumed_pointer = true;
                            }
                        }
                    }
                }
            }
            "object_field" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 36.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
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
                        let assigned = cmd
                            .value
                            .get("instanceId")
                            .and_then(Value::as_i64)
                            .unwrap_or(0)
                            != 0;
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(input_rect)
                                .layout(egui::Layout::left_to_right(egui::Align::Center)),
                        );
                        child.set_clip_rect(input_rect.intersect(current_clip));
                        if !cmd.enabled {
                            child.disable();
                        }
                        let resp = widgets::object_field(
                            &mut child,
                            theme,
                            input_rect.width().max(24.0),
                            if is_missing { "Missing" } else { &display },
                            is_missing,
                            assigned,
                        );
                        if resp.hovered() || resp.clicked() {
                            widget_consumed_pointer = true;
                        }
                        if cmd.enabled && resp.clicked() {
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "pick".into(),
                                value: json!(cmd.object_type),
                            });
                        }
                    }
                }
            }
            "curve" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 36.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        painter.rect_filled(input_rect, CornerRadius::same(2), theme.input);
                        painter.rect_stroke(
                            input_rect,
                            CornerRadius::same(2),
                            Stroke::new(1.0, theme.border),
                            StrokeKind::Inside,
                        );
                        if cmd.points.len() >= 2 {
                            let col = cmd
                                .color
                                .map(rgba_f32_to_color32)
                                .unwrap_or(Color32::from_rgb(90, 220, 120));
                            let pts: Vec<Pos2> = cmd
                                .points
                                .iter()
                                .filter(|p| p[0].is_finite() && p[1].is_finite())
                                .map(|p| {
                                    Pos2::new(
                                        input_rect.min.x
                                            + p[0].clamp(0.0, 1.0) * input_rect.width(),
                                        input_rect.max.y
                                            - p[1].clamp(0.0, 1.0) * input_rect.height(),
                                    )
                                })
                                .collect();
                            if pts.len() >= 2 {
                                painter.add(egui::Shape::line(pts, Stroke::new(1.5, col)));
                            }
                        }
                    }
                }
            }
            "gradient" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 36.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let inner = input_rect.shrink(1.0);
                        if let Some(stops) = cmd.value.as_array()
                            && stops.len() >= 2
                        {
                            let mut mesh = egui::Mesh::default();
                            for (si, stop) in stops.iter().enumerate() {
                                let t = stop
                                    .get("t")
                                    .and_then(Value::as_f64)
                                    .filter(|v| v.is_finite())
                                    .unwrap_or(0.0)
                                    .clamp(0.0, 1.0) as f32;
                                let x = inner.min.x + t * inner.width();
                                let col = rgba_f32_to_color32(json_to_rgba(stop));
                                mesh.vertices.push(egui::epaint::Vertex {
                                    pos: Pos2::new(x, inner.min.y),
                                    uv: egui::epaint::WHITE_UV,
                                    color: col,
                                });
                                mesh.vertices.push(egui::epaint::Vertex {
                                    pos: Pos2::new(x, inner.max.y),
                                    uv: egui::epaint::WHITE_UV,
                                    color: col,
                                });
                                if si > 0 {
                                    let b = ((si - 1) * 2) as u32;
                                    mesh.indices.extend_from_slice(&[
                                        b,
                                        b + 2,
                                        b + 1,
                                        b + 1,
                                        b + 2,
                                        b + 3,
                                    ]);
                                }
                            }
                            painter.add(egui::Shape::mesh(mesh));
                        } else {
                            painter.rect_filled(inner, CornerRadius::same(2), theme.input);
                        }
                        painter.rect_stroke(
                            input_rect,
                            CornerRadius::same(2),
                            Stroke::new(1.0, theme.border),
                            StrokeKind::Inside,
                        );
                    }
                }
            }
            "progress_bar" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 32.0, 14.0)) {
                    if dst.intersects(current_clip) {
                        let frac = cmd
                            .value
                            .as_f64()
                            .filter(|v| v.is_finite())
                            .unwrap_or(0.0)
                            .clamp(0.0, 1.0) as f32;
                        painter.rect_filled(dst, CornerRadius::same(3), theme.input);
                        if frac > 0.0 {
                            let fill_rect = Rect::from_min_size(
                                dst.min,
                                Vec2::new(dst.width() * frac, dst.height()),
                            );
                            let fill_col = cmd
                                .color
                                .map(rgba_f32_to_color32)
                                .unwrap_or(theme.selected_strong);
                            painter.rect_filled(fill_rect, CornerRadius::same(3), fill_col);
                        }
                        painter.rect_stroke(
                            dst,
                            CornerRadius::same(3),
                            Stroke::new(1.0, theme.border),
                            StrokeKind::Inside,
                        );
                        if !cmd.text.is_empty() {
                            painter.text(
                                dst.center(),
                                egui::Align2::CENTER_CENTER,
                                &cmd.text,
                                FontId::proportional(effective_font_size(cmd.font_size, 11.0)),
                                theme.text,
                            );
                        }
                    }
                }
            }
            "help_box" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 32.0, 20.0)) {
                    if dst.intersects(current_clip) {
                        let (bg_col, border_col, icon_col, glyph) =
                            match cmd.message_type.as_deref().unwrap_or("info") {
                                "warning" => (
                                    Color32::from_rgba_unmultiplied(120, 92, 22, 68),
                                    theme.sem_warn,
                                    theme.sem_warn,
                                    "!",
                                ),
                                "error" => (
                                    Color32::from_rgba_unmultiplied(140, 38, 38, 80),
                                    theme.sem_err,
                                    theme.sem_err,
                                    "x",
                                ),
                                _ => (
                                    Color32::from_rgba_unmultiplied(70, 90, 120, 56),
                                    theme.border,
                                    theme.text_2,
                                    "i",
                                ),
                            };
                        painter.rect_filled(dst, CornerRadius::same(3), bg_col);
                        painter.rect_stroke(
                            dst,
                            CornerRadius::same(3),
                            Stroke::new(1.0, border_col),
                            StrokeKind::Inside,
                        );
                        let badge = Pos2::new(dst.min.x + 12.0, dst.center().y);
                        painter.circle_stroke(badge, 6.5, Stroke::new(1.2, icon_col));
                        painter.text(
                            badge,
                            egui::Align2::CENTER_CENTER,
                            glyph,
                            FontId::proportional(9.5),
                            icon_col,
                        );
                        let text_rect = Rect::from_min_max(
                            Pos2::new(dst.min.x + 24.0, dst.min.y + 3.0),
                            Pos2::new((dst.max.x - 5.0).max(dst.min.x + 28.0), dst.max.y - 3.0),
                        );
                        let clipped = ui
                            .painter()
                            .with_clip_rect(text_rect.intersect(current_clip));
                        let galley = ui.fonts_mut(|f| {
                            f.layout(
                                cmd.text.clone(),
                                FontId::proportional(effective_font_size(cmd.font_size, 11.0)),
                                theme.text,
                                text_rect.width().max(24.0),
                            )
                        });
                        clipped.galley(text_rect.min, galley, theme.text);
                    }
                }
            }
            "min_max_slider" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 48.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let mut lo_v = cmd
                            .value
                            .get("x")
                            .and_then(Value::as_f64)
                            .filter(|v| v.is_finite())
                            .unwrap_or(0.0) as f32;
                        let mut hi_v = cmd
                            .value
                            .get("y")
                            .and_then(Value::as_f64)
                            .filter(|v| v.is_finite())
                            .unwrap_or(1.0) as f32;
                        let min_lim = cmd.min.filter(|v| v.is_finite()).unwrap_or(0.0) as f32;
                        let max_lim =
                            cmd.max
                                .filter(|v| v.is_finite())
                                .unwrap_or(1.0)
                                .max(min_lim as f64 + 1e-4) as f32;
                        if paint_min_max_slider_in_rect(
                            ui,
                            &painter,
                            theme,
                            id_prefix,
                            &cmd.id,
                            *idx,
                            input_rect,
                            current_clip,
                            cmd.enabled,
                            &mut lo_v,
                            &mut hi_v,
                            min_lim,
                            max_lim,
                        ) {
                            widget_consumed_pointer = true;
                            events.push(GuiEvent {
                                control_id: cmd.id.clone(),
                                kind: "change".into(),
                                value: json!({ "x": lo_v, "y": hi_v }),
                            });
                        }
                    }
                }
            }
            "vector2" | "vector3" | "vector4" => {
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 60.0, 18.0)) {
                    if dst.intersects(current_clip) {
                        let input_rect = paint_positioned_field_label(
                            &painter,
                            theme,
                            dst,
                            current_clip,
                            &cmd.label,
                            cmd.font_size,
                            cmd.enabled,
                        );
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(input_rect)
                                .layout(egui::Layout::left_to_right(egui::Align::Center)),
                        );
                        child.set_clip_rect(input_rect.intersect(current_clip));
                        if !cmd.enabled {
                            child.disable();
                        }
                        if ui.rect_contains_pointer(input_rect.intersect(current_clip)) {
                            widget_consumed_pointer = true;
                        }
                        match cmd.kind.as_str() {
                            "vector2" => {
                                let mut v = json_to_vec2(&cmd.value);
                                if widgets::vec2_editor(&mut child, theme, &mut v, 0.05) {
                                    events.push(GuiEvent {
                                        control_id: cmd.id.clone(),
                                        kind: "change".into(),
                                        value: json!({ "x": v[0], "y": v[1] }),
                                    });
                                }
                            }
                            "vector3" => {
                                let mut v = json_to_vec3(&cmd.value);
                                if widgets::vec3_editor(&mut child, theme, &mut v, 0.05) {
                                    events.push(GuiEvent {
                                        control_id: cmd.id.clone(),
                                        kind: "change".into(),
                                        value: json!({ "x": v[0], "y": v[1], "z": v[2] }),
                                    });
                                }
                            }
                            _ => {
                                let mut v = json_to_vec4(&cmd.value);
                                if widgets::vec4_editor(&mut child, theme, &mut v, 0.05) {
                                    events.push(GuiEvent {
                                        control_id: cmd.id.clone(),
                                        kind: "change".into(),
                                        value: json!({ "x": v[0], "y": v[1], "z": v[2], "w": v[3] }),
                                    });
                                }
                            }
                        }
                        if child.ctx().egui_wants_keyboard_input() {
                            text_widget_focused = true;
                        }
                    }
                }
            }
            "imgui_substream_begin" => {
                let end_idx =
                    find_matching_end(cmds, *idx, "imgui_substream_begin", "imgui_substream_end");
                if let Some(dst) = cmd.rect.and_then(|r| finite_rect(origin, r, 16.0, 16.0)) {
                    let clipped_dst = dst.intersect(current_clip);
                    if dst.intersects(current_clip) {
                        if ui.rect_contains_pointer(clipped_dst) {
                            widget_consumed_pointer = true;
                        }
                        let mut child = ui.new_child(
                            egui::UiBuilder::new()
                                .max_rect(dst)
                                .layout(egui::Layout::top_down(egui::Align::LEFT)),
                        );
                        child.set_clip_rect(clipped_dst);
                        let mut sub_idx = *idx;
                        render_slice(
                            &mut child,
                            theme,
                            id_prefix,
                            &cmds[..end_idx],
                            &mut sub_idx,
                            None,
                            foldouts,
                            textures,
                            events,
                        );
                    }
                }
                *idx = if end_idx < cmds.len() && cmds[end_idx].kind == "imgui_substream_end" {
                    end_idx + 1
                } else {
                    end_idx
                };
            }
            _ => {}
        }
    }

    // Forward real UI Toolkit pointer, wheel, drag, keyboard, and context-menu events into IPanel.
    if is_uitk {
        let suppress_pointer_buttons = widget_consumed_pointer || events.len() != events_before;
        collect_uitk_panel_events(
            ui,
            &canvas_resp,
            canvas_rect,
            origin,
            suppress_pointer_buttons,
            text_widget_focused,
            !is_uitk_inspector,
            events,
        );
    }
}

fn finite_rect(origin: Pos2, r: [f32; 4], min_w: f32, min_h: f32) -> Option<Rect> {
    if !r.iter().all(|v| v.is_finite()) {
        return None;
    }
    Some(Rect::from_min_size(
        origin + Vec2::new(r[0], r[1]),
        Vec2::new(r[2].max(min_w), r[3].max(min_h)),
    ))
}

fn corner_radii_to_egui(radii: [f32; 4], zero_default: bool) -> CornerRadius {
    let any = radii.iter().any(|r| r.is_finite() && *r > 0.25);
    if !any {
        return if zero_default {
            CornerRadius::ZERO
        } else {
            CornerRadius::same(2)
        };
    }
    CornerRadius {
        nw: radii[0].clamp(0.0, 255.0).round() as u8,
        ne: radii[1].clamp(0.0, 255.0).round() as u8,
        se: radii[2].clamp(0.0, 255.0).round() as u8,
        sw: radii[3].clamp(0.0, 255.0).round() as u8,
    }
}

fn effective_font_size(fs: f32, fallback: f32) -> f32 {
    if fs.is_finite() && fs >= 6.0 {
        fs.clamp(6.0, 72.0)
    } else {
        fallback
    }
}

fn brighten_color32(c: Color32, delta: u8) -> Color32 {
    let a = c.a();
    Color32::from_rgba_premultiplied(
        c.r().saturating_add(delta).min(a),
        c.g().saturating_add(delta).min(a),
        c.b().saturating_add(delta).min(a),
        a,
    )
}

fn paint_borders(painter: &egui::Painter, dst: Rect, radius: CornerRadius, cmd: &GuiCmd) {
    if let (Some(bw), Some(bc)) = (cmd.border_widths, cmd.border_colors) {
        let uniform_w = (bw[0] - bw[1]).abs() < 0.01
            && (bw[0] - bw[2]).abs() < 0.01
            && (bw[0] - bw[3]).abs() < 0.01;
        let uniform_c = bc[0] == bc[1] && bc[0] == bc[2] && bc[0] == bc[3];
        if uniform_w && uniform_c {
            let w = bw[0];
            let col = rgba_f32_to_color32(bc[0]);
            if w.is_finite() && w > 0.0 && col.a() > 0 {
                painter.rect_stroke(
                    dst,
                    radius,
                    Stroke::new(w.clamp(0.5, 12.0), col),
                    StrokeKind::Inside,
                );
            }
            return;
        }
        // Per-side borders: [top, right, bottom, left]
        let sides = [
            (
                bw[0],
                bc[0],
                Rect::from_min_size(
                    dst.min,
                    Vec2::new(dst.width(), bw[0].clamp(0.0, dst.height())),
                ),
            ),
            (
                bw[1],
                bc[1],
                Rect::from_min_size(
                    Pos2::new((dst.max.x - bw[1]).max(dst.min.x), dst.min.y),
                    Vec2::new(bw[1].clamp(0.0, dst.width()), dst.height()),
                ),
            ),
            (
                bw[2],
                bc[2],
                Rect::from_min_size(
                    Pos2::new(dst.min.x, (dst.max.y - bw[2]).max(dst.min.y)),
                    Vec2::new(dst.width(), bw[2].clamp(0.0, dst.height())),
                ),
            ),
            (
                bw[3],
                bc[3],
                Rect::from_min_size(
                    dst.min,
                    Vec2::new(bw[3].clamp(0.0, dst.width()), dst.height()),
                ),
            ),
        ];
        for (w, c, rect) in sides {
            let col = rgba_f32_to_color32(c);
            if w.is_finite() && w > 0.0 && col.a() > 0 && rect.width() > 0.0 && rect.height() > 0.0
            {
                painter.rect_filled(rect, CornerRadius::ZERO, col);
            }
        }
        return;
    }
    if let Some(sc) = cmd.stroke_color {
        let stroke_c = rgba_f32_to_color32(sc);
        if stroke_c.a() > 0 && cmd.thickness.is_finite() && cmd.thickness > 0.0 {
            painter.rect_stroke(
                dst,
                radius,
                Stroke::new(cmd.thickness.clamp(0.5, 12.0), stroke_c),
                StrokeKind::Inside,
            );
        }
    }
}

fn normalize_ui_glyphs(s: &str) -> std::borrow::Cow<'_, str> {
    if s.is_ascii()
        || !s.chars().any(|c| {
            matches!(
                c,
                '\u{2715}' | '\u{2716}' | '\u{2717}' | '\u{2718}' | '\u{2A2F}'
            )
        })
    {
        return std::borrow::Cow::Borrowed(s);
    }
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '\u{2715}' | '\u{2716}' | '\u{2717}' | '\u{2718}' | '\u{2A2F}' => out.push('×'),
            _ => out.push(c),
        }
    }
    std::borrow::Cow::Owned(out)
}

fn text_anchor_in_rect(dst: Rect, text_align: u8) -> (Pos2, egui::Align2) {
    let pad = 2.0f32.min(dst.width() * 0.1);
    match text_align {
        0 => (
            Pos2::new(dst.min.x + pad, dst.min.y + 1.0),
            egui::Align2::LEFT_TOP,
        ),
        1 => (
            Pos2::new(dst.center().x, dst.min.y + 1.0),
            egui::Align2::CENTER_TOP,
        ),
        2 => (
            Pos2::new(dst.max.x - pad, dst.min.y + 1.0),
            egui::Align2::RIGHT_TOP,
        ),
        4 => (dst.center(), egui::Align2::CENTER_CENTER),
        5 => (
            Pos2::new(dst.max.x - pad, dst.center().y),
            egui::Align2::RIGHT_CENTER,
        ),
        6 => (
            Pos2::new(dst.min.x + pad, dst.max.y - 1.0),
            egui::Align2::LEFT_BOTTOM,
        ),
        7 => (
            Pos2::new(dst.center().x, dst.max.y - 1.0),
            egui::Align2::CENTER_BOTTOM,
        ),
        8 => (
            Pos2::new(dst.max.x - pad, dst.max.y - 1.0),
            egui::Align2::RIGHT_BOTTOM,
        ),
        _ => (
            Pos2::new(dst.min.x + pad, dst.center().y),
            egui::Align2::LEFT_CENTER,
        ),
    }
}

fn align_galley_in_rect(dst: Rect, size: Vec2, text_align: u8) -> Pos2 {
    let pad = 2.0;
    let x = match text_align % 3 {
        1 => dst.center().x - size.x * 0.5,
        2 => dst.max.x - pad - size.x,
        _ => dst.min.x + pad,
    };
    let y = match text_align / 3 {
        1 => dst.center().y - size.y * 0.5,
        2 => dst.max.y - 1.0 - size.y,
        _ => dst.min.y + 1.0,
    };
    Pos2::new(x.max(dst.min.x), y.max(dst.min.y))
}

fn paint_positioned_field_label(
    painter: &egui::Painter,
    theme: &Theme,
    dst: Rect,
    current_clip: Rect,
    label: &str,
    font_size: f32,
    enabled: bool,
) -> Rect {
    if label.is_empty() || dst.width() < 48.0 {
        return dst;
    }
    let label_w = if dst.width() < 120.0 {
        (dst.width() * 0.36).clamp(24.0, 52.0)
    } else {
        (dst.width() * 0.42).clamp(52.0, 180.0)
    };
    let label_rect = Rect::from_min_size(dst.min, Vec2::new(label_w - 4.0, dst.height()));
    let clipped = painter.with_clip_rect(label_rect.intersect(current_clip));
    clipped.text(
        Pos2::new(label_rect.min.x + 2.0, dst.center().y),
        egui::Align2::LEFT_CENTER,
        label,
        FontId::proportional(effective_font_size(font_size, 11.5)),
        if enabled { theme.text } else { theme.text_3 },
    );
    Rect::from_min_max(Pos2::new(dst.min.x + label_w, dst.min.y), dst.max)
}

#[allow(clippy::too_many_arguments)]
fn paint_min_max_slider_in_rect(
    ui: &mut Ui,
    painter: &egui::Painter,
    theme: &Theme,
    id_prefix: &str,
    cmd_id: &str,
    idx: usize,
    rect: Rect,
    clip: Rect,
    enabled: bool,
    lo_val: &mut f32,
    hi_val: &mut f32,
    min_lim: f32,
    max_lim: f32,
) -> bool {
    let min_lim = if min_lim.is_finite() { min_lim } else { 0.0 };
    let max_lim = if max_lim.is_finite() && max_lim > min_lim + 1e-4 {
        max_lim
    } else {
        min_lim + 1.0
    };
    let span = (max_lim - min_lim).max(1e-4);
    if !span.is_finite() {
        return false;
    }
    if !lo_val.is_finite() {
        *lo_val = min_lim;
    }
    if !hi_val.is_finite() {
        *hi_val = max_lim;
    }
    *lo_val = lo_val.clamp(min_lim, max_lim);
    *hi_val = hi_val.clamp(*lo_val, max_lim);
    let t0 = ((*lo_val - min_lim) / span).clamp(0.0, 1.0);
    let t1 = ((*hi_val - min_lim) / span).clamp(t0, 1.0);
    let track_h = 4.0;
    let track_rect = Rect::from_min_size(
        Pos2::new(rect.min.x + 4.0, rect.center().y - track_h * 0.5),
        Vec2::new((rect.width() - 8.0).max(8.0), track_h),
    );
    painter.rect_filled(track_rect, CornerRadius::same(2), theme.input);
    painter.rect_stroke(
        track_rect,
        CornerRadius::same(2),
        Stroke::new(1.0, theme.border),
        StrokeKind::Inside,
    );
    let x0 = track_rect.min.x + t0 * track_rect.width();
    let x1 = track_rect.min.x + t1 * track_rect.width();
    let fill_rect = Rect::from_min_max(
        Pos2::new(x0, rect.center().y - 4.0),
        Pos2::new(x1.max(x0 + 6.0), rect.center().y + 4.0),
    );
    let fill_col = if enabled {
        theme.selected_strong
    } else {
        theme.text_3
    };
    painter.rect_filled(fill_rect, CornerRadius::same(3), fill_col);
    painter.circle_filled(Pos2::new(x0, rect.center().y), 4.5, theme.text);
    painter.circle_filled(Pos2::new(x1, rect.center().y), 4.5, theme.text);

    let id = ui.make_persistent_id((id_prefix, "minmax", cmd_id, idx));
    let resp = ui.interact(
        rect.intersect(clip),
        id,
        if enabled {
            Sense::click_and_drag()
        } else {
            Sense::hover()
        },
    );
    if !resp.dragged() {
        ui.ctx().data_mut(|d| d.remove::<u8>(id));
    }
    if enabled
        && (resp.dragged() || resp.clicked())
        && let Some(pos) = resp.interact_pointer_pos()
    {
        let t = ((pos.x - track_rect.min.x) / track_rect.width().max(1.0)).clamp(0.0, 1.0);
        let v = (min_lim + t * span).clamp(min_lim, max_lim);
        let thumb: u8 = if resp.dragged()
            && let Some(active) = ui.ctx().data(|d| d.get_temp::<u8>(id))
        {
            active
        } else {
            let picked = if (*hi_val - *lo_val).abs() <= 1e-6 {
                if v > *hi_val { 1 } else { 0 }
            } else if (v - *lo_val).abs() <= (v - *hi_val).abs() {
                0
            } else {
                1
            };
            if resp.dragged() {
                ui.ctx().data_mut(|d| d.insert_temp(id, picked));
            }
            picked
        };
        if thumb == 0 {
            *lo_val = v.min(*hi_val);
        } else {
            *hi_val = v.max(*lo_val);
        }
        return true;
    }
    false
}

fn egui_modifiers_bits(m: egui::Modifiers) -> i32 {
    let mut bits = 0i32;
    if m.shift {
        bits |= 1;
    }
    if m.ctrl {
        bits |= 2;
    }
    if m.alt {
        bits |= 4;
    }
    if m.command {
        bits |= 8;
    }
    bits
}

fn egui_key_to_unity_keycode(key: egui::Key) -> i32 {
    use egui::Key::*;
    match key {
        ArrowDown => 274,
        ArrowLeft => 276,
        ArrowRight => 275,
        ArrowUp => 273,
        Escape => 27,
        Tab => 9,
        Backspace => 8,
        Enter => 13,
        Space => 32,
        Insert => 277,
        Delete => 127,
        Home => 278,
        End => 279,
        PageUp => 280,
        PageDown => 281,
        Num0 => 48,
        Num1 => 49,
        Num2 => 50,
        Num3 => 51,
        Num4 => 52,
        Num5 => 53,
        Num6 => 54,
        Num7 => 55,
        Num8 => 56,
        Num9 => 57,
        A => 97,
        B => 98,
        C => 99,
        D => 100,
        E => 101,
        F => 102,
        G => 103,
        H => 104,
        I => 105,
        J => 106,
        K => 107,
        L => 108,
        M => 109,
        N => 110,
        O => 111,
        P => 112,
        Q => 113,
        R => 114,
        S => 115,
        T => 116,
        U => 117,
        V => 118,
        W => 119,
        X => 120,
        Y => 121,
        Z => 122,
        F1 => 282,
        F2 => 283,
        F3 => 284,
        F4 => 285,
        F5 => 286,
        F6 => 287,
        F7 => 288,
        F8 => 289,
        F9 => 290,
        F10 => 291,
        F11 => 292,
        F12 => 293,
        _ => 0,
    }
}

fn collect_uitk_panel_events(
    ui: &Ui,
    canvas_resp: &egui::Response,
    canvas_rect: Rect,
    origin: Pos2,
    suppress_pointer_buttons: bool,
    text_widget_focused: bool,
    forward_wheel: bool,
    events: &mut Vec<GuiEvent>,
) {
    let hovered = canvas_resp.hovered();
    let dragging = canvas_resp.dragged();
    let pointer_over_canvas = hovered || ui.rect_contains_pointer(canvas_rect);
    let mut has_focus = canvas_resp.has_focus();

    let mut request_canvas_focus = false;
    ui.input(|inp| {
        let mods = egui_modifiers_bits(inp.modifiers);
        for ev in &inp.events {
            match ev {
                egui::Event::PointerButton {
                    pos,
                    button,
                    pressed,
                    modifiers,
                } if !suppress_pointer_buttons => {
                    if !((hovered && canvas_rect.contains(*pos)) || dragging) {
                        continue;
                    }
                    if *pressed && *button == egui::PointerButton::Primary {
                        request_canvas_focus = true;
                        has_focus = true;
                    }
                    let local = *pos - origin;
                    let btn = match button {
                        egui::PointerButton::Primary => 0,
                        egui::PointerButton::Secondary => 1,
                        egui::PointerButton::Middle => 2,
                        _ => 0,
                    };
                    let mb = egui_modifiers_bits(*modifiers);
                    events.push(GuiEvent {
                        control_id: "__uitk__".into(),
                        kind: if *pressed {
                            "pointer_down".into()
                        } else {
                            "pointer_up".into()
                        },
                        value: json!({
                            "x": local.x,
                            "y": local.y,
                            "button": btn,
                            "clickCount": 1,
                            "mods": mb,
                        }),
                    });
                    if !*pressed && btn == 1 && hovered && canvas_rect.contains(*pos) {
                        events.push(GuiEvent {
                            control_id: "__uitk__".into(),
                            kind: "context_menu".into(),
                            value: json!({ "x": local.x, "y": local.y, "mods": mb }),
                        });
                    }
                }
                egui::Event::Key {
                    key,
                    pressed,
                    modifiers,
                    ..
                } if has_focus && !text_widget_focused => {
                    let kc = egui_key_to_unity_keycode(*key);
                    if kc != 0 {
                        events.push(GuiEvent {
                            control_id: "__uitk__".into(),
                            kind: if *pressed {
                                "key_down".into()
                            } else {
                                "key_up".into()
                            },
                            value: json!({
                                "keyCode": kc,
                                "char": "",
                                "mods": egui_modifiers_bits(*modifiers),
                            }),
                        });
                    }
                }
                egui::Event::Text(txt) if has_focus && !text_widget_focused && !txt.is_empty() => {
                    events.push(GuiEvent {
                        control_id: "__uitk__".into(),
                        kind: "key_down".into(),
                        value: json!({
                            "keyCode": 0,
                            "char": txt,
                            "mods": mods,
                        }),
                    });
                }
                _ => {}
            }
        }

        if !suppress_pointer_buttons
            && dragging
            && let Some(pos) = inp.pointer.interact_pos()
            && inp.pointer.delta().length_sq() > 0.25
        {
            let local = pos - origin;
            let delta = inp.pointer.delta();
            let mut buttons = 0i32;
            if inp.pointer.primary_down() {
                buttons |= 1;
            }
            if inp.pointer.secondary_down() {
                buttons |= 2;
            }
            if inp.pointer.middle_down() {
                buttons |= 4;
            }
            events.push(GuiEvent {
                control_id: "__uitk__".into(),
                kind: "pointer_move".into(),
                value: json!({
                    "x": local.x,
                    "y": local.y,
                    "dx": delta.x,
                    "dy": delta.y,
                    "buttons": buttons,
                    "mods": mods,
                }),
            });
        }

        if forward_wheel && pointer_over_canvas && inp.smooth_scroll_delta.length_sq() > 0.01 {
            let pos = inp
                .pointer
                .hover_pos()
                .unwrap_or_else(|| canvas_rect.center());
            let local = pos - origin;
            events.push(GuiEvent {
                control_id: "__uitk__".into(),
                kind: "wheel".into(),
                value: json!({
                    "x": local.x,
                    "y": local.y,
                    "dx": -inp.smooth_scroll_delta.x,
                    "dy": -inp.smooth_scroll_delta.y,
                    "mods": mods,
                }),
            });
        }
    });
    if request_canvas_focus {
        canvas_resp.request_focus();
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
        "min_max_slider" => {
            let mut lo_v = cmd
                .value
                .get("x")
                .and_then(Value::as_f64)
                .filter(|v| v.is_finite())
                .unwrap_or(0.0) as f32;
            let mut hi_v = cmd
                .value
                .get("y")
                .and_then(Value::as_f64)
                .filter(|v| v.is_finite())
                .unwrap_or(1.0) as f32;
            let min_lim = cmd.min.filter(|v| v.is_finite()).unwrap_or(0.0) as f32;
            let max_lim = cmd
                .max
                .filter(|v| v.is_finite())
                .unwrap_or(1.0)
                .max(min_lim as f64 + 1e-4) as f32;
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                let w = ui.available_width().max(64.0);
                let (rect, _) = ui.allocate_exact_size(Vec2::new(w, 18.0), Sense::hover());
                let painter = ui.painter().with_clip_rect(ui.clip_rect());
                if paint_min_max_slider_in_rect(
                    ui,
                    &painter,
                    theme,
                    id_prefix,
                    &cmd.id,
                    0,
                    rect,
                    ui.clip_rect(),
                    cmd.enabled,
                    &mut lo_v,
                    &mut hi_v,
                    min_lim,
                    max_lim,
                ) {
                    events.push(GuiEvent {
                        control_id: cmd.id.clone(),
                        kind: "change".into(),
                        value: json!({ "x": lo_v, "y": hi_v }),
                    });
                }
            });
        }
        "curve" => {
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                let w = ui.available_width().max(64.0);
                let (rect, _) = ui.allocate_exact_size(Vec2::new(w, 18.0), Sense::hover());
                let painter = ui.painter();
                painter.rect_filled(rect, CornerRadius::same(2), theme.input);
                painter.rect_stroke(
                    rect,
                    CornerRadius::same(2),
                    Stroke::new(1.0, theme.border),
                    StrokeKind::Inside,
                );
                if cmd.points.len() >= 2 {
                    let col = cmd
                        .color
                        .map(rgba_f32_to_color32)
                        .unwrap_or(Color32::from_rgb(90, 220, 120));
                    let inner = rect.shrink(1.5);
                    let pts: Vec<Pos2> = cmd
                        .points
                        .iter()
                        .filter(|p| p[0].is_finite() && p[1].is_finite())
                        .map(|p| {
                            Pos2::new(
                                inner.min.x + p[0].clamp(0.0, 1.0) * inner.width(),
                                inner.max.y - p[1].clamp(0.0, 1.0) * inner.height(),
                            )
                        })
                        .collect();
                    if pts.len() >= 2 {
                        painter.add(egui::Shape::line(pts, Stroke::new(1.5, col)));
                    }
                }
            });
        }
        "gradient" => {
            widgets::property_row(ui, theme, &cmd.label, false, |ui| {
                let w = ui.available_width().max(64.0);
                let (rect, _) = ui.allocate_exact_size(Vec2::new(w, 18.0), Sense::hover());
                let painter = ui.painter();
                let inner = rect.shrink(1.0);
                if let Some(stops) = cmd.value.as_array()
                    && stops.len() >= 2
                {
                    let mut mesh = egui::Mesh::default();
                    for (si, stop) in stops.iter().enumerate() {
                        let t = stop
                            .get("t")
                            .and_then(Value::as_f64)
                            .filter(|v| v.is_finite())
                            .unwrap_or(0.0)
                            .clamp(0.0, 1.0) as f32;
                        let x = inner.min.x + t * inner.width();
                        let col = rgba_f32_to_color32(json_to_rgba(stop));
                        mesh.vertices.push(egui::epaint::Vertex {
                            pos: Pos2::new(x, inner.min.y),
                            uv: egui::epaint::WHITE_UV,
                            color: col,
                        });
                        mesh.vertices.push(egui::epaint::Vertex {
                            pos: Pos2::new(x, inner.max.y),
                            uv: egui::epaint::WHITE_UV,
                            color: col,
                        });
                        if si > 0 {
                            let b = ((si - 1) * 2) as u32;
                            mesh.indices
                                .extend_from_slice(&[b, b + 2, b + 1, b + 1, b + 2, b + 3]);
                        }
                    }
                    painter.add(egui::Shape::mesh(mesh));
                } else {
                    painter.rect_filled(inner, CornerRadius::same(2), theme.input);
                }
                painter.rect_stroke(
                    rect,
                    CornerRadius::same(2),
                    Stroke::new(1.0, theme.border),
                    StrokeKind::Inside,
                );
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

    fn run_test_ui(
        ctx: &egui::Context,
        input: egui::RawInput,
        add_contents: impl FnMut(&mut egui::Ui),
    ) -> egui::FullOutput {
        let mut out = ctx.run_ui(input, add_contents);
        out.textures_delta.clear();
        out
    }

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
        let _ = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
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
            let out = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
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
        let _ = run_test_ui(&ctx, down, |ui| {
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
        let _ = run_test_ui(&ctx, up, |ui| {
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

    #[test]
    fn renders_uitk_root_canvas_with_painter2d_mesh_positioned_controls_and_events() {
        let ctx = egui::Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        let mut foldouts = HashMap::new();
        let textures = HashMap::new();

        let cmds = vec![
            GuiCmd {
                id: "__uitk_root__".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 640.0, 420.0]),
                color: Some([0.12, 0.13, 0.15, 1.0]),
                value: Value::Bool(true),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "box0".into(),
                kind: "rect_fill".into(),
                rect: Some([12.0, 12.0, 200.0, 60.0]),
                color: Some([0.2, 0.22, 0.26, 1.0]),
                corner_radii: [6.0, 6.0, 6.0, 6.0],
                border_widths: Some([1.0, 1.0, 2.0, 1.0]),
                border_colors: Some([
                    [0.3, 0.3, 0.3, 1.0],
                    [0.3, 0.3, 0.3, 1.0],
                    [0.2, 0.6, 0.9, 1.0],
                    [0.3, 0.3, 0.3, 1.0],
                ]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "m0".into(),
                kind: "mesh".into(),
                enabled: true,
                mesh: Some(GuiMesh {
                    positions: vec![[240.0, 40.0], [340.0, 40.0], [290.0, 120.0]],
                    colors: vec![
                        [80, 200, 255, 255],
                        [80, 200, 255, 255],
                        [240, 120, 180, 255],
                    ],
                    // Include an out-of-bounds triangle to ensure bounds checking never panics.
                    indices: vec![0, 1, 2, 0, 1, 99],
                }),
                ..Default::default()
            },
            GuiCmd {
                id: "btn0".into(),
                kind: "button".into(),
                text: "Compile".into(),
                rect: Some([20.0, 90.0, 100.0, 26.0]),
                corner_radii: [4.0, 4.0, 4.0, 4.0],
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "fld0".into(),
                kind: "foldout".into(),
                label: "Shader Params".into(),
                rect: Some([20.0, 124.0, 180.0, 22.0]),
                value: Value::Bool(true),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "sld0".into(),
                kind: "slider".into(),
                label: "Roughness".into(),
                rect: Some([20.0, 152.0, 220.0, 22.0]),
                value: json!(0.5),
                min: Some(0.0),
                max: Some(1.0),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "crv0".into(),
                kind: "curve".into(),
                label: "Falloff".into(),
                rect: Some([20.0, 180.0, 220.0, 22.0]),
                points: vec![[0.0, 0.0], [0.5, 0.8], [1.0, 1.0]],
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "grd0".into(),
                kind: "gradient".into(),
                label: "Ramp".into(),
                rect: Some([20.0, 208.0, 220.0, 22.0]),
                value: json!([
                    { "t": 0.0, "r": 0.1, "g": 0.2, "b": 0.4, "a": 1.0 },
                    { "t": 1.0, "r": 0.9, "g": 0.95, "b": 1.0, "a": 1.0 }
                ]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "prg0".into(),
                kind: "progress_bar".into(),
                text: "75%".into(),
                rect: Some([20.0, 236.0, 220.0, 20.0]),
                value: json!(0.75),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "im0".into(),
                kind: "imgui_substream_begin".into(),
                rect: Some([20.0, 264.0, 220.0, 50.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "im_lbl".into(),
                kind: "label".into(),
                text: "Nested IMGUI".into(),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "im1".into(),
                kind: "imgui_substream_end".into(),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "__uitk_root_end__".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];

        // 1. Idle pass produces ZERO events (no idle round-trip churn) and emits mesh triangles.
        let mut events = Vec::new();
        let out = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
            ui.set_width(640.0);
            ui.set_height(420.0);
            events = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:uitk:1",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });
        assert!(
            events.is_empty(),
            "idle UITK frame must emit 0 events, got {events:?}"
        );
        assert!(
            out.shapes
                .iter()
                .any(|s| matches!(&s.shape, egui::Shape::Mesh(m) if m.indices.len() == 3)),
            "expected Painter2D triangle mesh shape in egui output"
        );

        // 2. Clicking the empty graph canvas dispatches pointer_down / pointer_up to __uitk__.
        let click_pos = Pos2::new(400.0, 200.0);
        let mut down_input = egui::RawInput::default();
        down_input.events.push(egui::Event::PointerMoved(click_pos));
        down_input.events.push(egui::Event::PointerButton {
            pos: click_pos,
            button: egui::PointerButton::Primary,
            pressed: true,
            modifiers: egui::Modifiers::NONE,
        });
        let _ = run_test_ui(&ctx, down_input, |ui| {
            ui.set_width(640.0);
            ui.set_height(420.0);
            events = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:uitk:1",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });
        assert!(
            events
                .iter()
                .any(|e| e.control_id == "__uitk__" && e.kind == "pointer_down"),
            "expected __uitk__ pointer_down event, got {events:?}"
        );

        // 3. After clicking the empty canvas it holds focus and forwards key_down to __uitk__.
        let mut key_input = egui::RawInput::default();
        key_input.events.push(egui::Event::Key {
            key: egui::Key::Space,
            physical_key: None,
            pressed: true,
            repeat: false,
            modifiers: egui::Modifiers::NONE,
        });
        let _ = run_test_ui(&ctx, key_input, |ui| {
            ui.set_width(640.0);
            ui.set_height(420.0);
            events = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:uitk:1",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });
        assert!(
            events
                .iter()
                .any(|e| e.control_id == "__uitk__" && e.kind == "key_down"),
            "focused UITK canvas must forward key_down, got {events:?}"
        );

        // 4. Scrolling the mouse wheel while hovering over a positioned slider still forwards wheel to __uitk__.
        let slider_pos = Pos2::new(120.0, 162.0);
        let mut wheel_input = egui::RawInput::default();
        wheel_input
            .events
            .push(egui::Event::PointerMoved(slider_pos));
        wheel_input.events.push(egui::Event::MouseWheel {
            unit: egui::MouseWheelUnit::Line,
            delta: Vec2::new(0.0, -3.0),
            phase: egui::TouchPhase::Move,
            source: egui::MouseWheelSource::Wheel,
            modifiers: egui::Modifiers::NONE,
        });
        let _ = run_test_ui(&ctx, wheel_input, |ui| {
            ui.set_width(640.0);
            ui.set_height(420.0);
            events = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:uitk:1",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });
        assert!(
            events
                .iter()
                .any(|e| e.control_id == "__uitk__" && e.kind == "wheel"),
            "wheel over positioned child control must still forward to __uitk__, got {events:?}"
        );
    }

    #[test]
    fn uitk_canvas_handles_non_finite_and_extreme_values_without_panic() {
        let ctx = egui::Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        let mut foldouts = HashMap::new();
        let textures = HashMap::new();
        let cmds = vec![
            GuiCmd {
                id: "__uitk_root__".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 400.0, 300.0]),
                value: Value::Bool(true),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "nan_rect".into(),
                kind: "rect_fill".into(),
                rect: Some([f32::NAN, 0.0, f32::INFINITY, 20.0]),
                color: Some([1.0, 0.0, 0.0, 1.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "nan_mesh".into(),
                kind: "mesh".into(),
                enabled: true,
                mesh: Some(GuiMesh {
                    positions: vec![[f32::NAN, 1.0], [10.0, f32::INFINITY], [20.0, 20.0]],
                    colors: vec![[255, 255, 255, 255]; 3],
                    indices: vec![0, 1, 2],
                }),
                ..Default::default()
            },
            GuiCmd {
                id: "nan_poly".into(),
                kind: "polyline".into(),
                points: vec![[f32::NAN, 0.0], [10.0, 10.0]],
                thickness: f32::NAN,
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "nan_curve".into(),
                kind: "curve".into(),
                rect: Some([10.0, 10.0, 120.0, 20.0]),
                points: vec![[f32::NAN, 0.5], [0.5, f32::INFINITY]],
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "extreme_int_slider".into(),
                kind: "int_slider".into(),
                label: "Wide".into(),
                rect: Some([10.0, 40.0, 200.0, 20.0]),
                value: json!(0),
                min: Some(i64::MIN as f64),
                max: Some(i64::MAX as f64),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "nan_slider".into(),
                kind: "slider".into(),
                label: "Bad".into(),
                rect: Some([10.0, 70.0, 200.0, 20.0]),
                value: json!(0.5),
                min: Some(f64::NAN),
                max: Some(f64::INFINITY),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "__uitk_root_end__".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];
        let _ = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
            ui.set_width(400.0);
            ui.set_height(300.0);
            let _ = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:uitk:edge",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });
    }

    #[test]
    fn popped_out_secondary_window_hosts_uitk_custom_window_and_dispatches_events() {
        use crate::layout::{EditorDockLayout, EditorTab};
        let mut layout = EditorDockLayout::default();
        let tab = EditorTab::CustomWindow {
            window_id: "win:1:42".into(),
            title: "UITK Node Graph".into(),
        };
        layout.focus_or_open(tab.clone());
        assert!(layout.is_custom_window_visible("win:1:42"));

        // Pop the UI Toolkit EditorWindow tab out into a native E016 secondary OS window.
        let sec_id = layout
            .pop_out_tab(&tab, None)
            .expect("should pop out UITK CustomWindow into secondary window");
        assert!(
            layout.secondary_windows.iter().any(|w| w.id == sec_id),
            "secondary OS window should be registered"
        );
        assert!(
            layout.is_custom_window_visible("win:1:42"),
            "popped-out UITK CustomWindow must stay visible for live stream updates"
        );

        // Render the popped-out UITK stream inside an independent secondary-window egui pass.
        let ctx = egui::Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        let mut foldouts = HashMap::new();
        let textures = HashMap::new();
        let cmds = vec![
            GuiCmd {
                id: "__uitk_root__".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 680.0, 460.0]),
                value: Value::Bool(true),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "pop_btn".into(),
                kind: "button".into(),
                text: "Run".into(),
                rect: Some([16.0, 16.0, 80.0, 24.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "__uitk_root_end__".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];

        // Warm layout, then click the button inside the popped-out UITK window.
        let _ = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
            ui.set_width(680.0);
            ui.set_height(460.0);
            let ev = render_gui_stream_with_textures(
                ui,
                &theme,
                "win:1:42",
                &cmds,
                &mut foldouts,
                &textures,
            );
            assert!(ev.is_empty());
        });
        let btn_pos = Pos2::new(56.0, 28.0);
        for pressed in [true, false] {
            let mut inp = egui::RawInput::default();
            inp.events.push(egui::Event::PointerMoved(btn_pos));
            inp.events.push(egui::Event::PointerButton {
                pos: btn_pos,
                button: egui::PointerButton::Primary,
                pressed,
                modifiers: egui::Modifiers::NONE,
            });
            let mut got = Vec::new();
            let _ = run_test_ui(&ctx, inp, |ui| {
                ui.set_width(680.0);
                ui.set_height(460.0);
                got = render_gui_stream_with_textures(
                    ui,
                    &theme,
                    "win:1:42",
                    &cmds,
                    &mut foldouts,
                    &textures,
                );
            });
            if !pressed {
                assert!(
                    got.iter()
                        .any(|e| e.control_id == "pop_btn" && e.kind == "click"),
                    "clicking inside popped-out UITK window must emit button click event, got {got:?}"
                );
            }
        }
    }

    #[test]
    fn min_max_slider_equal_thumbs_expand_right_and_handle_non_finite_bounds() {
        let ctx = egui::Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        let mut foldouts = HashMap::new();
        let textures = HashMap::new();
        let cmds = vec![
            GuiCmd {
                id: "__canvas__".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 300.0, 80.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "mm_equal".into(),
                kind: "min_max_slider".into(),
                rect: Some([10.0, 10.0, 200.0, 20.0]),
                value: json!({ "x": 0.0, "y": 0.0 }),
                min: Some(0.0),
                max: Some(10.0),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "mm_nan".into(),
                kind: "min_max_slider".into(),
                rect: Some([10.0, 40.0, 200.0, 20.0]),
                value: json!({ "x": "bad", "y": null }),
                min: Some(f64::NAN),
                max: Some(f64::INFINITY),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "__canvas_end__".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];

        let _ = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
            ui.set_width(320.0);
            ui.set_height(100.0);
            let _ = render_gui_stream_with_textures(
                ui,
                &theme,
                "mm_test",
                &cmds,
                &mut foldouts,
                &textures,
            );
        });

        let click_right = Pos2::new(160.0, 20.0);
        let mut emitted = Vec::new();
        for pressed in [true, false] {
            let mut inp = egui::RawInput::default();
            inp.events.push(egui::Event::PointerMoved(click_right));
            inp.events.push(egui::Event::PointerButton {
                pos: click_right,
                button: egui::PointerButton::Primary,
                pressed,
                modifiers: egui::Modifiers::NONE,
            });
            let _ = run_test_ui(&ctx, inp, |ui| {
                ui.set_width(320.0);
                ui.set_height(100.0);
                emitted = render_gui_stream_with_textures(
                    ui,
                    &theme,
                    "mm_test",
                    &cmds,
                    &mut foldouts,
                    &textures,
                );
            });
        }
        let ev = emitted
            .iter()
            .find(|e| e.control_id == "mm_equal" && e.kind == "change")
            .expect("clicking right on equal-thumb MinMaxSlider must emit change");
        let lo = ev.value.get("x").and_then(Value::as_f64).unwrap_or(-1.0);
        let hi = ev.value.get("y").and_then(Value::as_f64).unwrap_or(-1.0);
        assert!(lo.is_finite() && hi.is_finite());
        assert!(
            hi > lo + 1.0,
            "expected hi to expand right of lo, got lo={lo} hi={hi}"
        );
    }

    #[test]
    fn transparent_mixed_layout_canvas_skips_outer_chrome_and_clamps_to_available_width() {
        let ctx = egui::Context::default();
        let theme = Theme::from_preset(crate::ThemePreset::Noir);
        let mut foldouts = HashMap::new();
        let textures = HashMap::new();

        // Promoted mixed-layout canvas (explicit transparent background alpha == 0) inside a
        // narrow 180px container: must clamp cleanly without overflowing and skip opaque panel
        // backdrop / outer border strokes.
        let transparent_cmds = vec![
            GuiCmd {
                id: "canvas_0".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 320.0, 22.0]),
                color: Some([0.0, 0.0, 0.0, 0.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "lbl_0".into(),
                kind: "label".into(),
                text: "Installers".into(),
                rect: Some([4.0, 2.0, 120.0, 18.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "btn_add".into(),
                kind: "button".into(),
                rect: Some([150.0, 2.0, 22.0, 18.0]),
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "canvas_end_0".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];

        let mut allocated_transparent = Rect::NOTHING;
        let out_transparent = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
            ui.set_max_width(180.0);
            let _ = render_gui_stream_with_textures(
                ui,
                &theme,
                "mixed_canvas",
                &transparent_cmds,
                &mut foldouts,
                &textures,
            );
            allocated_transparent = ui.min_rect();
        });
        assert!(
            allocated_transparent.width() <= 181.0,
            "mixed canvas must clamp to available width 180, got {}",
            allocated_transparent.width()
        );
        assert!(
            allocated_transparent.height() <= 30.0,
            "compact mixed canvas must not inflate vertically, got {}",
            allocated_transparent.height()
        );
        let transparent_rect_shapes = out_transparent
            .shapes
            .iter()
            .filter(|s| matches!(s.shape, egui::Shape::Rect(_)))
            .count();

        // Control: default canvas (color: None) renders the opaque panel fill + outer border.
        let default_cmds = vec![
            GuiCmd {
                id: "canvas_1".into(),
                kind: "canvas_begin".into(),
                rect: Some([0.0, 0.0, 160.0, 60.0]),
                color: None,
                enabled: true,
                ..Default::default()
            },
            GuiCmd {
                id: "canvas_end_1".into(),
                kind: "canvas_end".into(),
                enabled: true,
                ..Default::default()
            },
        ];
        let out_default = run_test_ui(&ctx, egui::RawInput::default(), |ui| {
            ui.set_max_width(180.0);
            let _ = render_gui_stream_with_textures(
                ui,
                &theme,
                "default_canvas",
                &default_cmds,
                &mut foldouts,
                &textures,
            );
        });
        let default_rect_shapes = out_default
            .shapes
            .iter()
            .filter(|s| matches!(s.shape, egui::Shape::Rect(_)))
            .count();
        assert!(
            default_rect_shapes >= 2,
            "control default canvas must paint panel fill and outer border (got {default_rect_shapes})"
        );
        // Transparent canvas with 1 button (fill + border) emits 0 outer canvas rects.
        assert_eq!(
            transparent_rect_shapes, 2,
            "transparent mixed canvas must not add outer panel/border rects beyond its child button"
        );
    }
}
