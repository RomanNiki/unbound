//! Process-wide atomic configuration and telemetry for asynchronous shader compilation.
//!
//! Kept free of `wgpu` dependencies so `unbound-runtime` (which depends on `unbound-render` with
//! `default-features = false`), `unbound-app`, `unbound-editor-ui`, and `unbound-render` all read
//! and write the exact same lock-free atomics with zero JSON overhead.

use std::sync::{
    OnceLock,
    atomic::{AtomicBool, AtomicU32, Ordering},
};

/// Whether the current host session allows asynchronous shader compilation (true only in
/// interactive Editor GUI mode without headless/scripted capture flags).
static SESSION_ALLOWS_ASYNC: AtomicBool = AtomicBool::new(false);

/// User / Editor setting (`EditorSettings.asyncShaderCompilation`, Project Settings -> Editor ->
/// Asynchronous Shader Compilation). Defaults to `true` (matching Unity 6000.0.71f1).
static USER_ASYNC_ENABLED: AtomicBool = AtomicBool::new(true);

/// Total number of shader variant and graphics pipeline compilations currently in flight across
/// active background worker pools (`ShaderUtil.anythingCompiling` and Editor status bar).
static PENDING_ASYNC_COMPILES: AtomicU32 = AtomicU32::new(0);

/// Cached `UNBOUND_ASYNC_SHADERS` environment override (`Some(true)` forces ON, `Some(false)`
/// forces OFF, `None` defers to `session_allows_async() && user_enabled()`).
static ENV_OVERRIDE: OnceLock<Option<bool>> = OnceLock::new();

fn parse_env_bool(value: &str) -> Option<bool> {
    let trimmed = value.trim();
    if trimmed == "1" || trimmed.eq_ignore_ascii_case("true") || trimmed.eq_ignore_ascii_case("yes")
    {
        Some(true)
    } else if trimmed == "0"
        || trimmed.eq_ignore_ascii_case("false")
        || trimmed.eq_ignore_ascii_case("no")
    {
        Some(false)
    } else {
        None
    }
}

/// Returns the cached `UNBOUND_ASYNC_SHADERS` environment variable override, if any.
#[inline]
pub fn env_override() -> Option<bool> {
    *ENV_OVERRIDE.get_or_init(|| {
        std::env::var("UNBOUND_ASYNC_SHADERS")
            .ok()
            .as_deref()
            .and_then(parse_env_bool)
    })
}

/// Enables or disables session-level eligibility for async shader compilation.
///
/// Interactive `unbound edit` GUI sets this to `true`; headless runs, parity probes, scripted
/// captures, standalone `unbound run`, and mobile player builds leave it `false`.
#[inline]
pub fn set_session_allows_async(allowed: bool) {
    SESSION_ALLOWS_ASYNC.store(allowed, Ordering::Release);
}

/// Returns whether the current session permits asynchronous shader compilation (ignoring env
/// overrides).
#[inline]
pub fn session_allows_async() -> bool {
    SESSION_ALLOWS_ASYNC.load(Ordering::Acquire)
}

/// Sets the user/Editor preference (`EditorSettings.asyncShaderCompilation`).
#[inline]
pub fn set_user_enabled(enabled: bool) {
    USER_ASYNC_ENABLED.store(enabled, Ordering::Release);
}

/// Returns the user/Editor preference (`EditorSettings.asyncShaderCompilation`).
#[inline]
pub fn user_enabled() -> bool {
    USER_ASYNC_ENABLED.load(Ordering::Acquire)
}

/// Returns whether asynchronous shader compilation is currently active on the render thread.
///
/// Precedence:
/// 1. `UNBOUND_ASYNC_SHADERS=1` / `0` environment override (when set)
/// 2. `session_allows_async() && user_enabled()`
#[inline]
pub fn effective_enabled() -> bool {
    match env_override() {
        Some(forced) => forced,
        None => session_allows_async() && user_enabled(),
    }
}

/// Returns the number of shader variants / graphics pipelines currently compiling in the background.
#[inline]
pub fn pending_count() -> u32 {
    PENDING_ASYNC_COMPILES.load(Ordering::Acquire)
}

/// Increments the process-wide in-flight async shader compile counter.
#[inline]
pub fn add_pending(count: u32) {
    if count > 0 {
        PENDING_ASYNC_COMPILES.fetch_add(count, Ordering::AcqRel);
    }
}

/// Decrements the process-wide in-flight async shader compile counter (saturating at zero).
#[inline]
pub fn sub_pending(count: u32) {
    if count == 0 {
        return;
    }
    let _ = PENDING_ASYNC_COMPILES.try_update(Ordering::AcqRel, Ordering::Acquire, |cur| {
        Some(cur.saturating_sub(count))
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_env_bool_handles_truthy_falsy_and_invalid() {
        assert_eq!(parse_env_bool("1"), Some(true));
        assert_eq!(parse_env_bool("true"), Some(true));
        assert_eq!(parse_env_bool("YES"), Some(true));
        assert_eq!(parse_env_bool(" 0 "), Some(false));
        assert_eq!(parse_env_bool("False"), Some(false));
        assert_eq!(parse_env_bool("no"), Some(false));
        assert_eq!(parse_env_bool(""), None);
        assert_eq!(parse_env_bool("maybe"), None);
    }

    #[test]
    fn pending_counter_tracks_and_saturates_at_zero() {
        let before = pending_count();
        add_pending(3);
        assert_eq!(pending_count(), before + 3);
        sub_pending(2);
        assert_eq!(pending_count(), before + 1);
        sub_pending(1);
        assert_eq!(pending_count(), before);
        // Control: saturating sub never wraps under zero when called with excess.
        if before == 0 {
            sub_pending(10);
            assert_eq!(pending_count(), 0);
        }
    }
}
