//! Shared by Project Settings and the Physics Debugger. The native settings response
//! carries a name and a 32-bit mask for every named layer, including sparse IDs.
use crate::{
    bridge::{EditorBridge, NativeGuiCommand, RefreshFlags},
    theme::Theme,
};
use egui::{Align2, FontId, Rect, Sense, Stroke, StrokeKind, Ui, vec2};
use serde_json::{Value, json};

const SIDE: f32 = 16.;
const MIN_PITCH: f32 = 20.;
const FULL_MATRIX_HEIGHT: f32 = MIN_PITCH * (32. + 1.);
const LABEL: f32 = 144.;

#[derive(Default, Clone, Copy)]
struct Layer<'a> {
    name: &'a str,
    id: u8,
    mask: u32,
}

fn named_layers<'a>(data: &'a Value, layers: &mut [Layer<'a>; 32]) -> usize {
    let mut count = 0;
    let mut seen = 0u32;
    for item in data
        .get("layerCollisionMasks")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
    {
        let (Some(id @ 0..32), Some(name), Some(mask)) = (
            item["layer"].as_u64(),
            item["name"].as_str(),
            item["mask"].as_i64(),
        ) else {
            continue;
        };
        if name.is_empty() || seen & (1 << id) != 0 {
            continue;
        }
        seen |= 1 << id;
        layers[count] = Layer {
            id: id as u8,
            name,
            mask: mask as u32,
        };
        count += 1;
    }
    count
}

fn pair(a: Layer, b: Layer, collide: bool) -> Value {
    json!({"layerA":a.id,"layerB":b.id,"collide":collide})
}

fn send(bridge: &EditorBridge, section: &str, pairs: Vec<Value>) {
    bridge.send_command(
        NativeGuiCommand::PhysicsSettingsSet {
            patch: json!({section:{"layerCollisions":pairs}}),
        },
        "Update Layer Collision Matrix",
        RefreshFlags::NONE,
    );
}

pub(super) fn show(
    ui: &mut Ui,
    theme: &Theme,
    bridge: &EditorBridge,
    section: &str,
    data: &Value,
    bulk: bool,
) {
    let mut storage = [Layer::default(); 32];
    let n = named_layers(data, &mut storage);
    let layers = &storage[..n];
    if n == 0 {
        ui.weak("No named layer masks available.");
        return;
    }
    // Leave extra breathing room when a smaller matrix fits the dock.
    let pitch = ((ui.available_width() - LABEL) / (n as f32))
        .floor()
        .clamp(MIN_PITCH, 28.)
        .min((FULL_MATRIX_HEIGHT / (n + 1) as f32).floor());
    if bulk {
        egui::Frame::NONE
            .fill(theme.chrome)
            .inner_margin(egui::Margin::symmetric(8, 6))
            .show(ui, |ui| {
                ui.set_width(ui.available_width());
                ui.horizontal_wrapped(|ui| {
                    ui.label(crate::theme::heading("Layer Collision Matrix"));
                    if ui.available_width() > 360. {
                        ui.colored_label(theme.sem_prefab, "Collides");
                        ui.weak("Ignored");
                    }
                    for (label, value) in [("Enable All", true), ("Disable All", false)] {
                        if ui
                            .add(crate::widgets::action_button(theme, label))
                            .clicked()
                        {
                            let mut pairs = Vec::with_capacity(n * (n + 1) / 2);
                            for (i, &a) in layers.iter().enumerate() {
                                for &b in &layers[i..] {
                                    pairs.push(pair(a, b, value));
                                }
                            }
                            send(bridge, section, pairs);
                        }
                    }
                });
            });
    }
    egui::ScrollArea::horizontal()
        .id_salt(section)
        .show(ui, |ui| {
            let (rect, _) = ui.allocate_exact_size(
                vec2(LABEL + n as f32 * pitch, n as f32 * pitch + MIN_PITCH),
                Sense::hover(),
            );
            let origin = rect.min + vec2(LABEL, MIN_PITCH);
            let cell = |row: usize, col: usize| {
                Rect::from_min_size(
                    origin + vec2(col as f32, row as f32) * pitch,
                    vec2(pitch, pitch),
                )
            };
            let hover = ui
                .input(|i| i.pointer.hover_pos())
                .filter(|&p| ui.rect_contains_pointer(rect) && p.x >= origin.x && p.y >= origin.y)
                .and_then(|p| {
                    let local = (p - origin) / pitch;
                    let (r, c) = (local.y as usize, local.x as usize);
                    (r + c < n).then_some((r, c))
                });
            let painter = ui.painter().clone();
            let top = rect.with_max_y(origin.y);
            painter.rect_filled(rect, 2, theme.panel_alt);
            painter.rect_filled(top, 2, theme.chrome);
            painter.rect_stroke(rect, 2, Stroke::new(1., theme.border), StrokeKind::Inside);
            painter.text(
                top.left_center() + vec2(6., 0.),
                Align2::LEFT_CENTER,
                "Layer",
                FontId::new(13., crate::theme::heading_family()),
                theme.text_2,
            );
            painter.vline(origin.x - 1., rect.y_range(), Stroke::new(1., theme.border));
            for r in 0..n {
                let region = cell(r, 0);
                painter.hline(
                    rect.left()..=rect.right(),
                    region.bottom() - 0.5,
                    Stroke::new(1., theme.border_subtle),
                );
            }
            if let Some((r, c)) = hover {
                let tile = cell(r, c);
                painter.rect_filled(
                    Rect::from_min_max(egui::pos2(rect.left(), tile.top()), cell(r, n - 1 - r).max),
                    0,
                    theme.hover,
                );
                painter.rect_filled(
                    Rect::from_min_max(egui::pos2(tile.left(), rect.top()), cell(n - 1 - c, c).max),
                    0,
                    theme.hover,
                );
            }
            for (r, &a) in layers.iter().enumerate() {
                let head = cell(0, n - 1 - r)
                    .with_max_y(origin.y + MIN_PITCH)
                    .translate(vec2(0., -MIN_PITCH));
                let ink = if hover.is_some_and(|(_, col)| col == n - 1 - r) {
                    theme.sem_prefab
                } else {
                    theme.text_3
                };
                painter.text(
                    head.center(),
                    Align2::CENTER_CENTER,
                    a.id,
                    FontId::monospace(11.),
                    ink,
                );
                let ink = if hover.is_some_and(|(row, _)| row == r) {
                    theme.sem_prefab
                } else {
                    theme.text_2
                };
                let row = cell(r, 0).translate(vec2(-LABEL, 0.));
                painter.text(
                    row.center(),
                    Align2::CENTER_CENTER,
                    a.id,
                    FontId::monospace(11.),
                    ink,
                );
                let name_rect = Rect::from_min_size(
                    row.right_top() + vec2(6., 0.),
                    vec2(LABEL - pitch - 10., pitch),
                );
                if ui.rect_contains_pointer(name_rect) {
                    ui.interact(
                        name_rect,
                        ui.scope_id().with((section, "name", a.id)),
                        Sense::hover(),
                    )
                    .on_hover_text(a.name);
                }
                painter.with_clip_rect(name_rect).text(
                    name_rect.left_center(),
                    Align2::LEFT_CENTER,
                    a.name,
                    FontId::proportional(13.),
                    ink,
                );
                for (c, &b) in layers[r..].iter().rev().enumerate() {
                    let region = cell(r, c);
                    if !ui.is_rect_visible(region) {
                        continue;
                    }
                    let checked = a.mask & (1 << b.id) != 0;
                    let response = ui.interact(
                        region,
                        ui.scope_id().with((section, a.id, b.id)),
                        Sense::click(),
                    );
                    let square = Rect::from_center_size(region.center(), vec2(SIDE, SIDE));
                    let edge = if response.hovered() || response.has_focus() {
                        theme.text
                    } else if checked {
                        theme.sem_prefab.lerp_to_gamma(theme.selected, 0.65)
                    } else {
                        theme.border_strong
                    };
                    painter.rect(
                        square,
                        3,
                        if checked { theme.selected } else { theme.input },
                        Stroke::new(1., edge),
                        StrokeKind::Inside,
                    );
                    if checked {
                        let p = square.center();
                        let stroke = Stroke::new(1.5, theme.sem_prefab);
                        painter.line_segment([p + vec2(-4., 0.), p + vec2(-1., 3.)], stroke);
                        painter.line_segment([p + vec2(-1., 3.), p + vec2(4., -3.)], stroke);
                    }
                    if response
                        .on_hover_ui(|ui| {
                            ui.label(format!(
                                "{} × {} · {}",
                                a.name,
                                b.name,
                                if checked { "Collides" } else { "Ignored" }
                            ));
                        })
                        .clicked()
                    {
                        send(bridge, section, vec![pair(a, b, !checked)]);
                    }
                }
            }
            if bulk {
                let (bar, _) = ui.allocate_exact_size(vec2(rect.width(), 30.), Sense::hover());
                painter.rect_filled(bar, 2, theme.chrome);
                if let Some((r, c)) = hover {
                    let a = layers[r];
                    let b = layers[n - 1 - c];
                    painter.with_clip_rect(bar).text(
                        bar.left_center() + vec2(8., 0.),
                        Align2::LEFT_CENTER,
                        format!(
                            "{} × {}    {}",
                            a.name,
                            b.name,
                            if a.mask & (1 << b.id) != 0 {
                                "Collides"
                            } else {
                                "Ignored"
                            }
                        ),
                        FontId::proportional(13.),
                        theme.sem_prefab,
                    );
                } else {
                    painter.text(
                        bar.left_center() + vec2(8., 0.),
                        Align2::LEFT_CENTER,
                        format!("{n} layers  ·  {} pairs", n * (n + 1) / 2),
                        FontId::monospace(12.),
                        theme.text_2,
                    );
                }
            }
        });
}
