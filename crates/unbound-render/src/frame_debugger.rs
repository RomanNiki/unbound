//! Process-wide lock-free Frame Debugger capture controls and draw-call snapshot store.
//!
//! Kept free of `wgpu` dependencies so `unbound-render` (`default-features = false`),
//! `unbound-runtime`, `unbound-app`, and `unbound-editor-ui` share the exact same atomics and
//! strongly typed Rust snapshot structs with zero JSON and zero per-frame allocations when the
//! Frame Debugger is disabled or closed.

use std::sync::{
    Mutex, OnceLock,
    atomic::{AtomicBool, AtomicU8, AtomicU32, Ordering},
};

/// Whether live Frame Debugger capture is currently active on the render thread.
static ENABLED: AtomicBool = AtomicBool::new(false);

/// Maximum 1-based draw event to submit to the GPU for the targeted frame (`0` = unlimited / draw all).
static STEP_LIMIT: AtomicU32 = AtomicU32::new(0);

/// Which viewport stream to limit/inspect: `0 = Auto/Both`, `1 = Scene`, `2 = Game`.
static TARGET_MODE: AtomicU8 = AtomicU8::new(0);

/// Lightweight draw metadata attached to `PlannedDraw` ONLY while [`is_enabled`] is `true`.
#[derive(Clone, Debug)]
pub struct FrameDebugDrawMeta {
    pub shader_name: String,
    pub pass_name: String,
    pub light_mode: String,
    pub mesh_handle: u64,
    pub material_handle: u64,
    pub submesh: u32,
    pub pass_index: i32,
    pub topology: u8,
    pub cull: u8,
    pub zwrite: bool,
    pub ztest: u8,
    pub blend: Option<[u8; 4]>,
    pub blend_op: [u8; 2],
    pub color_mask: u8,
    pub stencil_enabled: bool,
    pub stencil_ref: u32,
    pub wireframe: bool,
}

/// Summary of one GPU render pass recorded during a Frame Debugger capture.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct FrameDebugPassInfo {
    pub pass_index: u32,
    pub label: String,
    pub is_shadow_pass: bool,
    pub is_scene_view: bool,
    pub width: u32,
    pub height: u32,
    pub samples: u32,
    pub color_format: String,
    pub depth_format: String,
    pub first_event: u32,
    pub draw_count: u32,
}

/// Complete typed metadata for one captured GPU draw call (`1..=N`).
#[derive(Clone, Debug, PartialEq)]
pub struct FrameDebugDrawEvent {
    pub event_index: u32,
    pub pass_index: u32,
    pub shader_name: String,
    pub pass_name: String,
    pub light_mode: String,
    pub mesh_handle: u64,
    pub material_handle: u64,
    pub submesh: u32,
    pub vertex_count: u32,
    pub index_count: u32,
    pub triangle_count: u64,
    pub instances: u32,
    pub viewport: [f32; 4],
    pub topology: u8,
    pub cull: u8,
    pub zwrite: bool,
    pub ztest: u8,
    pub blend: Option<[u8; 4]>,
    pub blend_op: [u8; 2],
    pub color_mask: u8,
    pub stencil_enabled: bool,
    pub stencil_ref: u32,
    pub wireframe: bool,
    pub set_pass_changed: bool,
    pub is_shadow_pass: bool,
}

/// Complete captured render-pass & draw-call snapshot for one rendered frame.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct FrameDebuggerSnapshot {
    pub frame_number: u64,
    pub is_scene_view: bool,
    pub target_width: u32,
    pub target_height: u32,
    pub total_draws: u32,
    pub executed_draws: u32,
    pub set_pass_calls: u32,
    pub total_triangles: u64,
    pub total_vertices: u64,
    pub passes: Vec<FrameDebugPassInfo>,
    pub events: Vec<FrameDebugDrawEvent>,
}

#[derive(Default)]
struct SnapshotStore {
    latest: Option<FrameDebuggerSnapshot>,
    scene: Option<FrameDebuggerSnapshot>,
    game: Option<FrameDebuggerSnapshot>,
}

static SNAPSHOTS: OnceLock<Mutex<SnapshotStore>> = OnceLock::new();

fn store() -> &'static Mutex<SnapshotStore> {
    SNAPSHOTS.get_or_init(|| Mutex::new(SnapshotStore::default()))
}

#[inline]
pub fn is_enabled() -> bool {
    ENABLED.load(Ordering::Acquire)
}

#[inline]
pub fn set_enabled(enabled: bool) {
    ENABLED.store(enabled, Ordering::Release);
    if !enabled {
        STEP_LIMIT.store(0, Ordering::Release);
    }
}

/// Returns the active 1-based draw step limit (`0` means unlimited / render every draw call).
#[inline]
pub fn step_limit() -> u32 {
    STEP_LIMIT.load(Ordering::Acquire)
}

/// Sets the active 1-based draw step limit (`0` = render all draws, `k >= 1` = render draws `1..=k`).
#[inline]
pub fn set_step_limit(limit: u32) {
    STEP_LIMIT.store(limit, Ordering::Release);
}

/// Target viewport selector: `0 = Auto`, `1 = Scene`, `2 = Game`.
#[inline]
pub fn target_mode() -> u8 {
    TARGET_MODE.load(Ordering::Acquire)
}

#[inline]
pub fn set_target_mode(mode: u8) {
    TARGET_MODE.store(mode.min(2), Ordering::Release);
}

/// Returns the active step limit for a frame with the given `is_scene_view` flag (`0` = no limit).
#[inline]
pub fn effective_step_limit_for_frame(is_scene_view: bool) -> u32 {
    if !is_enabled() {
        return 0;
    }
    let limit = step_limit();
    if limit == 0 {
        return 0;
    }
    match target_mode() {
        1 => {
            if is_scene_view {
                limit
            } else {
                0
            }
        }
        2 => {
            if !is_scene_view {
                limit
            } else {
                0
            }
        }
        _ => limit,
    }
}

/// Publishes a newly captured frame snapshot from `UnityRenderer`.
pub fn publish_snapshot(snapshot: FrameDebuggerSnapshot) {
    let mut guard = store().lock().unwrap_or_else(|e| e.into_inner());
    if snapshot.is_scene_view {
        guard.scene = Some(snapshot.clone());
    } else {
        guard.game = Some(snapshot.clone());
    }
    guard.latest = Some(snapshot);
}

/// Reads the latest captured snapshot, optionally preferring Scene (`Some(true)`) or Game (`Some(false)`).
pub fn latest_snapshot(prefer_scene: Option<bool>) -> Option<FrameDebuggerSnapshot> {
    let guard = store().lock().unwrap_or_else(|e| e.into_inner());
    match prefer_scene {
        Some(true) => guard.scene.clone().or_else(|| guard.latest.clone()),
        Some(false) => guard.game.clone().or_else(|| guard.latest.clone()),
        None => guard.latest.clone(),
    }
}

/// Clears stored snapshots (e.g. when disabling the Frame Debugger or starting a test).
pub fn clear_snapshots() {
    let mut guard = store().lock().unwrap_or_else(|e| e.into_inner());
    guard.latest = None;
    guard.scene = None;
    guard.game = None;
}

pub fn cull_name(cull: u8) -> &'static str {
    match cull {
        0 => "Off",
        1 => "Front",
        2 => "Back",
        _ => "Back",
    }
}

pub fn ztest_name(ztest: u8) -> &'static str {
    match ztest {
        0 => "Disabled",
        1 => "Never",
        2 => "Less",
        3 => "Equal",
        4 => "LEqual",
        5 => "Greater",
        6 => "NotEqual",
        7 => "GEqual",
        8 => "Always",
        _ => "LEqual",
    }
}

pub fn blend_factor_name(f: u8) -> &'static str {
    match f {
        0 => "Zero",
        1 => "One",
        2 => "DstColor",
        3 => "SrcColor",
        4 => "OneMinusDstColor",
        5 => "SrcAlpha",
        6 => "OneMinusSrcColor",
        7 => "DstAlpha",
        8 => "OneMinusDstAlpha",
        9 => "SrcAlphaSaturate",
        10 => "OneMinusSrcAlpha",
        _ => "One",
    }
}

pub fn blend_op_name(op: u8) -> &'static str {
    match op {
        0 => "Add",
        1 => "Sub",
        2 => "RevSub",
        3 => "Min",
        4 => "Max",
        _ => "Add",
    }
}

pub fn topology_name(topology: u8) -> &'static str {
    match topology {
        0 => "Triangles",
        1 => "Lines",
        2 => "LineStrip",
        3 => "Points",
        _ => "Triangles",
    }
}

pub fn format_color_mask(mask: u8) -> String {
    if mask == 0 {
        return "0 (None)".to_string();
    }
    let mut s = String::with_capacity(4);
    if mask & 8 != 0 {
        s.push('R');
    }
    if mask & 4 != 0 {
        s.push('G');
    }
    if mask & 2 != 0 {
        s.push('B');
    }
    if mask & 1 != 0 {
        s.push('A');
    }
    if s.is_empty() {
        format!("0x{mask:02X}")
    } else {
        s
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frame_debugger_step_limit_respects_enabled_and_target_mode() {
        set_enabled(false);
        set_step_limit(5);
        assert_eq!(effective_step_limit_for_frame(true), 0);
        assert_eq!(effective_step_limit_for_frame(false), 0);

        set_enabled(true);
        set_step_limit(7);
        set_target_mode(0);
        assert_eq!(effective_step_limit_for_frame(true), 7);
        assert_eq!(effective_step_limit_for_frame(false), 7);

        set_target_mode(1);
        assert_eq!(effective_step_limit_for_frame(true), 7);
        assert_eq!(effective_step_limit_for_frame(false), 0);

        set_target_mode(2);
        assert_eq!(effective_step_limit_for_frame(true), 0);
        assert_eq!(effective_step_limit_for_frame(false), 7);

        set_enabled(false);
        assert_eq!(step_limit(), 0);
        set_target_mode(0);
    }

    #[test]
    fn frame_debugger_snapshot_publishes_by_view_and_clears() {
        clear_snapshots();
        let scene_snap = FrameDebuggerSnapshot {
            frame_number: 10,
            is_scene_view: true,
            total_draws: 4,
            executed_draws: 2,
            ..Default::default()
        };
        let game_snap = FrameDebuggerSnapshot {
            frame_number: 11,
            is_scene_view: false,
            total_draws: 9,
            executed_draws: 9,
            ..Default::default()
        };
        publish_snapshot(scene_snap.clone());
        publish_snapshot(game_snap.clone());
        assert_eq!(latest_snapshot(Some(true)), Some(scene_snap));
        assert_eq!(latest_snapshot(Some(false)), Some(game_snap.clone()));
        assert_eq!(latest_snapshot(None), Some(game_snap));
        clear_snapshots();
        assert_eq!(latest_snapshot(None), None);
    }
}
