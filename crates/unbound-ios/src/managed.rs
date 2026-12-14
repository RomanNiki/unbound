//! Bridge between `libunbound_ios.a` and the NativeAOT managed host (`libunbound_managed.a`),
//! plus live iOS display metrics, touch snapshots, and `os_log`/`NSLog` routing.
use std::collections::VecDeque;
use std::ffi::{CString, c_char};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

pub use unbound_mobile_runtime::input::{
    CutoutRect as IosCutoutRect, MAX_IOS_CUTOUTS, MAX_IOS_TOUCHES,
    MobileTouchPoint as IosTouchPoint, TouchFrame, compute_ios_safe_area_and_cutouts,
};

/// Blittable device & screen metrics passed from `UnityAppController.mm` to `Unbound.IosHost`.
#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct IosDeviceMetrics {
    pub system_version_utf8: *const c_char,
    pub machine_model_utf8: *const c_char,
    pub vendor_identifier_utf8: *const c_char,
    pub low_power_mode: i32,
    pub ios_app_on_mac: i32,
    pub runs_on_simulator: i32,
    pub screen_width: i32,
    pub screen_height: i32,
    pub screen_dpi: f32,
    pub safe_area_x: f32,
    pub safe_area_y: f32,
    pub safe_area_width: f32,
    pub safe_area_height: f32,
    pub screen_orientation: i32,
    pub cutouts: *const IosCutoutRect,
    pub cutout_count: i32,
}

/// Blittable per-frame screen/power/touch state matching `Unbound.IosHost.IosFrameState`.
#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct IosFrameState {
    pub screen_width: i32,
    pub screen_height: i32,
    pub screen_dpi: f32,
    pub safe_area_x: f32,
    pub safe_area_y: f32,
    pub safe_area_width: f32,
    pub safe_area_height: f32,
    pub screen_orientation: i32,
    pub low_power_mode: i32,
    pub touches: *const IosTouchPoint,
    pub touch_count: i32,
    pub cutouts: *const IosCutoutRect,
    pub cutout_count: i32,
}

pub type ManagedBootFn = unsafe extern "C" fn(
    *const c_char,
    *const c_char,
    *const c_char,
    *const IosDeviceMetrics,
) -> i32;
pub type ManagedTickFn = unsafe extern "C" fn(f64, *const IosFrameState) -> i32;
pub type ManagedSendMessageFn =
    unsafe extern "C" fn(*const c_char, *const c_char, *const c_char) -> i32;
pub type ManagedLifecycleFn = unsafe extern "C" fn(i32, *const c_char);
pub type ManagedShutdownFn = unsafe extern "C" fn();
pub type NativeLogSinkFn = unsafe extern "C" fn(i32, *const c_char);

/// Function pointer table registered by `UnityAppController.mm` when `libunbound_managed.a` is linked.
#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct IosManagedHooks {
    pub boot: Option<ManagedBootFn>,
    pub tick: Option<ManagedTickFn>,
    pub send_message: Option<ManagedSendMessageFn>,
    pub lifecycle: Option<ManagedLifecycleFn>,
    pub shutdown: Option<ManagedShutdownFn>,
}

#[derive(Debug, Clone, Copy)]
struct FrameSnapshot {
    screen_width: i32,
    screen_height: i32,
    screen_dpi: f32,
    screen_scale: f32,
    safe_area_x: f32,
    safe_area_y: f32,
    safe_area_width: f32,
    safe_area_height: f32,
    screen_orientation: i32,
    low_power_mode: i32,
    touches: TouchFrame,
    cutouts: [IosCutoutRect; MAX_IOS_CUTOUTS],
    cutout_count: usize,
}

impl Default for FrameSnapshot {
    fn default() -> Self {
        Self {
            screen_width: 1179,
            screen_height: 2556,
            screen_dpi: 460.0,
            screen_scale: 3.0,
            safe_area_x: 0.0,
            safe_area_y: 0.0,
            safe_area_width: 1179.0,
            safe_area_height: 2556.0,
            screen_orientation: 1, // Portrait
            low_power_mode: 0,
            touches: TouchFrame::default(),
            cutouts: [IosCutoutRect::default(); MAX_IOS_CUTOUTS],
            cutout_count: 0,
        }
    }
}

struct ManagedBridgeState {
    hooks: IosManagedHooks,
    booted: bool,
    native_log_sink: Option<NativeLogSinkFn>,
    snapshot: FrameSnapshot,
    display_version: u64,
    pending_touch_frames: VecDeque<TouchFrame>,
}

const MAX_PENDING_TOUCH_FRAMES: usize = 32;

impl Default for ManagedBridgeState {
    fn default() -> Self {
        Self {
            hooks: IosManagedHooks::default(),
            booted: false,
            native_log_sink: None,
            snapshot: FrameSnapshot::default(),
            display_version: 1,
            pending_touch_frames: VecDeque::with_capacity(MAX_PENDING_TOUCH_FRAMES),
        }
    }
}

static BRIDGE: OnceLock<Mutex<ManagedBridgeState>> = OnceLock::new();
static DISPLAY_VERSION: AtomicU64 = AtomicU64::new(1);

fn bridge() -> &'static Mutex<ManagedBridgeState> {
    BRIDGE.get_or_init(|| Mutex::new(ManagedBridgeState::default()))
}

/// Returns the current iOS display-metrics version without taking a lock.
pub fn display_version() -> u64 {
    DISPLAY_VERSION.load(Ordering::Acquire)
}

/// Registers an Objective-C/iOS `os_log`/`NSLog` sink for native & managed log lines.
pub fn set_native_log_sink(sink: Option<NativeLogSinkFn>) {
    let mut state = bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    state.native_log_sink = sink;
}

/// Emits a line to the registered iOS `os_log`/`NSLog` sink if installed.
pub fn emit_native_log(level: i32, text: &str) {
    let sink = bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .native_log_sink;
    if let Some(cb) = sink
        && let Ok(cstr) = CString::new(text.replace('\0', " "))
    {
        unsafe { cb(level, cstr.as_ptr()) };
    }
}

/// Registers the NativeAOT managed runtime hooks.
pub fn register_hooks(hooks: IosManagedHooks) {
    let mut state = bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    state.hooks = hooks;
}

/// Returns `true` if managed hooks have been registered and booted.
pub fn is_booted() -> bool {
    bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .booted
}

/// Boots the registered NativeAOT managed runtime.
///
/// # Safety
/// Pointer arguments must be valid NUL-terminated UTF-8 strings (or null) and `metrics` must be
/// valid if non-null.
pub unsafe fn boot_managed(
    data_dir: *const c_char,
    docs_dir: *const c_char,
    cache_dir: *const c_char,
    metrics: *const IosDeviceMetrics,
) -> i32 {
    let (boot_fn, resolved_metrics, cutouts_buf) = {
        let mut state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let resolved = if !metrics.is_null() {
            let mut m = unsafe { *metrics };
            if m.screen_width > 0 && m.screen_height > 0 {
                state.snapshot.screen_width = m.screen_width;
                state.snapshot.screen_height = m.screen_height;
            } else {
                m.screen_width = state.snapshot.screen_width;
                m.screen_height = state.snapshot.screen_height;
            }
            if m.screen_dpi > 0.0 {
                state.snapshot.screen_dpi = m.screen_dpi;
            } else {
                m.screen_dpi = state.snapshot.screen_dpi;
            }
            if m.safe_area_width > 0.0 && m.safe_area_height > 0.0 {
                state.snapshot.safe_area_x = m.safe_area_x;
                state.snapshot.safe_area_y = m.safe_area_y;
                state.snapshot.safe_area_width = m.safe_area_width;
                state.snapshot.safe_area_height = m.safe_area_height;
            } else {
                m.safe_area_x = state.snapshot.safe_area_x;
                m.safe_area_y = state.snapshot.safe_area_y;
                m.safe_area_width = state.snapshot.safe_area_width;
                m.safe_area_height = state.snapshot.safe_area_height;
            }
            if m.screen_orientation != 0 {
                state.snapshot.screen_orientation = m.screen_orientation;
            } else {
                m.screen_orientation = state.snapshot.screen_orientation;
            }
            state.snapshot.low_power_mode = m.low_power_mode;
            Some(m)
        } else {
            None
        };
        (
            state.hooks.boot,
            resolved,
            (state.snapshot.cutouts, state.snapshot.cutout_count),
        )
    };

    let Some(boot) = boot_fn else {
        return 0;
    };

    let rc = if let Some(mut resolved) = resolved_metrics {
        let (cutouts, cutout_count) = cutouts_buf;
        if resolved.cutouts.is_null() && resolved.cutout_count == 0 && cutout_count > 0 {
            resolved.cutouts = cutouts.as_ptr();
            resolved.cutout_count = cutout_count as i32;
        }
        unsafe { boot(data_dir, docs_dir, cache_dir, &resolved) }
    } else {
        unsafe { boot(data_dir, docs_dir, cache_dir, std::ptr::null()) }
    };
    if rc == 0 {
        let mut state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        state.booted = true;
    }
    rc
}

/// Updates cached display metrics and cutouts from raw UIKit safe-area insets (in points) using
/// `compute_ios_safe_area_and_cutouts` as the single source of truth.
#[allow(clippy::too_many_arguments)]
pub fn update_display_metrics_from_insets(
    width: i32,
    height: i32,
    scale: f32,
    dpi: f32,
    inset_left_pt: f32,
    inset_top_pt: f32,
    inset_right_pt: f32,
    inset_bottom_pt: f32,
    orientation: i32,
    low_power_mode: i32,
) {
    let w = width.max(1);
    let h = height.max(1);
    let (safe_area, cutouts, cutout_count) = compute_ios_safe_area_and_cutouts(
        w,
        h,
        inset_left_pt,
        inset_top_pt,
        inset_right_pt,
        inset_bottom_pt,
        scale,
        orientation,
    );
    let mut state = bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let next_scale = if scale > 0.0 && scale.is_finite() {
        scale
    } else {
        state.snapshot.screen_scale
    };
    let next_dpi = if dpi > 0.0 && dpi.is_finite() {
        dpi
    } else {
        state.snapshot.screen_dpi
    };
    let display_changed = state.snapshot.screen_width != w
        || state.snapshot.screen_height != h
        || state.snapshot.screen_scale.to_bits() != next_scale.to_bits()
        || state.snapshot.screen_dpi.to_bits() != next_dpi.to_bits()
        || state.snapshot.safe_area_x.to_bits() != safe_area[0].to_bits()
        || state.snapshot.safe_area_y.to_bits() != safe_area[1].to_bits()
        || state.snapshot.safe_area_width.to_bits() != safe_area[2].to_bits()
        || state.snapshot.safe_area_height.to_bits() != safe_area[3].to_bits();
    state.snapshot.screen_width = w;
    state.snapshot.screen_height = h;
    state.snapshot.screen_scale = next_scale;
    state.snapshot.screen_dpi = next_dpi;
    state.snapshot.safe_area_x = safe_area[0];
    state.snapshot.safe_area_y = safe_area[1];
    state.snapshot.safe_area_width = safe_area[2];
    state.snapshot.safe_area_height = safe_area[3];
    if orientation != 0 {
        state.snapshot.screen_orientation = orientation;
    }
    state.snapshot.low_power_mode = low_power_mode;
    state.snapshot.cutouts = cutouts;
    state.snapshot.cutout_count = cutout_count;
    if display_changed {
        state.display_version = state.display_version.wrapping_add(1).max(1);
        DISPLAY_VERSION.store(state.display_version, Ordering::Release);
    }
}

/// Updates cached display metrics from `UnityAppController`.
#[allow(clippy::too_many_arguments)]
pub fn update_display_metrics(
    width: i32,
    height: i32,
    dpi: f32,
    safe_x: f32,
    safe_y: f32,
    safe_w: f32,
    safe_h: f32,
    orientation: i32,
    low_power_mode: i32,
) {
    let mut state = bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut display_changed = false;
    if width > 0 && height > 0 {
        if state.snapshot.screen_width != width || state.snapshot.screen_height != height {
            display_changed = true;
        }
        state.snapshot.screen_width = width;
        state.snapshot.screen_height = height;
    }
    if dpi > 0.0 && dpi.is_finite() {
        if state.snapshot.screen_dpi.to_bits() != dpi.to_bits() {
            display_changed = true;
        }
        state.snapshot.screen_dpi = dpi;
    }
    if safe_x.is_finite()
        && safe_y.is_finite()
        && safe_w.is_finite()
        && safe_h.is_finite()
        && safe_w > 0.0
        && safe_h > 0.0
    {
        if state.snapshot.safe_area_x.to_bits() != safe_x.to_bits()
            || state.snapshot.safe_area_y.to_bits() != safe_y.to_bits()
            || state.snapshot.safe_area_width.to_bits() != safe_w.to_bits()
            || state.snapshot.safe_area_height.to_bits() != safe_h.to_bits()
        {
            display_changed = true;
        }
        state.snapshot.safe_area_x = safe_x;
        state.snapshot.safe_area_y = safe_y;
        state.snapshot.safe_area_width = safe_w;
        state.snapshot.safe_area_height = safe_h;
    }
    if orientation != 0 {
        state.snapshot.screen_orientation = orientation;
    }
    state.snapshot.low_power_mode = low_power_mode;
    if display_changed {
        state.display_version = state.display_version.wrapping_add(1).max(1);
        DISPLAY_VERSION.store(state.display_version, Ordering::Release);
    }
}

/// Handles the `display-info` native RPC for `Screen.currentResolution`, `Screen.resolutions`,
/// `Screen.dpi`, and `Screen.mainWindowDisplayInfo` using live UIKit display metrics.
pub fn handle_display_info(request: &str) -> anyhow::Result<String> {
    let since = if request.trim().is_empty() {
        None
    } else {
        serde_json::from_str::<serde_json::Value>(request)
            .ok()
            .and_then(|v| v.get("since").and_then(serde_json::Value::as_u64))
    };
    let (version, snap) = {
        let state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        (state.display_version, state.snapshot)
    };
    if since == Some(version) {
        return Ok(serde_json::json!({
            "version": version,
            "unchanged": true,
        })
        .to_string());
    }
    let width = snap.screen_width.max(1);
    let height = snap.screen_height.max(1);
    let dpi = if snap.screen_dpi > 0.0 && snap.screen_dpi.is_finite() {
        snap.screen_dpi
    } else {
        326.0
    };
    let scale = if snap.screen_scale > 0.0 && snap.screen_scale.is_finite() {
        snap.screen_scale
    } else {
        (dpi / 160.0).max(1.0)
    };
    let safe_valid = snap.safe_area_x.is_finite()
        && snap.safe_area_y.is_finite()
        && snap.safe_area_width.is_finite()
        && snap.safe_area_height.is_finite()
        && snap.safe_area_width > 0.0
        && snap.safe_area_height > 0.0;
    let (work_x, work_y, work_w, work_h) = if safe_valid {
        let wx = (snap.safe_area_x.round() as i32).clamp(0, width - 1);
        let wy = (snap.safe_area_y.round() as i32).clamp(0, height - 1);
        let ww = (snap.safe_area_width.round() as i32).clamp(1, width - wx);
        let wh = (snap.safe_area_height.round() as i32).clamp(1, height - wy);
        (wx, wy, ww, wh)
    } else {
        (0, 0, width, height)
    };
    let rate = serde_json::json!({ "numerator": 60u32, "denominator": 1u32 });
    Ok(serde_json::json!({
        "version": version,
        "available": true,
        "id": 0u64,
        "dpi": dpi,
        "infoRefreshRate": &rate,
        "workArea": [work_x, work_y, work_w, work_h],
        "name": "iOS Display",
        "width": width,
        "height": height,
        "refreshRate": &rate,
        "scaleFactor": scale,
        "modes": [{
            "width": width,
            "height": height,
            "refreshRate": &rate,
        }],
    })
    .to_string())
}

#[cfg(test)]
pub(crate) static TEST_LOCK: Mutex<()> = Mutex::new(());

/// Queues or updates the active touches snapshot without heap allocations.
///
/// If UIKit delivers both `Began` (0) and `Ended`/`Canceled` (3/4) before the next `CADisplayLink`
/// tick (common for fast taps), both snapshots are queued in order so Unity's `EventSystem` always
/// observes `TouchPhase.Began` on one frame and `TouchPhase.Ended` on the next frame.
/// Coalesced intermediate `Moved`/`Stationary` snapshots accumulate `delta_x`/`delta_y` per
/// `finger_id` without ever overwriting an edge snapshot (`Began`/`Ended`/`Canceled`).
pub fn set_touches(touches: &[IosTouchPoint]) {
    let mut state = bridge()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let incoming = TouchFrame::from_slice(touches);
    let has_edge = |list: &[IosTouchPoint]| {
        list.iter()
            .any(|t| t.phase == 0 || t.phase == 3 || t.phase == 4)
    };
    let incoming_has_edge = has_edge(incoming.as_slice());
    let can_coalesce = state
        .pending_touch_frames
        .back()
        .is_some_and(|last| !has_edge(last.as_slice()) && !incoming_has_edge);
    if can_coalesce && let Some(last) = state.pending_touch_frames.back_mut() {
        let mut merged = incoming;
        for pt in &mut merged.points[..merged.count] {
            if let Some(prev) = last.as_slice().iter().find(|p| p.finger_id == pt.finger_id) {
                pt.delta_x += prev.delta_x;
                pt.delta_y += prev.delta_y;
                pt.delta_time += prev.delta_time;
                if pt.phase == 2 && (pt.delta_x != 0.0 || pt.delta_y != 0.0) {
                    pt.phase = 1;
                }
            }
        }
        *last = merged;
        return;
    }

    if state.pending_touch_frames.len() >= MAX_PENDING_TOUCH_FRAMES {
        // Evict the oldest non-edge intermediate frame first so Began/Ended/Canceled transitions
        // are never overwritten or dropped under burst input during a slow frame.
        if let Some(idx) = state
            .pending_touch_frames
            .iter()
            .position(|f| !has_edge(f.as_slice()))
        {
            state.pending_touch_frames.remove(idx);
        } else {
            state.pending_touch_frames.pop_front();
        }
    }
    state.pending_touch_frames.push_back(incoming);
}

/// Advances the managed runtime by one frame (`Start`, `FixedUpdate`, `Update`, `Coroutines`, `LateUpdate`).
pub fn tick_managed(delta_time: f64) -> i32 {
    let (tick_fn, mut snapshot) = {
        let mut state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if !state.booted {
            return 0;
        }
        let tick = state.hooks.tick;
        if let Some(next_touches) = state.pending_touch_frames.pop_front() {
            state.snapshot.touches = next_touches;
        }
        let snap = state.snapshot;
        // Ended (3) and Canceled (4) touches live for a single frame in Unity; Began (0) / Moved (1)
        // transition to Stationary (2) with zero delta on subsequent frames until UIKit sends an update.
        let mut write = 0usize;
        let count = state.snapshot.touches.count;
        for read in 0..count {
            let mut t = state.snapshot.touches.points[read];
            if t.phase == 3 || t.phase == 4 {
                continue;
            }
            if t.phase == 0 || t.phase == 1 {
                t.phase = 2;
                t.delta_x = 0.0;
                t.delta_y = 0.0;
            }
            state.snapshot.touches.points[write] = t;
            write += 1;
        }
        state.snapshot.touches.count = write;
        (tick, snap)
    };

    let Some(tick) = tick_fn else {
        return 0;
    };

    let dt_f32 = if delta_time > 0.0 && delta_time.is_finite() {
        delta_time as f32
    } else {
        1.0 / 60.0
    };
    for t in &mut snapshot.touches.points[..snapshot.touches.count] {
        if t.delta_time <= 0.0 || !t.delta_time.is_finite() {
            t.delta_time = dt_f32;
        }
    }

    let frame = IosFrameState {
        screen_width: snapshot.screen_width,
        screen_height: snapshot.screen_height,
        screen_dpi: snapshot.screen_dpi,
        safe_area_x: snapshot.safe_area_x,
        safe_area_y: snapshot.safe_area_y,
        safe_area_width: snapshot.safe_area_width,
        safe_area_height: snapshot.safe_area_height,
        screen_orientation: snapshot.screen_orientation,
        low_power_mode: snapshot.low_power_mode,
        touches: if snapshot.touches.count == 0 {
            std::ptr::null()
        } else {
            snapshot.touches.points.as_ptr()
        },
        touch_count: snapshot.touches.count as i32,
        cutouts: if snapshot.cutout_count == 0 {
            std::ptr::null()
        } else {
            snapshot.cutouts.as_ptr()
        },
        cutout_count: snapshot.cutout_count as i32,
    };

    unsafe { tick(delta_time, &frame) }
}

/// Dispatches a `UnitySendMessage(obj, method, msg)` item into the managed runtime.
pub fn dispatch_send_message(obj: &str, method: &str, msg: &str) -> bool {
    let send_fn = {
        let state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if !state.booted {
            return false;
        }
        state.hooks.send_message
    };
    let Some(cb) = send_fn else {
        return false;
    };
    if let (Ok(c_obj), Ok(c_method), Ok(c_msg)) =
        (CString::new(obj), CString::new(method), CString::new(msg))
    {
        unsafe { cb(c_obj.as_ptr(), c_method.as_ptr(), c_msg.as_ptr()) != 0 }
    } else {
        false
    }
}

/// Forwards a `UIApplicationDelegate` lifecycle event into the managed runtime.
pub fn dispatch_lifecycle(code: i32, payload: Option<&str>) {
    let lifecycle_fn = {
        let state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if !state.booted {
            return;
        }
        state.hooks.lifecycle
    };
    let Some(cb) = lifecycle_fn else {
        return;
    };
    match payload.and_then(|s| CString::new(s).ok()) {
        Some(cstr) => unsafe { cb(code, cstr.as_ptr()) },
        None => unsafe { cb(code, std::ptr::null()) },
    }
}

/// Shuts down the managed runtime (`OnApplicationQuit`).
pub fn shutdown_managed() {
    let shutdown_fn = {
        let mut state = bridge()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if !state.booted {
            return;
        }
        state.booted = false;
        state.pending_touch_frames.clear();
        state.snapshot.touches.count = 0;
        state.hooks.shutdown
    };
    if let Some(cb) = shutdown_fn {
        unsafe { cb() };
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CStr;
    use std::sync::atomic::{AtomicI32, Ordering};

    static BOOT_CALLS: AtomicI32 = AtomicI32::new(0);
    static TICK_CALLS: AtomicI32 = AtomicI32::new(0);
    static MSG_CALLS: AtomicI32 = AtomicI32::new(0);
    static SHUTDOWN_CALLS: AtomicI32 = AtomicI32::new(0);

    unsafe extern "C" fn fake_boot(
        _data: *const c_char,
        _docs: *const c_char,
        _cache: *const c_char,
        _metrics: *const IosDeviceMetrics,
    ) -> i32 {
        BOOT_CALLS.fetch_add(1, Ordering::SeqCst);
        0
    }

    unsafe extern "C" fn fake_tick(_dt: f64, frame: *const IosFrameState) -> i32 {
        let f = unsafe { &*frame };
        assert_eq!(f.screen_width, 1179);
        assert_eq!(f.touch_count, 1);
        TICK_CALLS.fetch_add(1, Ordering::SeqCst);
        0
    }

    unsafe extern "C" fn fake_send(
        obj: *const c_char,
        method: *const c_char,
        msg: *const c_char,
    ) -> i32 {
        let o = unsafe { CStr::from_ptr(obj) }.to_str().unwrap();
        let m = unsafe { CStr::from_ptr(method) }.to_str().unwrap();
        let p = unsafe { CStr::from_ptr(msg) }.to_str().unwrap();
        assert_eq!(o, "Bootstrap");
        assert_eq!(m, "OnNativeCallback");
        assert_eq!(p, "ok_from_objc");
        MSG_CALLS.fetch_add(1, Ordering::SeqCst);
        1
    }

    unsafe extern "C" fn fake_shutdown() {
        SHUTDOWN_CALLS.fetch_add(1, Ordering::SeqCst);
    }

    #[test]
    fn managed_hooks_boot_tick_send_and_shutdown() {
        let _guard = TEST_LOCK.lock().unwrap();
        BOOT_CALLS.store(0, Ordering::SeqCst);
        TICK_CALLS.store(0, Ordering::SeqCst);
        MSG_CALLS.store(0, Ordering::SeqCst);
        SHUTDOWN_CALLS.store(0, Ordering::SeqCst);

        register_hooks(IosManagedHooks {
            boot: Some(fake_boot),
            tick: Some(fake_tick),
            send_message: Some(fake_send),
            lifecycle: None,
            shutdown: Some(fake_shutdown),
        });
        unsafe {
            assert_eq!(
                boot_managed(
                    c"/tmp/Data".as_ptr(),
                    c"/tmp/Docs".as_ptr(),
                    c"/tmp/Cache".as_ptr(),
                    std::ptr::null(),
                ),
                0
            );
        }
        assert!(is_booted());
        update_display_metrics(1179, 2556, 460.0, 0.0, 102.0, 1179.0, 2277.0, 1, 0);
        set_touches(&[IosTouchPoint {
            finger_id: 1,
            pos_x: 100.0,
            pos_y: 200.0,
            phase: 3, // Ended: delivered once, then cleared.
            ..Default::default()
        }]);
        assert_eq!(tick_managed(1.0 / 60.0), 0);
        assert!(dispatch_send_message(
            "Bootstrap",
            "OnNativeCallback",
            "ok_from_objc"
        ));
        shutdown_managed();
        assert!(!is_booted());
        assert_eq!(BOOT_CALLS.load(Ordering::SeqCst), 1);
        assert_eq!(TICK_CALLS.load(Ordering::SeqCst), 1);
        assert_eq!(MSG_CALLS.load(Ordering::SeqCst), 1);
        assert_eq!(SHUTDOWN_CALLS.load(Ordering::SeqCst), 1);
    }

    static OBSERVED_PHASES: Mutex<Vec<i32>> = Mutex::new(Vec::new());

    unsafe extern "C" fn record_touch_phase_tick(_dt: f64, frame: *const IosFrameState) -> i32 {
        let f = unsafe { &*frame };
        let mut phases = OBSERVED_PHASES.lock().unwrap();
        if f.touch_count == 0 {
            phases.push(-1);
        } else {
            let slice = unsafe { std::slice::from_raw_parts(f.touches, f.touch_count as usize) };
            phases.push(slice[0].phase);
        }
        0
    }

    #[test]
    fn quick_tap_preserves_began_and_ended_across_consecutive_ticks() {
        let _guard = TEST_LOCK.lock().unwrap();
        OBSERVED_PHASES.lock().unwrap().clear();

        register_hooks(IosManagedHooks {
            boot: Some(fake_boot),
            tick: Some(record_touch_phase_tick),
            send_message: None,
            lifecycle: None,
            shutdown: Some(fake_shutdown),
        });
        unsafe {
            assert_eq!(
                boot_managed(
                    c"/tmp/Data".as_ptr(),
                    c"/tmp/Docs".as_ptr(),
                    c"/tmp/Cache".as_ptr(),
                    std::ptr::null(),
                ),
                0
            );
        }

        // Simulate a fast UIKit tap where touchesBegan (0) and touchesEnded (3) arrive
        // before the next CADisplayLink frame tick.
        set_touches(&[IosTouchPoint {
            finger_id: 7,
            pos_x: 320.0,
            pos_y: 480.0,
            phase: 0, // Began
            ..Default::default()
        }]);
        set_touches(&[IosTouchPoint {
            finger_id: 7,
            pos_x: 320.0,
            pos_y: 480.0,
            phase: 3, // Ended
            ..Default::default()
        }]);

        assert_eq!(tick_managed(1.0 / 60.0), 0);
        assert_eq!(tick_managed(1.0 / 60.0), 0);
        assert_eq!(tick_managed(1.0 / 60.0), 0);

        let phases = OBSERVED_PHASES.lock().unwrap().clone();
        assert_eq!(phases, vec![0, 3, -1]);

        shutdown_managed();
    }

    #[test]
    fn ios_safe_area_and_cutouts_dynamic_island_and_non_notched_control() {
        // iPhone 16 portrait: 1179x2556 @3x, Dynamic Island top=59pt (177px), home indicator bottom=34pt (102px).
        let (safe, cutouts, count) =
            compute_ios_safe_area_and_cutouts(1179, 2556, 0.0, 59.0, 0.0, 34.0, 3.0, 1);
        assert_eq!(safe, [0.0, 102.0, 1179.0, 2556.0 - 177.0 - 102.0]);
        assert_eq!(count, 1);
        assert_eq!(
            cutouts[0],
            IosCutoutRect {
                x: 0.0,
                y: 2556.0 - 177.0,
                width: 1179.0,
                height: 177.0,
            }
        );

        // iPhone 16 LandscapeLeft (Unity=3, UIInterfaceOrientationLandscapeRight): UIKit reports
        // symmetrical left=59pt and right=59pt, but the physical Dynamic Island is on the left edge only.
        let (safe_ll, cutouts_ll, count_ll) =
            compute_ios_safe_area_and_cutouts(2556, 1179, 59.0, 0.0, 59.0, 21.0, 3.0, 3);
        assert_eq!(safe_ll, [177.0, 63.0, 2556.0 - 354.0, 1179.0 - 63.0]);
        assert_eq!(count_ll, 1);
        assert_eq!(
            cutouts_ll[0],
            IosCutoutRect {
                x: 0.0,
                y: 0.0,
                width: 177.0,
                height: 1179.0,
            }
        );

        // iPhone 16 LandscapeRight (Unity=4, UIInterfaceOrientationLandscapeLeft): physical sensor housing on right only.
        let (safe_lr, cutouts_lr, count_lr) =
            compute_ios_safe_area_and_cutouts(2556, 1179, 59.0, 0.0, 59.0, 21.0, 3.0, 4);
        assert_eq!(safe_lr, [177.0, 63.0, 2556.0 - 354.0, 1179.0 - 63.0]);
        assert_eq!(count_lr, 1);
        assert_eq!(
            cutouts_lr[0],
            IosCutoutRect {
                x: 2556.0 - 177.0,
                y: 0.0,
                width: 177.0,
                height: 1179.0,
            }
        );

        // Control: non-notched iPad/iPhone SE (top=20pt status bar only) -> 0 cutouts.
        let (safe_pad, _, count_pad) =
            compute_ios_safe_area_and_cutouts(1640, 2360, 0.0, 20.0, 0.0, 0.0, 2.0, 1);
        assert_eq!(safe_pad, [0.0, 0.0, 1640.0, 2320.0]);
        assert_eq!(count_pad, 0);

        // Edge case: NaN/negative insets & zero scale clamp cleanly without NaN.
        let (safe_nan, _, count_nan) =
            compute_ios_safe_area_and_cutouts(1179, 2556, f32::NAN, -10.0, 0.0, f32::NAN, 0.0, 1);
        assert_eq!(safe_nan, [0.0, 0.0, 1179.0, 2556.0]);
        assert_eq!(count_nan, 0);
    }

    static OBSERVED_DELTA_AND_CUTOUTS: Mutex<(f32, f32, f32, i32)> = Mutex::new((0.0, 0.0, 0.0, 0));

    unsafe extern "C" fn record_delta_and_cutouts(_dt: f64, frame: *const IosFrameState) -> i32 {
        let f = unsafe { &*frame };
        let (dx, dy, dt) = if f.touch_count > 0 {
            let slice = unsafe { std::slice::from_raw_parts(f.touches, f.touch_count as usize) };
            (slice[0].delta_x, slice[0].delta_y, slice[0].delta_time)
        } else {
            (0.0, 0.0, 0.0)
        };
        *OBSERVED_DELTA_AND_CUTOUTS.lock().unwrap() = (dx, dy, dt, f.cutout_count);
        0
    }

    #[test]
    fn ios_coalesced_moves_accumulate_delta_and_deliver_cutouts() {
        let _guard = TEST_LOCK.lock().unwrap();
        register_hooks(IosManagedHooks {
            boot: Some(fake_boot),
            tick: Some(record_delta_and_cutouts),
            send_message: None,
            lifecycle: None,
            shutdown: Some(fake_shutdown),
        });
        update_display_metrics_from_insets(1179, 2556, 3.0, 460.0, 0.0, 59.0, 0.0, 34.0, 1, 0);
        unsafe {
            assert_eq!(
                boot_managed(
                    c"/tmp/Data".as_ptr(),
                    c"/tmp/Docs".as_ptr(),
                    c"/tmp/Cache".as_ptr(),
                    std::ptr::null(),
                ),
                0
            );
        }
        // Two Moved snapshots between ticks must accumulate deltas and delta_time.
        set_touches(&[IosTouchPoint {
            finger_id: 0,
            pos_x: 110.0,
            pos_y: 205.0,
            raw_pos_x: 100.0,
            raw_pos_y: 200.0,
            delta_x: 10.0,
            delta_y: 5.0,
            delta_time: 0.008,
            phase: 1,
            ..Default::default()
        }]);
        set_touches(&[IosTouchPoint {
            finger_id: 0,
            pos_x: 125.0,
            pos_y: 220.0,
            raw_pos_x: 100.0,
            raw_pos_y: 200.0,
            delta_x: 15.0,
            delta_y: 15.0,
            delta_time: 0.009,
            phase: 1,
            ..Default::default()
        }]);

        assert_eq!(tick_managed(1.0 / 60.0), 0);
        let (dx, dy, dt, cutouts) = *OBSERVED_DELTA_AND_CUTOUTS.lock().unwrap();
        assert_eq!((dx, dy, cutouts), (25.0, 20.0, 1));
        assert!((dt - 0.017).abs() < 1e-5);

        update_display_metrics_from_insets(1179, 2556, 3.0, 460.0, 0.0, 0.0, 0.0, 0.0, 1, 0);
        shutdown_managed();
    }

    #[test]
    fn burst_taps_beyond_eight_snapshots_never_overwrite_began_or_ended_edges() {
        let _guard = TEST_LOCK.lock().unwrap();
        OBSERVED_PHASES.lock().unwrap().clear();

        register_hooks(IosManagedHooks {
            boot: Some(fake_boot),
            tick: Some(record_touch_phase_tick),
            send_message: None,
            lifecycle: None,
            shutdown: Some(fake_shutdown),
        });
        unsafe {
            assert_eq!(
                boot_managed(
                    c"/tmp/Data".as_ptr(),
                    c"/tmp/Docs".as_ptr(),
                    c"/tmp/Cache".as_ptr(),
                    std::ptr::null(),
                ),
                0
            );
        }

        // Push 6 quick taps (12 edge snapshots: Began/Ended pairs) before any CADisplayLink tick.
        // Previously the queue capped at 8 and overwrote the trailing edge frame, dropping taps.
        for tap in 0..6 {
            let x = 100.0 + tap as f32 * 50.0;
            set_touches(&[IosTouchPoint {
                finger_id: tap,
                pos_x: x,
                pos_y: 400.0,
                raw_pos_x: x,
                raw_pos_y: 400.0,
                phase: 0, // Began
                ..Default::default()
            }]);
            set_touches(&[IosTouchPoint {
                finger_id: tap,
                pos_x: x,
                pos_y: 400.0,
                raw_pos_x: x,
                raw_pos_y: 400.0,
                phase: 3, // Ended
                ..Default::default()
            }]);
        }

        for _ in 0..13 {
            assert_eq!(tick_managed(1.0 / 60.0), 0);
        }

        let phases = OBSERVED_PHASES.lock().unwrap().clone();
        assert_eq!(phases, vec![0, 3, 0, 3, 0, 3, 0, 3, 0, 3, 0, 3, -1]);

        shutdown_managed();
    }

    #[test]
    fn display_info_rpc_reports_live_metrics_and_supports_since_caching() {
        let _guard = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        update_display_metrics_from_insets(2556, 1179, 3.0, 460.0, 59.0, 0.0, 59.0, 21.0, 3, 0);

        let initial: serde_json::Value =
            serde_json::from_str(&handle_display_info("{}").unwrap()).unwrap();
        assert_eq!(initial["available"], true);
        assert_eq!(initial["width"], 2556);
        assert_eq!(initial["height"], 1179);
        assert_eq!(initial["dpi"], 460.0);
        assert_eq!(initial["scaleFactor"], 3.0);
        assert_eq!(initial["modes"][0]["width"], 2556);
        assert_eq!(initial["modes"][0]["height"], 1179);
        let ver = initial["version"].as_u64().unwrap();
        assert!(ver >= 1);
        assert_eq!(display_version(), ver);

        // Identical display metrics must not bump version.
        update_display_metrics_from_insets(2556, 1179, 3.0, 460.0, 59.0, 0.0, 59.0, 21.0, 3, 0);
        assert_eq!(display_version(), ver);

        let cached: serde_json::Value =
            serde_json::from_str(&handle_display_info(&format!(r#"{{"since":{ver}}}"#)).unwrap())
                .unwrap();
        assert_eq!(cached["unchanged"], true);
        assert_eq!(cached["version"], ver);

        // Non-finite inputs must be ignored without corrupting snapshot or bumping version.
        update_display_metrics(
            2556,
            1179,
            f32::INFINITY,
            f32::NAN,
            -10.0,
            f32::INFINITY,
            100.0,
            3,
            0,
        );
        assert_eq!(display_version(), ver);

        // Sub-pixel / negative safe area must clamp cleanly to non-negative origin and >= 1 size.
        update_display_metrics(1179, 2556, 460.0, -5.0, -2.0, 0.25, 0.25, 1, 0);
        let clamped: serde_json::Value =
            serde_json::from_str(&handle_display_info(&format!(r#"{{"since":{ver}}}"#)).unwrap())
                .unwrap();
        assert_eq!(clamped["available"], true);
        assert_eq!(clamped["width"], 1179);
        assert_eq!(clamped["height"], 2556);
        assert_eq!(clamped["workArea"], serde_json::json!([0, 0, 1, 1]));
        let ver2 = clamped["version"].as_u64().unwrap();
        assert_ne!(ver2, ver);
        assert_eq!(display_version(), ver2);
    }
}
