//! Whether the window's frames wait for the display's vertical sync and window resolution/mode
//! changes requested through `Screen.SetResolution`, `Screen.fullScreen`, and
//! `Screen.fullScreenMode`.
use anyhow::{Result, bail};
use std::sync::{
    Mutex,
    atomic::{AtomicU8, AtomicU64, Ordering},
};

const UNSET: u8 = 0;
const SYNCED: u8 = 1;
const UNSYNCED: u8 = 2;

static VSYNC: AtomicU8 = AtomicU8::new(UNSET);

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
    let value = match request.trim() {
        "1" => SYNCED,
        "0" => UNSYNCED,
        other => bail!("vsync: expected 0 or 1, got `{other}`"),
    };
    VSYNC.store(value, Ordering::Relaxed);
    Ok("{}".into())
}

/// Whether frames should wait for the vertical sync; None until the game said.
pub fn vsync() -> Option<bool> {
    match VSYNC.load(Ordering::Relaxed) {
        SYNCED => Some(true),
        UNSYNCED => Some(false),
        _ => None,
    }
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

    #[test]
    fn the_request_sets_the_sync_and_rejects_anything_else() {
        assert!(set("2").is_err());
        set("0").unwrap();
        assert_eq!(vsync(), Some(false));
        set("1").unwrap();
        assert_eq!(vsync(), Some(true));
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
