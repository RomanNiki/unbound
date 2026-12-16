//! Scene viewport 3D Orientation Gizmo, Marquee Selection box, and dockable/collapsible
//! Scene View Overlays (`Tools`, `Grid & Snap`, `Orientation`).

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, RefreshFlags},
    state::{EditorState, EditorTool, OverlayDockEdge},
    widgets::{self, IconKind},
};
use egui::{Align2, Color32, CornerRadius, FontId, Pos2, Rect, Sense, Stroke, Ui, pos2, vec2};

/// Renders the interactive Scene viewport overlays:
/// - Translucent Box Marquee selection rectangle (live 60 FPS)
/// - Play Mode border and top-center status pill
/// - Dockable/collapsible `Tools` and `Grid & Snap` overlays
/// - Top-right 3D `Orientation` Gizmo with axis snap handles, right-click presets, and Persp/Iso toggle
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

    // 1. Live Box Marquee selection rectangle (Unity blue translucent fill + crisp border)
    if let Some([u0, v0, u1, v1]) = state.scene_marquee_rect {
        let min_x = vp_rect.left() + u0.clamp(0.0, 1.0) * vp_rect.width();
        let max_x = vp_rect.left() + u1.clamp(0.0, 1.0) * vp_rect.width();
        let min_y = vp_rect.bottom() - v1.clamp(0.0, 1.0) * vp_rect.height();
        let max_y = vp_rect.bottom() - v0.clamp(0.0, 1.0) * vp_rect.height();
        let marquee_rect = Rect::from_min_max(pos2(min_x, min_y), pos2(max_x, max_y));
        if marquee_rect.width() >= 2.0 || marquee_rect.height() >= 2.0 {
            painter.rect(
                marquee_rect,
                CornerRadius::ZERO,
                Color32::from_rgba_unmultiplied(70, 145, 245, 42),
                Stroke::new(1.0, Color32::from_rgba_unmultiplied(96, 174, 255, 225)),
                egui::StrokeKind::Inside,
            );
        }
    }

    // 2. Subtle Play Mode viewport frame + top-center banner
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

    if !state.scene_overlays.visible {
        return;
    }

    let pill_bg = if theme.dark_mode {
        Color32::from_rgba_unmultiplied(22, 24, 30, 218)
    } else {
        Color32::from_rgba_unmultiplied(245, 245, 248, 228)
    };
    let pill_border = Color32::from_rgba_unmultiplied(
        theme.border_strong.r(),
        theme.border_strong.g(),
        theme.border_strong.b(),
        185,
    );

    // 3. Dockable / Collapsible Tools Overlay
    if let Some(tools_rect) = tools_overlay_bounds(vp_rect, state) {
        paint_tools_overlay(
            ui,
            &painter,
            tools_rect,
            state,
            bridge,
            pill_bg,
            pill_border,
        );
    }

    // 4. Collapsible Grid & Snap Overlay
    if let Some(grid_rect) = grid_overlay_bounds(vp_rect, state) {
        paint_grid_overlay(ui, &painter, grid_rect, state, bridge, pill_bg, pill_border);
    }

    // 5. Top-right interactive 3D Orientation Gizmo
    if orientation_bounds(vp_rect, state).is_some() {
        paint_orientation_gizmo(ui, &painter, vp_rect, state, bridge, pill_bg, pill_border);
    }
}

/// Returns hit regions of all currently visible Scene View overlays so viewport pointer routing
/// does not treat clicks/drags on overlay cards as Scene picking or orbit drags.
pub(super) fn overlay_hit_rects(vp_rect: Rect, state: &EditorState) -> [Option<Rect>; 3] {
    if !state.scene_overlays.visible {
        return [None, None, None];
    }
    [
        orientation_bounds(vp_rect, state),
        tools_overlay_bounds(vp_rect, state),
        grid_overlay_bounds(vp_rect, state),
    ]
}

pub(super) fn orientation_bounds(rect: Rect, state: &EditorState) -> Option<Rect> {
    (state.scene_overlays.visible
        && state.scene_overlays.orientation_open
        && !state.scene_2d_mode
        && rect.width() >= 140.
        && rect.height() >= 130.)
        .then(|| {
            Rect::from_center_size(pos2(rect.right() - 48., rect.top() + 55.), vec2(86., 106.))
        })
}

pub(super) fn tools_overlay_bounds(rect: Rect, state: &EditorState) -> Option<Rect> {
    if !state.scene_overlays.visible
        || !state.scene_overlays.tools_open
        || rect.width() < 240.0
        || rect.height() < 180.0
    {
        return None;
    }
    let collapsed = state.scene_overlays.tools_collapsed;
    match state.scene_overlays.tools_dock {
        OverlayDockEdge::Left => {
            let size = if collapsed {
                vec2(32.0, 26.0)
            } else {
                vec2(34.0, 198.0)
            };
            Some(Rect::from_min_size(
                pos2(rect.left() + 10.0, rect.top() + 10.0),
                size,
            ))
        }
        OverlayDockEdge::Top => {
            let size = if collapsed {
                vec2(66.0, 26.0)
            } else {
                vec2(214.0, 30.0)
            };
            Some(Rect::from_min_size(
                pos2(rect.left() + 10.0, rect.top() + 10.0),
                size,
            ))
        }
        OverlayDockEdge::Right => {
            let top_offset = if orientation_bounds(rect, state).is_some() {
                118.0
            } else {
                10.0
            };
            if rect.height() < top_offset + 210.0 && !collapsed {
                return None;
            }
            let size = if collapsed {
                vec2(32.0, 26.0)
            } else {
                vec2(34.0, 198.0)
            };
            Some(Rect::from_min_size(
                pos2(rect.right() - size.x - 10.0, rect.top() + top_offset),
                size,
            ))
        }
    }
}

pub(super) fn grid_overlay_bounds(rect: Rect, state: &EditorState) -> Option<Rect> {
    if !state.scene_overlays.visible
        || !state.scene_overlays.grid_open
        || rect.width() < 260.0
        || rect.height() < 180.0
    {
        return None;
    }
    let size = if state.scene_overlays.grid_collapsed {
        vec2(84.0, 24.0)
    } else {
        vec2(174.0, 118.0)
    };
    Some(Rect::from_min_size(
        pos2(rect.left() + 10.0, rect.bottom() - size.y - 10.0),
        size,
    ))
}

fn paint_tools_overlay(
    ui: &mut Ui,
    painter: &egui::Painter,
    rect: Rect,
    state: &mut EditorState,
    bridge: &EditorBridge,
    pill_bg: Color32,
    pill_border: Color32,
) {
    let theme = state.theme.clone();
    painter.rect(
        rect,
        CornerRadius::same(6),
        pill_bg,
        Stroke::new(1.0, pill_border),
        egui::StrokeKind::Inside,
    );

    let horizontal = state.scene_overlays.tools_dock == OverlayDockEdge::Top;
    let tools = [
        (EditorTool::View, IconKind::ViewTool, "View Tool (Q)"),
        (EditorTool::Move, IconKind::MoveTool, "Move Tool (W)"),
        (EditorTool::Rotate, IconKind::RotateTool, "Rotate Tool (E)"),
        (EditorTool::Scale, IconKind::ScaleTool, "Scale Tool (R)"),
        (EditorTool::Rect, IconKind::RectTool, "Rect Tool (T)"),
        (
            EditorTool::Transform,
            IconKind::TransformTool,
            "Transform Tool (Y)",
        ),
    ];

    let inner = rect.shrink(3.0);
    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(inner));
    child.spacing_mut().item_spacing = vec2(2.0, 2.0);

    let show_controls = |ui: &mut Ui, state: &mut EditorState| {
        let grip_tip = "Click to collapse/expand Tools overlay · Right-click to move dock edge";
        let grip_label = if state.scene_overlays.tools_collapsed {
            "Tools"
        } else {
            "···"
        };
        let grip = ui
            .add(
                egui::Button::new(
                    egui::RichText::new(grip_label)
                        .size(10.0)
                        .color(theme.text_2),
                )
                .fill(Color32::TRANSPARENT)
                .stroke(Stroke::NONE)
                .min_size(if horizontal {
                    vec2(26.0, 22.0)
                } else {
                    vec2(26.0, 18.0)
                }),
            )
            .on_hover_text(grip_tip);
        if grip.clicked() {
            state.scene_overlays.tools_collapsed = !state.scene_overlays.tools_collapsed;
        }
        grip.context_menu(|ui| {
            ui.label(egui::RichText::new("Tools Overlay").strong().size(11.0));
            ui.separator();
            ui.selectable_value(
                &mut state.scene_overlays.tools_dock,
                OverlayDockEdge::Left,
                "Dock Left",
            );
            ui.selectable_value(
                &mut state.scene_overlays.tools_dock,
                OverlayDockEdge::Top,
                "Dock Top",
            );
            ui.selectable_value(
                &mut state.scene_overlays.tools_dock,
                OverlayDockEdge::Right,
                "Dock Right",
            );
            ui.separator();
            if ui.button("Hide Tools Overlay").clicked() {
                state.scene_overlays.tools_open = false;
                ui.close();
            }
        });

        if state.scene_overlays.tools_collapsed {
            return;
        }

        for (tool, icon, tip) in tools {
            let active = state.active_tool == tool;
            if widgets::toolbar_icon_btn(ui, &theme, active, false, icon, tip).clicked() {
                state.active_tool = tool;
                bridge.send_command(
                    NativeGuiCommand::EditorToolSet {
                        tool: Some(tool.as_mcp_str().into()),
                        pivot_space: None,
                    },
                    format!("Set {}", tool.display_name()),
                    RefreshFlags::NONE,
                );
            }
        }
    };

    if horizontal {
        child.horizontal(|ui| show_controls(ui, state));
    } else {
        child.vertical_centered(|ui| show_controls(ui, state));
    }
}

fn paint_grid_overlay(
    ui: &mut Ui,
    painter: &egui::Painter,
    rect: Rect,
    state: &mut EditorState,
    bridge: &EditorBridge,
    pill_bg: Color32,
    pill_border: Color32,
) {
    let theme = state.theme.clone();
    painter.rect(
        rect,
        CornerRadius::same(6),
        pill_bg,
        Stroke::new(1.0, pill_border),
        egui::StrokeKind::Inside,
    );

    let inner = rect.shrink2(vec2(6.0, 3.0));
    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(inner));
    child.spacing_mut().item_spacing = vec2(4.0, 3.0);

    child.horizontal(|ui| {
        let (bounds, header) =
            ui.allocate_exact_size(vec2(ui.available_width(), 17.), Sense::click());
        let header = header.on_hover_text("Toggle Grid & Snap overlay");
        let chevron = if state.scene_overlays.grid_collapsed {
            IconKind::ChevronRight
        } else {
            IconKind::ChevronDown
        };
        if header.hovered() {
            ui.painter()
                .rect_filled(bounds, theme.small_radius(), theme.hover);
        }
        widgets::paint_icon(
            ui.painter(),
            Rect::from_center_size(bounds.left_center() + vec2(7., 0.), vec2(12., 12.)),
            chevron,
            theme.text_2,
        );
        ui.painter().text(
            bounds.left_center() + vec2(16., 0.),
            Align2::LEFT_CENTER,
            "Grid",
            FontId::new(11., crate::theme::heading_family()),
            theme.text,
        );
        if header.clicked() {
            state.scene_overlays.grid_collapsed = !state.scene_overlays.grid_collapsed;
        }
        header.context_menu(|ui| {
            if ui.button("Hide Grid & Snap Overlay").clicked() {
                state.scene_overlays.grid_open = false;
                ui.close();
            }
        });
    });

    if state.scene_overlays.grid_collapsed {
        return;
    }

    child.horizontal(|ui| {
        if ui
            .checkbox(
                &mut state.scene_show_grid,
                egui::RichText::new("Show").size(10.5).color(theme.text_2),
            )
            .changed()
        {
            bridge.send_command(
                NativeGuiCommand::EditorCameraSet {
                    patch: Box::new(EditorCameraPatch {
                        show_grid: Some(state.scene_show_grid),
                        ..Default::default()
                    }),
                },
                "Toggle Grid",
                RefreshFlags::NONE,
            );
        }

        ui.label(egui::RichText::new("Plane").size(10.0).color(theme.text_3));
        for (plane, label) in [(0u8, "Y"), (1u8, "X"), (2u8, "Z")] {
            let active = state.scene_grid_plane == plane;
            if widgets::toolbar_text_btn(ui, &theme, active, label, "Grid axis plane").clicked()
                && !active
            {
                state.scene_grid_plane = plane;
                bridge.send_command(
                    NativeGuiCommand::EditorCameraSet {
                        patch: Box::new(EditorCameraPatch {
                            grid_plane: Some(plane),
                            ..Default::default()
                        }),
                    },
                    "Set Grid Plane",
                    RefreshFlags::NONE,
                );
            }
        }
    });

    let mut snap_changed = false;
    child.horizontal(|ui| {
        snap_changed |= ui
            .checkbox(
                &mut state.scene_snap_enabled,
                egui::RichText::new("Snap").size(10.5).color(theme.text_2),
            )
            .changed();
        ui.label(egui::RichText::new("Step").size(10.0).color(theme.text_3));
        snap_changed |= ui
            .add(
                egui::DragValue::new(&mut state.scene_snap_step)
                    .range(0.05..=25.0)
                    .speed(0.05)
                    .max_decimals(2),
            )
            .changed();
    });
    child.horizontal(|ui| {
        ui.label(egui::RichText::new("Rot").size(10.0).color(theme.text_3));
        snap_changed |= ui
            .add(
                egui::DragValue::new(&mut state.scene_rotate_snap_step)
                    .range(1.0..=90.0)
                    .speed(1.0)
                    .suffix("°")
                    .max_decimals(0),
            )
            .changed();
        ui.label(egui::RichText::new("Scl").size(10.0).color(theme.text_3));
        snap_changed |= ui
            .add(
                egui::DragValue::new(&mut state.scene_scale_snap_step)
                    .range(0.05..=5.0)
                    .speed(0.05)
                    .max_decimals(2),
            )
            .changed();
    });

    if snap_changed {
        bridge.coalesce_command(
            "grid_snap",
            NativeGuiCommand::EditorCameraSet {
                patch: Box::new(EditorCameraPatch {
                    snap_enabled: Some(state.scene_snap_enabled),
                    move_snap: Some(state.scene_snap_step),
                    rotate_snap: Some(state.scene_rotate_snap_step),
                    scale_snap: Some(state.scene_scale_snap_step),
                    ..Default::default()
                }),
            },
            "Update Grid Snap",
            RefreshFlags::NONE,
        );
    }
}

struct AxisHandle {
    label: &'static str,
    dir: [f32; 3],
    positive: bool,
    color: Color32,
    snap_euler: [f32; 3],
}

fn snap_camera_to_axis(
    state: &mut EditorState,
    bridge: &EditorBridge,
    dir: [f32; 3],
    snap_euler: [f32; 3],
    label: &str,
) {
    let pivot = state.scene_cam_pivot;
    let dx = state.scene_cam_pos[0] - pivot[0];
    let dy = state.scene_cam_pos[1] - pivot[1];
    let dz = state.scene_cam_pos[2] - pivot[2];
    let dist = (dx * dx + dy * dy + dz * dz).sqrt().max(2.5);
    let new_pos = [
        pivot[0] + dir[0] * dist,
        pivot[1] + dir[1] * dist,
        pivot[2] + dir[2] * dist,
    ];
    state.scene_cam_pos = new_pos;
    state.scene_cam_euler = snap_euler;
    bridge.send_command(
        NativeGuiCommand::EditorCameraSet {
            patch: Box::new(EditorCameraPatch {
                position: Some(new_pos),
                euler_angles: Some(snap_euler),
                ..Default::default()
            }),
        },
        format!("Snap Camera {label}"),
        RefreshFlags::NONE,
    );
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
    let theme = state.theme.clone();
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

    // Handle click on any axis handle + right-click preset menu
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
        snap_camera_to_axis(state, bridge, h.dir, h.snap_euler, h.label);
    }
    gizmo_resp.context_menu(|ui| {
        ui.label(egui::RichText::new("View Orientation").strong().size(11.0));
        ui.separator();
        for (name, dir, euler) in [
            ("Top (Y)", [0.0, 1.0, 0.0], [90.0, 0.0, 0.0]),
            ("Bottom (-Y)", [0.0, -1.0, 0.0], [-90.0, 0.0, 0.0]),
            ("Right (X)", [1.0, 0.0, 0.0], [0.0, -90.0, 0.0]),
            ("Left (-X)", [-1.0, 0.0, 0.0], [0.0, 90.0, 0.0]),
            ("Front (Z)", [0.0, 0.0, 1.0], [0.0, 180.0, 0.0]),
            ("Back (-Z)", [0.0, 0.0, -1.0], [0.0, 0.0, 0.0]),
        ] {
            if ui.button(name).clicked() {
                snap_camera_to_axis(state, bridge, dir, euler, name);
                ui.close();
            }
        }
        ui.separator();
        if ui
            .checkbox(&mut state.scene_orthographic, "Orthographic / Iso")
            .changed()
        {
            if !state.scene_orthographic {
                state.scene_2d_mode = false;
            }
            bridge.send_command(
                NativeGuiCommand::EditorCameraSet {
                    patch: Box::new(EditorCameraPatch {
                        orthographic: Some(state.scene_orthographic),
                        is_2d: Some(state.scene_2d_mode),
                        ..Default::default()
                    }),
                },
                "Toggle Projection",
                RefreshFlags::NONE,
            );
            ui.close();
        }
        if ui.button("Hide Orientation Overlay").clicked() {
            state.scene_overlays.orientation_open = false;
            ui.close();
        }
    });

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
                patch: Box::new(EditorCameraPatch {
                    orthographic: Some(state.scene_orthographic),
                    is_2d: Some(state.scene_2d_mode),
                    ..Default::default()
                }),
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
