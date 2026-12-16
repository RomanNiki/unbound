//! Resizable Live GPU Bottom Preview Pane docked at the bottom of the Unity `6000.0` Inspector.
//!
//! Renders Textures (RGBA/RGB/R/G/B/A channel toggles + Mip slider + stats), Materials (3D
//! orbit-drag Sphere/Cube/Cylinder/Torus + Light/Wireframe toggles), Models & Prefabs (3D orbit +
//! wireframe + vertex/triangle/submesh/bounds stats), and AudioClips (crisp min/max waveform +
//! Play/Pause/Stop/Loop controls). Zero CPU pixel readback and zero JSON!

use crate::{
    bridge::{EditorBridge, NativeGuiRequest},
    panels::asset_inspectors::format_bytes,
    state::{AssetPreviewState, EditorState},
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{Color32, CursorIcon, Margin, Pos2, Rect, RichText, Sense, Stroke, Ui, Vec2};

/// Returns `true` when `asset_path` supports a bottom Preview Pane (Texture, Material, Model,
/// Prefab, Mesh, or AudioClip).
pub fn asset_has_preview_pane(state: &EditorState, asset_path: &str) -> bool {
    let lower = asset_path.to_ascii_lowercase();
    if lower.ends_with(".png")
        || lower.ends_with(".jpg")
        || lower.ends_with(".jpeg")
        || lower.ends_with(".tga")
        || lower.ends_with(".psd")
        || lower.ends_with(".bmp")
        || lower.ends_with(".tif")
        || lower.ends_with(".tiff")
        || lower.ends_with(".exr")
        || lower.ends_with(".hdr")
        || lower.ends_with(".mat")
        || lower.ends_with(".fbx")
        || lower.ends_with(".obj")
        || lower.ends_with(".glb")
        || lower.ends_with(".gltf")
        || lower.ends_with(".dae")
        || lower.ends_with(".blend")
        || lower.ends_with(".prefab")
        || lower.ends_with(".wav")
        || lower.ends_with(".ogg")
        || lower.ends_with(".mp3")
        || lower.ends_with(".aif")
        || lower.ends_with(".aiff")
        || lower.ends_with(".flac")
    {
        return true;
    }
    matches!(
        state.asset_preview.info.kind.as_str(),
        "texture" | "material" | "model" | "prefab" | "audio"
    )
}

/// Renders the draggable splitter + docked bottom Preview Pane inside the Inspector tab.
pub fn show(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    asset_path: &str,
    avail_total_h: f32,
) {
    let bottom =
        ui.next_widget_position().y + ui.available_height().min(state.asset_preview.height);
    // 1. Draggable resize splitter when expanded.
    if state.asset_preview.expanded {
        let (sep_rect, sep_resp) = ui.allocate_exact_size(
            Vec2::new(ui.available_width().max(80.0), 5.0),
            Sense::click_and_drag(),
        );
        let hovered = sep_resp.hovered() || sep_resp.dragged();
        if hovered {
            ui.ctx().set_cursor_icon(CursorIcon::ResizeVertical);
        }
        let line_col = if hovered {
            theme.sem_prefab
        } else {
            theme.border
        };
        ui.painter().line_segment(
            [
                Pos2::new(sep_rect.min.x, sep_rect.center().y),
                Pos2::new(sep_rect.max.x, sep_rect.center().y),
            ],
            Stroke::new(if hovered { 2.0 } else { 1.0 }, line_col),
        );
        if sep_resp.dragged() {
            let max_h = (avail_total_h - 140.0)
                .clamp(AssetPreviewState::MIN_HEIGHT, AssetPreviewState::MAX_HEIGHT);
            let next = (state.asset_preview.height - sep_resp.drag_delta().y)
                .clamp(AssetPreviewState::MIN_HEIGHT, max_h);
            state.asset_preview.set_height_clamped(next);
        }
    } else {
        ui.separator();
    }

    // 2. Preview Header Bar (Collapse/Expand + Asset-Specific Controls).
    let file_name = asset_path.rsplit('/').next().unwrap_or(asset_path);
    let kind = effective_preview_kind(state, asset_path);

    egui::Frame::NONE
        .fill(theme.panel_alt)
        .stroke(Stroke::new(1.0, theme.border))
        .inner_margin(Margin::symmetric(8, 4))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.spacing_mut().item_spacing.y = 0.;
            ui.horizontal(|ui| {
                let text = ui.painter().layout_no_wrap(
                    file_name.to_owned(),
                    egui::FontId::proportional(11.0),
                    theme.text,
                );
                let toggle_w = (17.0 + text.size().x + 6.0).min(ui.available_width().max(48.0));
                let (toggle_rect, toggle_resp) =
                    ui.allocate_exact_size(Vec2::new(toggle_w, 20.0), Sense::click());
                if toggle_resp.hovered() {
                    ui.painter()
                        .rect_filled(toggle_rect, theme.small_radius(), theme.hover);
                }
                let chevron = if state.asset_preview.expanded {
                    IconKind::ChevronDown
                } else {
                    IconKind::ChevronRight
                };
                widgets::paint_icon(
                    ui.painter(),
                    Rect::from_center_size(
                        Pos2::new(toggle_rect.left() + 8.0, toggle_rect.center().y),
                        Vec2::splat(11.0),
                    ),
                    chevron,
                    theme.text_2,
                );
                ui.painter().with_clip_rect(toggle_rect).galley(
                    Pos2::new(
                        toggle_rect.left() + 17.0,
                        toggle_rect.center().y - text.size().y * 0.5,
                    ),
                    text,
                    theme.text,
                );
                if toggle_resp.clicked() {
                    state.asset_preview.expanded = !state.asset_preview.expanded;
                    if state.asset_preview.expanded {
                        state.asset_preview.dirty = true;
                    }
                }

                toggle_resp.on_hover_text(file_name);
            });
            if state.asset_preview.expanded {
                ui.allocate_ui_with_layout(
                    Vec2::new(ui.available_width(), 22.),
                    egui::Layout::right_to_left(egui::Align::Center),
                    |ui| {
                        ui.spacing_mut().item_spacing.x = 3.;
                        match kind {
                            PreviewKind::Texture => {
                                show_texture_toolbar(ui, theme, &mut state.asset_preview)
                            }
                            PreviewKind::Material => {
                                show_material_toolbar(ui, theme, &mut state.asset_preview)
                            }
                            PreviewKind::ModelOrPrefab => {
                                show_model_toolbar(ui, theme, &mut state.asset_preview)
                            }
                            PreviewKind::Audio => show_audio_toolbar(
                                ui,
                                theme,
                                &mut state.asset_preview,
                                asset_path,
                                bridge,
                            ),
                        }
                    },
                );
            }
        });

    if !state.asset_preview.expanded {
        return;
    }

    let remaining = bottom - ui.next_widget_position().y;
    let footer_visible = remaining >= 58.;
    let canvas_h = (remaining - if footer_visible { 30. } else { 2. }).max(1.);

    egui::Frame::NONE
        .fill(theme.bg)
        .stroke(Stroke::new(1.0, theme.border))
        .inner_margin(Margin::ZERO)
        .show(ui, |ui| {
            ui.spacing_mut().item_spacing.y = 0.;
            let canvas_w = ui.available_width().max(80.0);
            let ppp = ui.ctx().pixels_per_point().max(1.0);
            if matches!(kind, PreviewKind::Material | PreviewKind::ModelOrPrefab) {
                let req_w = (canvas_w * ppp).round().clamp(128.0, 768.0) as u32;
                let req_h = (canvas_h * ppp).round().clamp(128.0, 768.0) as u32;
                let prev_sz = state.asset_preview.last_requested_size;
                if prev_sz.0.abs_diff(req_w) > 32 || prev_sz.1.abs_diff(req_h) > 32 {
                    state.asset_preview.last_requested_size = (req_w, req_h);
                    state.asset_preview.dirty = true;
                }
            }

            match kind {
                PreviewKind::Audio => {
                    show_audio_waveform_canvas(ui, theme, &state.asset_preview, canvas_w, canvas_h);
                }
                PreviewKind::Texture | PreviewKind::Material | PreviewKind::ModelOrPrefab => {
                    show_gpu_preview_canvas(
                        ui,
                        theme,
                        &mut state.asset_preview,
                        matches!(kind, PreviewKind::Material | PreviewKind::ModelOrPrefab),
                        canvas_w,
                        canvas_h,
                    );
                }
            }

            if !footer_visible {
                return;
            }
            // 4. Stats Footer Bar
            egui::Frame::NONE
                .fill(theme.chrome)
                .inner_margin(Margin::symmetric(8, 3))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.horizontal(|ui| {
                        let footer = format_preview_footer(&state.asset_preview, kind);
                        ui.add(
                            egui::Label::new(
                                RichText::new(&footer)
                                    .size(11.5)
                                    .monospace()
                                    .color(theme.text_2),
                            )
                            .truncate(),
                        )
                        .on_hover_text(footer);
                    });
                });
        });
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum PreviewKind {
    Texture,
    Material,
    ModelOrPrefab,
    Audio,
}

fn effective_preview_kind(state: &EditorState, asset_path: &str) -> PreviewKind {
    match state.asset_preview.info.kind.as_str() {
        "texture" => return PreviewKind::Texture,
        "material" => return PreviewKind::Material,
        "model" | "prefab" => return PreviewKind::ModelOrPrefab,
        "audio" => return PreviewKind::Audio,
        _ => {}
    }
    let lower = asset_path.to_ascii_lowercase();
    if lower.ends_with(".mat") {
        PreviewKind::Material
    } else if lower.ends_with(".wav")
        || lower.ends_with(".ogg")
        || lower.ends_with(".mp3")
        || lower.ends_with(".aif")
        || lower.ends_with(".aiff")
        || lower.ends_with(".flac")
    {
        PreviewKind::Audio
    } else if lower.ends_with(".fbx")
        || lower.ends_with(".obj")
        || lower.ends_with(".glb")
        || lower.ends_with(".gltf")
        || lower.ends_with(".dae")
        || lower.ends_with(".blend")
        || lower.ends_with(".prefab")
    {
        PreviewKind::ModelOrPrefab
    } else {
        PreviewKind::Texture
    }
}

fn mini_toggle_btn(ui: &mut Ui, theme: &Theme, label: &str, active: bool) -> bool {
    ui.add(
        egui::Button::new(RichText::new(label).size(10.0).strong().color(if active {
            theme.text
        } else {
            theme.text_2
        }))
        .fill(if active {
            theme.selected_strong
        } else {
            theme.elevated
        })
        .stroke(Stroke::new(
            1.0,
            if active {
                theme.sem_prefab
            } else {
                theme.border
            },
        ))
        .corner_radius(3.0),
    )
    .clicked()
}

fn show_texture_toolbar(ui: &mut Ui, theme: &Theme, pv: &mut AssetPreviewState) {
    let compact = ui.available_width() < 320.;
    if compact {
        ui.spacing_mut().button_padding.x = 4.;
    }
    let max_mip = pv.info.mip_count.saturating_sub(1);
    if max_mip > 0 {
        let mut mip = pv.mip_level.min(max_mip);
        if compact {
            ui.add(
                egui::DragValue::new(&mut mip)
                    .range(0..=max_mip)
                    .prefix("Mip "),
            );
        } else {
            ui.spacing_mut().slider_width = (ui.available_width() - 260.).clamp(32., 110.);
            ui.add(egui::Slider::new(&mut mip, 0..=max_mip).text("Mip"));
        }
        pv.mip_level = mip;
    }
    for (mask, lbl) in [
        (5u8, "A"),
        (4, "B"),
        (3, "G"),
        (2, "R"),
        (1, "RGB"),
        (0, "RGBA"),
    ] {
        if mini_toggle_btn(ui, theme, lbl, pv.channel_mask == mask) {
            pv.channel_mask = mask;
        }
    }
}

fn show_material_toolbar(ui: &mut Ui, theme: &Theme, pv: &mut AssetPreviewState) {
    if mini_toggle_btn(ui, theme, "Reset", false) {
        pv.reset_view();
    }
    if mini_toggle_btn(ui, theme, "Wire", pv.wireframe) {
        pv.wireframe = !pv.wireframe;
        pv.dirty = true;
    }
    if mini_toggle_btn(ui, theme, "Light", pv.light_enabled) {
        pv.light_enabled = !pv.light_enabled;
        pv.dirty = true;
    }
    let shape_lbl = match pv.primitive_shape {
        1 => "Cube",
        2 => "Cylinder",
        3 => "Torus",
        _ => "Sphere",
    };
    if mini_toggle_btn(ui, theme, shape_lbl, false) {
        pv.primitive_shape = (pv.primitive_shape + 1) % 4;
        pv.dirty = true;
    }
}

fn show_model_toolbar(ui: &mut Ui, theme: &Theme, pv: &mut AssetPreviewState) {
    if mini_toggle_btn(ui, theme, "Reset", false) {
        pv.reset_view();
    }
    if mini_toggle_btn(ui, theme, "Wire", pv.wireframe) {
        pv.wireframe = !pv.wireframe;
        pv.dirty = true;
    }
    if mini_toggle_btn(ui, theme, "Light", pv.light_enabled) {
        pv.light_enabled = !pv.light_enabled;
        pv.dirty = true;
    }
}

fn show_audio_toolbar(
    ui: &mut Ui,
    theme: &Theme,
    pv: &mut AssetPreviewState,
    asset_path: &str,
    bridge: &EditorBridge,
) {
    let is_this_clip = pv.audio_playback.path == asset_path;
    let is_playing = is_this_clip && pv.audio_playback.is_playing;
    let is_paused = is_this_clip && pv.audio_playback.is_paused;
    let looping = pv.audio_playback.looping;

    if mini_toggle_btn(ui, theme, "Loop", looping) {
        let next_loop = !looping;
        pv.audio_playback.looping = next_loop;
        bridge.request_native(NativeGuiRequest::AudioPreviewPlayStop {
            action: 3,
            path: Some(asset_path.to_string()),
            looping: next_loop,
        });
    }
    if mini_toggle_btn(ui, theme, "Stop", false) {
        bridge.request_native(NativeGuiRequest::AudioPreviewPlayStop {
            action: 2,
            path: None,
            looping,
        });
    }
    if is_playing {
        if mini_toggle_btn(ui, theme, "Pause", true) {
            bridge.request_native(NativeGuiRequest::AudioPreviewPlayStop {
                action: 4,
                path: Some(asset_path.to_string()),
                looping,
            });
        }
    } else if is_paused {
        if mini_toggle_btn(ui, theme, "Resume", false) {
            bridge.request_native(NativeGuiRequest::AudioPreviewPlayStop {
                action: 4,
                path: Some(asset_path.to_string()),
                looping,
            });
        }
    } else if mini_toggle_btn(ui, theme, "Play", false) {
        bridge.request_native(NativeGuiRequest::AudioPreviewPlayStop {
            action: 1,
            path: Some(asset_path.to_string()),
            looping,
        });
    }
}

fn show_gpu_preview_canvas(
    ui: &mut Ui,
    theme: &Theme,
    pv: &mut AssetPreviewState,
    interactive_orbit: bool,
    canvas_w: f32,
    canvas_h: f32,
) {
    let (rect, resp) = ui.allocate_exact_size(
        Vec2::new(canvas_w, canvas_h),
        if interactive_orbit {
            Sense::click_and_drag()
        } else {
            Sense::hover()
        },
    );

    if interactive_orbit {
        if resp.dragged() {
            let delta = resp.drag_delta();
            pv.orbit_yaw = (pv.orbit_yaw + delta.x * 0.65) % 360.0;
            pv.orbit_pitch = (pv.orbit_pitch + delta.y * 0.55).clamp(-85.0, 85.0);
            pv.dirty = true;
            ui.ctx().set_cursor_icon(CursorIcon::Grabbing);
        } else if resp.hovered() {
            ui.ctx().set_cursor_icon(CursorIcon::Grab);
            let scroll_y = ui.input(|i| i.smooth_scroll_delta.y);
            if scroll_y.abs() > 0.1 {
                pv.zoom = (pv.zoom * (1.0 + scroll_y * 0.002)).clamp(0.25, 4.5);
                pv.dirty = true;
            }
        }
    }

    if let Some(tex_id) = pv.egui_texture_id {
        // Fit 2D texture aspect ratio cleanly inside `rect` once (never double-letterboxed)
        // and size the offscreen blit target to match `draw_rect` so checkerboard tiles stay square.
        let (src_w, src_h) = (pv.info.width.max(1) as f32, pv.info.height.max(1) as f32);
        let draw_rect = if interactive_orbit {
            rect
        } else {
            let scale = (rect.width() / src_w).min(rect.height() / src_h);
            let w = (src_w * scale).max(1.0);
            let h = (src_h * scale).max(1.0);
            let fitted = Rect::from_center_size(rect.center(), Vec2::new(w, h));
            let ppp = ui.ctx().pixels_per_point().max(1.0);
            let target_w = (fitted.width() * ppp).round().clamp(64.0, 1024.0) as u32;
            let target_h = (fitted.height() * ppp).round().clamp(64.0, 1024.0) as u32;
            let prev_sz = pv.last_requested_size;
            if prev_sz.0.abs_diff(target_w) > 2 || prev_sz.1.abs_diff(target_h) > 2 {
                pv.last_requested_size = (target_w, target_h);
            }
            fitted
        };
        ui.painter().image(
            tex_id,
            draw_rect,
            Rect::from_min_max(Pos2::ZERO, Pos2::new(1.0, 1.0)),
            Color32::WHITE,
        );
    } else {
        ui.painter().text(
            rect.center(),
            egui::Align2::CENTER_CENTER,
            "Rendering GPU preview...",
            egui::FontId::proportional(11.0),
            theme.text_3,
        );
    }
}

fn show_audio_waveform_canvas(
    ui: &mut Ui,
    theme: &Theme,
    pv: &AssetPreviewState,
    canvas_w: f32,
    canvas_h: f32,
) {
    let (rect, _) = ui.allocate_exact_size(Vec2::new(canvas_w, canvas_h), Sense::hover());
    let painter = ui.painter_at(rect);
    let mid_y = rect.center().y;
    let half_h = (rect.height() * 0.44).max(4.0);

    // Center zero line
    painter.line_segment(
        [Pos2::new(rect.min.x, mid_y), Pos2::new(rect.max.x, mid_y)],
        Stroke::new(1.0, Color32::from_rgb(56, 62, 72)),
    );

    if let Some(wf) = pv.audio_waveform.as_ref()
        && !wf.mins.is_empty()
        && wf.mins.len() == wf.maxs.len()
    {
        let bins = wf.mins.len();
        let step = rect.width() / bins as f32;
        let wave_col = Color32::from_rgb(245, 166, 35);
        for i in 0..bins {
            let x = rect.min.x + (i as f32 + 0.5) * step;
            let lo = wf.mins[i].clamp(-1.0, 1.0);
            let hi = wf.maxs[i].clamp(-1.0, 1.0);
            let y_top = mid_y - hi * half_h;
            let y_bot = mid_y - lo * half_h;
            let y0 = y_top.min(y_bot - 0.8);
            let y1 = y_bot.max(y_top + 0.8);
            painter.line_segment(
                [Pos2::new(x, y0), Pos2::new(x, y1)],
                Stroke::new(step.max(1.2), wave_col),
            );
        }

        // Live playhead cursor
        if pv.audio_playback.path == wf.path && wf.duration > 0.0001 {
            let t = (pv.audio_playback.time / wf.duration).clamp(0.0, 1.0);
            let px = rect.min.x + t * rect.width();
            painter.line_segment(
                [Pos2::new(px, rect.min.y), Pos2::new(px, rect.max.y)],
                Stroke::new(1.5, Color32::from_rgb(255, 255, 255)),
            );
        }
    } else {
        painter.text(
            rect.center(),
            egui::Align2::CENTER_CENTER,
            "Loading waveform...",
            egui::FontId::proportional(11.0),
            theme.text_3,
        );
    }
}

fn format_preview_footer(pv: &AssetPreviewState, kind: PreviewKind) -> String {
    match kind {
        PreviewKind::Texture => {
            if pv.info.width > 0 {
                format!(
                    "{}×{}  |  {}  |  {} mip{}  |  {}",
                    pv.info.width,
                    pv.info.height,
                    pv.info.format_name,
                    pv.info.mip_count,
                    if pv.info.mip_count == 1 { "" } else { "s" },
                    format_bytes(pv.info.memory_bytes),
                )
            } else {
                "Texture Preview".into()
            }
        }
        PreviewKind::Material => {
            format!(
                "Shader: {}  |  {} verts  {} tris",
                if pv.info.format_name.is_empty() {
                    "—"
                } else {
                    pv.info.format_name.as_str()
                },
                pv.info.vertex_count,
                pv.info.triangle_count,
            )
        }
        PreviewKind::ModelOrPrefab => {
            format!(
                "{} verts  |  {} tris  |  {} submesh{}  |  {:.2}×{:.2}×{:.2} m",
                pv.info.vertex_count,
                pv.info.triangle_count,
                pv.info.submesh_count,
                if pv.info.submesh_count == 1 { "" } else { "es" },
                pv.info.bounds_size[0],
                pv.info.bounds_size[1],
                pv.info.bounds_size[2],
            )
        }
        PreviewKind::Audio => {
            if let Some(wf) = pv.audio_waveform.as_ref() {
                let ch = match wf.channels {
                    1 => "Mono",
                    2 => "Stereo",
                    _ => "Multi",
                };
                format!(
                    "{:.2}s  |  {} ({} ch)  |  {} Hz  |  {}  |  {}",
                    wf.duration,
                    ch,
                    wf.channels,
                    wf.frequency,
                    wf.load_type,
                    format_bytes(wf.file_size_bytes),
                )
            } else {
                "AudioClip Preview".into()
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::theme::ThemePreset;

    #[test]
    fn preview_pane_splitter_clamping_and_asset_selection_reset() {
        let mut pv = AssetPreviewState::default();
        pv.set_height_clamped(20.0);
        assert_eq!(pv.height, AssetPreviewState::MIN_HEIGHT);
        pv.set_height_clamped(900.0);
        assert_eq!(pv.height, AssetPreviewState::MAX_HEIGHT);

        pv.channel_mask = 5;
        pv.mip_level = 3;
        pv.orbit_yaw = 90.0;
        pv.select_asset("Assets/Textures/Wall.png");
        assert_eq!(pv.asset_path, "Assets/Textures/Wall.png");
        assert_eq!(pv.channel_mask, 0);
        assert_eq!(pv.mip_level, 0);
        assert!(pv.dirty);

        let state = EditorState::new(ThemePreset::Noir);
        assert!(asset_has_preview_pane(&state, "Assets/Tex.png"));
        assert!(asset_has_preview_pane(&state, "Assets/Mat.mat"));
        assert!(asset_has_preview_pane(&state, "Assets/Mesh.fbx"));
        assert!(asset_has_preview_pane(&state, "Assets/Hero.prefab"));
        assert!(asset_has_preview_pane(&state, "Assets/Sfx.wav"));
        assert!(!asset_has_preview_pane(&state, "Assets/Script.cs"));
    }
}
