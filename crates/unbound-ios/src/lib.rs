//! Standalone iOS static runtime library (`libunbound_ios.a`):
//! - `wgpu` Metal surface attached to `UnityAppController`'s `CAMetalLayer`
//! - `IUnityInterfaces`, `IUnityGraphics`, `IUnityGraphicsMetal` / `V1` / `V2`, and
//!   `UnityRegisterRenderingPluginV5` / `UnityRegisterRenderingPlugin`
//! - Thread-safe `UnitySendMessage` queue and `UIApplicationDelegate` lifecycle bridge
//!   (`didFinishLaunchingWithOptions`, `didBecomeActive`, `willResignActive`, `openURL`,
//!   `continueUserActivity`)
pub mod audio;
pub mod bundles;
pub mod managed;
pub mod manifest;
pub mod messages;
pub mod plugins;
pub mod resources;
pub mod unified_render;

pub type IosNativeBuffer = NativeBuffer;

use std::ffi::{CStr, c_char, c_void};
use std::path::Path;
use std::sync::{Mutex, OnceLock};
use std::time::Instant;

#[cfg(target_os = "ios")]
mod ios_tracing {
    use std::fmt;
    use tracing::{
        Event, Level, Metadata, Subscriber,
        field::{Field, Visit},
        span::{Attributes, Id, Record},
    };

    struct MsgVisitor(String);
    impl Visit for MsgVisitor {
        fn record_str(&mut self, field: &Field, value: &str) {
            if field.name() == "message" {
                self.0.push_str(value);
            } else {
                let _ = fmt::write(&mut self.0, format_args!(" {}={value}", field.name()));
            }
        }
        fn record_debug(&mut self, field: &Field, value: &dyn fmt::Debug) {
            if field.name() == "message" {
                let _ = fmt::write(&mut self.0, format_args!("{value:?}"));
            } else {
                let _ = fmt::write(&mut self.0, format_args!(" {}={value:?}", field.name()));
            }
        }
    }

    struct IosTracingSubscriber;
    impl Subscriber for IosTracingSubscriber {
        fn enabled(&self, metadata: &Metadata<'_>) -> bool {
            *metadata.level() <= Level::WARN
        }
        fn new_span(&self, _: &Attributes<'_>) -> Id {
            Id::from_u64(1)
        }
        fn record(&self, _: &Id, _: &Record<'_>) {}
        fn record_follows_from(&self, _: &Id, _: &Id) {}
        fn event(&self, event: &Event<'_>) {
            let meta = event.metadata();
            if *meta.level() > Level::WARN {
                return;
            }
            let mut v = MsgVisitor(String::new());
            event.record(&mut v);
            crate::ios_log_error(&format!("[{}][{}] {}", meta.level(), meta.target(), v.0));
        }
        fn enter(&self, _: &Id) {}
        fn exit(&self, _: &Id) {}
    }

    pub(crate) fn install() {
        let _ = tracing::subscriber::set_global_default(IosTracingSubscriber);
    }
}

pub(crate) fn ios_log_info(msg: &str) {
    #[cfg(target_os = "ios")]
    {
        use std::io::Write;
        let _ = writeln!(std::io::stderr(), "[Unbound] {msg}");
        managed::emit_native_log(3, &format!("[Unbound] {msg}"));
    }
    #[cfg(not(target_os = "ios"))]
    tracing::info!("{msg}");
}

pub(crate) fn ios_log_error(msg: &str) {
    #[cfg(target_os = "ios")]
    {
        use std::io::Write;
        let _ = writeln!(std::io::stderr(), "[Unbound][ERROR] {msg}");
        managed::emit_native_log(0, &format!("[Unbound][ERROR] {msg}"));
    }
    #[cfg(not(target_os = "ios"))]
    tracing::error!("{msg}");
}

struct IosEngineState {
    manifest: manifest::IosPackManifest,
    paused: bool,
    frame_count: u64,
    last_frame_at: Option<Instant>,
    initialized: bool,
}

impl Default for IosEngineState {
    fn default() -> Self {
        Self {
            manifest: manifest::IosPackManifest::default(),
            paused: false,
            frame_count: 0,
            last_frame_at: None,
            initialized: false,
        }
    }
}

static ENGINE: OnceLock<Mutex<IosEngineState>> = OnceLock::new();

fn engine() -> &'static Mutex<IosEngineState> {
    ENGINE.get_or_init(|| Mutex::new(IosEngineState::default()))
}

/// Initializes the iOS engine state from the app bundle's `Data` directory.
/// Returns `0` on success.
///
/// # Safety
/// `bundle_data_dir`, if non-null, must point to a NUL-terminated UTF-8 path string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_init(bundle_data_dir: *const c_char) -> i32 {
    #[cfg(target_os = "ios")]
    ios_tracing::install();
    unbound_graphics::stage_profile::set_log_sink(crate::ios_log_info);
    if unbound_graphics::stage_profile::enable_from_host(false) {
        #[cfg(unix)]
        unsafe {
            libc::setenv(c"UNBOUND_STAGE_PROFILE".as_ptr(), c"1".as_ptr(), 1);
        }
        unbound_graphics::stage_profile::emit_process_entry();
    }
    let asset_index_span = unbound_graphics::stage_profile::StageSpan::begin();
    let manifest = if bundle_data_dir.is_null() {
        manifest::IosPackManifest::default()
    } else {
        let dir_str = unsafe { CStr::from_ptr(bundle_data_dir) }.to_string_lossy();
        let data_path = Path::new(dir_str.as_ref());
        resources::set_bundle_data_dir(data_path.to_path_buf());
        let manifest = manifest::load_from_data_dir(data_path);
        resources::load_from_data_dir(data_path, &manifest.unity_version);
        unified_render::load_precompiled_shaders(data_path);
        manifest
    };
    asset_index_span.finish("asset_index_init");

    plugins::init_graphics_interface();
    audio::init_device();
    ios_log_info(&format!(
        "unbound_ios_init '{}' ({}) v{} ({}) scenes={} managed={} plugins={}",
        manifest.product_name,
        manifest.bundle_identifier,
        manifest.version_name,
        manifest.build_number,
        manifest.scenes.len(),
        manifest.managed_assemblies.len(),
        manifest.native_plugins.len(),
    ));

    let mut state = engine()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    state.manifest = manifest;
    state.initialized = true;
    0
}

/// Attaches the `wgpu` Metal surface to `UnityAppController`'s `CAMetalLayer`, wires
/// `IUnityGraphicsMetal{,V1,V2}`, and notifies all statically registered rendering plugins.
/// Returns `0` on success, non-zero on failure.
///
/// # Safety
/// `ca_metal_layer` must be a valid `CAMetalLayer*` on iOS.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_attach_metal_layer(
    ca_metal_layer: *mut c_void,
    width: u32,
    height: u32,
) -> i32 {
    #[cfg(target_os = "ios")]
    {
        match unsafe { unified_render::attach_metal_layer(ca_metal_layer, width, height) } {
            Ok(()) => {
                plugins::notify_device_initialized();
                ios_log_info(&format!(
                    "Metal surface attached ({width}x{height}) via unified unbound-render"
                ));
                0
            }
            Err(err) => {
                ios_log_error(&format!("unbound_ios_attach_metal_layer failed: {err:#}"));
                -1
            }
        }
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (ca_metal_layer, width, height);
        plugins::notify_device_initialized();
        0
    }
}

/// Updates the Metal drawable size when the view's bounds or scale change.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_resize(width: u32, height: u32) {
    #[cfg(target_os = "ios")]
    unified_render::resize(width, height);
    #[cfg(not(target_os = "ios"))]
    let _ = (width, height);
}

/// Renders one frame on the `CADisplayLink` tick, draining queued `UnitySendMessage` items,
/// lifecycle events, ticking the AOT managed player loop, and running native rendering plugins.
/// Returns `0` on success.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_frame() -> i32 {
    let mut dispatched = messages::dispatch_pending_unity_messages();
    if dispatched == 0 && managed::has_send_message_hook() {
        for msg in messages::drain_unity_messages() {
            let _ = managed::dispatch_send_message(&msg.game_object, &msg.method, &msg.message);
            dispatched += 1;
        }
    }
    for ev in messages::drain_lifecycle_events() {
        ios_log_info(&format!("lifecycle {ev:?}"));
        let (code, payload) = ev.to_code_and_payload();
        managed::dispatch_lifecycle(code, payload);
    }

    let (paused, delta_time) = {
        let mut state = engine()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let now = Instant::now();
        let dt = state
            .last_frame_at
            .map(|prev| now.saturating_duration_since(prev).as_secs_f64())
            .unwrap_or(1.0 / 60.0)
            .clamp(1.0 / 240.0, 0.25);
        state.last_frame_at = Some(now);
        (state.paused, dt)
    };
    if paused {
        return 0;
    }

    // Tick the NativeAOT managed runtime outside the engine lock so scripts can safely call back
    // into UnitySendMessage / GL.IssuePluginEvent / native plugins without deadlocking.
    let _ = managed::tick_managed(delta_time);

    let mut state = engine()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if state.paused {
        return 0;
    }

    let pres_start = (state.frame_count == 0 && unbound_graphics::stage_profile::is_enabled())
        .then(Instant::now);
    #[cfg(target_os = "ios")]
    if let Err(err) = unified_render::present_latest_frame() {
        ios_log_error(&format!("present_latest_frame failed: {err:#}"));
        return -1;
    }
    state.frame_count += 1;
    if state.frame_count == 1 {
        if let Some(start) = pres_start {
            unbound_graphics::stage_profile::emit_first_frame_present(
                start.elapsed().as_secs_f64() * 1000.0,
            );
        }
        // Re-anchor the frame clock after frame #1 finishes so initial shader compilation or
        // boot work does not hand frame #2 a 250ms delta and trigger a FixedUpdate catch-up burst.
        state.last_frame_at = Some(Instant::now());
    } else {
        unbound_graphics::stage_profile::maybe_emit_burst();
    }
    if state.frame_count == 1 || (dispatched > 0 && state.frame_count <= 5) {
        ios_log_info(&format!(
            "rendered Metal frame #{} (dispatched_messages={dispatched})",
            state.frame_count
        ));
    }
    0
}

/// Pauses rendering (e.g. `applicationWillResignActive` / `applicationDidEnterBackground`).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_pause() {
    let mut state = engine()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if !state.paused {
        state.paused = true;
        drop(state);
        audio::pause_device();
        plugins::notify_before_reset();
    }
}

/// Resumes rendering (e.g. `applicationDidBecomeActive`).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_resume() {
    let mut state = engine()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if state.paused {
        state.paused = false;
        // Clear the pre-pause timestamp so the first resumed tick does not accumulate background
        // dwell time into a large delta_time / FixedUpdate spiral.
        state.last_frame_at = None;
        drop(state);
        audio::resume_device();
        plugins::notify_after_reset();
    }
}

/// Records `Application.targetFrameRate` from managed C# so `UnityAppController` can update
/// `CADisplayLink.preferredFramesPerSecond` / `preferredFrameRateRange`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_set_target_frame_rate(fps: i32) {
    unbound_mobile_runtime::input::set_target_frame_rate(fps);
}

/// Returns the latest `Application.targetFrameRate` requested by managed C# (`-1` = platform default).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_target_frame_rate() -> i32 {
    unbound_mobile_runtime::input::target_frame_rate()
}

/// Returns the effective iOS pacing target frame rate (`<= 0` resolves to 30 FPS per Unity 6000.0).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_effective_target_frame_rate() -> i32 {
    unbound_mobile_runtime::input::effective_target_frame_rate()
}

/// Shuts down managed runtime, plugins, and Metal resources (`applicationWillTerminate`).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_shutdown() {
    managed::shutdown_managed();
    audio::shutdown_device();
    plugins::shutdown_plugins();
    let mut state = engine()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    ios_log_info(&format!(
        "unbound_ios_shutdown after {} frames",
        state.frame_count
    ));
    #[cfg(target_os = "ios")]
    unified_render::shutdown();
    state.initialized = false;
}

/// Records an iOS `UIApplicationDelegate` lifecycle or deep-link event.
///
/// # Safety
/// `payload`, if non-null, must point to a NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_lifecycle_event(kind: i32, payload: *const c_char) {
    let text = if payload.is_null() {
        None
    } else {
        Some(
            unsafe { CStr::from_ptr(payload) }
                .to_string_lossy()
                .into_owned(),
        )
    };
    if let Some(event) = messages::IosLifecycleEvent::from_code(kind, text) {
        // Events that pause or terminate the runloop (WillResignActive=2, DidEnterBackground=3,
        // WillTerminate=5, MemoryWarning=8) must be delivered immediately on the main thread
        // rather than waiting for the next CADisplayLink frame, which is paused right away.
        if matches!(kind, 2 | 3 | 5 | 8) && managed::is_booted() {
            // Drain any previously queued lifecycle events first so immediate pause/background/
            // terminate notifications can never overtake earlier foreground/active callbacks.
            for queued in messages::drain_lifecycle_events() {
                ios_log_info(&format!("lifecycle (flushed) {queued:?}"));
                let (q_code, q_payload) = queued.to_code_and_payload();
                managed::dispatch_lifecycle(q_code, q_payload);
            }
            ios_log_info(&format!("lifecycle (immediate) {event:?}"));
            let (code, payload) = event.to_code_and_payload();
            managed::dispatch_lifecycle(code, payload);
        } else {
            messages::enqueue_lifecycle_event(event);
        }
    }
}

/// Thread-safe `UnitySendMessage` queue entry point called by `UnityAppController` and native SDKs.
///
/// # Safety
/// Non-null pointers must reference valid NUL-terminated C strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_unity_send_message(
    obj: *const c_char,
    method: *const c_char,
    msg: *const c_char,
) {
    unsafe { messages::enqueue_unity_message_cstr(obj, method, msg) };
}

/// Standard Unity iOS C ABI entry point `UnitySendMessage(obj, method, msg)`.
///
/// # Safety
/// Non-null pointers must reference valid NUL-terminated C strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn UnitySendMessage(
    obj: *const c_char,
    method: *const c_char,
    msg: *const c_char,
) {
    unsafe { unbound_ios_unity_send_message(obj, method, msg) };
}

/// Standard Unity iOS static plugin registration entry point `UnityRegisterRenderingPluginV5`.
#[unsafe(no_mangle)]
pub extern "C" fn UnityRegisterRenderingPluginV5(
    load: Option<plugins::UnityPluginLoadFn>,
    unload: Option<plugins::UnityPluginUnloadFn>,
) {
    plugins::register_rendering_plugin_v5(load, unload);
}

/// Legacy Unity iOS static plugin registration entry point `UnityRegisterRenderingPlugin`.
#[unsafe(no_mangle)]
pub extern "C" fn UnityRegisterRenderingPlugin(
    load: Option<plugins::UnityPluginLoadFn>,
    unload: Option<plugins::UnityPluginUnloadFn>,
) {
    plugins::register_rendering_plugin_v5(load, unload);
}

/// Queues a plugin rendering callback (`GL.IssuePluginEvent`).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_issue_plugin_event(
    callback: Option<plugins::UnityRenderingEvent>,
    event_id: i32,
) {
    plugins::issue_plugin_event(callback, event_id);
}

/// Queues a plugin rendering callback with user data (`CommandBuffer.IssuePluginEventAndData`).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_issue_plugin_event_and_data(
    callback: Option<plugins::UnityRenderingEventAndData>,
    event_id: i32,
    data: *mut c_void,
) {
    plugins::issue_plugin_event_and_data(callback, event_id, data);
}

/// Registers a managed/native sink to receive drained `UnitySendMessage` items.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_set_message_callback(sink: Option<messages::MessageCallback>) {
    messages::set_message_sink(sink);
}

/// Registers an iOS `os_log`/`NSLog` sink for native & C# `Debug.Log` output.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_set_native_log_sink(sink: Option<managed::NativeLogSinkFn>) {
    managed::set_native_log_sink(sink);
}

/// Registers the NativeAOT managed runtime entry points (`Unbound.IosHost`).
///
/// # Safety
/// `hooks`, if non-null, must point to a valid `IosManagedHooks` struct.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_register_managed_hooks(
    hooks: *const managed::IosManagedHooks,
) {
    if !hooks.is_null() {
        managed::register_hooks(unsafe { *hooks });
    }
}

/// Boots the NativeAOT managed runtime, loading the packed scene and running `Awake`/`OnEnable`.
///
/// # Safety
/// Non-null string pointers must be valid NUL-terminated UTF-8 strings and `metrics` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_boot_managed(
    data_dir: *const c_char,
    docs_dir: *const c_char,
    cache_dir: *const c_char,
    metrics: *const managed::IosDeviceMetrics,
) -> i32 {
    let rc = unsafe { managed::boot_managed(data_dir, docs_dir, cache_dir, metrics) };
    if rc == 0 && managed::is_booted() {
        ios_log_info("NativeAOT managed runtime booted and initial scene activated");
    } else if rc != 0 {
        ios_log_error(&format!("NativeAOT managed runtime boot failed (rc={rc})"));
    }
    rc
}

/// Updates live iOS display metrics (`Screen.width/height/dpi/safeArea/orientation`, low-power).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_update_display_metrics(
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
    managed::update_display_metrics(
        width,
        height,
        dpi,
        safe_x,
        safe_y,
        safe_w,
        safe_h,
        orientation,
        low_power_mode,
    );
}

/// Updates live iOS display metrics and sensor-housing cutouts from raw UIKit `safeAreaInsets`
/// (in points) using `managed::compute_ios_safe_area_and_cutouts` as the single source of truth.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_update_display_metrics_from_insets(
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
    managed::update_display_metrics_from_insets(
        width,
        height,
        scale,
        dpi,
        inset_left_pt,
        inset_top_pt,
        inset_right_pt,
        inset_bottom_pt,
        orientation,
        low_power_mode,
    );
}

/// Returns the monotonically increasing iOS display-metrics version so managed `Screen` skips
/// redundant `display-info` RPC calls on steady-state frames.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_display_version() -> u64 {
    managed::display_version()
}

/// Updates the active iOS touch snapshot from `UnityMetalView`.
///
/// # Safety
/// When `count > 0`, `touches` must point to `count` valid `IosTouchPoint` elements.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_set_touches(
    touches: *const managed::IosTouchPoint,
    count: i32,
) {
    if touches.is_null() || count <= 0 {
        managed::set_touches(&[]);
        return;
    }
    let slice = unsafe { std::slice::from_raw_parts(touches, count as usize) };
    managed::set_touches(slice);
}

/// Receives C# `Debug.Log` / `LogWarning` / `LogError` / `LogException` lines via `__Internal` P/Invoke
/// and routes them to `os_log`/`NSLog` and `stderr`.
///
/// # Safety
/// When `length > 0`, `utf8` must point to `length` readable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_managed_log(level: i32, utf8: *const u8, length: i32) {
    if utf8.is_null() || length <= 0 {
        return;
    }
    let bytes = unsafe { std::slice::from_raw_parts(utf8, length as usize) };
    let text = String::from_utf8_lossy(bytes);
    let tag = match level {
        0 => "ERROR",
        1 => "ASSERT",
        2 => "WARN",
        4 => "EXCEPTION",
        _ => "LOG",
    };
    let formatted = format!("[Unbound][C#][{tag}] {text}");
    #[cfg(target_os = "ios")]
    {
        use std::io::Write;
        let _ = writeln!(std::io::stderr(), "{formatted}");
        managed::emit_native_log(level, &formatted);
    }
    #[cfg(not(target_os = "ios"))]
    tracing::info!("{formatted}");
}

/// Byte buffer owned by Rust and released via `unbound_ios_free_buffer`, matching
/// `managed/UnityEngine/Runtime/Native.cs` `NativeBuffer`.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeBuffer {
    pub data: *mut u8,
    pub length: i64,
}

impl NativeBuffer {
    fn empty() -> Self {
        Self {
            data: std::ptr::null_mut(),
            length: 0,
        }
    }

    pub(crate) fn from_vec(mut vec: Vec<u8>) -> Self {
        if vec.is_empty() {
            return Self::empty();
        }
        vec.shrink_to_fit();
        let boxed = vec.into_boxed_slice();
        let len = boxed.len() as i64;
        let ptr = Box::into_raw(boxed) as *mut u8;
        Self {
            data: ptr,
            length: len,
        }
    }
}

/// Frees a [`NativeBuffer`] previously allocated by `unbound_ios_call`, `unbound_ios_load_documents`,
/// or `unbound_ios_alloc_buffer`.
///
/// # Safety
/// `buf` must have been returned by this library and freed at most once.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_free_buffer(buf: NativeBuffer) {
    if buf.data.is_null() || buf.length <= 0 {
        return;
    }
    let slice = std::ptr::slice_from_raw_parts_mut(buf.data, buf.length as usize);
    let _ = unsafe { Box::from_raw(slice) };
}

/// Copies `len` bytes from `src` into a Rust-owned [`NativeBuffer`] (used to adapt CoreGraphics
/// image decode output to the uniform `NativeApi.ImageDecode` / `FreeBuffer` contract).
///
/// # Safety
/// When `len > 0`, `src` must point to `len` readable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_alloc_buffer(src: *const u8, len: i32) -> NativeBuffer {
    if src.is_null() || len <= 0 {
        return NativeBuffer::empty();
    }
    let bytes = unsafe { std::slice::from_raw_parts(src, len as usize) };
    NativeBuffer::from_vec(bytes.to_vec())
}

/// Dispatches an iOS `NativeApi.Call` (`asset-info`, `resources-find`, `shader-find`,
/// `builtin-resources`, `bundle-*`, `model-*`, and `audio-*`).
/// Returns `0` on success with UTF-8 JSON written to `out_buf`, or `1` with UTF-8 error text.
///
/// # Safety
/// Input pointers must be readable for their lengths; `out_buf` must be a valid writable pointer.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_call(
    method_utf8: *const u8,
    method_len: i32,
    request_utf8: *const u8,
    request_len: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 1;
    }
    if method_utf8.is_null() || method_len <= 0 {
        unsafe { *out_buf = NativeBuffer::from_vec(b"empty native method".to_vec()) };
        return 1;
    }
    let method_bytes = unsafe { std::slice::from_raw_parts(method_utf8, method_len as usize) };
    let method = String::from_utf8_lossy(method_bytes);
    let req_bytes = if request_utf8.is_null() || request_len <= 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(request_utf8, request_len as usize) }
    };
    let request = String::from_utf8_lossy(req_bytes);

    let result = if let Some(res) = resources::handle_native_call(method.as_ref(), request.as_ref())
    {
        res
    } else {
        bundles::handle_native_call(method.as_ref(), request.as_ref())
    };
    match result {
        Ok(resp) => {
            unsafe { *out_buf = NativeBuffer::from_vec(resp.into_bytes()) };
            0
        }
        Err(err) => {
            let msg = format!("{err:#}");
            unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
            1
        }
    }
}

/// Handles a binary `Native.CallBinary` request (`bundle-open`) on iOS without Base64 overhead.
///
/// # Safety
/// Input pointers must be readable for their lengths; `out_json` and `out_blob` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_call_binary(
    method: *const u8,
    method_len: i32,
    req: *const u8,
    req_len: i32,
    blob: *const u8,
    blob_len: i64,
    out_json: *mut NativeBuffer,
    out_blob: *mut NativeBuffer,
) -> i32 {
    if out_json.is_null() || out_blob.is_null() {
        return 1;
    }
    unsafe {
        *out_json = NativeBuffer::empty();
        *out_blob = NativeBuffer::empty();
    }
    if method.is_null() || method_len <= 0 {
        unsafe { *out_json = NativeBuffer::from_vec(b"empty binary method".to_vec()) };
        return 1;
    }
    let method_str =
        String::from_utf8_lossy(unsafe { std::slice::from_raw_parts(method, method_len as usize) });
    let req_str = if !req.is_null() && req_len > 0 {
        String::from_utf8_lossy(unsafe { std::slice::from_raw_parts(req, req_len as usize) })
            .into_owned()
    } else {
        String::new()
    };
    let blob_slice: &[u8] = if !blob.is_null() && blob_len > 0 {
        unsafe { std::slice::from_raw_parts(blob, blob_len as usize) }
    } else {
        &[]
    };

    match method_str.as_ref() {
        "bundle-open" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Req {
                #[serde(default)]
                crc: u32,
                #[serde(default)]
                report_crc: bool,
            }
            let parsed: Req = match serde_json::from_str(&req_str) {
                Ok(r) => r,
                Err(err) => {
                    let msg = format!("bundle-open invalid request: {err}");
                    unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
                    return 1;
                }
            };
            let opened =
                unbound_mobile_runtime::bundles::open_owned(blob_slice.to_vec(), parsed.crc);
            let reply = match opened {
                Ok(ok) => Ok(ok),
                Err(err) if parsed.report_crc => {
                    match err.downcast_ref::<unbound_bundle::bundle::CrcMismatch>() {
                        Some(m) => Ok(serde_json::json!({
                            "crcMismatch": { "expected": m.expected, "actual": m.actual }
                        })
                        .to_string()),
                        None => Err(err),
                    }
                }
                Err(err) => Err(err),
            };
            match reply {
                Ok(json_str) => {
                    unsafe { *out_json = NativeBuffer::from_vec(json_str.into_bytes()) };
                    0
                }
                Err(err) => {
                    let msg = format!("{err:#}");
                    unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
        }
        other => {
            if let Some(res) = unbound_mobile_runtime::rpc::handle_common_mobile_call_binary(
                other, &req_str, blob_slice,
            ) {
                match res {
                    Ok((json_str, out_bytes)) => {
                        unsafe {
                            *out_json = NativeBuffer::from_vec(json_str.into_bytes());
                            *out_blob = NativeBuffer::from_vec(out_bytes);
                        }
                        return 0;
                    }
                    Err(err) => {
                        let msg = format!("{err:#}");
                        ios_log_error(&msg);
                        unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
                        return 1;
                    }
                }
            }
            let msg = format!("unsupported iOS binary call '{other}'");
            ios_log_error(&msg);
            unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
            1
        }
    }
}

/// Decodes a Unity block-compressed texture level (BC/ETC2/ASTC/DXT) to RGBA8 (`flags == 0`),
/// HDR RGBA32F (`flags == 1`), or unsigned EAC16 normalized RGBA32F (`flags == 2`) via binary FFI.
///
/// # Safety
/// `blocks` must point to `blocks_len` readable bytes and `out_buf` must be a valid writable slot.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_texture_decode_blocks(
    format: i32,
    width: u32,
    height: u32,
    flags: u32,
    blocks: *const u8,
    blocks_len: i64,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 1;
    }
    unsafe { *out_buf = NativeBuffer::empty() };
    if blocks.is_null() || blocks_len <= 0 {
        unsafe {
            *out_buf = NativeBuffer::from_vec(b"invalid block texture decode arguments".to_vec())
        };
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(blocks, blocks_len as usize) };
    match unbound_mobile_runtime::rpc::decode_blocks_binary(
        format,
        width,
        height,
        flags,
        slice,
        resources::measured_eac16(),
    ) {
        Ok(decoded) => {
            unsafe { *out_buf = NativeBuffer::from_vec(decoded) };
            0
        }
        Err(err) => {
            let msg = format!("{err:#}");
            unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
            1
        }
    }
}

/// Decodes one texel from a single compressed texture block (`NativeApi.DecodeBlockTexel`).
///
/// # Safety
/// `block` must point to one complete compressed block for `format`; `output` must point to 4 `f32`s.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_decode_block_texel(
    format: i32,
    block: *const u8,
    index: u32,
    output: *mut f32,
) -> i32 {
    if block.is_null() || output.is_null() {
        return 0;
    }
    let Some((_, _, block_bytes)) = unbound_mobile_runtime::rpc::unity_block_geometry(format)
    else {
        return 0;
    };
    let slice = unsafe { std::slice::from_raw_parts(block, block_bytes) };
    let Some(pixel) =
        unbound_mobile_runtime::rpc::decode_block_texel(format, slice, index as usize)
    else {
        return 0;
    };
    unsafe { std::slice::from_raw_parts_mut(output, 4) }.copy_from_slice(&pixel);
    1
}

/// Encodes Unity bottom-up RGBA8 or RGBA32F pixels (`0` PNG, `1` JPG, `2` TGA) for `NativeApi.ImageEncode`.
///
/// # Safety
/// `pixels` must point to `width * height * (4 or 16)` readable bytes; `out_buf` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_image_encode(
    encoding: i32,
    quality: i32,
    pixels: *const u8,
    width: i32,
    height: i32,
    float: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 0;
    }
    unsafe { *out_buf = NativeBuffer::empty() };
    if pixels.is_null() || width <= 0 || height <= 0 {
        return 0;
    }
    let bpp = if float != 0 { 16usize } else { 4usize };
    let Some(byte_len) = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(bpp))
    else {
        return 0;
    };
    let slice = unsafe { std::slice::from_raw_parts(pixels, byte_len) };
    let Some(encoded) = unbound_mobile_runtime::rpc::image_encode(
        encoding,
        quality,
        slice,
        width as u32,
        height as u32,
        float != 0,
    ) else {
        return 0;
    };
    unsafe { *out_buf = NativeBuffer::from_vec(encoded) };
    1
}

/// Loads `YBinary` encoded documents for `NativeApi.LoadDocuments` (`bundle:*`, `umesh:*`,
/// `raw:*`, asset GUIDs, scene paths, or `.udoc` files).
/// Returns `0` on success, or `1` with UTF-8 error text in `out_buf`.
///
/// # Safety
/// Input key pointer must be readable for `key_len` bytes; `out_buf` must be a valid writable slot.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_load_documents(
    key_utf8: *const u8,
    key_len: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 1;
    }
    if key_utf8.is_null() || key_len <= 0 {
        unsafe { *out_buf = NativeBuffer::from_vec(b"empty document key".to_vec()) };
        return 1;
    }
    let key_bytes = unsafe { std::slice::from_raw_parts(key_utf8, key_len as usize) };
    let key = String::from_utf8_lossy(key_bytes);
    match resources::load_documents(key.as_ref()) {
        Ok(bytes) => {
            unsafe { *out_buf = NativeBuffer::from_vec(bytes) };
            0
        }
        Err(err) => {
            let msg = format!("{err:#}");
            unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
            1
        }
    }
}

/// Returns the native `unbound-jobs` C function table (`JobsApi`) for `Native.Initialize`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_jobs_api() -> *const c_void {
    std::ptr::from_ref(unbound_jobs::ffi::api()).cast()
}

/// Returns the native `unbound-world` SIMD C function table (`WorldApi`) for `Native.Initialize`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_world_api() -> *const c_void {
    #[cfg(target_os = "ios")]
    unbound_world::draw_table::set_direct_stream_sink(Some(
        unified_render::submit_direct_world_stream,
    ));
    std::ptr::from_ref(unbound_world::ffi::api()).cast()
}

/// Rasterizes a legacy `UnityEngine.Font` glyph into an 8-bit top-row-first coverage buffer.
///
/// # Safety
/// `out_info` and `out_buf` must be valid writable pointers.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_font_glyph(
    font: u64,
    codepoint: u32,
    size: f32,
    style: i32,
    out_info: *mut unbound_mobile_runtime::fonts::GlyphInfo,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_info.is_null() || out_buf.is_null() {
        return 0;
    }
    unsafe {
        *out_info = unbound_mobile_runtime::fonts::GlyphInfo::default();
        *out_buf = NativeBuffer::empty();
    }
    let Some((info, cov)) =
        unbound_mobile_runtime::fonts::render_legacy_glyph(font, codepoint, size, style)
    else {
        return 0;
    };
    unsafe {
        *out_info = info;
        if !cov.is_empty() {
            *out_buf = NativeBuffer::from_vec(cov);
        }
    }
    1
}

/// Returns the TrueType/OpenType glyph index for `codepoint` in `font` (or `0` if missing).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_font_glyph_index(font: u64, codepoint: u32) -> u32 {
    unbound_mobile_runtime::fonts::glyph_index(font, codepoint)
}

/// Rasterizes a TextCore/TMP glyph by glyph index for dynamic font atlases.
///
/// # Safety
/// `out_info` and `out_buf` must be valid writable pointers.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_font_render_glyph(
    font: u64,
    glyph: u32,
    pixel_size: i32,
    load_flags: i32,
    render_mode: i32,
    padding: i32,
    out_info: *mut unbound_mobile_runtime::fonts::TextCoreGlyphInfo,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_info.is_null() || out_buf.is_null() {
        return 0;
    }
    unsafe {
        *out_info = unbound_mobile_runtime::fonts::TextCoreGlyphInfo::default();
        *out_buf = NativeBuffer::empty();
    }
    let Some((info, pixels)) = unbound_mobile_runtime::fonts::render_textcore_glyph(
        font,
        glyph,
        pixel_size,
        load_flags,
        render_mode,
        padding,
    ) else {
        return 0;
    };
    unsafe {
        *out_info = info;
        if !pixels.is_empty() {
            *out_buf = NativeBuffer::from_vec(pixels);
        }
    }
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    static RECORDED_LIFECYCLE: Mutex<Vec<i32>> = Mutex::new(Vec::new());

    unsafe extern "C" fn fake_boot(
        _data: *const c_char,
        _docs: *const c_char,
        _cache: *const c_char,
        _metrics: *const managed::IosDeviceMetrics,
    ) -> i32 {
        0
    }

    unsafe extern "C" fn record_lifecycle(kind: i32, _payload: *const c_char) {
        RECORDED_LIFECYCLE.lock().unwrap().push(kind);
    }

    unsafe extern "C" fn fake_shutdown() {}

    #[test]
    fn immediate_lifecycle_event_flushes_earlier_queued_events_in_fifo_order() {
        let _mg = managed::TEST_LOCK.lock().unwrap();
        let _lg = messages::LIFECYCLE_TEST_LOCK.lock().unwrap();
        let _ = messages::drain_lifecycle_events();
        RECORDED_LIFECYCLE.lock().unwrap().clear();

        managed::register_hooks(managed::IosManagedHooks {
            boot: Some(fake_boot),
            tick: None,
            send_message: None,
            lifecycle: Some(record_lifecycle),
            shutdown: Some(fake_shutdown),
        });
        unsafe {
            assert_eq!(
                managed::boot_managed(
                    c"/tmp/Data".as_ptr(),
                    c"/tmp/Docs".as_ptr(),
                    c"/tmp/Cache".as_ptr(),
                    std::ptr::null(),
                ),
                0
            );
            // Queue foreground + active (deferred to next CADisplayLink), then immediately
            // interrupt with WillResignActive (2) before a render tick runs.
            unbound_ios_lifecycle_event(4, std::ptr::null()); // WillEnterForeground
            unbound_ios_lifecycle_event(1, std::ptr::null()); // DidBecomeActive
            unbound_ios_lifecycle_event(2, std::ptr::null()); // WillResignActive (immediate)
        }

        assert_eq!(*RECORDED_LIFECYCLE.lock().unwrap(), vec![4, 1, 2]);
        assert!(messages::drain_lifecycle_events().is_empty());

        managed::shutdown_managed();
    }

    #[test]
    fn ios_exposes_valid_world_and_jobs_native_apis() {
        let jobs_ptr = unbound_ios_jobs_api();
        assert!(
            !jobs_ptr.is_null(),
            "unbound_ios_jobs_api must return non-null"
        );
        let jobs_api = unsafe { &*(jobs_ptr as *const unbound_jobs::ffi::JobsApi) };
        assert_eq!(jobs_api.version, unbound_jobs::ffi::JOBS_API_VERSION);

        let world_ptr = unbound_ios_world_api();
        assert!(
            !world_ptr.is_null(),
            "unbound_ios_world_api must return non-null"
        );
        let world_api = unsafe { &*(world_ptr as *const unbound_world::ffi::WorldApi) };
        assert_eq!(world_api.version, unbound_world::ffi::WORLD_API_VERSION);
        let rw_ptr = (world_api.render_world_api)();
        assert!(
            !rw_ptr.is_null(),
            "WorldApi.render_world_api must return non-null"
        );
        assert_eq!(
            unsafe { (*rw_ptr).version },
            unbound_world::ffi::RENDER_WORLD_API_VERSION
        );
    }

    #[test]
    fn ios_native_call_serves_asset_info_resources_shaders_and_documents() {
        let _guard = resources::TEST_INDEX_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let tmp = std::env::temp_dir().join(format!("unbound_ios_res_test_{}", std::process::id()));
        let unbound_dir = tmp.join("unbound");
        std::fs::create_dir_all(&unbound_dir).unwrap();
        let doc_bytes = b"YDOC_TEST_PAYLOAD";
        std::fs::write(unbound_dir.join("scene0.udoc"), doc_bytes).unwrap();
        let mut raw_uyb2 = b"UYB2".to_vec();
        for _ in 0..64 {
            raw_uyb2.extend_from_slice(b"Transform\0m_LocalPosition\0m_LocalRotation\0");
        }
        let compressed_udoc = unbound_bundle::udoc::encode(&raw_uyb2).unwrap();
        assert_eq!(
            &compressed_udoc[..4],
            unbound_bundle::udoc::UDOC_LZ4_MAGIC,
            "expected UDZ1 compression"
        );
        std::fs::write(unbound_dir.join("scene1.udoc"), &compressed_udoc).unwrap();
        let res_json = serde_json::json!({
            "resources": [
                { "resource_path": "UI/HUD", "guid": "aaaa1111bbbb2222cccc3333dddd4444", "asset_path": "Assets/Resources/UI/HUD.prefab", "kind": "prefab" }
            ],
            "assets": {
                "aaaa1111bbbb2222cccc3333dddd4444": {
                    "path": "Assets/Resources/UI/HUD.prefab",
                    "kind": "prefab",
                    "main_file_id": 100100000,
                    "doc_path": "scene0.udoc",
                    "raw_path": ""
                }
            },
            "scenes": [
                { "name": "Main", "path": "Assets/Scenes/Main.unity", "guid": "99998888777766665555444433332222", "build_index": 0, "doc_path": "scene0.udoc" },
                { "name": "Compressed", "path": "Assets/Scenes/Compressed.unity", "guid": "88887777666655554444333322221111", "build_index": 1, "doc_path": "scene1.udoc" }
            ],
            "shader_guids": {
                "12341234123412341234123412341234": "Custom/TestShader"
            }
        });
        std::fs::write(unbound_dir.join("resources.json"), res_json.to_string()).unwrap();

        resources::load_from_data_dir(&tmp, "6000.0.71f1");

        let call = |method: &str, req: &str| -> String {
            let mut buf = NativeBuffer::empty();
            let rc = unsafe {
                unbound_ios_call(
                    method.as_ptr(),
                    method.len() as i32,
                    req.as_ptr(),
                    req.len() as i32,
                    &mut buf,
                )
            };
            assert_eq!(rc, 0, "unbound_ios_call('{method}') failed");
            let text = unsafe {
                std::str::from_utf8(std::slice::from_raw_parts(buf.data, buf.length as usize))
                    .unwrap()
                    .to_string()
            };
            unsafe { unbound_ios_free_buffer(buf) };
            text
        };

        let info: serde_json::Value = serde_json::from_str(&call(
            "asset-info",
            r#"{"guid":"aaaa1111bbbb2222cccc3333dddd4444"}"#,
        ))
        .unwrap();
        assert_eq!(info["kind"], "prefab");
        assert_eq!(info["mainFileId"], 100100000);

        let found: serde_json::Value = serde_json::from_str(&call(
            "resources-find",
            r#"{"path":"UI/HUD","folder":false}"#,
        ))
        .unwrap();
        assert_eq!(found.as_array().unwrap().len(), 1);
        assert_eq!(found[0]["guid"], "aaaa1111bbbb2222cccc3333dddd4444");

        let sh_guid: String =
            serde_json::from_str(&call("shader-find", r#"{"name":"Custom/TestShader"}"#)).unwrap();
        assert_eq!(sh_guid, "12341234123412341234123412341234");

        let builtins: serde_json::Value =
            serde_json::from_str(&call("builtin-resources", "{}")).unwrap();
        assert!(builtins["extra"].is_object());
        assert!(builtins["default"].is_object());

        let mut doc_buf = NativeBuffer::empty();
        let key = "Assets/Scenes/Main.unity";
        let rc =
            unsafe { unbound_ios_load_documents(key.as_ptr(), key.len() as i32, &mut doc_buf) };
        assert_eq!(rc, 0);
        let loaded = unsafe { std::slice::from_raw_parts(doc_buf.data, doc_buf.length as usize) };
        assert_eq!(loaded, doc_bytes);
        unsafe { unbound_ios_free_buffer(doc_buf) };

        let mut comp_buf = NativeBuffer::empty();
        let comp_key = "Assets/Scenes/Compressed.unity";
        let comp_rc = unsafe {
            unbound_ios_load_documents(comp_key.as_ptr(), comp_key.len() as i32, &mut comp_buf)
        };
        assert_eq!(comp_rc, 0);
        let comp_loaded =
            unsafe { std::slice::from_raw_parts(comp_buf.data, comp_buf.length as usize) };
        assert_eq!(comp_loaded, raw_uyb2.as_slice());
        unsafe { unbound_ios_free_buffer(comp_buf) };

        // Reject path traversal and absolute paths on direct and raw: document keys.
        assert!(resources::load_documents("../escape.udoc").is_err());
        assert!(resources::load_documents("raw:../../escape.udoc").is_err());
        assert!(resources::load_documents("/etc/passwd.udoc").is_err());
        assert!(resources::load_documents("raw:a\\..\\..\\escape.udoc").is_err());

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn ios_target_frame_rate_defaults_to_30_and_updates_dynamically() {
        unbound_ios_set_target_frame_rate(-1);
        assert_eq!(unbound_ios_target_frame_rate(), -1);
        assert_eq!(unbound_ios_effective_target_frame_rate(), 30);

        for explicit in [60, 120, 24] {
            unbound_ios_set_target_frame_rate(explicit);
            assert_eq!(unbound_ios_target_frame_rate(), explicit);
            assert_eq!(unbound_ios_effective_target_frame_rate(), explicit);
        }

        unbound_ios_set_target_frame_rate(-1);
        assert_eq!(unbound_ios_target_frame_rate(), -1);
        assert_eq!(unbound_ios_effective_target_frame_rate(), 30);
    }

    static RECORDED_MESSAGES: Mutex<Vec<(String, String, String)>> = Mutex::new(Vec::new());

    unsafe extern "C" fn record_send_message(
        obj: *const c_char,
        method: *const c_char,
        msg: *const c_char,
    ) -> i32 {
        let read = |p: *const c_char| -> String {
            if p.is_null() {
                String::new()
            } else {
                unsafe { CStr::from_ptr(p) }.to_string_lossy().into_owned()
            }
        };
        RECORDED_MESSAGES
            .lock()
            .unwrap()
            .push((read(obj), read(method), read(msg)));
        1
    }

    #[test]
    fn render_frame_dispatches_unity_send_message_to_managed_hook_in_fifo_order() {
        let _mg = managed::TEST_LOCK.lock().unwrap();
        let _lg = messages::LIFECYCLE_TEST_LOCK.lock().unwrap();
        messages::set_message_sink(None);
        let _ = messages::drain_unity_messages();
        let _ = messages::drain_lifecycle_events();
        RECORDED_MESSAGES.lock().unwrap().clear();

        // Messages queued before managed boot must stay buffered across frames until boot finishes.
        unsafe {
            UnitySendMessage(
                c"Usercentrics".as_ptr(),
                c"HandleInitSuccess".as_ptr(),
                c"{\"ready\":true}".as_ptr(),
            );
        }
        assert_eq!(unbound_ios_render_frame(), 0);
        assert!(
            RECORDED_MESSAGES.lock().unwrap().is_empty(),
            "messages must not be dropped before managed runtime boots"
        );

        managed::register_hooks(managed::IosManagedHooks {
            boot: Some(fake_boot),
            tick: None,
            send_message: Some(record_send_message),
            lifecycle: None,
            shutdown: Some(fake_shutdown),
        });
        unsafe {
            assert_eq!(
                managed::boot_managed(
                    c"/tmp/Data".as_ptr(),
                    c"/tmp/Docs".as_ptr(),
                    c"/tmp/Cache".as_ptr(),
                    std::ptr::null(),
                ),
                0
            );
            UnitySendMessage(
                c"UnityFacebookSDKPlugin".as_ptr(),
                c"OnInitComplete".as_ptr(),
                c"{}".as_ptr(),
            );
        }

        assert_eq!(unbound_ios_render_frame(), 0);
        assert_eq!(
            *RECORDED_MESSAGES.lock().unwrap(),
            vec![
                (
                    "Usercentrics".to_string(),
                    "HandleInitSuccess".to_string(),
                    "{\"ready\":true}".to_string(),
                ),
                (
                    "UnityFacebookSDKPlugin".to_string(),
                    "OnInitComplete".to_string(),
                    "{}".to_string(),
                ),
            ]
        );
        assert!(messages::drain_unity_messages().is_empty());

        managed::shutdown_managed();
    }

    #[test]
    fn ios_binary_ffi_decodes_blocks_texel_and_encodes_png_and_rejects_unknown_binary_method() {
        let mut out_json = NativeBuffer::empty();
        let mut out_blob = NativeBuffer::empty();
        let method = "unknown-binary-rpc";
        let rc = unsafe {
            unbound_ios_call_binary(
                method.as_ptr(),
                method.len() as i32,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &mut out_json,
                &mut out_blob,
            )
        };
        assert_eq!(rc, 1);
        let msg = unsafe {
            String::from_utf8_lossy(std::slice::from_raw_parts(
                out_json.data,
                out_json.length as usize,
            ))
            .into_owned()
        };
        assert!(msg.contains("unsupported iOS binary call"));
        unsafe {
            unbound_ios_free_buffer(out_json);
            unbound_ios_free_buffer(out_blob);
        }

        // ASTC 4x4 HDR void-extent block (RGBA = 3.0, 1.5, 0.5, 1.0)
        let mut block = [0u8; 16];
        block[0] = 0xFC;
        block[1] = 0xFF;
        block[2..8].fill(0xFF);
        for (i, v) in [3.0f32, 1.5, 0.5, 1.0].iter().enumerate() {
            block[8 + i * 2..10 + i * 2]
                .copy_from_slice(&unbound_bundle::utex::f32_to_f16(*v).to_le_bytes());
        }
        let mut hdr_buf = NativeBuffer::empty();
        let rc_hdr = unsafe {
            unbound_ios_texture_decode_blocks(66, 4, 4, 1, block.as_ptr(), 16, &mut hdr_buf)
        };
        assert_eq!(rc_hdr, 0);
        assert_eq!(hdr_buf.length, (4 * 4 * 16) as i64);
        unsafe { unbound_ios_free_buffer(hdr_buf) };

        let mut texel = [0.0f32; 4];
        let rc_texel =
            unsafe { unbound_ios_decode_block_texel(66, block.as_ptr(), 0, texel.as_mut_ptr()) };
        assert_eq!(rc_texel, 1);
        assert!((texel[0] - 3.0).abs() < 1e-3);

        // PNG encode round-trip
        let rgba = [255u8, 0, 0, 255];
        let mut png_buf = NativeBuffer::empty();
        let rc_png =
            unsafe { unbound_ios_image_encode(0, 75, rgba.as_ptr(), 1, 1, 0, &mut png_buf) };
        assert_eq!(rc_png, 1);
        let png_bytes =
            unsafe { std::slice::from_raw_parts(png_buf.data, png_buf.length as usize) };
        assert_eq!(&png_bytes[..8], b"\x89PNG\r\n\x1a\n");
        unsafe { unbound_ios_free_buffer(png_buf) };
    }
}
