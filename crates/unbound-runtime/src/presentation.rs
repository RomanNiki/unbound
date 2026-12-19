//! Whether the window's frames wait for the display's vertical sync and window resolution/mode
//! changes requested through `Screen.SetResolution`, `Screen.fullScreen`, and
//! `Screen.fullScreenMode`.
use anyhow::{Result, bail};
use std::sync::{
    Mutex,
    atomic::{AtomicI32, AtomicU8, AtomicU64, Ordering},
};

const UNSET: u8 = 0;
const SYNCED: u8 = 1;
const UNSYNCED: u8 = 2;

static VSYNC: AtomicU8 = AtomicU8::new(UNSET);
/// Unset sentinel for `QualitySettings.vSyncCount`.
const VSYNC_COUNT_UNSET: i32 = -1;
/// Cached `QualitySettings.vSyncCount` reported by managed C# (`-1` until set).
static VSYNC_COUNT: AtomicI32 = AtomicI32::new(VSYNC_COUNT_UNSET);
/// Cached `Application.targetFrameRate` reported by managed C# (`-1` = platform default/uncapped).
static TARGET_FRAME_RATE: AtomicI32 = AtomicI32::new(-1);

/// Pending window resolution and fullscreen mode request from `Screen.SetResolution` /
/// `Screen.fullScreenMode`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WindowResolutionRequest {
    pub width: u32,
    pub height: u32,
    /// Unity `FullScreenMode`: 0 = ExclusiveFullScreen, 1 = FullScreenWindow,
    /// 2 = MaximizedWindow, 3 = Windowed.
    pub fullscreen_mode: u8,
}

static RESOLUTION_SEQ: AtomicU64 = AtomicU64::new(0);
static RESOLUTION: Mutex<Option<WindowResolutionRequest>> = Mutex::new(None);

/// The `vsync` control call: `"1"` to wait for the vertical sync, `"0"` not to.
pub fn set(request: &str) -> Result<String> {
    let (value, count) = match request.trim() {
        "1" => (SYNCED, 1),
        "0" => (UNSYNCED, 0),
        other => bail!("vsync: expected 0 or 1, got `{other}`"),
    };
    VSYNC.store(value, Ordering::Relaxed);
    VSYNC_COUNT.store(count, Ordering::Relaxed);
    Ok("{}".into())
}

/// Lock-free update of managed `QualitySettings.vSyncCount` and `Application.targetFrameRate`
/// so desktop hosts can pace frames after swapchain presentation without sleeping inside
/// `FrameDriver::frame`.
pub fn set_pacing(vsync_count: i32, target_frame_rate: i32) {
    let count = vsync_count.max(0);
    VSYNC_COUNT.store(count, Ordering::Relaxed);
    VSYNC.store(
        if count != 0 { SYNCED } else { UNSYNCED },
        Ordering::Relaxed,
    );
    TARGET_FRAME_RATE.store(target_frame_rate, Ordering::Relaxed);
}

/// Whether frames should wait for the vertical sync; None until the game said.
pub fn vsync() -> Option<bool> {
    match VSYNC.load(Ordering::Relaxed) {
        SYNCED => Some(true),
        UNSYNCED => Some(false),
        _ => None,
    }
}

/// Cached `QualitySettings.vSyncCount` (`0..=4`), or `None` until the game reports it.
pub fn vsync_count() -> Option<i32> {
    let count = VSYNC_COUNT.load(Ordering::Relaxed);
    (count != VSYNC_COUNT_UNSET).then_some(count)
}

/// Cached `Application.targetFrameRate` (`-1` default / uncapped on desktop).
pub fn target_frame_rate() -> i32 {
    TARGET_FRAME_RATE.load(Ordering::Relaxed)
}

/// The `screen-resolution` control call from `Screen.SetResolution` / `Screen.fullScreenMode`.
pub fn set_resolution(request: &str) -> Result<String> {
    #[derive(serde::Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Payload {
        #[serde(default)]
        width: i64,
        #[serde(default)]
        height: i64,
        #[serde(default = "default_windowed")]
        full_screen_mode: i64,
    }
    fn default_windowed() -> i64 {
        3
    }
    let payload: Payload = serde_json::from_str(request)?;
    let width = payload.width.clamp(0, u32::MAX as i64) as u32;
    let height = payload.height.clamp(0, u32::MAX as i64) as u32;
    let fullscreen_mode = payload.full_screen_mode.clamp(0, 3) as u8;
    *RESOLUTION.lock().unwrap_or_else(|e| e.into_inner()) = Some(WindowResolutionRequest {
        width,
        height,
        fullscreen_mode,
    });
    RESOLUTION_SEQ.fetch_add(1, Ordering::Release);
    Ok("{}".into())
}

/// Returns the latest pending resolution/fullscreen change if its sequence advanced past `seen`.
pub fn changed_resolution(seen: &mut u64) -> Option<WindowResolutionRequest> {
    let seq = RESOLUTION_SEQ.load(Ordering::Acquire);
    if seq == *seen {
        return None;
    }
    *seen = seq;
    *RESOLUTION.lock().unwrap_or_else(|e| e.into_inner())
}

#[cfg(test)]
mod tests {
    use super::*;

    static TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn the_request_sets_the_sync_and_rejects_anything_else() {
        let _guard = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        assert!(set("2").is_err());
        set("0").unwrap();
        assert_eq!(vsync(), Some(false));
        assert_eq!(vsync_count(), Some(0));
        set("1").unwrap();
        assert_eq!(vsync(), Some(true));
        assert_eq!(vsync_count(), Some(1));
    }

    #[test]
    fn set_pacing_updates_vsync_count_and_target_frame_rate_atomically() {
        let _guard = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        set_pacing(2, 60);
        assert_eq!(vsync(), Some(true));
        assert_eq!(vsync_count(), Some(2));
        assert_eq!(target_frame_rate(), 60);

        set_pacing(0, 30);
        assert_eq!(vsync(), Some(false));
        assert_eq!(vsync_count(), Some(0));
        assert_eq!(target_frame_rate(), 30);

        // Negative vSyncCount clamps to 0; targetFrameRate preserves -1 (uncapped).
        set_pacing(-3, -1);
        assert_eq!(vsync(), Some(false));
        assert_eq!(vsync_count(), Some(0));
        assert_eq!(target_frame_rate(), -1);
    }

    #[test]
    fn screen_resolution_request_tracks_sequence_and_clamps_values() {
        let mut seen = RESOLUTION_SEQ.load(Ordering::Acquire);
        assert_eq!(changed_resolution(&mut seen), None);
        set_resolution(r#"{"width":1920,"height":1080,"fullScreenMode":1}"#).unwrap();
        assert_eq!(
            changed_resolution(&mut seen),
            Some(WindowResolutionRequest {
                width: 1920,
                height: 1080,
                fullscreen_mode: 1,
            })
        );
        assert_eq!(changed_resolution(&mut seen), None);
        set_resolution(r#"{"width":1280,"height":720,"fullScreenMode":3}"#).unwrap();
        assert_eq!(
            changed_resolution(&mut seen),
            Some(WindowResolutionRequest {
                width: 1280,
                height: 720,
                fullscreen_mode: 3,
            })
        );
    }
}
