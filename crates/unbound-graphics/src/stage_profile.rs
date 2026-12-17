//! Opt-in, zero-overhead-when-disabled per-stage load-time and runtime performance profiler.
//!
//! Activation is resolved once at startup and cached in a single [`AtomicU8`]:
//! - environment variable `UNBOUND_STAGE_PROFILE=1` (or `true`/`yes`/`on`),
//! - CLI argument `--unbound-stage-profile`,
//! - Android system property `debug.unbound.stage_profile=1` (via `__system_property_get`), or
//! - host-supplied flag (for example Android intent extra `unbound_stage_profile`).
//!
//! When disabled, every instrumentation point performs a single relaxed atomic load and returns
//! immediately with zero allocations, zero syscalls, and zero clock reads.
//!
//! When enabled, structured single-line telemetry is emitted in the form:
//! ```text
//! [UNBOUND_STAGE] phase=<name> t_ms=<f2> dur_ms=<f2> [key=val ...]
//! ```

use std::borrow::Cow;
use std::ffi::OsStr;
use std::fmt::Write as _;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering};
use std::time::{Instant, SystemTime, UNIX_EPOCH};

/// Environment variable that enables stage profiling across Desktop, Android, and iOS.
pub const ENV_VAR: &str = "UNBOUND_STAGE_PROFILE";

/// CLI argument that enables stage profiling on Desktop and iOS.
pub const CLI_FLAG: &str = "--unbound-stage-profile";

/// Android system property checked once at startup via `__system_property_get`.
pub const ANDROID_SYSPROP: &str = "debug.unbound.stage_profile";

/// Android intent extra key checked once at startup via JNI.
pub const ANDROID_INTENT_EXTRA: &str = "unbound_stage_profile";

/// Threshold (250 ms in microseconds) for periodic GPU/asset burst emission between scene loads.
pub const BURST_THRESHOLD_US: u64 = 250_000;

const STATE_UNSET: u8 = 0;
const STATE_DISABLED: u8 = 1;
const STATE_ENABLED: u8 = 2;

/// Log emission callback registered by the host (`tracing::info!`, Android `logcat`, iOS stderr).
pub type StageLogSink = fn(&str);

/// Snapshot of cumulative lock-free GPU and asset upload counters.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct CounterSnapshot {
    pub pso_count: u64,
    pub pso_us: u64,
    pub tex_count: u64,
    pub tex_us: u64,
    pub mesh_count: u64,
    pub mesh_us: u64,
}

impl CounterSnapshot {
    /// Computes the saturating delta `self - earlier` across all counters.
    #[inline]
    pub const fn delta(self, earlier: Self) -> Self {
        Self {
            pso_count: self.pso_count.saturating_sub(earlier.pso_count),
            pso_us: self.pso_us.saturating_sub(earlier.pso_us),
            tex_count: self.tex_count.saturating_sub(earlier.tex_count),
            tex_us: self.tex_us.saturating_sub(earlier.tex_us),
            mesh_count: self.mesh_count.saturating_sub(earlier.mesh_count),
            mesh_us: self.mesh_us.saturating_sub(earlier.mesh_us),
        }
    }

    /// Combined microseconds across PSO, texture, and mesh accumulators.
    #[inline]
    pub const fn total_us(self) -> u64 {
        self.pso_us
            .saturating_add(self.tex_us)
            .saturating_add(self.mesh_us)
    }

    /// Formats the snapshot as `key=val` tokens suitable for RPC or stage telemetry.
    pub fn format_kv(self) -> String {
        format!(
            "pso_count={} pso_us={} tex_count={} tex_us={} mesh_count={} mesh_us={}",
            self.pso_count, self.pso_us, self.tex_count, self.tex_us, self.mesh_count, self.mesh_us,
        )
    }
}

/// Self-contained profiler state backing the process-wide [`GLOBAL`] singleton and isolated unit tests.
pub struct StageProfiler {
    enabled: AtomicU8,
    epoch: OnceLock<Instant>,
    sink: OnceLock<StageLogSink>,
    process_entry_emitted: AtomicBool,
    first_frame_emitted: AtomicBool,
    pso_count: AtomicU64,
    pso_us: AtomicU64,
    tex_count: AtomicU64,
    tex_us: AtomicU64,
    mesh_count: AtomicU64,
    mesh_us: AtomicU64,
    burst_pso_count: AtomicU64,
    burst_pso_us: AtomicU64,
    burst_tex_count: AtomicU64,
    burst_tex_us: AtomicU64,
    burst_mesh_count: AtomicU64,
    burst_mesh_us: AtomicU64,
    burst_flushing: AtomicBool,
}

impl StageProfiler {
    pub const fn new() -> Self {
        Self {
            enabled: AtomicU8::new(STATE_UNSET),
            epoch: OnceLock::new(),
            sink: OnceLock::new(),
            process_entry_emitted: AtomicBool::new(false),
            first_frame_emitted: AtomicBool::new(false),
            pso_count: AtomicU64::new(0),
            pso_us: AtomicU64::new(0),
            tex_count: AtomicU64::new(0),
            tex_us: AtomicU64::new(0),
            mesh_count: AtomicU64::new(0),
            mesh_us: AtomicU64::new(0),
            burst_pso_count: AtomicU64::new(0),
            burst_pso_us: AtomicU64::new(0),
            burst_tex_count: AtomicU64::new(0),
            burst_tex_us: AtomicU64::new(0),
            burst_mesh_count: AtomicU64::new(0),
            burst_mesh_us: AtomicU64::new(0),
            burst_flushing: AtomicBool::new(false),
        }
    }

    #[inline(always)]
    pub fn is_enabled(&self) -> bool {
        let s = self.enabled.load(Ordering::Acquire);
        if s != STATE_UNSET {
            return s == STATE_ENABLED;
        }
        self.init_from_env()
    }

    #[cold]
    #[inline(never)]
    fn init_from_env(&self) -> bool {
        let detected = detect_process_activation();
        self.resolve_state(detected)
    }

    /// Explicitly resolves activation once at host startup (combining `extra_flag` with env/args/sysprop).
    pub fn configure(&self, extra_flag: bool) -> bool {
        if extra_flag {
            let _ = self.epoch.get_or_init(Instant::now);
            self.enabled.store(STATE_ENABLED, Ordering::Release);
            return true;
        }
        let detected = detect_process_activation();
        self.resolve_state(detected)
    }

    fn resolve_state(&self, enabled: bool) -> bool {
        if enabled {
            let _ = self.epoch.get_or_init(Instant::now);
        }
        let target = if enabled {
            STATE_ENABLED
        } else {
            STATE_DISABLED
        };
        let state = match self.enabled.compare_exchange(
            STATE_UNSET,
            target,
            Ordering::Release,
            Ordering::Acquire,
        ) {
            Ok(_) => target,
            Err(existing) => existing,
        };
        if state == STATE_ENABLED {
            let _ = self.epoch.get_or_init(Instant::now);
            true
        } else {
            false
        }
    }

    /// Configures this profiler directly with an explicit boolean (used by tests).
    pub fn configure_explicit(&self, enabled: bool) {
        if enabled {
            let _ = self.epoch.get_or_init(Instant::now);
        }
        let target = if enabled {
            STATE_ENABLED
        } else {
            STATE_DISABLED
        };
        self.enabled.store(target, Ordering::Release);
    }

    pub fn set_log_sink(&self, sink: StageLogSink) {
        let _ = self.sink.set(sink);
    }

    /// Monotonic milliseconds since the profiler epoch (returns `0.0` before activation).
    #[inline]
    pub fn elapsed_ms(&self) -> f64 {
        match self.epoch.get() {
            Some(epoch) => epoch.elapsed().as_secs_f64() * 1000.0,
            None => 0.0,
        }
    }

    fn emit_line_with(&self, line: &str, custom_emit: Option<&mut dyn FnMut(&str)>) {
        if let Some(f) = custom_emit {
            f(line);
            return;
        }
        if let Some(sink) = self.sink.get() {
            sink(line);
        } else {
            eprintln!("{line}");
        }
    }

    pub fn emit_process_entry(&self) {
        self.emit_process_entry_with(None);
    }

    pub fn emit_process_entry_with(&self, custom_emit: Option<&mut dyn FnMut(&str)>) {
        if !self.is_enabled() {
            return;
        }
        if self.process_entry_emitted.swap(true, Ordering::AcqRel) {
            return;
        }
        let _ = self.epoch.get_or_init(Instant::now);
        let utc_ms = current_utc_ms();
        let extra = format!("utc_ms={utc_ms}");
        let line = format_stage_line("process_entry", 0.0, 0.0, &extra);
        self.emit_line_with(&line, custom_emit);
    }

    pub fn emit_phase(&self, phase: &str, dur_ms: f64, extra: &str) {
        self.emit_phase_with(phase, dur_ms, extra, None);
    }

    pub fn emit_phase_with(
        &self,
        phase: &str,
        dur_ms: f64,
        extra: &str,
        custom_emit: Option<&mut dyn FnMut(&str)>,
    ) {
        if !self.is_enabled() {
            return;
        }
        let t_ms = self.elapsed_ms();
        let line = format_stage_line(phase, t_ms, dur_ms, extra);
        self.emit_line_with(&line, custom_emit);
    }

    #[inline(always)]
    pub fn is_first_frame_pending(&self) -> bool {
        self.is_enabled() && !self.first_frame_emitted.load(Ordering::Relaxed)
    }

    pub fn emit_first_frame_present(&self, dur_ms: f64) {
        self.emit_first_frame_present_with(dur_ms, None);
    }

    pub fn emit_first_frame_present_with(
        &self,
        dur_ms: f64,
        custom_emit: Option<&mut dyn FnMut(&str)>,
    ) {
        if !self.is_enabled() {
            return;
        }
        if self.first_frame_emitted.swap(true, Ordering::AcqRel) {
            return;
        }
        let snap = self.snapshot_counters();
        self.sync_burst_watermark(snap);
        let extra = format!(
            "pso_count={} pso_ms={:.2} tex_count={} tex_ms={:.2} mesh_count={} mesh_ms={:.2}",
            snap.pso_count,
            us_to_ms(snap.pso_us),
            snap.tex_count,
            us_to_ms(snap.tex_us),
            snap.mesh_count,
            us_to_ms(snap.mesh_us),
        );
        let t_ms = self.elapsed_ms();
        let line = format_stage_line("first_frame_present", t_ms, dur_ms, &extra);
        self.emit_line_with(&line, custom_emit);
    }

    #[inline(always)]
    pub fn record_pso_us(&self, us: u64) {
        if !self.is_enabled() {
            return;
        }
        self.pso_count.fetch_add(1, Ordering::Relaxed);
        self.pso_us.fetch_add(us, Ordering::Relaxed);
    }

    #[inline(always)]
    pub fn record_texture_us(&self, us: u64) {
        if !self.is_enabled() {
            return;
        }
        self.tex_count.fetch_add(1, Ordering::Relaxed);
        self.tex_us.fetch_add(us, Ordering::Relaxed);
    }

    #[inline(always)]
    pub fn record_mesh_us(&self, us: u64) {
        if !self.is_enabled() {
            return;
        }
        self.mesh_count.fetch_add(1, Ordering::Relaxed);
        self.mesh_us.fetch_add(us, Ordering::Relaxed);
    }

    #[inline]
    pub fn snapshot_counters(&self) -> CounterSnapshot {
        CounterSnapshot {
            pso_count: self.pso_count.load(Ordering::Relaxed),
            pso_us: self.pso_us.load(Ordering::Relaxed),
            tex_count: self.tex_count.load(Ordering::Relaxed),
            tex_us: self.tex_us.load(Ordering::Relaxed),
            mesh_count: self.mesh_count.load(Ordering::Relaxed),
            mesh_us: self.mesh_us.load(Ordering::Relaxed),
        }
    }

    fn burst_watermark(&self) -> CounterSnapshot {
        CounterSnapshot {
            pso_count: self.burst_pso_count.load(Ordering::Relaxed),
            pso_us: self.burst_pso_us.load(Ordering::Relaxed),
            tex_count: self.burst_tex_count.load(Ordering::Relaxed),
            tex_us: self.burst_tex_us.load(Ordering::Relaxed),
            mesh_count: self.burst_mesh_count.load(Ordering::Relaxed),
            mesh_us: self.burst_mesh_us.load(Ordering::Relaxed),
        }
    }

    pub fn sync_burst_watermark(&self, snap: CounterSnapshot) {
        self.burst_pso_count
            .store(snap.pso_count, Ordering::Relaxed);
        self.burst_pso_us.store(snap.pso_us, Ordering::Relaxed);
        self.burst_tex_count
            .store(snap.tex_count, Ordering::Relaxed);
        self.burst_tex_us.store(snap.tex_us, Ordering::Relaxed);
        self.burst_mesh_count
            .store(snap.mesh_count, Ordering::Relaxed);
        self.burst_mesh_us.store(snap.mesh_us, Ordering::Relaxed);
    }

    /// Emits a coarse `gpu_burst` delta line only if accumulated GPU/asset upload time since the
    /// last watermark exceeds [`BURST_THRESHOLD_US`] (250 ms). Safe to call once per frame.
    #[inline(always)]
    pub fn maybe_emit_burst(&self) {
        if !self.is_enabled() {
            return;
        }
        self.maybe_emit_burst_slow(None);
    }

    #[cold]
    #[inline(never)]
    pub fn maybe_emit_burst_slow(&self, custom_emit: Option<&mut dyn FnMut(&str)>) {
        if !self.is_enabled() {
            return;
        }
        let now = self.snapshot_counters();
        let prev = self.burst_watermark();
        let delta = now.delta(prev);
        if delta.total_us() < BURST_THRESHOLD_US {
            return;
        }
        if self
            .burst_flushing
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Relaxed)
            .is_err()
        {
            return;
        }
        let now = self.snapshot_counters();
        let prev = self.burst_watermark();
        let delta = now.delta(prev);
        if delta.total_us() >= BURST_THRESHOLD_US {
            self.sync_burst_watermark(now);
            let dur_ms = us_to_ms(delta.total_us());
            let extra = format!(
                "pso_delta_count={} pso_delta_ms={:.2} tex_delta_count={} tex_delta_ms={:.2} mesh_delta_count={} mesh_delta_ms={:.2} pso_total_count={} pso_total_ms={:.2} tex_total_ms={:.2} mesh_total_ms={:.2}",
                delta.pso_count,
                us_to_ms(delta.pso_us),
                delta.tex_count,
                us_to_ms(delta.tex_us),
                delta.mesh_count,
                us_to_ms(delta.mesh_us),
                now.pso_count,
                us_to_ms(now.pso_us),
                us_to_ms(now.tex_us),
                us_to_ms(now.mesh_us),
            );
            let t_ms = self.elapsed_ms();
            let line = format_stage_line("gpu_burst", t_ms, dur_ms, &extra);
            self.emit_line_with(&line, custom_emit);
        }
        self.burst_flushing.store(false, Ordering::Release);
    }

    /// Formats the current profiler status and counters for the managed `stage-profile-counters` RPC.
    pub fn format_rpc_counters(&self) -> String {
        let enabled = self.is_enabled();
        let snap = self.snapshot_counters();
        let t_ms = self.elapsed_ms();
        format!(
            "enabled={} t_ms={:.2} {}",
            u8::from(enabled),
            t_ms,
            snap.format_kv()
        )
    }
}

impl Default for StageProfiler {
    fn default() -> Self {
        Self::new()
    }
}

static GLOBAL: StageProfiler = StageProfiler::new();

/// Parses an environment variable, system property, or intent string value into an activation boolean.
pub fn parse_flag_value(value: &str) -> bool {
    let trimmed = value.trim();
    trimmed == "1"
        || trimmed.eq_ignore_ascii_case("true")
        || trimmed.eq_ignore_ascii_case("yes")
        || trimmed.eq_ignore_ascii_case("on")
}

/// Returns whether any CLI argument matches [`CLI_FLAG`].
pub fn has_cli_flag<I, S>(args: I) -> bool
where
    I: IntoIterator<Item = S>,
    S: AsRef<OsStr>,
{
    args.into_iter().any(|arg| arg.as_ref() == CLI_FLAG)
}

#[cfg(target_os = "android")]
fn android_sysprop_enabled() -> bool {
    use std::ffi::{c_char, c_int};
    unsafe extern "C" {
        fn __system_property_get(name: *const c_char, value: *mut c_char) -> c_int;
    }
    let mut buf = [0u8; 92];
    let len = unsafe {
        __system_property_get(
            c"debug.unbound.stage_profile".as_ptr(),
            buf.as_mut_ptr().cast::<c_char>(),
        )
    };
    if len <= 0 {
        return false;
    }
    let n = (len as usize).min(buf.len());
    std::str::from_utf8(&buf[..n]).is_ok_and(parse_flag_value)
}

#[cfg(not(target_os = "android"))]
fn android_sysprop_enabled() -> bool {
    false
}

fn detect_process_activation() -> bool {
    if std::env::var(ENV_VAR).is_ok_and(|v| parse_flag_value(&v)) {
        return true;
    }
    if has_cli_flag(std::env::args_os()) {
        return true;
    }
    android_sysprop_enabled()
}

#[inline]
pub fn us_to_ms(us: u64) -> f64 {
    us as f64 / 1000.0
}

fn current_utc_ms() -> u128 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0)
}

/// Replaces whitespace in a value token with `_` so structured `key=val` lines remain single-line
/// and whitespace-delimited.
pub fn sanitize_token(value: &str) -> Cow<'_, str> {
    if value.is_empty() {
        return Cow::Borrowed("unknown");
    }
    if !value.chars().any(char::is_whitespace) {
        return Cow::Borrowed(value);
    }
    let mut out = String::with_capacity(value.len());
    for ch in value.chars() {
        if ch.is_whitespace() {
            out.push('_');
        } else {
            out.push(ch);
        }
    }
    Cow::Owned(out)
}

/// Formats a canonical `[UNBOUND_STAGE]` telemetry line.
pub fn format_stage_line(phase: &str, t_ms: f64, dur_ms: f64, extra: &str) -> String {
    let t_ms = if t_ms.is_finite() && t_ms >= 0.0 {
        t_ms
    } else {
        0.0
    };
    let dur_ms = if dur_ms.is_finite() && dur_ms >= 0.0 {
        dur_ms
    } else {
        0.0
    };
    let mut line = String::with_capacity(64 + extra.len());
    let _ = write!(
        line,
        "[UNBOUND_STAGE] phase={} t_ms={:.2} dur_ms={:.2}",
        sanitize_token(phase),
        t_ms,
        dur_ms
    );
    let trimmed = extra.trim();
    if !trimmed.is_empty() {
        line.push(' ');
        line.push_str(trimmed);
    }
    line
}

/// Returns whether stage profiling is enabled for this process.
#[inline(always)]
pub fn is_enabled() -> bool {
    GLOBAL.is_enabled()
}

/// Initializes activation once at process startup, combining `extra_flag` (CLI arg or Android
/// intent extra) with env/args/sysprop checks. Returns whether profiling is enabled.
pub fn enable_from_host(extra_flag: bool) -> bool {
    GLOBAL.configure(extra_flag)
}

/// Registers the platform log sink (`tracing::info!`, Android `logcat`, iOS stderr/log).
pub fn set_log_sink(sink: StageLogSink) {
    GLOBAL.set_log_sink(sink);
}

/// Emits the initial `process_entry` anchor once when enabled.
pub fn emit_process_entry() {
    GLOBAL.emit_process_entry();
}

/// Emits a stage phase line with an explicit duration and optional extra `key=val` fields.
#[inline(always)]
pub fn emit_phase(phase: &str, dur_ms: f64, extra: &str) {
    if !GLOBAL.is_enabled() {
        return;
    }
    GLOBAL.emit_phase(phase, dur_ms, extra);
}

/// Returns whether profiling is enabled and `first_frame_present` has not been emitted yet.
#[inline(always)]
pub fn is_first_frame_pending() -> bool {
    GLOBAL.is_first_frame_pending()
}

/// Emits the `first_frame_present` milestone once, including cumulative GPU/asset counters.
#[inline(always)]
pub fn emit_first_frame_present(dur_ms: f64) {
    if !GLOBAL.is_enabled() {
        return;
    }
    GLOBAL.emit_first_frame_present(dur_ms);
}

/// Returns the current cumulative lock-free GPU/asset counters.
#[inline]
pub fn snapshot_counters() -> CounterSnapshot {
    GLOBAL.snapshot_counters()
}

/// Syncs the periodic burst watermark to the current counters (e.g., on scene load completion).
#[inline]
pub fn sync_burst_watermark() {
    if !GLOBAL.is_enabled() {
        return;
    }
    GLOBAL.sync_burst_watermark(GLOBAL.snapshot_counters());
}

/// Emits a `gpu_burst` delta line if >= 250 ms of GPU/asset upload time accumulated since the last flush.
#[inline(always)]
pub fn maybe_emit_burst() {
    GLOBAL.maybe_emit_burst();
}

/// Formats current profiler state & counters for the `stage-profile-counters` managed control RPC.
pub fn format_rpc_counters() -> String {
    GLOBAL.format_rpc_counters()
}

/// Zero-overhead-when-disabled span for measuring a coarse lifecycle stage (`runtime_init`,
/// `gpu_device_init`, `asset_index_init`, etc.).
pub struct StageSpan {
    start: Option<Instant>,
}

impl StageSpan {
    #[inline(always)]
    pub fn begin() -> Self {
        if !GLOBAL.is_enabled() {
            return Self { start: None };
        }
        Self {
            start: Some(Instant::now()),
        }
    }

    #[inline(always)]
    pub fn finish(self, phase: &str) {
        if let Some(start) = self.start {
            GLOBAL.emit_phase(phase, start.elapsed().as_secs_f64() * 1000.0, "");
        }
    }

    #[inline(always)]
    pub fn finish_with(self, phase: &str, extra: &str) {
        if let Some(start) = self.start {
            GLOBAL.emit_phase(phase, start.elapsed().as_secs_f64() * 1000.0, extra);
        }
    }
}

/// Zero-overhead-when-disabled hot-path timer for lock-free GPU/asset upload accumulators.
pub struct MetricTimer {
    start: Option<Instant>,
}

impl MetricTimer {
    #[inline(always)]
    pub fn start() -> Self {
        if !GLOBAL.is_enabled() {
            return Self { start: None };
        }
        Self {
            start: Some(Instant::now()),
        }
    }

    #[inline(always)]
    pub fn finish_pso(self) {
        if let Some(start) = self.start {
            GLOBAL.record_pso_us(start.elapsed().as_micros() as u64);
        }
    }

    #[inline(always)]
    pub fn finish_texture(self) {
        if let Some(start) = self.start {
            GLOBAL.record_texture_us(start.elapsed().as_micros() as u64);
        }
    }

    #[inline(always)]
    pub fn finish_mesh(self) {
        if let Some(start) = self.start {
            GLOBAL.record_mesh_us(start.elapsed().as_micros() as u64);
        }
    }
}

#[derive(Clone, Copy)]
enum MetricKind {
    Pso,
    Texture,
    Mesh,
}

/// RAII drop guard that records elapsed microseconds into the selected lock-free accumulator on
/// scope exit, handling early returns safely while remaining a single atomic branch when disabled.
pub struct MetricScope {
    start: Option<Instant>,
    kind: MetricKind,
}

impl Drop for MetricScope {
    #[inline(always)]
    fn drop(&mut self) {
        if let Some(start) = self.start {
            let us = start.elapsed().as_micros() as u64;
            match self.kind {
                MetricKind::Pso => GLOBAL.record_pso_us(us),
                MetricKind::Texture => GLOBAL.record_texture_us(us),
                MetricKind::Mesh => GLOBAL.record_mesh_us(us),
            }
        }
    }
}

/// Starts a zero-overhead-when-disabled RAII timer for shader module / pipeline creation.
#[inline(always)]
pub fn scope_pso() -> MetricScope {
    MetricScope {
        start: GLOBAL.is_enabled().then(Instant::now),
        kind: MetricKind::Pso,
    }
}

/// Starts a zero-overhead-when-disabled RAII timer for texture decode / GPU upload.
#[inline(always)]
pub fn scope_texture() -> MetricScope {
    MetricScope {
        start: GLOBAL.is_enabled().then(Instant::now),
        kind: MetricKind::Texture,
    }
}

/// Starts a zero-overhead-when-disabled RAII timer for mesh decode / GPU upload.
#[inline(always)]
pub fn scope_mesh() -> MetricScope {
    MetricScope {
        start: GLOBAL.is_enabled().then(Instant::now),
        kind: MetricKind::Mesh,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_flag_value_accepts_expected_truthy_and_rejects_falsy() {
        for truthy in [
            "1", "true", "TRUE", "True", "yes", "YES", "on", " ON ", " 1\n",
        ] {
            assert!(
                parse_flag_value(truthy),
                "expected '{truthy}' to enable stage profiler"
            );
        }
        for falsy in ["", "0", "false", "FALSE", "no", "off", "2", "enabled"] {
            assert!(
                !parse_flag_value(falsy),
                "expected '{falsy}' to keep stage profiler disabled"
            );
        }
    }

    #[test]
    fn has_cli_flag_detects_exact_argument() {
        assert!(has_cli_flag(["unbound", "run", "--unbound-stage-profile"]));
        assert!(!has_cli_flag(["unbound", "run", "--stage-profile"]));
        assert!(!has_cli_flag([
            "unbound",
            "run",
            "--unbound-stage-profile=1"
        ]));
        assert!(!has_cli_flag(Vec::<&str>::new()));
    }

    #[test]
    fn disabled_profiler_emits_nothing_and_leaves_counters_zero() {
        let profiler = StageProfiler::new();
        profiler.configure_explicit(false);
        assert!(!profiler.is_enabled());

        let mut lines = Vec::new();
        let mut capture = |line: &str| lines.push(line.to_string());

        profiler.emit_process_entry_with(Some(&mut capture));
        profiler.emit_phase_with("runtime_init", 12.34, "foo=bar", Some(&mut capture));
        profiler.record_pso_us(500_000);
        profiler.record_texture_us(300_000);
        profiler.record_mesh_us(100_000);
        profiler.maybe_emit_burst_slow(Some(&mut capture));
        profiler.emit_first_frame_present_with(4.56, Some(&mut capture));

        assert!(lines.is_empty(), "disabled profiler emitted: {lines:?}");
        assert_eq!(profiler.snapshot_counters(), CounterSnapshot::default());
    }

    #[test]
    fn enabled_profiler_emits_monotonic_structured_lines_and_once_guards() {
        let profiler = StageProfiler::new();
        profiler.configure_explicit(true);
        assert!(profiler.is_enabled());

        let mut lines = Vec::new();
        let mut capture = |line: &str| lines.push(line.to_string());

        profiler.emit_process_entry_with(Some(&mut capture));
        // Second process_entry call must be ignored.
        profiler.emit_process_entry_with(Some(&mut capture));

        profiler.record_pso_us(12_500);
        profiler.record_pso_us(7_500);
        profiler.record_texture_us(3_250);
        profiler.record_mesh_us(1_750);

        std::thread::sleep(std::time::Duration::from_millis(2));
        profiler.emit_phase_with("gpu_device_init", 14.5, "", Some(&mut capture));
        profiler.emit_first_frame_present_with(6.25, Some(&mut capture));
        // Second first_frame_present call must be ignored.
        profiler.emit_first_frame_present_with(9.99, Some(&mut capture));

        assert_eq!(lines.len(), 3, "lines: {lines:?}");
        assert!(
            lines[0]
                .starts_with("[UNBOUND_STAGE] phase=process_entry t_ms=0.00 dur_ms=0.00 utc_ms=")
        );
        assert!(lines[1].starts_with("[UNBOUND_STAGE] phase=gpu_device_init t_ms="));
        assert!(lines[1].contains(" dur_ms=14.50"));
        assert!(lines[2].starts_with("[UNBOUND_STAGE] phase=first_frame_present t_ms="));
        assert!(lines[2].contains(
            " dur_ms=6.25 pso_count=2 pso_ms=20.00 tex_count=1 tex_ms=3.25 mesh_count=1 mesh_ms=1.75"
        ));

        // Verify monotonic t_ms across emitted events.
        let parse_t = |line: &str| -> f64 {
            line.split_whitespace()
                .find_map(|tok| tok.strip_prefix("t_ms="))
                .expect("t_ms token")
                .parse::<f64>()
                .expect("valid f64")
        };
        let t0 = parse_t(&lines[0]);
        let t1 = parse_t(&lines[1]);
        let t2 = parse_t(&lines[2]);
        assert!(t0 == 0.0);
        assert!(t1 >= t0);
        assert!(t2 >= t1);
    }

    #[test]
    fn counter_snapshot_delta_and_burst_threshold_behavior() {
        let profiler = StageProfiler::new();
        profiler.configure_explicit(true);

        let before = profiler.snapshot_counters();
        profiler.record_pso_us(100_000);
        profiler.record_texture_us(50_000);
        let mid = profiler.snapshot_counters();
        let d1 = mid.delta(before);
        assert_eq!(d1.pso_count, 1);
        assert_eq!(d1.pso_us, 100_000);
        assert_eq!(d1.tex_count, 1);
        assert_eq!(d1.tex_us, 50_000);
        assert_eq!(d1.total_us(), 150_000);

        let mut lines = Vec::new();

        // Below 250ms threshold -> no burst emitted.
        profiler.maybe_emit_burst_slow(Some(&mut |line: &str| lines.push(line.to_string())));
        assert!(lines.is_empty());

        // Push total over 250ms -> burst emitted once and watermark updated.
        profiler.record_mesh_us(120_000);
        profiler.maybe_emit_burst_slow(Some(&mut |line: &str| lines.push(line.to_string())));
        assert_eq!(lines.len(), 1);
        assert!(lines[0].contains("phase=gpu_burst"));
        assert!(lines[0].contains("dur_ms=270.00"));
        assert!(lines[0].contains("pso_delta_count=1 pso_delta_ms=100.00"));
        assert!(lines[0].contains("tex_delta_count=1 tex_delta_ms=50.00"));
        assert!(lines[0].contains("mesh_delta_count=1 mesh_delta_ms=120.00"));
        assert!(lines[0].contains(
            "pso_total_count=1 pso_total_ms=100.00 tex_total_ms=50.00 mesh_total_ms=120.00"
        ));

        // Immediate second check without new work -> no duplicate burst.
        profiler.maybe_emit_burst_slow(Some(&mut |line: &str| lines.push(line.to_string())));
        assert_eq!(lines.len(), 1);
    }

    #[test]
    fn sanitize_token_and_format_stage_line_keep_single_line_tokens() {
        assert_eq!(sanitize_token(""), "unknown");
        assert_eq!(sanitize_token("Level 01\tMain\n"), "Level_01_Main_");
        assert_eq!(sanitize_token("Level\u{00A0}02"), "Level_02");
        let line = format_stage_line("scene load", f64::NAN, -5.0, "scene=Intro_01");
        assert_eq!(
            line,
            "[UNBOUND_STAGE] phase=scene_load t_ms=0.00 dur_ms=0.00 scene=Intro_01"
        );
    }
}
