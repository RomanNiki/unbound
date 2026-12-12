//! Scene viewport 3D Orientation Gizmo and HUD overlays.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, RefreshFlags},
    state::EditorState,
};
use egui::{Align2, Color32, CornerRadius, FontId, Pos2, Rect, Sense, Stroke, Ui, pos2, vec2};
use serde_json::json;

/// Renders the interactive Scene viewport overlays:
/// - Play Mode border and top-center status pill
/// - Top-right 3D Orientation Gizmo with clickable axis snap handles and Persp/Iso toggle
pub fn paint_scene_overlays(
    ui: &mut Ui,
    vp_rect: Rect,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    if vp_rect.width() < 32.0 || vp_rect.height() < 32.0 {
        return;
    }

    let theme = state.theme.clone();
    let painter = ui.painter().with_clip_rect(vp_rect);

    // 1. Subtle Play Mode viewport frame + top-center banner
    if state.status.is_playing {
        let play_border = Color32::from_rgba_unmultiplied(
            theme.sem_play.r(),
            theme.sem_play.g(),
            theme.sem_play.b(),
            190,
        );
        painter.rect_stroke(
            vp_rect.shrink(1.0),
            CornerRadius::ZERO,
            Stroke::new(2.0, play_border),
            egui::StrokeKind::Inside,
        );

        let banner_text = if state.status.is_paused {
            "PLAY MODE · PAUSED"
        } else {
            "PLAY MODE ACTIVE"
        };
        let galley = painter.layout_no_wrap(
            banner_text.to_string(),
            FontId::proportional(10.5),
            Color32::WHITE,
        );
        let pill_size = vec2(galley.size().x + 20.0, 20.0);
        let pill_rect =
            Rect::from_center_size(pos2(vp_rect.center().x, vp_rect.top() + 18.0), pill_size);
        let bg = Color32::from_rgba_unmultiplied(
            theme.sem_play.r(),
            theme.sem_play.g(),
            theme.sem_play.b(),
            215,
        );
        painter.rect(
            pill_rect,
            CornerRadius::same(10),
            bg,
            Stroke::new(1.0, Color32::from_white_alpha(70)),
            egui::StrokeKind::Inside,
        );
        painter.text(
            pill_rect.center(),
            Align2::CENTER_CENTER,
            banner_text,
            FontId::proportional(10.5),
            Color32::WHITE,
        );
    }

    // 2. Top-right interactive 3D Orientation Gizmo (only if viewport has room and not in 2D mode)
    let pill_bg = if theme.dark_mode {
        Color32::from_rgba_unmultiplied(12, 12, 15, 196)
    } else {
        Color32::from_rgba_unmultiplied(245, 245, 248, 220)
    };
    let pill_border = Color32::from_rgba_unmultiplied(
        theme.border_strong.r(),
        theme.border_strong.g(),
        theme.border_strong.b(),
        180,
    );

    if orientation_bounds(vp_rect, state.scene_2d_mode).is_some() {
        paint_orientation_gizmo(ui, &painter, vp_rect, state, bridge, pill_bg, pill_border);
    }
}

pub(super) fn orientation_bounds(rect: Rect, is_2d: bool) -> Option<Rect> {
    (!is_2d && rect.width() >= 140. && rect.height() >= 130.).then(|| {
        Rect::from_center_size(pos2(rect.right() - 48., rect.top() + 55.), vec2(86., 106.))
    })
}

struct AxisHandle {
    label: &'static str,
    dir: [f32; 3],
    positive: bool,
    color: Color32,
    snap_euler: [f32; 3],
}

fn paint_orientation_gizmo(
    ui: &mut Ui,
    painter: &egui::Painter,
    vp_rect: Rect,
    state: &mut EditorState,
    bridge: &EditorBridge,
    pill_bg: Color32,
    pill_border: Color32,
) {
    let theme = &state.theme;
    let center = pos2(vp_rect.right() - 48.0, vp_rect.top() + 46.0);
    let arm_len = 29.0;
    let (cam_right, cam_up, cam_forward) = camera_basis_from_euler(state.scene_cam_euler);

    let handles = [
        AxisHandle {
            label: "X",
            dir: [1.0, 0.0, 0.0],
            positive: true,
            color: theme.sem_x,
            snap_euler: [0.0, -90.0, 0.0],
        },
        AxisHandle {
            label: "-X",
            dir: [-1.0, 0.0, 0.0],
            positive: false,
            color: Color32::from_rgb(138, 70, 74),
            snap_euler: [0.0, 90.0, 0.0],
        },
        AxisHandle {
            label: "Y",
            dir: [0.0, 1.0, 0.0],
            positive: true,
            color: theme.sem_y,
            snap_euler: [90.0, 0.0, 0.0],
        },
        AxisHandle {
            label: "-Y",
            dir: [0.0, -1.0, 0.0],
            positive: false,
            color: Color32::from_rgb(66, 120, 92),
            snap_euler: [-90.0, 0.0, 0.0],
        },
        AxisHandle {
            label: "Z",
            dir: [0.0, 0.0, 1.0],
            positive: true,
            color: theme.sem_z,
            snap_euler: [0.0, 180.0, 0.0],
        },
        AxisHandle {
            label: "-Z",
            dir: [0.0, 0.0, -1.0],
            positive: false,
            color: Color32::from_rgb(72, 102, 152),
            snap_euler: [0.0, 0.0, 0.0],
        },
    ];

    // Project the same world basis for the cube, its six handles and their hit regions.
    let project = |v| vec2(dot3(v, cam_right), -dot3(v, cam_up));
    let mut order = [0, 1, 2, 3, 4, 5];
    order.sort_unstable_by(|&a, &b| {
        dot3(handles[b].dir, cam_forward).total_cmp(&dot3(handles[a].dir, cam_forward))
    });
    let endpoints = handles.each_ref().map(|h| project(h.dir) * arm_len);
    let pointer = ui
        .input(|i| i.pointer.hover_pos())
        .filter(|p| vp_rect.contains(*p));
    let over_cube = pointer.is_some_and(|p| p.distance(center) <= 9.);
    let hovered_axis = pointer.filter(|_| !over_cube).and_then(|p| {
        order.iter().rev().copied().find(|&i| {
            let axis = endpoints[i];
            if axis.length() < 10. {
                return false;
            }
            if handles[i].positive
                && axis.length() >= 17.
                && (center + axis.normalized() * 36.).distance(p) <= 7.
            {
                return true;
            }
            let t = ((p - center).dot(axis) / axis.length_sq()).clamp(0.4, 1.);
            (center + axis * t).distance(p) <= 7.
        })
    });
    let mut mesh = egui::Mesh::default();
    mesh.reserve_vertices(54);
    mesh.reserve_triangles(18);
    let mut triangle = |points: [Pos2; 3], color| {
        let start = mesh.vertices.len() as u32;
        for point in points {
            mesh.colored_vertex(point, color);
        }
        mesh.add_triangle(start, start + 1, start + 2);
    };
    for &i in &order {
        let h = &handles[i];
        let axis = endpoints[i];
        if axis.length() < 10. {
            continue;
        }
        let dir = axis.normalized();
        let side = dir.rot90() * 5.8;
        let tip = center + dir * 6.;
        let base = center + axis;
        let tint = if hovered_axis == Some(i) {
            Color32::from_rgb(255, 213, 88)
        } else if h.positive {
            brighten(h.color, 24)
        } else {
            Color32::from_rgb(177, 186, 202)
        };
        triangle([tip, base - side, base], tint);
        triangle([tip, base, base + side], tint.gamma_multiply(0.76));
    }
    // Draw only the three camera-facing faces, with fixed per-axis shading.
    let unit = [endpoints[0], endpoints[2], endpoints[4]].map(|v| v * (6.5 / arm_len));
    for i in 0..3 {
        let face = center - unit[i] * cam_forward[i].signum();
        let u = unit[(i + 1) % 3];
        let v = unit[(i + 2) % 3];
        let tint = if over_cube {
            Color32::from_rgb(255, 219, 109)
        } else {
            Color32::from_gray([165, 246, 209][i])
        };
        triangle([face - u - v, face + u - v, face + u + v], tint);
        triangle([face - u - v, face + u + v, face - u + v], tint);
    }
    painter.add(mesh);
    for i in [0, 2, 4] {
        let axis = endpoints[i];
        if axis.length() < 17. {
            continue;
        }
        let label_pos = center + axis.normalized() * 36.;
        for (offset, color) in [
            (vec2(1., 1.), Color32::BLACK),
            (vec2(0., 0.), Color32::WHITE),
        ] {
            painter.text(
                label_pos + offset,
                Align2::CENTER_CENTER,
                handles[i].label,
                FontId::proportional(11.),
                color,
            );
        }
    }

    // Handle click on any axis handle
    let gizmo_hit_rect = Rect::from_center_size(center, vec2(86.0, 82.0));
    let gizmo_resp = ui.interact(
        gizmo_hit_rect,
        ui.scope_id().with("scene_orientation_gizmo"),
        Sense::click(),
    );
    if hovered_axis.is_some() || over_cube {
        ui.ctx().set_cursor_icon(egui::CursorIcon::PointingHand);
    }
    if gizmo_resp.clicked()
        && let Some(axis_idx) = hovered_axis
    {
        let h = &handles[axis_idx];
        let pivot = state.scene_cam_pivot;
        let dx = state.scene_cam_pos[0] - pivot[0];
        let dy = state.scene_cam_pos[1] - pivot[1];
        let dz = state.scene_cam_pos[2] - pivot[2];
        let dist = (dx * dx + dy * dy + dz * dz).sqrt().max(2.5);
        let new_pos = [
            pivot[0] + h.dir[0] * dist,
            pivot[1] + h.dir[1] * dist,
            pivot[2] + h.dir[2] * dist,
        ];
        state.scene_cam_pos = new_pos;
        state.scene_cam_euler = h.snap_euler;
        bridge.send_command(
            NativeGuiCommand::EditorCameraSet {
                patch: json!({
                    "position": new_pos,
                    "eulerAngles": h.snap_euler,
                }),
            },
            format!("Snap Camera {}", h.label),
            RefreshFlags::NONE,
        );
    }

    // Clickable Persp / Iso toggle label directly below the orientation gizmo
    let proj_rect = Rect::from_center_size(pos2(center.x, center.y + 50.0), vec2(52.0, 18.0));
    let proj_resp = ui.interact(
        proj_rect,
        ui.scope_id().with("scene_gizmo_proj_toggle"),
        Sense::click(),
    );
    if proj_resp.hovered() {
        ui.ctx().set_cursor_icon(egui::CursorIcon::PointingHand);
    }
    let proj_label = if state.scene_orthographic {
        "Iso"
    } else {
        "Persp"
    };
    let proj_fill = if proj_resp.hovered() {
        theme.selected_strong
    } else {
        pill_bg
    };
    painter.rect(
        proj_rect,
        CornerRadius::same(4),
        proj_fill,
        Stroke::new(1.0, pill_border),
        egui::StrokeKind::Inside,
    );
    painter.text(
        proj_rect.center(),
        Align2::CENTER_CENTER,
        proj_label,
        FontId::proportional(10.0),
        if proj_resp.hovered() {
            theme.text
        } else {
            theme.text_2
        },
    );
    if proj_resp.clicked() || (gizmo_resp.clicked() && over_cube) {
        state.scene_orthographic = !state.scene_orthographic;
        if !state.scene_orthographic {
            state.scene_2d_mode = false;
        }
        bridge.send_command(
            NativeGuiCommand::EditorCameraSet {
                patch: json!({ "orthographic": state.scene_orthographic }),
            },
            "Toggle Projection",
            RefreshFlags::NONE,
        );
    }
    proj_resp.on_hover_text("Click to toggle Perspective / Isometric projection");
}

/// Computes Unity left-handed camera world basis `(right, up, forward)` from Euler angles `[pitch, yaw, roll]` in degrees.
fn camera_basis_from_euler(euler_deg: [f32; 3]) -> ([f32; 3], [f32; 3], [f32; 3]) {
    let (sp, cp) = euler_deg[0].to_radians().sin_cos();
    let (sy, cy) = euler_deg[1].to_radians().sin_cos();
    let (sr, cr) = euler_deg[2].to_radians().sin_cos();

    // Intrinsic ZXY rotation R = Ry(yaw) * Rx(pitch) * Rz(roll) in Unity's left-handed Y-up space.
    let right = [cy * cr + sy * sp * sr, cp * sr, -sy * cr + cy * sp * sr];
    let up = [-cy * sr + sy * sp * cr, cp * cr, sy * sr + cy * sp * cr];
    let forward = [sy * cp, -sp, cy * cp];
    (right, up, forward)
}

#[inline]
fn dot3(a: [f32; 3], b: [f32; 3]) -> f32 {
    a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
}

#[inline]
fn brighten(c: Color32, delta: u8) -> Color32 {
    Color32::from_rgb(
        c.r().saturating_add(delta),
        c.g().saturating_add(delta),
        c.b().saturating_add(delta),
    )
}
