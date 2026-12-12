//! Standalone iOS static runtime library (`libunbound_ios.a`):
//! - `wgpu` Metal surface attached to `UnityAppController`'s `CAMetalLayer`
//! - `IUnityInterfaces`, `IUnityGraphics`, `IUnityGraphicsMetal` / `V1` / `V2`, and
//!   `UnityRegisterRenderingPluginV5` / `UnityRegisterRenderingPlugin`
//! - Thread-safe `UnitySendMessage` queue and `UIApplicationDelegate` lifecycle bridge
//!   (`didFinishLaunchingWithOptions`, `didBecomeActive`, `willResignActive`, `openURL`,
//!   `continueUserActivity`)
pub mod audio;
pub mod bundles;
pub mod gfx;
pub mod managed;
pub mod manifest;
pub mod messages;
#[cfg(target_os = "ios")]
pub mod metal_plugin;
pub mod plugins;
#[cfg(target_os = "ios")]
pub mod renderer;
pub mod resources;

use std::ffi::{CStr, c_char, c_void};
use std::path::Path;
use std::sync::{Mutex, OnceLock};
use std::time::Instant;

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
    #[cfg(target_os = "ios")]
    renderer: Option<renderer::IosMetalRenderer>,
    paused: bool,
    frame_count: u64,
    last_frame_at: Option<Instant>,
    initialized: bool,
}

impl Default for IosEngineState {
    fn default() -> Self {
        Self {
            manifest: manifest::IosPackManifest::default(),
            #[cfg(target_os = "ios")]
            renderer: None,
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
    let manifest = if bundle_data_dir.is_null() {
        manifest::IosPackManifest::default()
    } else {
        let dir_str = unsafe { CStr::from_ptr(bundle_data_dir) }.to_string_lossy();
        let data_path = Path::new(dir_str.as_ref());
        gfx::set_bundle_data_dir(data_path.to_path_buf());
        let manifest = manifest::load_from_data_dir(data_path);
        resources::load_from_data_dir(data_path, &manifest.unity_version);
        manifest
    };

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
        let manifest = {
            let state = engine()
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            state.manifest.clone()
        };
        match unsafe { renderer::IosMetalRenderer::new(ca_metal_layer, width, height, &manifest) } {
            Ok(renderer) => {
                {
                    let mut state = engine()
                        .lock()
                        .unwrap_or_else(|poisoned| poisoned.into_inner());
                    state.renderer = Some(renderer);
                }
                plugins::notify_device_initialized();
                ios_log_info(&format!(
                    "Metal surface attached ({width}x{height}) and plugins initialized"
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
    {
        let mut state = engine()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if let Some(renderer) = &mut state.renderer {
            renderer.resize(width, height);
        }
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (width, height);
}

/// Renders one frame on the `CADisplayLink` tick, draining queued `UnitySendMessage` items,
/// lifecycle events, ticking the AOT managed player loop, and running native rendering plugins.
/// Returns `0` on success.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_frame() -> i32 {
    let dispatched = messages::dispatch_pending_unity_messages();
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

    #[cfg(target_os = "ios")]
    if let Some(renderer) = &mut state.renderer {
        if let Err(err) = renderer.render_frame() {
            ios_log_error(&format!("render_frame failed: {err:#}"));
            return -1;
        }
    }
    state.frame_count += 1;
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
        drop(state);
        audio::resume_device();
        plugins::notify_after_reset();
    }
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
    {
        state.renderer = None;
    }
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

/// Uploads interleaved 48-byte vertices and `u32` indices for a mesh from managed code.
///
/// # Safety
/// `vertices` must point to `vertex_count` valid `IosVertex` items and `indices` to `index_count`
/// valid `u32` items.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_upload_mesh(
    mesh_id: u32,
    vertices: *const gfx::IosVertex,
    vertex_count: u32,
    indices: *const u32,
    index_count: u32,
) {
    if mesh_id == 0
        || vertices.is_null()
        || indices.is_null()
        || vertex_count == 0
        || index_count == 0
    {
        return;
    }
    let v = unsafe { std::slice::from_raw_parts(vertices, vertex_count as usize) };
    let i = unsafe { std::slice::from_raw_parts(indices, index_count as usize) };
    gfx::queue_mesh_upload(mesh_id, v, i);
}

/// Uploads an uncompressed RGBA8 2D texture from managed code (`Texture2D`).
///
/// # Safety
/// `pixels` must point to at least `byte_len` readable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_upload_texture_rgba(
    tex_id: u32,
    width: u32,
    height: u32,
    srgb: i32,
    wrap_mode: u32,
    filter_mode: u32,
    pixels: *const u8,
    byte_len: u32,
) {
    if tex_id == 0 || pixels.is_null() || byte_len == 0 {
        return;
    }
    let bytes = unsafe { std::slice::from_raw_parts(pixels, byte_len as usize) };
    gfx::queue_texture_rgba(
        tex_id,
        width,
        height,
        srgb != 0,
        wrap_mode,
        filter_mode,
        bytes,
    );
}

/// Loads a host-packed `.utex` (ASTC or RGBA8 with mipmaps) directly from
/// `Data/unbound/<rel_path>` into the Metal GPU texture cache. Returns `0` on success.
///
/// # Safety
/// `rel_path_utf8` must be a valid NUL-terminated UTF-8 path string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_load_packed_texture(
    tex_id: u32,
    rel_path_utf8: *const c_char,
) -> i32 {
    if tex_id == 0 || rel_path_utf8.is_null() {
        return -1;
    }
    let rel = unsafe { CStr::from_ptr(rel_path_utf8) }.to_string_lossy();
    match gfx::queue_packed_texture(tex_id, rel.as_ref()) {
        Ok((w, h, fmt)) => {
            ios_log_info(&format!(
                "Loaded packed iOS texture id={tex_id} '{rel}' ({w}x{h}, fmt={fmt:?})"
            ));
            0
        }
        Err(err) => {
            ios_log_error(&format!("failed to load packed texture '{}': {err:#}", rel));
            -1
        }
    }
}

/// Begins a new multi-pass Metal frame with shared scene lights and ambient color.
///
/// # Safety
/// Non-null pointers must reference valid arrays of the specified counts for the duration of the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_begin_frame(
    lights: *const gfx::IosLightData,
    light_count: u32,
    ambient_rgba: *const f32,
) {
    let light_slice = if lights.is_null() || light_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(lights, (light_count as usize).min(8)) }
    };
    let ambient = if ambient_rgba.is_null() {
        [0.22, 0.25, 0.30, 1.0]
    } else {
        let a = unsafe { std::slice::from_raw_parts(ambient_rgba, 4) };
        [a[0], a[1], a[2], a[3]]
    };
    gfx::begin_frame(light_slice, ambient);
}

/// Ensures an offscreen Metal `RenderTexture` color+depth attachment exists at `(width, height)`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_gfx_ensure_render_target(
    tex_id: u32,
    width: u32,
    height: u32,
    wrap_mode: u32,
    filter_mode: u32,
) {
    gfx::queue_ensure_render_target(tex_id, width, height, wrap_mode, filter_mode);
}

/// Releases a GPU texture or offscreen `RenderTexture` from the Metal cache.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_gfx_release_texture(tex_id: u32) {
    gfx::queue_texture_release(tex_id);
}

/// Begins a camera or overlay render pass inside the current frame targeting the screen.
///
/// # Safety
/// `clear_rgba`, `view_proj_16`, and `camera_pos_4`, if non-null, must point to 4, 16, and 4 floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_begin_pass(
    clear_flags: u32,
    clear_rgba: *const f32,
    view_proj_16: *const f32,
    camera_pos_4: *const f32,
) {
    unsafe {
        unbound_ios_gfx_begin_pass_target(
            0,
            0,
            0,
            clear_flags,
            clear_rgba,
            view_proj_16,
            camera_pos_4,
        );
    }
}

/// Begins a render pass targeting either the screen (`target_texture_id == 0`) or an offscreen
/// `RenderTexture` (`target_texture_id != 0`).
///
/// # Safety
/// `clear_rgba`, `view_proj_16`, and `camera_pos_4`, if non-null, must point to 4, 16, and 4 floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_begin_pass_target(
    target_texture_id: u32,
    target_width: u32,
    target_height: u32,
    clear_flags: u32,
    clear_rgba: *const f32,
    view_proj_16: *const f32,
    camera_pos_4: *const f32,
) {
    let clear_color = if clear_rgba.is_null() {
        [0.192, 0.302, 0.475, 1.0]
    } else {
        let c = unsafe { std::slice::from_raw_parts(clear_rgba, 4) };
        [c[0], c[1], c[2], c[3]]
    };
    let mut vp = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    if !view_proj_16.is_null() {
        vp.copy_from_slice(unsafe { std::slice::from_raw_parts(view_proj_16, 16) });
    }
    let camera_pos = if camera_pos_4.is_null() {
        [0.0, 0.0, -10.0, 1.0]
    } else {
        let p = unsafe { std::slice::from_raw_parts(camera_pos_4, 4) };
        [p[0], p[1], p[2], p[3]]
    };
    gfx::begin_pass_target(
        target_texture_id,
        target_width,
        target_height,
        clear_flags,
        clear_color,
        vp,
        camera_pos,
    );
}

/// Marks the active render pass as a ScreenSpaceOverlay UI pass (excluded from 3D shadow passes).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_gfx_mark_pass_overlay() {
    gfx::mark_pass_overlay();
}

/// Appends draw items to the current render pass.
///
/// # Safety
/// When `draw_count > 0`, `draws` must point to `draw_count` valid `IosDrawItem` structs.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_gfx_submit_pass_draws(
    draws: *const gfx::IosDrawItem,
    draw_count: u32,
) {
    if draws.is_null() || draw_count == 0 {
        return;
    }
    let slice = unsafe { std::slice::from_raw_parts(draws, draw_count as usize) };
    gfx::submit_pass_draws(slice);
}

/// Finalizes and commits the current multi-pass frame for Metal rendering.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_gfx_finish_frame() {
    gfx::finish_frame();
}

/// Queues the shared inward-facing unit skybox cube (full 6-face mesh + per-face meshes) built
/// natively in `unbound_mobile_runtime::skybox`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_gfx_ensure_skybox_meshes(full_cube_id: u32, face_mesh_base_id: u32) {
    gfx::queue_skybox_meshes(full_cube_id, face_mesh_base_id);
}

/// Partitions and sorts draw keys natively in `unbound_mobile_runtime::batching` (zero alloc).
///
/// # Safety
/// `keys` must point to `count` valid `DrawSortKey`s; `out_opaque` and `out_transparent` must
/// each point to writable buffers of at least `count` `u32` elements.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_sort_draw_keys(
    keys: *const unbound_mobile_runtime::batching::DrawSortKey,
    count: i32,
    out_opaque: *mut u32,
    out_opaque_count: *mut i32,
    out_transparent: *mut u32,
    out_transparent_count: *mut i32,
) {
    unsafe {
        unbound_mobile_runtime::batching::sort_draw_keys_ffi(
            keys,
            count,
            out_opaque,
            out_opaque_count,
            out_transparent,
            out_transparent_count,
        );
    }
}

/// Packs up to `max_out` raw scene lights into `MobileLightData` natively in Rust.
///
/// # Safety
/// `raw` must point to `raw_count` valid `RawSceneLight`s and `out` to `max_out` writable slots.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_pack_lights(
    raw: *const unbound_mobile_runtime::lighting::RawSceneLight,
    raw_count: i32,
    out: *mut gfx::IosLightData,
    max_out: i32,
) -> i32 {
    if out.is_null() || max_out <= 0 {
        return 0;
    }
    let raw_slice = if raw.is_null() || raw_count <= 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(raw, raw_count as usize) }
    };
    let out_slice = unsafe { std::slice::from_raw_parts_mut(out, max_out as usize) };
    unbound_mobile_runtime::lighting::pack_mobile_lights(raw_slice, out_slice) as i32
}

/// Computes per-pass 3D PBR lighting, closest local lights, and directional shadow frustum matrix
/// natively in `unbound_mobile_runtime::lighting` and installs it on the active Metal render pass.
///
/// # Safety
/// `input` must point to a valid `SceneLightingInput`, and `lights` (if non-null) to `light_count`
/// valid `RawSceneLight`s.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_build_and_set_pass_lighting(
    input: *const unbound_mobile_runtime::lighting::SceneLightingInput,
    lights: *const unbound_mobile_runtime::lighting::RawSceneLight,
    light_count: i32,
) {
    if input.is_null() {
        return;
    }
    let input_val = unsafe { &*input };
    let light_slice = if lights.is_null() || light_count <= 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(lights, light_count as usize) }
    };
    let lighting =
        unbound_mobile_runtime::lighting::build_scene_lighting_uniform(input_val, light_slice);
    gfx::set_pass_lighting(lighting);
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

    fn from_vec(mut vec: Vec<u8>) -> Self {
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
    std::ptr::from_ref(unbound_world::ffi::api()).cast()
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
        let tmp = std::env::temp_dir().join(format!("unbound_ios_res_test_{}", std::process::id()));
        let unbound_dir = tmp.join("unbound");
        std::fs::create_dir_all(&unbound_dir).unwrap();
        let doc_bytes = b"YDOC_TEST_PAYLOAD";
        std::fs::write(unbound_dir.join("scene0.udoc"), doc_bytes).unwrap();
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
                { "name": "Main", "path": "Assets/Scenes/Main.unity", "guid": "99998888777766665555444433332222", "build_index": 0, "doc_path": "scene0.udoc" }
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

        // Reject path traversal and absolute paths on direct and raw: document keys.
        assert!(resources::load_documents("../escape.udoc").is_err());
        assert!(resources::load_documents("raw:../../escape.udoc").is_err());
        assert!(resources::load_documents("/etc/passwd.udoc").is_err());
        assert!(resources::load_documents("raw:a\\..\\..\\escape.udoc").is_err());

        let _ = std::fs::remove_dir_all(&tmp);
    }
}
