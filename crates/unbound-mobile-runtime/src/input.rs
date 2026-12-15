//! Shared mobile input queues (multi-touch, hardware keys), target frame rate, display cutout
//! and `Screen.safeArea` coordinate transforms for Android and iOS.

use std::sync::atomic::{AtomicBool, AtomicI32, AtomicUsize, Ordering};
use std::sync::{Mutex, OnceLock};

pub const MAX_IOS_TOUCHES: usize = 16;
pub const MAX_IOS_CUTOUTS: usize = 4;
pub const MAX_ANDROID_CUTOUTS: usize = 8;

/// A display cutout rectangle in Unity bottom-left pixel coordinates.
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct CutoutRect {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

/// Blittable touch event matching Android's `AndroidTouchEvent` C-ABI layout.
/// `phase`: 0=Began, 1=Moved, 2=Stationary, 3=Ended, 4=Canceled (`UnityEngine.TouchPhase`).
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct MobileTouchEvent {
    pub finger_id: i32,
    pub phase: i32,
    pub x: f32,
    pub y: f32,
}

/// Blittable full touch point matching iOS's `IosTouchPoint` C-ABI layout.
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct MobileTouchPoint {
    pub finger_id: i32,
    pub pos_x: f32,
    pub pos_y: f32,
    pub raw_pos_x: f32,
    pub raw_pos_y: f32,
    pub delta_x: f32,
    pub delta_y: f32,
    pub delta_time: f32,
    pub tap_count: i32,
    pub phase: i32,
    pub pressure: f32,
    pub max_pressure: f32,
    pub radius: f32,
    pub radius_variance: f32,
    pub touch_type: i32,
}

/// Fixed-capacity snapshot of active touch points for a single frame (zero heap allocation).
#[derive(Debug, Clone, Copy)]
pub struct TouchFrame {
    pub points: [MobileTouchPoint; MAX_IOS_TOUCHES],
    pub count: usize,
}

impl Default for TouchFrame {
    fn default() -> Self {
        Self {
            points: [MobileTouchPoint::default(); MAX_IOS_TOUCHES],
            count: 0,
        }
    }
}

impl TouchFrame {
    pub fn from_slice(touches: &[MobileTouchPoint]) -> Self {
        let mut frame = Self::default();
        let n = touches.len().min(MAX_IOS_TOUCHES);
        frame.points[..n].copy_from_slice(&touches[..n]);
        frame.count = n;
        frame
    }

    pub fn as_slice(&self) -> &[MobileTouchPoint] {
        &self.points[..self.count]
    }
}

/// Blittable hardware key event (`key_code` matches `UnityEngine.KeyCode`).
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct MobileKeyEvent {
    pub key_code: i32,
    pub pressed: i32,
}

static TOUCH_QUEUE: OnceLock<Mutex<Vec<MobileTouchEvent>>> = OnceLock::new();
static KEY_QUEUE: OnceLock<Mutex<Vec<MobileKeyEvent>>> = OnceLock::new();
static TOUCH_PENDING: AtomicUsize = AtomicUsize::new(0);
static KEY_PENDING: AtomicUsize = AtomicUsize::new(0);
static TARGET_FRAME_RATE: AtomicI32 = AtomicI32::new(-1);
static BACK_BUTTON_LEAVES_APP: AtomicBool = AtomicBool::new(false);

fn touch_queue() -> &'static Mutex<Vec<MobileTouchEvent>> {
    TOUCH_QUEUE.get_or_init(|| Mutex::new(Vec::with_capacity(16)))
}

fn key_queue() -> &'static Mutex<Vec<MobileKeyEvent>> {
    KEY_QUEUE.get_or_init(|| Mutex::new(Vec::with_capacity(16)))
}

pub fn push_touch_event(finger_id: i32, phase: i32, x: f32, y: f32) {
    if let Ok(mut q) = touch_queue().lock() {
        q.push(MobileTouchEvent {
            finger_id,
            phase,
            x,
            y,
        });
        TOUCH_PENDING.store(q.len(), Ordering::Release);
    }
}

/// Drains up to `out.len()` queued touch events into `out`, returning the count written.
pub fn poll_touch_events(out: &mut [MobileTouchEvent]) -> usize {
    if out.is_empty() || TOUCH_PENDING.load(Ordering::Acquire) == 0 {
        return 0;
    }
    let Ok(mut q) = touch_queue().lock() else {
        return 0;
    };
    let n = q.len().min(out.len());
    if n > 0 {
        out[..n].copy_from_slice(&q[..n]);
        q.drain(..n);
    }
    TOUCH_PENDING.store(q.len(), Ordering::Release);
    n
}

pub fn push_key_event(key_code: i32, pressed: bool) {
    if key_code <= 0 {
        return;
    }
    if let Ok(mut q) = key_queue().lock() {
        q.push(MobileKeyEvent {
            key_code,
            pressed: i32::from(pressed),
        });
        KEY_PENDING.store(q.len(), Ordering::Release);
    }
}

/// Drains up to `out.len()` queued hardware key events into `out`, returning the count written.
pub fn poll_key_events(out: &mut [MobileKeyEvent]) -> usize {
    if out.is_empty() || KEY_PENDING.load(Ordering::Acquire) == 0 {
        return 0;
    }
    let Ok(mut q) = key_queue().lock() else {
        return 0;
    };
    let n = q.len().min(out.len());
    if n > 0 {
        out[..n].copy_from_slice(&q[..n]);
        q.drain(..n);
    }
    KEY_PENDING.store(q.len(), Ordering::Release);
    n
}

/// Default mobile frame rate (FPS) when `Application.targetFrameRate <= 0` (including the
/// default `-1`), matching Unity 6000.0's documented 30 FPS default on iOS and Android.
pub const MOBILE_DEFAULT_TARGET_FRAME_RATE: i32 = 30;

pub fn target_frame_rate() -> i32 {
    TARGET_FRAME_RATE.load(Ordering::Relaxed)
}

pub fn set_target_frame_rate(fps: i32) {
    TARGET_FRAME_RATE.store(fps, Ordering::Relaxed);
}

/// Resolves the effective mobile pacing target FPS from `Application.targetFrameRate`.
///
/// Per Unity 6000.0 Scripting API (`Application.targetFrameRate` on iOS and Android),
/// `-1` (and any non-positive value) paces at 30 FPS by default; positive values request
/// that explicit rate (capped to display refresh by the platform).
pub fn effective_mobile_target_frame_rate(requested_fps: i32) -> i32 {
    if requested_fps > 0 {
        requested_fps
    } else {
        MOBILE_DEFAULT_TARGET_FRAME_RATE
    }
}

/// Returns the current effective mobile pacing target FPS (resolving `<= 0` to `30`).
pub fn effective_target_frame_rate() -> i32 {
    effective_mobile_target_frame_rate(target_frame_rate())
}

pub fn back_button_leaves_app() -> bool {
    BACK_BUTTON_LEAVES_APP.load(Ordering::Relaxed)
}

pub fn set_back_button_leaves_app(leaves: bool) {
    BACK_BUTTON_LEAVES_APP.store(leaves, Ordering::Relaxed);
}

/// Converts Android top-left pixel insets `(left, top, right, bottom)` and top-left display cutout
/// bounding rects `(left, top, right, bottom)` into Unity bottom-left screen pixel coordinates.
pub fn compute_android_safe_area_and_cutouts(
    screen_w: i32,
    screen_h: i32,
    inset_left: i32,
    inset_top: i32,
    inset_right: i32,
    inset_bottom: i32,
    raw_cutouts_ltrb: &[[i32; 4]],
) -> ([f32; 4], [CutoutRect; MAX_ANDROID_CUTOUTS], usize) {
    let w = screen_w.max(1);
    let h = screen_h.max(1);
    let left = inset_left.clamp(0, w);
    let right = inset_right.clamp(0, w);
    let top = inset_top.clamp(0, h);
    let bottom = inset_bottom.clamp(0, h);
    let safe_w = w.saturating_sub(left).saturating_sub(right);
    let safe_h = h.saturating_sub(top).saturating_sub(bottom);
    let safe_area = if safe_w > 0 && safe_h > 0 {
        [left as f32, bottom as f32, safe_w as f32, safe_h as f32]
    } else {
        [0.0, 0.0, w as f32, h as f32]
    };

    let mut cutouts = [CutoutRect::default(); MAX_ANDROID_CUTOUTS];
    let mut count = 0usize;
    for &[cl, ct, cr, cb] in raw_cutouts_ltrb {
        if count >= MAX_ANDROID_CUTOUTS {
            break;
        }
        let l = cl.clamp(0, w);
        let r = cr.clamp(0, w);
        let t = ct.clamp(0, h);
        let b = cb.clamp(0, h);
        if r > l && b > t {
            cutouts[count] = CutoutRect {
                x: l as f32,
                y: (h - b) as f32,
                width: (r - l) as f32,
                height: (b - t) as f32,
            };
            count += 1;
        }
    }
    (safe_area, cutouts, count)
}

/// Converts UIKit safe-area insets (in points, top-left origin) scaled by `nativeScale` into Unity
/// bottom-left pixel `safeArea` `[x, y, width, height]` and hardware sensor-housing `cutouts`.
#[allow(clippy::too_many_arguments)]
pub fn compute_ios_safe_area_and_cutouts(
    screen_w: i32,
    screen_h: i32,
    inset_left_pt: f32,
    inset_top_pt: f32,
    inset_right_pt: f32,
    inset_bottom_pt: f32,
    scale: f32,
    screen_orientation: i32,
) -> ([f32; 4], [CutoutRect; MAX_IOS_CUTOUTS], usize) {
    let w = screen_w.max(1) as f32;
    let h = screen_h.max(1) as f32;
    let s = if scale > 0.0 && scale.is_finite() {
        scale
    } else {
        1.0
    };
    let clean_pt = |v: f32| if v.is_finite() { v.max(0.0) } else { 0.0 };
    let left_pt = clean_pt(inset_left_pt);
    let top_pt = clean_pt(inset_top_pt);
    let right_pt = clean_pt(inset_right_pt);
    let bottom_pt = clean_pt(inset_bottom_pt);

    let left_px = (left_pt * s).clamp(0.0, w);
    let right_px = (right_pt * s).clamp(0.0, w);
    let top_px = (top_pt * s).clamp(0.0, h);
    let bottom_px = (bottom_pt * s).clamp(0.0, h);
    let safe_w = (w - left_px - right_px).max(0.0);
    let safe_h = (h - top_px - bottom_px).max(0.0);
    let safe_area = if safe_w > 0.0 && safe_h > 0.0 {
        [left_px, bottom_px, safe_w, safe_h]
    } else {
        [0.0, 0.0, w, h]
    };

    const CUTOUT_THRESHOLD_PT: f32 = 44.0;
    let mut cutouts = [CutoutRect::default(); MAX_IOS_CUTOUTS];
    let mut count = 0usize;
    match screen_orientation {
        1 => {
            if top_pt >= CUTOUT_THRESHOLD_PT && top_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: 0.0,
                    y: (h - top_px).max(0.0),
                    width: w,
                    height: top_px,
                };
                count += 1;
            }
        }
        2 => {
            if bottom_pt >= CUTOUT_THRESHOLD_PT && bottom_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: 0.0,
                    y: 0.0,
                    width: w,
                    height: bottom_px,
                };
                count += 1;
            }
        }
        3 => {
            if left_pt >= CUTOUT_THRESHOLD_PT && left_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: 0.0,
                    y: 0.0,
                    width: left_px,
                    height: h,
                };
                count += 1;
            }
        }
        4 => {
            if right_pt >= CUTOUT_THRESHOLD_PT && right_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: (w - right_px).max(0.0),
                    y: 0.0,
                    width: right_px,
                    height: h,
                };
                count += 1;
            }
        }
        _ => {
            if top_pt >= CUTOUT_THRESHOLD_PT && top_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: 0.0,
                    y: (h - top_px).max(0.0),
                    width: w,
                    height: top_px,
                };
                count += 1;
            } else if left_pt >= CUTOUT_THRESHOLD_PT && left_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: 0.0,
                    y: 0.0,
                    width: left_px,
                    height: h,
                };
                count += 1;
            } else if right_pt >= CUTOUT_THRESHOLD_PT && right_px > 0.0 {
                cutouts[count] = CutoutRect {
                    x: (w - right_px).max(0.0),
                    y: 0.0,
                    width: right_px,
                    height: h,
                };
                count += 1;
            }
        }
    }
    (safe_area, cutouts, count)
}

/// Converts a top-left logical point `(logical_x, logical_y)` inside a view with bounds
/// `(view_origin_x, view_origin_y, view_w_pt, view_h_pt)` into Unity bottom-left physical pixel
/// coordinates for a drawable of size `(drawable_w_px, drawable_h_px)`.
///
/// When both view bounds and drawable size are valid, scales linearly by
/// `(drawable_w_px / view_w_pt, drawable_h_px / view_h_pt)` so touch positions stay exact across
/// 1x, 2x, 3x, and fractional Retina `nativeScale` factors (or scaled drawables); otherwise falls
/// back to `fallback_scale`.
#[allow(clippy::too_many_arguments)]
pub fn logical_point_to_unity_pixels(
    logical_x: f32,
    logical_y: f32,
    view_origin_x: f32,
    view_origin_y: f32,
    view_w_pt: f32,
    view_h_pt: f32,
    drawable_w_px: f32,
    drawable_h_px: f32,
    fallback_scale: f32,
) -> (f32, f32) {
    let lx = if logical_x.is_finite() {
        logical_x
    } else {
        0.0
    };
    let ly = if logical_y.is_finite() {
        logical_y
    } else {
        0.0
    };
    let ox = if view_origin_x.is_finite() {
        view_origin_x
    } else {
        0.0
    };
    let oy = if view_origin_y.is_finite() {
        view_origin_y
    } else {
        0.0
    };
    let safe_scale = if fallback_scale > 0.0 && fallback_scale.is_finite() {
        fallback_scale
    } else {
        1.0
    };
    let (scale_x, scale_y, height_px): (f64, f64, f64) = if view_w_pt > 0.0
        && view_w_pt.is_finite()
        && view_h_pt > 0.0
        && view_h_pt.is_finite()
        && drawable_w_px > 0.0
        && drawable_w_px.is_finite()
        && drawable_h_px > 0.0
        && drawable_h_px.is_finite()
    {
        (
            f64::from(drawable_w_px) / f64::from(view_w_pt),
            f64::from(drawable_h_px) / f64::from(view_h_pt),
            f64::from(drawable_h_px),
        )
    } else {
        let h = if view_h_pt > 0.0 && view_h_pt.is_finite() {
            (f64::from(view_h_pt) * f64::from(safe_scale)).max(1.0)
        } else if drawable_h_px > 0.0 && drawable_h_px.is_finite() {
            f64::from(drawable_h_px)
        } else {
            1.0
        };
        (f64::from(safe_scale), f64::from(safe_scale), h)
    };
    let px = ((f64::from(lx) - f64::from(ox)) * scale_x) as f32;
    let py = (height_px - (f64::from(ly) - f64::from(oy)) * scale_y) as f32;
    (px, py)
}

/// Scales top-left platform view pixel coordinates `(raw_x, raw_y)` into swapchain surface pixel
/// coordinates when `view_size != surface_size` (e.g. Android orientation transition or scaled
/// surface). Identity when sizes match or view size is zero.
pub fn scale_view_to_surface_pixels(
    raw_x: f32,
    raw_y: f32,
    view_w: u32,
    view_h: u32,
    surface_w: u32,
    surface_h: u32,
) -> (f32, f32) {
    let x = if raw_x.is_finite() { raw_x } else { 0.0 };
    let y = if raw_y.is_finite() { raw_y } else { 0.0 };
    if view_w == 0
        || view_h == 0
        || surface_w == 0
        || surface_h == 0
        || (view_w == surface_w && view_h == surface_h)
    {
        return (x, y);
    }
    let sx = surface_w as f32 / view_w as f32;
    let sy = surface_h as f32 / view_h as f32;
    (x * sx, y * sy)
}

/// Converts top-left physical pixel coordinates `(x, y)` to Unity bottom-left screen pixels.
pub fn top_left_pixels_to_unity_bottom_left(x: f32, y: f32, screen_h: f32) -> (f32, f32) {
    let sx = if x.is_finite() { x } else { 0.0 };
    let sy = if y.is_finite() { y } else { 0.0 };
    let sh = if screen_h > 0.0 && screen_h.is_finite() {
        screen_h
    } else {
        1.0
    };
    (sx, sh - sy)
}

/// Platform-neutral display snapshot used to answer Unity's `display-info` RPC on mobile hosts
/// (`Screen.currentResolution`, `Screen.resolutions`, `Screen.dpi`, `Screen.mainWindowDisplayInfo`).
#[derive(Debug, Clone, Copy)]
pub struct MobileDisplayInfo<'a> {
    pub version: u64,
    pub name: &'a str,
    pub width: i32,
    pub height: i32,
    pub dpi: f32,
    pub default_dpi: f32,
    pub scale_factor: f32,
    pub safe_area_x: f32,
    pub safe_area_y: f32,
    pub safe_area_width: f32,
    pub safe_area_height: f32,
    pub refresh_numerator: u32,
    pub refresh_denominator: u32,
}

/// Formats the `display-info` native RPC JSON response shared by iOS and Android hosts.
/// Returns `{"version": v, "unchanged": true}` when `request` supplies a matching `"since"` version.
pub fn build_display_info_json(
    request: &str,
    info: &MobileDisplayInfo<'_>,
) -> anyhow::Result<String> {
    let since = if request.trim().is_empty() {
        None
    } else {
        serde_json::from_str::<serde_json::Value>(request)
            .ok()
            .and_then(|v| v.get("since").and_then(serde_json::Value::as_u64))
    };
    if since == Some(info.version) {
        return Ok(serde_json::json!({
            "version": info.version,
            "unchanged": true,
        })
        .to_string());
    }
    let width = info.width.max(1);
    let height = info.height.max(1);
    let fallback_dpi = if info.default_dpi > 0.0 && info.default_dpi.is_finite() {
        info.default_dpi
    } else {
        320.0
    };
    let dpi = if info.dpi > 0.0 && info.dpi.is_finite() {
        info.dpi
    } else {
        fallback_dpi
    };
    let scale = if info.scale_factor > 0.0 && info.scale_factor.is_finite() {
        info.scale_factor
    } else {
        (dpi / 160.0).max(1.0)
    };
    let safe_valid = info.safe_area_x.is_finite()
        && info.safe_area_y.is_finite()
        && info.safe_area_width.is_finite()
        && info.safe_area_height.is_finite()
        && info.safe_area_width > 0.0
        && info.safe_area_height > 0.0;
    let (work_x, work_y, work_w, work_h) = if safe_valid {
        let wx = (info.safe_area_x.round() as i32).clamp(0, width - 1);
        let wy = (info.safe_area_y.round() as i32).clamp(0, height - 1);
        let ww = (info.safe_area_width.round() as i32).clamp(1, width - wx);
        let wh = (info.safe_area_height.round() as i32).clamp(1, height - wy);
        (wx, wy, ww, wh)
    } else {
        (0, 0, width, height)
    };
    let (num, den) = if info.refresh_numerator > 0 && info.refresh_denominator > 0 {
        (info.refresh_numerator, info.refresh_denominator)
    } else {
        (60u32, 1u32)
    };
    let rate = serde_json::json!({ "numerator": num, "denominator": den });
    Ok(serde_json::json!({
        "version": info.version,
        "available": true,
        "id": 0u64,
        "dpi": dpi,
        "infoRefreshRate": &rate,
        "workArea": [work_x, work_y, work_w, work_h],
        "name": info.name,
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
mod tests {
    use super::*;

    #[test]
    fn logical_point_to_unity_pixels_handles_1x_2x_3x_and_fractional_scales() {
        // 1x: 320x480 pt -> 320x480 px
        let (x, y) =
            logical_point_to_unity_pixels(160.0, 120.0, 0.0, 0.0, 320.0, 480.0, 320.0, 480.0, 1.0);
        assert_eq!((x, y), (160.0, 360.0));

        // 2x Retina: 375x667 pt -> 750x1334 px; top-left (0,0) -> (0,1334), bottom-right -> (750,0)
        assert_eq!(
            logical_point_to_unity_pixels(0.0, 0.0, 0.0, 0.0, 375.0, 667.0, 750.0, 1334.0, 2.0),
            (0.0, 1334.0)
        );
        assert_eq!(
            logical_point_to_unity_pixels(375.0, 667.0, 0.0, 0.0, 375.0, 667.0, 750.0, 1334.0, 2.0),
            (750.0, 0.0)
        );

        // 3x Retina (iPhone 16 portrait 393x852 pt -> 1179x2556 px): center tap hits exact center
        let (cx, cy) = logical_point_to_unity_pixels(
            196.5, 426.0, 0.0, 0.0, 393.0, 852.0, 1179.0, 2556.0, 3.0,
        );
        assert!((cx - 589.5).abs() < 1e-4);
        assert!((cy - 1278.0).abs() < 1e-4);

        // Fractional nativeScale (e.g. 414x736 pt -> 1080x1920 px): bottom-right lands exactly on (1080, 0)
        let (fx, fy) = logical_point_to_unity_pixels(
            414.0, 736.0, 0.0, 0.0, 414.0, 736.0, 1080.0, 1920.0, 2.6087,
        );
        assert!((fx - 1080.0).abs() < 1e-4);
        assert!(fy.abs() < 1e-4);

        // Delta upward in UIKit (y decreases by 10pt at 3x) -> +30px in Unity bottom-left space
        let (_, y0) = logical_point_to_unity_pixels(
            100.0, 200.0, 0.0, 0.0, 393.0, 852.0, 1179.0, 2556.0, 3.0,
        );
        let (_, y1) = logical_point_to_unity_pixels(
            100.0, 190.0, 0.0, 0.0, 393.0, 852.0, 1179.0, 2556.0, 3.0,
        );
        assert!(((y1 - y0) - 30.0).abs() < 1e-4);

        // Non-zero view bounds origin (e.g. inset scroll/container bounds): local point subtracts origin
        let (ox, oy) = logical_point_to_unity_pixels(
            110.0, 220.0, 10.0, 20.0, 393.0, 852.0, 1179.0, 2556.0, 3.0,
        );
        assert!((ox - 300.0).abs() < 1e-4);
        assert!((oy - (2556.0 - 600.0)).abs() < 1e-4);

        // Fallback scale path when bounds_w / drawable_w are zero uses fallback_scale cleanly
        let (sx, sy) =
            logical_point_to_unity_pixels(50.0, 100.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1334.0, 2.0);
        assert!((sx - 100.0).abs() < 1e-4);
        assert!((sy - (1334.0 - 200.0)).abs() < 1e-4);

        // Non-finite guard
        let (nx, ny) = logical_point_to_unity_pixels(
            f32::NAN,
            f32::INFINITY,
            0.0,
            0.0,
            393.0,
            852.0,
            1179.0,
            2556.0,
            3.0,
        );
        assert!(nx.is_finite() && ny.is_finite());
    }

    #[test]
    fn android_view_to_surface_scaling_and_y_flip() {
        // Identity when view == surface
        assert_eq!(
            scale_view_to_surface_pixels(540.0, 480.0, 1080, 2400, 1080, 2400),
            (540.0, 480.0)
        );
        // Scaled surface (e.g. 0.5x backbuffer 540x1200 for 1080x2400 view)
        let (sx, sy) = scale_view_to_surface_pixels(540.0, 480.0, 1080, 2400, 540, 1200);
        assert!((sx - 270.0).abs() < 1e-4);
        assert!((sy - 240.0).abs() < 1e-4);
        let (ux, uy) = top_left_pixels_to_unity_bottom_left(sx, sy, 1200.0);
        assert!((ux - 270.0).abs() < 1e-4);
        assert!((uy - 960.0).abs() < 1e-4);
    }

    #[test]
    fn android_safe_area_and_cutout_flip_top_left_to_bottom_left() {
        let (safe, cutouts, count) =
            compute_android_safe_area_and_cutouts(1080, 2400, 0, 100, 0, 60, &[[440, 0, 640, 100]]);
        assert_eq!(safe, [0.0, 60.0, 1080.0, 2240.0]);
        assert_eq!(count, 1);
        assert_eq!(
            cutouts[0],
            CutoutRect {
                x: 440.0,
                y: 2300.0,
                width: 200.0,
                height: 100.0,
            }
        );
    }

    #[test]
    fn ios_safe_area_reports_sensor_housing_cutout_only_on_matching_edge() {
        let (safe, cutouts, count) = compute_ios_safe_area_and_cutouts(
            1179, 2556, 0.0, 59.0, 0.0, 34.0, 3.0, 1, // Portrait
        );
        assert_eq!(safe, [0.0, 102.0, 1179.0, 2277.0]);
        assert_eq!(count, 1);
        assert_eq!(cutouts[0].y, 2556.0 - 177.0);
        assert_eq!(cutouts[0].height, 177.0);
    }

    #[test]
    fn build_display_info_json_formats_payload_and_respects_since_version() {
        let info = MobileDisplayInfo {
            version: 7,
            name: "Android Display",
            width: 1080,
            height: 2400,
            dpi: 420.0,
            default_dpi: 320.0,
            scale_factor: 0.0,
            safe_area_x: 0.0,
            safe_area_y: 48.0,
            safe_area_width: 1080.0,
            safe_area_height: 2224.0,
            refresh_numerator: 60,
            refresh_denominator: 1,
        };
        let full: serde_json::Value =
            serde_json::from_str(&build_display_info_json("{}", &info).unwrap()).unwrap();
        assert_eq!(full["version"], 7);
        assert_eq!(full["available"], true);
        assert_eq!(full["name"], "Android Display");
        assert_eq!(full["width"], 1080);
        assert_eq!(full["height"], 2400);
        assert_eq!(full["dpi"], 420.0);
        assert_eq!(full["workArea"], serde_json::json!([0, 48, 1080, 2224]));
        assert_eq!(full["modes"][0]["width"], 1080);
        assert_eq!(full["modes"][0]["height"], 2400);
        assert!((full["scaleFactor"].as_f64().unwrap() - (420.0 / 160.0)).abs() < 1e-4);

        let unchanged: serde_json::Value =
            serde_json::from_str(&build_display_info_json(r#"{"since":7}"#, &info).unwrap())
                .unwrap();
        assert_eq!(unchanged["version"], 7);
        assert_eq!(unchanged["unchanged"], true);
        assert!(unchanged.get("available").is_none());

        // Stale since returns full payload; invalid DPI/safe area fall back safely.
        let invalid = MobileDisplayInfo {
            version: 8,
            name: "Android Display",
            width: 0,
            height: -5,
            dpi: f32::NAN,
            default_dpi: 320.0,
            scale_factor: f32::INFINITY,
            safe_area_x: f32::NAN,
            safe_area_y: 0.0,
            safe_area_width: -10.0,
            safe_area_height: 0.0,
            refresh_numerator: 0,
            refresh_denominator: 0,
        };
        let fallback: serde_json::Value =
            serde_json::from_str(&build_display_info_json(r#"{"since":7}"#, &invalid).unwrap())
                .unwrap();
        assert_eq!(fallback["version"], 8);
        assert_eq!(fallback["width"], 1);
        assert_eq!(fallback["height"], 1);
        assert_eq!(fallback["dpi"], 320.0);
        assert_eq!(fallback["workArea"], serde_json::json!([0, 0, 1, 1]));
        assert_eq!(fallback["refreshRate"]["numerator"], 60);
        assert_eq!(fallback["refreshRate"]["denominator"], 1);
    }

    #[test]
    fn mobile_target_frame_rate_defaults_to_30_and_supports_overrides_and_reset() {
        // Pure resolution helper checks: -1 and non-positive values resolve to 30 FPS.
        assert_eq!(
            effective_mobile_target_frame_rate(-1),
            MOBILE_DEFAULT_TARGET_FRAME_RATE
        );
        assert_eq!(effective_mobile_target_frame_rate(-1), 30);
        assert_eq!(effective_mobile_target_frame_rate(0), 30);
        assert_eq!(effective_mobile_target_frame_rate(-60), 30);
        assert_eq!(effective_mobile_target_frame_rate(24), 24);
        assert_eq!(effective_mobile_target_frame_rate(60), 60);
        assert_eq!(effective_mobile_target_frame_rate(120), 120);

        // Atomic state round-trip: default -1 -> explicit overrides -> reset to -1.
        set_target_frame_rate(-1);
        assert_eq!(target_frame_rate(), -1);
        assert_eq!(effective_target_frame_rate(), 30);

        for explicit in [60, 120, 24] {
            set_target_frame_rate(explicit);
            assert_eq!(target_frame_rate(), explicit);
            assert_eq!(effective_target_frame_rate(), explicit);
        }

        set_target_frame_rate(-1);
        assert_eq!(target_frame_rate(), -1);
        assert_eq!(effective_target_frame_rate(), 30);
    }
}
