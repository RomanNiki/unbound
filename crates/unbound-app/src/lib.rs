//! The windowed player: a `winit` + `wgpu` host that drives the game's frames on the main thread
//! and executes the managed engine's rendering commands with Unity's shaders compiled from their
//! sources.
//!
//! ```text
//! main thread (winit event loop)                       render thread (GpuBackend)
//! ──────────────────────────────                       ──────────────────────────
//! FrameDriver::frame ─calls─▶ GpuBackend ─▶ UnityRenderer   Presenter: shows the latest frame
//!                              (encodes and queues on the GPU)
//! ```
pub use unbound_render::backend;
pub mod input;
pub mod overlay;
#[cfg(feature = "remote")]
pub mod remote;
pub mod render;
pub use unbound_shaders::{materials, shaderlab};

mod host_display;
mod host_ime;
#[cfg(target_os = "linux")]
mod host_keyboard;
mod host_pen;
mod host_pointer;
#[cfg(target_os = "macos")]
mod macos_activity;

/// Opens the host keymap before the managed keyboard is discovered.
pub fn initialize_keyboard() {
    #[cfg(target_os = "linux")]
    host_keyboard::initialize();
}

/// Initializes host input-method state before the first frame runs (macOS and Linux X11).
pub fn initialize_ime() {
    #[cfg(target_os = "macos")]
    {
        host_ime::initialize();
        unbound_runtime::ime::attach(true);
        host_ime::poll_selected();
    }
    #[cfg(target_os = "linux")]
    {
        if host_ime::is_x11_session() {
            unbound_runtime::ime::attach(true);
        }
    }
}

use anyhow::{Context, Result};
use backend::GpuBackend;
use std::{
    collections::HashMap,
    path::PathBuf,
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};
pub use unbound_runtime::{FrameInput, KeyEvent, PenEvent};
use winit::{
    application::ApplicationHandler,
    dpi::{LogicalPosition, LogicalSize, PhysicalPosition, PhysicalSize},
    event::{
        DeviceEvent, DeviceId, ElementState, Ime, Modifiers, MouseButton, MouseScrollDelta,
        WindowEvent,
    },
    event_loop::{ActiveEventLoop, ControlFlow, EventLoop},
    keyboard::{Key, KeyCode, ModifiersKeyState, NamedKey, PhysicalKey},
    monitor::MonitorHandle,
    window::{Cursor, CursorGrabMode, CursorIcon, CustomCursor, Window, WindowId},
};

/// Two-dimensional `f32` vector for window/input coordinates.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Vec2 {
    pub x: f32,
    pub y: f32,
}

impl Vec2 {
    pub const ZERO: Self = Self { x: 0.0, y: 0.0 };

    pub const fn new(x: f32, y: f32) -> Self {
        Self { x, y }
    }
}

impl From<[f32; 2]> for Vec2 {
    fn from([x, y]: [f32; 2]) -> Self {
        Self { x, y }
    }
}

impl std::ops::Add for Vec2 {
    type Output = Self;
    fn add(self, rhs: Self) -> Self {
        Self::new(self.x + rhs.x, self.y + rhs.y)
    }
}

impl std::ops::AddAssign for Vec2 {
    fn add_assign(&mut self, rhs: Self) {
        self.x += rhs.x;
        self.y += rhs.y;
    }
}

impl std::ops::Sub for Vec2 {
    type Output = Self;
    fn sub(self, rhs: Self) -> Self {
        Self::new(self.x - rhs.x, self.y - rhs.y)
    }
}

impl std::ops::Mul<f32> for Vec2 {
    type Output = Self;
    fn mul(self, rhs: f32) -> Self {
        Self::new(self.x * rhs, self.y * rhs)
    }
}

impl std::ops::Mul for Vec2 {
    type Output = Self;
    fn mul(self, rhs: Self) -> Self {
        Self::new(self.x * rhs.x, self.y * rhs.y)
    }
}

impl std::ops::Div<f32> for Vec2 {
    type Output = Self;
    fn div(self, rhs: f32) -> Self {
        Self::new(self.x / rhs, self.y / rhs)
    }
}

/// What produces frames: the managed game, or a synthetic producer (tests, demos). Called on
/// the main thread only.
pub trait FrameDriver: 'static {
    /// Runs one frame; false when the game asked to quit.
    fn frame(&mut self, input: &FrameInput) -> bool;
    fn shutdown(&mut self);
    /// Process exit code requested via `Application.Quit(exitCode)`, if any.
    fn exit_code(&self) -> Option<i32> {
        None
    }
    /// Whether wall-clock frame pacing applies (false under scripted `--fixed-fps`).
    fn is_wall_clock_paced(&self) -> bool {
        true
    }
}

impl FrameDriver for unbound_runtime::Game {
    fn frame(&mut self, input: &FrameInput) -> bool {
        // Edits made since the last frame are patched in between frames, as in the Editor; one
        // that cannot be patched ends the session for a restart.
        self.apply_changes();
        if unbound_runtime::restart_requested() {
            return false;
        }
        unbound_runtime::Game::frame(self, input)
    }

    fn shutdown(&mut self) {
        unbound_runtime::Game::shutdown(self);
    }

    fn exit_code(&self) -> Option<i32> {
        unbound_runtime::Game::exit_code(self)
    }

    fn is_wall_clock_paced(&self) -> bool {
        !self.has_fixed_delta()
    }
}

impl FrameDriver for unbound_runtime::standalone_pack::StandaloneGame {
    fn frame(&mut self, input: &FrameInput) -> bool {
        unbound_runtime::standalone_pack::StandaloneGame::frame(self, input)
    }

    fn shutdown(&mut self) {
        unbound_runtime::standalone_pack::StandaloneGame::shutdown(self);
    }

    fn exit_code(&self) -> Option<i32> {
        unbound_runtime::standalone_pack::StandaloneGame::exit_code(self)
    }

    fn is_wall_clock_paced(&self) -> bool {
        !self.has_fixed_delta()
    }
}

#[derive(Debug, Clone)]
pub struct AppOptions {
    pub title: String,
    /// Window size in physical pixels.
    pub width: u32,
    pub height: u32,
    /// Write the image of the last frame here (PNG) and exit.
    pub screenshot: Option<PathBuf>,
    /// Run this many frames, then exit (after the screenshot, if any).
    pub frames: Option<u32>,
    /// Write the image after these frames (PNG) and keep running.
    pub snapshots: Vec<(u32, PathBuf)>,
    /// Where the project's `.shader` files are (its `Assets` and package roots).
    pub shader_roots: Vec<PathBuf>,
    /// How shader programs compile.
    pub shader_compiler: Option<unbound_shaders::Settings>,
    /// Optional host-precompiled `shaders.ushader` index for standalone desktop players.
    pub precompiled_shaders: Option<Arc<unbound_shaders::bundle::PrecompiledShaderIndex>>,
    /// Initial Unity `FullScreenMode` (`0` ExclusiveFullScreen, `1` FullScreenWindow,
    /// `2` MaximizedWindow, `3` Windowed). `None` opens a standard resizable window.
    pub fullscreen_mode: Option<u8>,
    /// Whether the window may be resized by the user (defaults to `true`).
    pub resizable: bool,
    /// Optional RGBA8 window icon `(width, height, rgba_bytes)` applied to the OS window.
    pub window_icon: Option<(u32, u32, Vec<u8>)>,
    /// Remote play: the session the window's frames go to and whose viewers' input joins the
    /// window's.
    #[cfg(feature = "remote")]
    pub remote: Option<Arc<unbound_remote::Session>>,
    /// True when the project's Unity release family has measured macOS cursor-warp behaviour
    /// (`MeasuredFamily::Unity6000_0`). Unmeasured families retain the prior in-window window path.
    pub mac_warp_measured: bool,
    /// True when the project's Unity release family has measured macOS Input System `Pen` device
    /// and Cocoa tablet event behaviour (`MeasuredFamily::Unity6000_0`).
    pub mac_pen_measured: bool,
    /// True when the project's Unity release family has measured Linux X11 cursor-warp,
    /// outside-window pointer, and locked/confined cursor behaviour (`MeasuredFamily::Unity6000_0`).
    /// Unmeasured families and Wayland retain the prior in-window window path.
    pub linux_warp_measured: bool,
    /// Whether the project's Unity release has measured host IME parity on this OS.
    pub ime_supported: bool,
    /// True when the project's Unity release family has measured Metal 6000.0 native packed
    /// target and integer clear behaviour (`MeasuredFamily::Unity6000_0`).
    pub metal_packed_measured: bool,
}

impl Default for AppOptions {
    fn default() -> Self {
        AppOptions {
            title: "Unbound".into(),
            width: 540,
            height: 960,
            screenshot: None,
            frames: None,
            snapshots: Vec::new(),
            shader_roots: Vec::new(),
            shader_compiler: None,
            precompiled_shaders: None,
            fullscreen_mode: None,
            resizable: true,
            window_icon: None,
            #[cfg(feature = "remote")]
            remote: None,
            mac_warp_measured: false,
            mac_pen_measured: false,
            linux_warp_measured: false,
            ime_supported: false,
            metal_packed_measured: false,
        }
    }
}

/// Unlocked Linux X11 warp applied immediately after ungrabbing the pointer when
/// `Cursor.lockState` unlocks on the same frame as `Mouse.WarpCursorPosition`.
#[derive(Clone, Copy)]
struct DeferredX11Warp {
    window: host_pointer::PointerWindow,
    x: f64,
    y: f64,
    width: u32,
    height: u32,
}

/// Tracked primary-window geometry, focus, cursor, and IME state.
struct WindowState {
    physical_width: u32,
    physical_height: u32,
    base_scale_factor: f64,
    focused: bool,
    cursor_position: Option<Vec2>,
    grab_mode: CursorGrabMode,
    cursor_visible: bool,
    ime_enabled: bool,
    ime_position: Vec2,
    present_mode: render::PresentMode,
}

impl WindowState {
    fn new(width: u32, height: u32, scale_factor: f64) -> Self {
        Self {
            physical_width: width,
            physical_height: height,
            base_scale_factor: if scale_factor.is_finite() && scale_factor > 0.0 {
                scale_factor
            } else {
                1.0
            },
            focused: true,
            cursor_position: None,
            grab_mode: CursorGrabMode::None,
            cursor_visible: true,
            ime_enabled: false,
            ime_position: Vec2::ZERO,
            present_mode: render::PresentMode::AutoVsync,
        }
    }

    fn physical_width(&self) -> u32 {
        self.physical_width
    }

    fn physical_height(&self) -> u32 {
        self.physical_height
    }

    fn physical_cursor_position(&self) -> Option<Vec2> {
        self.cursor_position.filter(|pos| {
            pos.x >= 0.0
                && pos.y >= 0.0
                && pos.x < self.physical_width as f32
                && pos.y < self.physical_height as f32
        })
    }

    fn set_physical_cursor_position(&mut self, pos: Option<(f64, f64)>) {
        self.cursor_position = pos.map(|(x, y)| Vec2::new(x as f32, y as f32));
    }
}

/// Buffered per-frame window events processed in chronological order inside [`App::drive`].
enum PendingWindowEvent {
    CursorMoved(Vec2),
    KeyboardInput {
        key_code: Option<KeyCode>,
        logical_key: Key,
        pressed: bool,
        text: Option<String>,
    },
    MouseButton {
        bit: usize,
        pressed: bool,
    },
    Ime(Ime),
    FocusLost,
}

struct Driver {
    inner: Box<dyn FrameDriver>,
    backend: Arc<GpuBackend>,
    last: Option<Instant>,
    frames: u32,
    stopped: bool,
    keys: input::KeySet,
    text: String,
    key_events: Vec<KeyEvent>,
    pen_events: Vec<PenEvent>,
    mouse: Vec2,
    quit_requested: bool,
    #[cfg(feature = "remote")]
    remote: remote::RemoteInput,
    /// The game's cursor request last applied (`unbound_runtime::cursor`).
    cursor_seen: u64,
    /// The game's screen resolution/fullscreen request last applied (`unbound_runtime::presentation`).
    resolution_seen: u64,
    /// The game's cursor, and whether Escape gave the pointer back (as the Editor does; a click
    /// in the window takes it again).
    cursor: Option<unbound_runtime::cursor::CursorState>,
    cursor_released: bool,
    /// The images of the cursors set so far ([`CursorImages`]).
    cursor_images: CursorImages,
    /// Whether a warp outside the window was reported (once).
    warp_outside_warned: bool,
    /// True when the project's Unity release family has measured macOS cursor-warp behaviour.
    mac_warp_measured: bool,
    /// True when the project's Unity release family has measured macOS Input System `Pen` behaviour.
    mac_pen_measured: bool,
    /// True when the project's Unity release family has measured Linux X11 cursor-warp behaviour.
    linux_warp_measured: bool,
    /// Post-warp cursor position (window physical pixels from the top left) confirmed by the host
    /// after applying a measured warp at the end of the previous frame; delivered once on the next
    /// frame's `FrameInput` so input backends exclude the warp jump while keeping physical motion.
    applied_warp: Option<Vec2>,
    /// Cumulative Quartz display-point jump `(new_qx - old_qx, new_qy - old_qy)` from locked macOS
    /// warps since the last raw mouse motion event; subtracted once from the first locked motion
    /// event frame so Quartz's warp-induced delta jump is excluded while keeping real motion.
    pending_locked_warp_jump: Option<Vec2>,
    /// Native AppKit mouse-motion event counter snapshot taken on the last frame or locked warp,
    /// used to detect single zero-delta native motion events dropped by winit before delivery.
    locked_warp_motion_seq: u64,
    /// True once a locked Linux X11 cursor has observed motion or a warp and centered in the view.
    linux_locked_engaged: bool,
    /// Actual root-clamped window-relative anchor where the locked Linux X11 cursor was last
    /// re-centered (prevents phantom deltas when a window's center lies off-screen).
    linux_locked_anchor: Option<Vec2>,
    /// Last physical window size observed while Linux X11 locked cursor was engaged, so a window
    /// resize while locked re-centers without emitting phantom displacement.
    linux_locked_size: Option<(u32, u32)>,
    /// Pending Linux X11 locked-warp delta (right and down in window pixels) to deliver on the next
    /// frame as raw motion while the locked cursor stays centered.
    pending_linux_locked_warp_delta: Option<Vec2>,
    /// True after an X11 dead-key press on Linux 6000.0 so the next composed key press can attach
    /// its uncomposed XKB character for legacy `Input.inputString`.
    #[cfg(target_os = "linux")]
    dead_key_pending: bool,
    /// Chronological in-frame left/right Shift state for Linux X11 dead-key uncomposed lookup
    /// (preserves exact Shift state even when Shift is pressed and released in the same frame).
    #[cfg(target_os = "linux")]
    shift_left_down: bool,
    #[cfg(target_os = "linux")]
    shift_right_down: bool,
    /// True when `XMODIFIERS` configures an external XIM server that is actively registered on
    /// the current X11 display (`XIM_SERVERS` + live selection owner).
    #[cfg(target_os = "linux")]
    linux_external_xim: bool,
}

impl Driver {
    fn stop(&mut self) {
        if !self.stopped {
            self.stopped = true;
            self.backend.flush();
            self.inner.shutdown();
            self.backend.flush();
        }
    }
}

impl Drop for Driver {
    fn drop(&mut self) {
        self.stop();
    }
}

struct RunSettings {
    title: String,
    width: u32,
    height: u32,
    screenshot: Option<PathBuf>,
    frames: Option<u32>,
    screenshot_requested: bool,
    /// Set by the screenshot callback once the file is written.
    saved: Arc<AtomicBool>,
    snapshots: Vec<(u32, PathBuf)>,
    /// Snapshots requested but not yet written; the run waits for them before exiting.
    pending: Arc<AtomicUsize>,
    fullscreen_mode: Option<u8>,
    resizable: bool,
    window_icon: Option<(u32, u32, Vec<u8>)>,
    #[cfg(feature = "remote")]
    remote: Option<Arc<unbound_remote::Session>>,
    /// A frame for the remote session being captured.
    #[cfg(feature = "remote")]
    remote_capture: remote::CaptureState,
    ime_supported: bool,
    last_main_thread_ms: f32,
}

#[derive(PartialEq)]
struct PublishedMonitor {
    handle: Option<MonitorHandle>,
    size: Option<(u32, u32)>,
    refresh_rate_millihertz: Option<u32>,
}

/// Starts the graphics device: makes its GPU device, which the window's renderer then takes;
/// false when its backend has no GPU that can draw it.
pub fn start_device(device: unbound_compat::GraphicsDevice) -> bool {
    render::device::start(device)
}

/// [`start_device`], distinguishing a device explicitly forced on the command line (such as
/// `--force-vulkan`, which skips Windows' automatic DX12 fallback).
pub fn start_device_with_forced(device: unbound_compat::GraphicsDevice, forced: bool) -> bool {
    render::device::start_with_forced(device, forced)
}

/// Offers the graphics device's own plugin interfaces (`IUnityGraphicsVulkan` on Vulkan,
/// `IUnityGraphicsMetal` on Metal), before any plugin loads; their device handles are filled
/// once the renderer is up. On OpenGL Core the Vulkan interfaces are answered too, as the Editor
/// answers them, and refuse every call.
pub fn provide_plugin_interfaces(device: unbound_compat::GraphicsDevice) {
    #[cfg(target_os = "macos")]
    if device == unbound_compat::GraphicsDevice::Metal {
        render::executor::provide_metal_plugin_interfaces();
    }
    #[cfg(target_os = "linux")]
    match device {
        unbound_compat::GraphicsDevice::Vulkan => {
            render::executor::provide_vulkan_plugin_interfaces()
        }
        unbound_compat::GraphicsDevice::OpenGLCore => {
            render::executor::provide_vulkan_plugin_interfaces_elsewhere()
        }
        unbound_compat::GraphicsDevice::Metal => {}
    }
    let _ = device;
}

static ALLOW_DESKTOP_MOBILE_TEXTURE_BYPASS: std::sync::atomic::AtomicBool =
    std::sync::atomic::AtomicBool::new(false);

fn env_flag_truthy(name: &str) -> Option<bool> {
    let value = std::env::var(name).ok()?;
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

/// Configures whether desktop Editor/Play rendering skips CPU software encoding of mobile block
/// formats (ASTC, ETC1/ETC2/EAC, ETC Crunch) that the host GPU does not sample natively.
///
/// `UNBOUND_FAST_MOBILE_TEXTURES=0` or `UNBOUND_EXACT_MOBILE_COMPRESSION=1` force exact software
/// compression; `UNBOUND_FAST_MOBILE_TEXTURES=1` forces bypass on even when disabled by default.
pub fn configure_desktop_mobile_texture_bypass(default_enabled: bool) {
    let forced_exact = env_flag_truthy("UNBOUND_FAST_MOBILE_TEXTURES") == Some(false)
        || env_flag_truthy("UNBOUND_EXACT_MOBILE_COMPRESSION") == Some(true);
    let forced_fast = env_flag_truthy("UNBOUND_FAST_MOBILE_TEXTURES") == Some(true);
    let enabled = !forced_exact && (forced_fast || default_enabled);
    ALLOW_DESKTOP_MOBILE_TEXTURE_BYPASS.store(enabled, std::sync::atomic::Ordering::Relaxed);
    if !enabled {
        unbound_assets::texture::set_desktop_mobile_compression_bypass(
            unbound_assets::texture::MobileCompressionBypass::NONE,
        );
        return;
    }
    let initial = if forced_fast {
        unbound_assets::texture::MobileCompressionBypass::ALL
    } else if cfg!(all(target_os = "macos", target_arch = "aarch64")) {
        unbound_assets::texture::MobileCompressionBypass {
            skip_astc: false,
            skip_astc_hdr: true,
            skip_etc: false,
        }
    } else {
        unbound_assets::texture::MobileCompressionBypass::ALL
    };
    unbound_assets::texture::set_desktop_mobile_compression_bypass(initial);
}

fn publish_gpu_mobile_texture_bypass(features: wgpu::Features) {
    if !ALLOW_DESKTOP_MOBILE_TEXTURE_BYPASS.load(std::sync::atomic::Ordering::Relaxed) {
        return;
    }
    let forced_fast = env_flag_truthy("UNBOUND_FAST_MOBILE_TEXTURES") == Some(true);
    let bypass = if forced_fast {
        unbound_assets::texture::MobileCompressionBypass::ALL
    } else {
        unbound_assets::texture::MobileCompressionBypass {
            skip_astc: !features.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC),
            skip_astc_hdr: !features.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC_HDR),
            skip_etc: !features.contains(wgpu::Features::TEXTURE_COMPRESSION_ETC2),
        }
    };
    unbound_assets::texture::set_desktop_mobile_compression_bypass(bypass);
}

/// Owns the GPU device, backend handle, and capture handles for a headless renderer (no `winit`
/// window), flushing persistent Metal PSO / Vulkan pipeline caches on shutdown and drop.
pub struct HeadlessRenderer {
    backend: Arc<GpuBackend>,
    resources: render::device::RenderResources,
    captures: render::WindowCaptures,
    #[cfg(target_os = "macos")]
    summary_logged: bool,
}

impl HeadlessRenderer {
    /// Captures the latest rendered offscreen frame as a lossless PNG file at `path`.
    pub fn capture_png(&self, width: u32, height: u32, path: &std::path::Path) -> Result<()> {
        render::capture_latest_png(&self.resources, &self.captures, (width, height), path)
    }

    /// Runs one headless offscreen GPU pass of `overlay` (driving UI state/bridge requests and
    /// GPU texture blits without creating a native OS window).
    pub fn step_overlay_frame(
        &self,
        overlay: &mut dyn overlay::EditorOverlay,
        width: u32,
        height: u32,
    ) -> Result<()> {
        render::render_headless_overlay(
            &self.resources,
            &self.captures,
            overlay,
            (width, height),
            None,
        )
    }

    /// Renders `overlay` offscreen on the GPU and writes the full Editor UI frame to `path`.
    pub fn capture_overlay_png(
        &self,
        overlay: &mut dyn overlay::EditorOverlay,
        width: u32,
        height: u32,
        path: &std::path::Path,
    ) -> Result<()> {
        render::render_headless_overlay(
            &self.resources,
            &self.captures,
            overlay,
            (width, height),
            Some(path),
        )
    }

    /// Drains any queued render-thread work and flushes persistent Metal PSO binary archives and
    /// Vulkan pipeline caches to disk. Safe to call multiple times (logs the Metal summary once).
    pub fn flush_caches(&mut self) {
        self.backend.flush();
        #[cfg(target_os = "macos")]
        if self.summary_logged {
            render::metal_pso_cache::flush_device_quiet(&self.resources.device);
        } else {
            self.summary_logged = true;
            render::metal_pso_cache::flush_device(&self.resources.device);
        }
        if let Some(cache) = self.resources.pipeline_cache.as_ref() {
            cache.flush_shutdown();
        }
    }
}

impl Drop for HeadlessRenderer {
    fn drop(&mut self) {
        self.flush_caches();
    }
}

/// Installs the GPU renderer onto `backend` without creating a `winit` window.
pub fn init_headless_renderer(
    backend: &Arc<GpuBackend>,
    shader_roots: &[PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    metal_packed_measured: bool,
) -> Result<HeadlessRenderer> {
    init_headless_renderer_with_precompiled(
        backend,
        shader_roots,
        shader_compiler,
        None,
        metal_packed_measured,
    )
}

/// Like [`init_headless_renderer`], attaching an optional host-precompiled `shaders.ushader` index.
pub fn init_headless_renderer_with_precompiled(
    backend: &Arc<GpuBackend>,
    shader_roots: &[PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    precompiled: Option<Arc<unbound_shaders::bundle::PrecompiledShaderIndex>>,
    metal_packed_measured: bool,
) -> Result<HeadlessRenderer> {
    let resources = render::device::try_take_started(unbound_runtime::graphics_device::get())
        .context("no graphics device available for headless rendering")?;
    publish_gpu_mobile_texture_bypass(resources.device.features());
    backend.set_gpu_upload_flusher(
        resources.device.clone(),
        resources.queue.clone(),
        resources.adapter_info.backend,
    );
    backend.set_deterministic_readback_poll(true);
    unbound_render::async_shader_config::set_session_allows_async(false);
    let captures = render::install_renderer_with_precompiled(
        &resources,
        backend,
        shader_roots,
        shader_compiler,
        precompiled,
        metal_packed_measured,
    );
    Ok(HeadlessRenderer {
        backend: Arc::clone(backend),
        resources,
        captures,
        #[cfg(target_os = "macos")]
        summary_logged: false,
    })
}

/// Runs the windowed app until the game quits or the window closes. `backend` must be the
/// backend the driver's frames submit to.
pub fn run(
    driver: Box<dyn FrameDriver>,
    backend: Arc<GpuBackend>,
    options: AppOptions,
) -> Result<()> {
    run_internal(driver, backend, options, None).map(|_| ())
}

/// Runs the windowed app and returns the exit code requested by `Application.Quit(exitCode)`
/// (or `0` when the window closes normally).
pub fn run_returning_exit_code(
    driver: Box<dyn FrameDriver>,
    backend: Arc<GpuBackend>,
    options: AppOptions,
) -> Result<i32> {
    run_internal(driver, backend, options, None)
}

/// Runs the windowed app with a native GPU [`overlay::EditorOverlay`] wrapping and embedding
/// the live engine viewport (used by interactive `unbound edit`).
pub fn run_with_overlay(
    driver: Box<dyn FrameDriver>,
    backend: Arc<GpuBackend>,
    options: AppOptions,
    overlay: Box<dyn overlay::EditorOverlay>,
) -> Result<()> {
    run_internal(driver, backend, options, Some(overlay)).map(|_| ())
}

fn run_internal(
    driver: Box<dyn FrameDriver>,
    backend: Arc<GpuBackend>,
    options: AppOptions,
    overlay: Option<Box<dyn overlay::EditorOverlay>>,
) -> Result<i32> {
    #[cfg(target_os = "macos")]
    let _activity = macos_activity::AppNapGuard::begin();
    let resources = render::device::take_started(unbound_runtime::graphics_device::get());
    publish_gpu_mobile_texture_bypass(resources.device.features());
    backend.set_gpu_upload_flusher(
        resources.device.clone(),
        resources.queue.clone(),
        resources.adapter_info.backend,
    );
    let deterministic_capture =
        options.frames.is_some() || options.screenshot.is_some() || !options.snapshots.is_empty();
    backend.set_deterministic_readback_poll(deterministic_capture);
    let interactive_editor = overlay.is_some() && !deterministic_capture;
    unbound_render::async_shader_config::set_session_allows_async(interactive_editor);
    let captures = render::install_renderer_with_precompiled(
        &resources,
        &backend,
        &options.shader_roots,
        options.shader_compiler.clone(),
        options.precompiled_shaders.clone(),
        options.metal_packed_measured,
    );
    let event_loop = EventLoop::new().context("creating window event loop")?;
    let mut app = App {
        resources,
        captures,
        window: None,
        window_state: WindowState::new(options.width.max(1), options.height.max(1), 1.0),
        presenter: None,
        overlay,
        overlay_screenshot_saved: false,
        secondary_screenshot_dir: std::env::var_os("UNBOUND_EDIT_SECONDARY_SCREENSHOT_DIR")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from),
        secondary_windows: HashMap::new(),
        secondary_id_to_winit: HashMap::new(),
        window_commands_scratch: Vec::new(),
        monitors_scratch: Vec::new(),
        secondary_winit_ids_scratch: Vec::new(),
        active_viewport_window: None,
        cursor_lock_window: None,
        empty_keys: input::KeySet::default(),
        mouse_only_keys: input::KeySet::default(),
        driver: Driver {
            inner: driver,
            backend,
            last: None,
            frames: 0,
            stopped: false,
            keys: input::KeySet::default(),
            text: String::new(),
            key_events: Vec::new(),
            pen_events: Vec::new(),
            mouse: Vec2::ZERO,
            quit_requested: false,
            #[cfg(feature = "remote")]
            remote: remote::RemoteInput::default(),
            cursor_seen: 0,
            resolution_seen: 0,
            cursor: None,
            cursor_released: false,
            cursor_images: CursorImages::default(),
            warp_outside_warned: false,
            mac_warp_measured: options.mac_warp_measured,
            mac_pen_measured: options.mac_pen_measured,
            linux_warp_measured: options.linux_warp_measured,
            applied_warp: None,
            pending_locked_warp_jump: None,
            locked_warp_motion_seq: 0,
            linux_locked_engaged: false,
            linux_locked_anchor: None,
            linux_locked_size: None,
            pending_linux_locked_warp_delta: None,
            #[cfg(target_os = "linux")]
            dead_key_pending: false,
            #[cfg(target_os = "linux")]
            shift_left_down: false,
            #[cfg(target_os = "linux")]
            shift_right_down: false,
            #[cfg(target_os = "linux")]
            linux_external_xim: host_ime::has_active_external_xim(),
        },
        settings: RunSettings {
            title: options.title,
            width: options.width,
            height: options.height,
            screenshot: options.screenshot,
            frames: options.frames,
            screenshot_requested: false,
            saved: Arc::new(AtomicBool::new(false)),
            snapshots: options.snapshots,
            pending: Arc::new(AtomicUsize::new(0)),
            fullscreen_mode: options.fullscreen_mode,
            resizable: options.resizable,
            window_icon: options.window_icon,
            #[cfg(feature = "remote")]
            remote: options.remote,
            #[cfg(feature = "remote")]
            remote_capture: Default::default(),
            ime_supported: options.ime_supported,
            last_main_thread_ms: 0.0,
        },
        pressed_keys: HashMap::new(),
        pressed_mouse_buttons: 0,
        just_pressed_escape: false,
        just_pressed_left_mouse: false,
        pending_modifiers: None,
        pending_scroll: Vec2::ZERO,
        pending_mouse_motion: Vec::new(),
        pending_events: Vec::new(),
        display_dirty: true,
        display_poll_tick: 0,
        published_monitor: None,
        last_overlay_vsync: None,
        frame_pacer: FramePacer::default(),
        caches_flushed: false,
        exiting: false,
        error: None,
    };
    let run_result = event_loop.run_app(&mut app);
    app.release_window_resources();
    let exit_code = app.driver.inner.exit_code().unwrap_or(0);
    run_result.context("running window event loop")?;
    if let Some(error) = app.error.take() {
        return Err(error);
    }
    Ok(exit_code)
}

/// The window's mouse buttons in `FrameInput::mouse_buttons` bit order (Unity's `Mouse0` on).
const MOUSE_BUTTONS: [MouseButton; 5] = [
    MouseButton::Left,
    MouseButton::Right,
    MouseButton::Middle,
    MouseButton::Back,
    MouseButton::Forward,
];

/// Live native OS secondary Editor window paired with its swapchain surface and input state.
struct SecondaryWindowHost {
    id: overlay::SecondaryWindowId,
    // Declare `surface` before `window` so even implicit drop order (e.g. panic unwinds) tears
    // down the wgpu swapchain surface before its backing winit window.
    surface: render::SecondaryWindowSurface,
    window: Arc<Window>,
    state: WindowState,
    screenshot_saved: bool,
}

struct App {
    resources: render::device::RenderResources,
    captures: render::WindowCaptures,
    window: Option<Arc<Window>>,
    window_state: WindowState,
    presenter: Option<render::Presenter>,
    overlay: Option<Box<dyn overlay::EditorOverlay>>,
    overlay_screenshot_saved: bool,
    secondary_screenshot_dir: Option<PathBuf>,
    secondary_windows: HashMap<WindowId, SecondaryWindowHost>,
    secondary_id_to_winit: HashMap<overlay::SecondaryWindowId, WindowId>,
    window_commands_scratch: Vec<overlay::SecondaryWindowCommand>,
    monitors_scratch: Vec<overlay::MonitorWorkArea>,
    secondary_winit_ids_scratch: Vec<WindowId>,
    active_viewport_window: Option<overlay::SecondaryWindowId>,
    cursor_lock_window: Option<overlay::SecondaryWindowId>,
    empty_keys: input::KeySet,
    mouse_only_keys: input::KeySet,
    driver: Driver,
    settings: RunSettings,
    pressed_keys: HashMap<KeyCode, Key>,
    pressed_mouse_buttons: u32,
    just_pressed_escape: bool,
    just_pressed_left_mouse: bool,
    pending_modifiers: Option<Modifiers>,
    pending_scroll: Vec2,
    pending_mouse_motion: Vec<Vec2>,
    pending_events: Vec<PendingWindowEvent>,
    display_dirty: bool,
    display_poll_tick: u32,
    published_monitor: Option<PublishedMonitor>,
    /// Most recent Editor overlay VSync override observed during `drive()`.
    last_overlay_vsync: Option<bool>,
    /// Post-present frame pacer so sleep runs after swapchain presentation and outside `CPU main`.
    frame_pacer: FramePacer,
    caches_flushed: bool,
    exiting: bool,
    error: Option<anyhow::Error>,
}

/// Typical X11 window-manager decoration margins in logical pixels (e.g. GNOME/Mutter titlebar is
/// ~37px, KDE Breeze ~36-44px). When a requested non-overlay player window fits inside
/// `_NET_WORKAREA` without decorations, yet adding decorations would overflow the work area,
/// X11/XWayland window managers clamp the resizable client area down (e.g. `540x960` -> `540x923`
/// on a `1920x1080` GNOME desktop whose work area is `1920x960`). Dropping server-side decorations
/// preserves the exact requested client pixel dimensions inside the visible work area.
#[cfg(any(target_os = "linux", test))]
const X11_DECORATION_HEIGHT_RESERVE_LOGICAL: f64 = 48.0;
#[cfg(any(target_os = "linux", test))]
const X11_DECORATION_WIDTH_RESERVE_LOGICAL: f64 = 16.0;

#[cfg(any(target_os = "linux", test))]
fn x11_window_needs_borderless(
    requested_width: u32,
    requested_height: u32,
    work_area: [i32; 4],
    scale_factor: f64,
) -> bool {
    let work_w = work_area[2].max(0) as u32;
    let work_h = work_area[3].max(0) as u32;
    if work_w == 0 || work_h == 0 {
        return false;
    }
    let scale = if scale_factor.is_finite() && scale_factor > 0.0 {
        scale_factor
    } else {
        1.0
    };
    let width_reserve = (X11_DECORATION_WIDTH_RESERVE_LOGICAL * scale).ceil() as u32;
    let height_reserve = (X11_DECORATION_HEIGHT_RESERVE_LOGICAL * scale).ceil() as u32;
    let fits_undecorated = requested_width <= work_w && requested_height <= work_h;
    let overflows_decorated = requested_width.saturating_add(width_reserve) > work_w
        || requested_height.saturating_add(height_reserve) > work_h;
    fits_undecorated && overflows_decorated
}

impl ApplicationHandler for App {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        if self.exiting || self.window.is_some() {
            return;
        }
        // Unity's screen sizes are pixels (`Screen.width`, `Screen.SetResolution`), so is the
        // size the run asks for: on a display that scales its windows (a HiDPI Mac, 2x) the
        // window has that many pixels, not that many points.
        let requested_width = self.settings.width.max(1);
        let requested_height = self.settings.height.max(1);
        // The OpenGL backend's window surfaces take its EGL config's visual, 32-bit with alpha:
        // winit makes a window of that visual when it may be transparent (the present writes
        // opaque alpha).
        let transparent =
            render::device::backends(unbound_runtime::graphics_device::get()) == wgpu::Backends::GL;
        // Any size the run asks for (`--size`, `Screen.SetResolution`): keep the minimum size
        // constraint at 1x1 so X11 size hints never clamp small windows up.
        let mut attrs = Window::default_attributes()
            .with_title(self.settings.title.as_str())
            .with_inner_size(PhysicalSize::new(requested_width, requested_height))
            .with_min_inner_size(LogicalSize::new(1.0, 1.0))
            .with_resizable(self.settings.resizable)
            .with_transparent(transparent);
        if let Some((iw, ih, rgba)) = self.settings.window_icon.as_ref()
            && let Ok(icon) = winit::window::Icon::from_rgba(rgba.clone(), *iw, *ih)
        {
            attrs = attrs.with_window_icon(Some(icon));
        }
        if let Some(fs_mode) = self.settings.fullscreen_mode {
            match fs_mode {
                0 | 1 => {
                    attrs =
                        attrs.with_fullscreen(Some(winit::window::Fullscreen::Borderless(None)));
                }
                2 => {
                    attrs = attrs.with_maximized(true);
                }
                _ => {}
            }
        }
        #[cfg(target_os = "linux")]
        if self.overlay.is_none()
            && host_ime::is_x11_session()
            && let Ok(display) = host_display::snapshot(None, host_display::WindowView::default())
        {
            let scale = event_loop
                .primary_monitor()
                .or_else(|| event_loop.available_monitors().next())
                .map(|m| m.scale_factor())
                .unwrap_or(1.0);
            if x11_window_needs_borderless(
                requested_width,
                requested_height,
                display.work_area,
                scale,
            ) {
                attrs = attrs.with_decorations(false);
            }
        }
        let window = match event_loop.create_window(attrs) {
            Ok(window) => Arc::new(window),
            Err(error) => {
                self.error = Some(anyhow::anyhow!("creating window: {error}"));
                self.exit_app(event_loop);
                return;
            }
        };
        let size = window.inner_size();
        let width = if size.width > 0 {
            size.width
        } else {
            requested_width
        };
        let height = if size.height > 0 {
            size.height
        } else {
            requested_height
        };
        self.window_state = WindowState::new(width, height, window.scale_factor());
        let overlay_initial_vsync = self
            .overlay
            .as_ref()
            .and_then(|o| o.initial_vsync_override());
        let initial_present_mode = desired_present_mode(
            overlay_initial_vsync,
            unbound_runtime::presentation::vsync(),
            render::PresentMode::AutoVsync,
        );
        self.window_state.present_mode = initial_present_mode;
        match render::Presenter::new(
            window.clone(),
            &self.resources,
            self.captures.clone(),
            (width, height),
            initial_present_mode,
        ) {
            Ok(presenter) => {
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.init(
                        &window,
                        presenter.device(),
                        presenter.queue(),
                        presenter.overlay_format(),
                    );
                }
                self.presenter = Some(presenter);
                self.window = Some(window);
                self.sync_overlay_monitors(event_loop);
                self.process_overlay_window_commands(event_loop);
            }
            Err(error) => {
                self.error = Some(error);
                self.exit_app(event_loop);
            }
        }
    }

    fn window_event(
        &mut self,
        _event_loop: &ActiveEventLoop,
        window_id: WindowId,
        event: WindowEvent,
    ) {
        if self.exiting {
            return;
        }
        let Some(window) = self.window.clone() else {
            return;
        };
        if window.id() != window_id {
            self.handle_secondary_window_event(window_id, event);
            return;
        }
        if let Some(overlay) = self.overlay.as_mut() {
            let _ = overlay.on_window_event(&window, &event);
        }
        match event {
            WindowEvent::CloseRequested => {
                let allow_close = self
                    .overlay
                    .as_mut()
                    .map_or(true, |o| o.on_main_close_requested());
                if allow_close {
                    self.driver.quit_requested = true;
                }
            }
            WindowEvent::Moved(_) => {
                self.display_dirty = true;
            }
            WindowEvent::Resized(size) => {
                self.window_state.physical_width = size.width;
                self.window_state.physical_height = size.height;
                self.display_dirty = true;
                if let Some(presenter) = self.presenter.as_mut() {
                    presenter.resize(size.width, size.height);
                }
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.on_resize(size.width, size.height);
                }
            }
            WindowEvent::ScaleFactorChanged { scale_factor, .. } => {
                if scale_factor.is_finite() && scale_factor > 0.0 {
                    self.window_state.base_scale_factor = scale_factor;
                }
                self.display_dirty = true;
            }
            WindowEvent::Focused(focused) => {
                self.window_state.focused = focused;
                if !focused {
                    self.pending_modifiers = None;
                    for (key_code, logical_key) in self.pressed_keys.drain() {
                        self.pending_events.push(PendingWindowEvent::KeyboardInput {
                            key_code: Some(key_code),
                            logical_key,
                            pressed: false,
                            text: None,
                        });
                    }
                    self.pending_events.push(PendingWindowEvent::FocusLost);
                }
            }
            WindowEvent::Occluded(occluded) => {
                if let Some(presenter) = self.presenter.as_mut() {
                    presenter.on_occluded(occluded);
                }
            }
            WindowEvent::KeyboardInput {
                event,
                // Ignore platform-specific synthetic key events on focus changes; focus-loss
                // releases are synthesized consistently from `pressed_keys` above.
                is_synthetic: false,
                ..
            } => {
                let pressed = event.state == ElementState::Pressed;
                let key_code = match event.physical_key {
                    PhysicalKey::Code(code) => Some(code),
                    PhysicalKey::Unidentified(_) => None,
                };
                if let Some(code) = key_code {
                    if pressed {
                        if code == KeyCode::Escape && !self.pressed_keys.contains_key(&code) {
                            self.just_pressed_escape = true;
                        }
                        self.pressed_keys.insert(code, event.logical_key.clone());
                    } else {
                        self.pressed_keys.remove(&code);
                    }
                }
                self.pending_events.push(PendingWindowEvent::KeyboardInput {
                    key_code,
                    logical_key: event.logical_key,
                    pressed,
                    text: event.text.map(|t| t.to_string()),
                });
            }
            WindowEvent::ModifiersChanged(mods) => {
                self.pending_modifiers = Some(mods);
            }
            WindowEvent::CursorMoved { position, .. } => {
                let pos = Vec2::new(position.x as f32, position.y as f32);
                self.window_state.cursor_position = Some(pos);
                if self.active_viewport_window.is_none() {
                    self.pending_events
                        .push(PendingWindowEvent::CursorMoved(pos));
                }
            }
            WindowEvent::CursorLeft { .. } => {
                self.window_state.cursor_position = None;
            }
            WindowEvent::MouseInput { state, button, .. } => {
                let Some(bit) = MOUSE_BUTTONS.iter().position(|b| *b == button) else {
                    return;
                };
                let pressed = state == ElementState::Pressed;
                let is_active_window = self.active_viewport_window.is_none();
                let accept_press = pressed
                    && (is_active_window
                        || self.overlay.as_ref().is_some_and(|o| {
                            let pos = self.window_state.cursor_position.map(|p| (p.x, p.y));
                            o.viewport_contains_point(None, pos)
                        }));
                let accept_release = !pressed
                    && (is_active_window || (self.pressed_mouse_buttons & (1 << bit)) != 0);
                if accept_press || accept_release {
                    if accept_press && !is_active_window {
                        self.active_viewport_window = None;
                        if let Some(pos) = self.window_state.cursor_position {
                            self.pending_events
                                .push(PendingWindowEvent::CursorMoved(pos));
                        }
                    }
                    if pressed {
                        if bit == 0 && self.pressed_mouse_buttons & 1 == 0 {
                            self.just_pressed_left_mouse = true;
                        }
                        self.pressed_mouse_buttons |= 1 << bit;
                    } else {
                        self.pressed_mouse_buttons &= !(1 << bit);
                    }
                    self.pending_events
                        .push(PendingWindowEvent::MouseButton { bit, pressed });
                }
            }
            WindowEvent::MouseWheel { delta, .. } => {
                if self.active_viewport_window.is_none() {
                    let (x, y) = match delta {
                        MouseScrollDelta::LineDelta(x, y) => (x, y),
                        // Unity reports wheel notches; a notch is ~16 pixels of smooth scrolling.
                        MouseScrollDelta::PixelDelta(p) => (p.x as f32 / 16.0, p.y as f32 / 16.0),
                    };
                    self.pending_scroll += Vec2::new(x, y);
                }
            }
            WindowEvent::Ime(ime) => {
                self.pending_events.push(PendingWindowEvent::Ime(ime));
            }
            _ => {}
        }
    }

    fn device_event(
        &mut self,
        _event_loop: &ActiveEventLoop,
        _device_id: DeviceId,
        event: DeviceEvent,
    ) {
        if self.exiting {
            return;
        }
        if let DeviceEvent::MouseMotion { delta: (x, y) } = event {
            self.pending_mouse_motion
                .push(Vec2::new(x as f32, y as f32));
        }
    }

    fn about_to_wait(&mut self, event_loop: &ActiveEventLoop) {
        if self.exiting || self.window.is_none() {
            return;
        }
        self.step(event_loop);
        if self.exiting {
            return;
        }
        let main_minimized =
            self.window_state.physical_width == 0 || self.window_state.physical_height == 0;
        let all_secondary_minimized = self
            .secondary_windows
            .values()
            .all(|h| h.state.physical_width == 0 || h.state.physical_height == 0);
        let minimized = main_minimized && all_secondary_minimized;
        let waiting_for_captures = self
            .settings
            .frames
            .is_some_and(|limit| self.driver.frames >= limit);
        if waiting_for_captures {
            event_loop.set_control_flow(ControlFlow::WaitUntil(
                Instant::now() + Duration::from_millis(2),
            ));
        } else if minimized {
            event_loop.set_control_flow(ControlFlow::WaitUntil(
                Instant::now() + Duration::from_millis(16),
            ));
        } else {
            event_loop.set_control_flow(ControlFlow::Poll);
        }
    }

    fn exiting(&mut self, _event_loop: &ActiveEventLoop) {
        self.exiting = true;
        self.driver.stop();
        self.release_window_resources();
    }
}

impl App {
    fn release_window_resources(&mut self) {
        // Always drop secondary wgpu surfaces before their winit windows (and before the main
        // overlay/presenter/window) on the main thread so Vulkan/Metal/EGL teardown is clean.
        let secondary_hosts: Vec<SecondaryWindowHost> =
            self.secondary_windows.drain().map(|(_, h)| h).collect();
        self.secondary_id_to_winit.clear();
        for host in secondary_hosts {
            let SecondaryWindowHost {
                id,
                window,
                surface,
                ..
            } = host;
            if let Some(overlay) = self.overlay.as_mut() {
                overlay.on_secondary_window_closed(id);
            }
            drop(surface);
            drop(window);
        }
        if let Some(mut overlay) = self.overlay.take() {
            overlay.shutdown();
        }
        if !self.caches_flushed {
            self.driver.backend.flush();
        }
        // Drop the wgpu Surface before the winit Window, both on the main thread (macOS hangs if
        // a window is dropped on another thread or after the event loop tears down).
        let had_presenter = self.presenter.take().is_some();
        if !self.caches_flushed && !had_presenter {
            #[cfg(target_os = "macos")]
            render::metal_pso_cache::flush_device(&self.resources.device);
            if let Some(cache) = self.resources.pipeline_cache.as_ref() {
                cache.flush_shutdown();
            }
        }
        self.caches_flushed = true;
        self.window = None;
    }

    fn reset_locked_cursor_driver_state(&mut self, mark_released: bool) {
        self.driver.pending_locked_warp_jump = None;
        self.driver.linux_locked_engaged = false;
        self.driver.linux_locked_anchor = None;
        self.driver.linux_locked_size = None;
        self.driver.pending_linux_locked_warp_delta = None;
        if mark_released {
            self.driver.cursor_released = true;
        }
    }

    fn sync_overlay_monitors(&mut self, event_loop: &ActiveEventLoop) {
        let Some(overlay) = self.overlay.as_mut() else {
            return;
        };
        let push_monitor = |out: &mut Vec<overlay::MonitorWorkArea>,
                            monitor: &winit::monitor::MonitorHandle| {
            let pos = monitor.position();
            let size = monitor.size();
            let scale = monitor.scale_factor();
            let scale_millis = if scale.is_finite() && scale > 0.0 {
                (scale * 1000.0).round().clamp(500.0, 8000.0) as u32
            } else {
                1000
            };
            out.push(overlay::MonitorWorkArea {
                name: monitor.name(),
                position_px: (pos.x, pos.y),
                size_px: (size.width, size.height),
                scale_factor_millis: scale_millis,
            });
        };
        self.monitors_scratch.clear();
        // Keep the primary monitor at index 0 so layout bounds clamping always falls back to the
        // OS primary display when a secondary monitor is disconnected.
        let primary = event_loop.primary_monitor();
        if let Some(ref primary_mon) = primary {
            push_monitor(&mut self.monitors_scratch, primary_mon);
        }
        for monitor in event_loop.available_monitors() {
            if primary.as_ref().is_some_and(|p| p == &monitor) {
                continue;
            }
            push_monitor(&mut self.monitors_scratch, &monitor);
        }
        overlay.update_monitors(&self.monitors_scratch);
    }

    fn secondary_geometry(
        id: overlay::SecondaryWindowId,
        window: &Window,
    ) -> overlay::SecondaryWindowGeometry {
        let inner = window.inner_size();
        let outer = window.outer_position().ok().map(|p| (p.x, p.y));
        let monitor_name = window.current_monitor().and_then(|m| m.name());
        overlay::SecondaryWindowGeometry {
            id,
            outer_position_px: outer,
            inner_size_px: (inner.width, inner.height),
            maximized: window.is_maximized(),
            monitor_name,
        }
    }

    fn open_secondary_window(
        &mut self,
        event_loop: &ActiveEventLoop,
        spec: overlay::SecondaryWindowSpec,
    ) {
        if self.secondary_id_to_winit.contains_key(&spec.id) {
            return;
        }
        let Some(presenter) = self.presenter.as_ref() else {
            return;
        };
        let requested_w = spec.inner_size_px.0.max(320);
        let requested_h = spec.inner_size_px.1.max(240);
        let transparent =
            render::device::backends(unbound_runtime::graphics_device::get()) == wgpu::Backends::GL;
        let mut attrs = Window::default_attributes()
            .with_title(spec.title.as_str())
            .with_inner_size(PhysicalSize::new(requested_w, requested_h))
            .with_min_inner_size(LogicalSize::new(320.0, 240.0))
            .with_resizable(true)
            .with_transparent(transparent)
            .with_maximized(spec.maximized);
        if let Some((x, y)) = spec.outer_position_px {
            attrs = attrs.with_position(PhysicalPosition::new(x, y));
        }
        let window = match event_loop.create_window(attrs) {
            Ok(w) => Arc::new(w),
            Err(err) => {
                let reason = format!("creating OS window failed: {err}");
                tracing::error!(
                    id = spec.id.0,
                    title = %spec.title,
                    "failed to create secondary Editor OS window: {err}"
                );
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.on_secondary_window_open_failed(spec.id, &reason);
                }
                return;
            }
        };
        let size = window.inner_size();
        let width = if size.width > 0 {
            size.width
        } else {
            requested_w
        };
        let height = if size.height > 0 {
            size.height
        } else {
            requested_h
        };
        let surface = match presenter.create_secondary_surface(
            &self.resources.instance,
            window.clone(),
            (width, height),
        ) {
            Ok(s) => s,
            Err(err) => {
                let reason = format!("{err:#}");
                tracing::error!(
                    id = spec.id.0,
                    "failed to create wgpu surface for secondary Editor OS window: {reason}"
                );
                drop(window);
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.on_secondary_window_open_failed(spec.id, &reason);
                }
                return;
            }
        };
        let overlay_format = surface.overlay_format();
        if let Some(overlay) = self.overlay.as_mut() {
            overlay.on_secondary_window_opened(
                spec.id,
                &window,
                presenter.device(),
                presenter.queue(),
                overlay_format,
            );
            overlay.on_secondary_window_geometry(Self::secondary_geometry(spec.id, &window));
        }
        let winit_id = window.id();
        let mut state = WindowState::new(width, height, window.scale_factor());
        state.present_mode = self.window_state.present_mode;
        self.secondary_id_to_winit.insert(spec.id, winit_id);
        self.secondary_windows.insert(
            winit_id,
            SecondaryWindowHost {
                id: spec.id,
                window,
                state,
                surface,
                screenshot_saved: false,
            },
        );
    }

    fn close_secondary_window(&mut self, id: overlay::SecondaryWindowId) {
        let Some(winit_id) = self.secondary_id_to_winit.remove(&id) else {
            return;
        };
        if self.active_viewport_window == Some(id) {
            self.active_viewport_window = None;
        }
        let was_cursor_lock_window = self.cursor_lock_window == Some(id);
        if was_cursor_lock_window {
            self.cursor_lock_window = None;
        }
        if let Some(host) = self.secondary_windows.remove(&winit_id) {
            let SecondaryWindowHost {
                window,
                mut state,
                surface,
                ..
            } = host;
            let had_grab = state.grab_mode != CursorGrabMode::None;
            if had_grab {
                set_grab_mode(&window, &mut state, CursorGrabMode::None);
                set_cursor_visible(&window, &mut state, true);
            }
            if had_grab || was_cursor_lock_window {
                let mark_released = had_grab
                    || self
                        .driver
                        .cursor
                        .as_ref()
                        .is_some_and(|c| c.lock != 0 || !c.visible);
                self.reset_locked_cursor_driver_state(mark_released);
            }
            if let Some(overlay) = self.overlay.as_mut() {
                overlay.on_secondary_window_closed(id);
            }
            drop(surface);
            drop(window);
        }
        if let Some(main_win) = self.window.as_ref() {
            main_win.focus_window();
        }
    }

    fn process_overlay_window_commands(&mut self, event_loop: &ActiveEventLoop) {
        let Some(overlay) = self.overlay.as_mut() else {
            return;
        };
        self.window_commands_scratch.clear();
        overlay.drain_window_commands(&mut self.window_commands_scratch);
        if self.window_commands_scratch.is_empty() {
            return;
        }
        let mut commands = std::mem::take(&mut self.window_commands_scratch);
        for cmd in commands.drain(..) {
            match cmd {
                overlay::SecondaryWindowCommand::Open(spec) => {
                    self.open_secondary_window(event_loop, spec);
                }
                overlay::SecondaryWindowCommand::Close(id) => {
                    self.close_secondary_window(id);
                }
                overlay::SecondaryWindowCommand::Focus(id) => {
                    if let Some(&winit_id) = self.secondary_id_to_winit.get(&id)
                        && let Some(host) = self.secondary_windows.get(&winit_id)
                    {
                        host.window.focus_window();
                    }
                }
                overlay::SecondaryWindowCommand::SetTitle { id, title } => {
                    if let Some(&winit_id) = self.secondary_id_to_winit.get(&id)
                        && let Some(host) = self.secondary_windows.get(&winit_id)
                    {
                        host.window.set_title(&title);
                    }
                }
            }
        }
        self.window_commands_scratch = commands;
    }

    fn handle_secondary_window_event(&mut self, window_id: WindowId, event: WindowEvent) {
        let Some((sec_id, sec_window)) = self
            .secondary_windows
            .get(&window_id)
            .map(|h| (h.id, h.window.clone()))
        else {
            return;
        };
        if let Some(overlay) = self.overlay.as_mut() {
            let _ = overlay.on_secondary_window_event(sec_id, &sec_window, &event);
        }
        match event {
            WindowEvent::CloseRequested => {
                let allow_close = self
                    .overlay
                    .as_mut()
                    .map_or(true, |o| o.on_secondary_window_close_requested(sec_id));
                if allow_close {
                    self.close_secondary_window(sec_id);
                }
            }
            WindowEvent::Moved(_) => {
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.on_secondary_window_geometry(Self::secondary_geometry(
                        sec_id,
                        &sec_window,
                    ));
                }
            }
            WindowEvent::Resized(size) => {
                if let Some(host) = self.secondary_windows.get_mut(&window_id) {
                    host.state.physical_width = size.width;
                    host.state.physical_height = size.height;
                    host.surface.resize(size.width, size.height);
                }
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.on_secondary_window_geometry(Self::secondary_geometry(
                        sec_id,
                        &sec_window,
                    ));
                }
            }
            WindowEvent::ScaleFactorChanged { scale_factor, .. } => {
                if let Some(host) = self.secondary_windows.get_mut(&window_id)
                    && scale_factor.is_finite()
                    && scale_factor > 0.0
                {
                    host.state.base_scale_factor = scale_factor;
                }
                if let Some(overlay) = self.overlay.as_mut() {
                    overlay.on_secondary_window_geometry(Self::secondary_geometry(
                        sec_id,
                        &sec_window,
                    ));
                }
            }
            WindowEvent::Focused(focused) => {
                if let Some(host) = self.secondary_windows.get_mut(&window_id) {
                    host.state.focused = focused;
                }
                if !focused {
                    self.pending_modifiers = None;
                    for (key_code, logical_key) in self.pressed_keys.drain() {
                        self.pending_events.push(PendingWindowEvent::KeyboardInput {
                            key_code: Some(key_code),
                            logical_key,
                            pressed: false,
                            text: None,
                        });
                    }
                    self.pending_events.push(PendingWindowEvent::FocusLost);
                }
            }
            WindowEvent::Occluded(occluded) => {
                if let Some(host) = self.secondary_windows.get_mut(&window_id) {
                    host.surface.on_occluded(occluded);
                }
            }
            WindowEvent::KeyboardInput {
                event,
                is_synthetic: false,
                ..
            } => {
                let pressed = event.state == ElementState::Pressed;
                let key_code = match event.physical_key {
                    PhysicalKey::Code(code) => Some(code),
                    PhysicalKey::Unidentified(_) => None,
                };
                if let Some(code) = key_code {
                    if pressed {
                        if code == KeyCode::Escape && !self.pressed_keys.contains_key(&code) {
                            self.just_pressed_escape = true;
                        }
                        self.pressed_keys.insert(code, event.logical_key.clone());
                    } else {
                        self.pressed_keys.remove(&code);
                    }
                }
                self.pending_events.push(PendingWindowEvent::KeyboardInput {
                    key_code,
                    logical_key: event.logical_key,
                    pressed,
                    text: event.text.map(|t| t.to_string()),
                });
            }
            WindowEvent::ModifiersChanged(mods) => {
                self.pending_modifiers = Some(mods);
            }
            WindowEvent::CursorMoved { position, .. } => {
                let pos = Vec2::new(position.x as f32, position.y as f32);
                if let Some(host) = self.secondary_windows.get_mut(&window_id) {
                    host.state.cursor_position = Some(pos);
                }
                if self.active_viewport_window == Some(sec_id) {
                    self.pending_events
                        .push(PendingWindowEvent::CursorMoved(pos));
                }
            }
            WindowEvent::CursorLeft { .. } => {
                if let Some(host) = self.secondary_windows.get_mut(&window_id) {
                    host.state.cursor_position = None;
                }
            }
            WindowEvent::MouseInput { state, button, .. } => {
                let Some(bit) = MOUSE_BUTTONS.iter().position(|b| *b == button) else {
                    return;
                };
                let pressed = state == ElementState::Pressed;
                let is_active_window = self.active_viewport_window == Some(sec_id);
                let sec_cursor_pos = self
                    .secondary_windows
                    .get(&window_id)
                    .and_then(|h| h.state.cursor_position);
                let accept_press = pressed
                    && (is_active_window
                        || self.overlay.as_ref().is_some_and(|o| {
                            let pos = sec_cursor_pos.map(|p| (p.x, p.y));
                            o.viewport_contains_point(Some(sec_id), pos)
                        }));
                let accept_release = !pressed
                    && (is_active_window || (self.pressed_mouse_buttons & (1 << bit)) != 0);
                if accept_press || accept_release {
                    if accept_press && !is_active_window {
                        self.active_viewport_window = Some(sec_id);
                        if let Some(pos) = sec_cursor_pos {
                            self.pending_events
                                .push(PendingWindowEvent::CursorMoved(pos));
                        }
                    }
                    if pressed {
                        if bit == 0 && self.pressed_mouse_buttons & 1 == 0 {
                            self.just_pressed_left_mouse = true;
                        }
                        self.pressed_mouse_buttons |= 1 << bit;
                    } else {
                        self.pressed_mouse_buttons &= !(1 << bit);
                    }
                    self.pending_events
                        .push(PendingWindowEvent::MouseButton { bit, pressed });
                }
            }
            WindowEvent::MouseWheel { delta, .. } => {
                if self.active_viewport_window == Some(sec_id) {
                    let (x, y) = match delta {
                        MouseScrollDelta::LineDelta(x, y) => (x, y),
                        MouseScrollDelta::PixelDelta(p) => (p.x as f32 / 16.0, p.y as f32 / 16.0),
                    };
                    self.pending_scroll += Vec2::new(x, y);
                }
            }
            WindowEvent::Ime(ime) => {
                self.pending_events.push(PendingWindowEvent::Ime(ime));
            }
            _ => {}
        }
    }

    fn exit_app(&mut self, event_loop: &ActiveEventLoop) {
        self.exiting = true;
        self.driver.stop();
        // Defer overlay/presenter/window teardown to `ApplicationHandler::exiting()` so the winit
        // window is not destroyed synchronously inside an active event-loop callback.
        event_loop.exit();
    }

    /// Reconciles `WindowEvent::ModifiersChanged` against `pressed_keys`, synthesizing key
    /// press/release events for modifier transitions the OS consumed without delivering a key
    /// event (e.g. macOS shortcut chords or focus return with a modifier already held).
    fn reconcile_pending_modifiers(&mut self) {
        let Some(mods) = self.pending_modifiers.take() else {
            return;
        };
        let state = mods.state();
        for (key_codes, logical_key, group_pressed) in [
            (
                [
                    (KeyCode::SuperLeft, mods.lsuper_state()),
                    (KeyCode::SuperRight, mods.rsuper_state()),
                ],
                Key::Named(NamedKey::Super),
                state.super_key(),
            ),
            (
                [
                    (KeyCode::ControlLeft, mods.lcontrol_state()),
                    (KeyCode::ControlRight, mods.rcontrol_state()),
                ],
                Key::Named(NamedKey::Control),
                state.control_key(),
            ),
            (
                [
                    (KeyCode::AltLeft, mods.lalt_state()),
                    (KeyCode::AltRight, mods.ralt_state()),
                ],
                Key::Named(NamedKey::Alt),
                state.alt_key(),
            ),
            (
                [
                    (KeyCode::ShiftLeft, mods.lshift_state()),
                    (KeyCode::ShiftRight, mods.rshift_state()),
                ],
                Key::Named(NamedKey::Shift),
                state.shift_key(),
            ),
        ] {
            let any_group_keycode_pressed = key_codes
                .iter()
                .any(|(_, s)| *s == ModifiersKeyState::Pressed);
            for (key_code, key_state) in key_codes {
                let recorded = self.pressed_keys.contains_key(&key_code);
                let known_released = !group_pressed
                    || (key_state == ModifiersKeyState::Unknown && any_group_keycode_pressed);
                if key_state == ModifiersKeyState::Pressed && !recorded {
                    self.pressed_keys.insert(key_code, logical_key.clone());
                    self.pending_events.push(PendingWindowEvent::KeyboardInput {
                        key_code: Some(key_code),
                        logical_key: logical_key.clone(),
                        pressed: true,
                        text: None,
                    });
                } else if recorded && known_released {
                    let Some(removed_logical) = self.pressed_keys.remove(&key_code) else {
                        continue;
                    };
                    self.pending_events.push(PendingWindowEvent::KeyboardInput {
                        key_code: Some(key_code),
                        logical_key: removed_logical,
                        pressed: false,
                        text: None,
                    });
                }
            }
        }
    }

    fn step(&mut self, event_loop: &ActiveEventLoop) {
        let step_start = Instant::now();
        self.reconcile_pending_modifiers();
        if self.display_dirty {
            self.sync_overlay_monitors(event_loop);
        }
        self.publish_display(event_loop);
        self.process_overlay_window_commands(event_loop);
        let should_exit = self.drive(event_loop);
        let minimized =
            self.window_state.physical_width == 0 || self.window_state.physical_height == 0;
        let frozen = self
            .settings
            .frames
            .is_some_and(|limit| self.driver.frames >= limit);
        let mut presented_with_hardware_vsync = false;
        if let (Some(presenter), Some(window)) = (self.presenter.as_mut(), self.window.as_ref()) {
            if let Some(overlay) = self.overlay.as_mut() {
                let capture_path = if frozen
                    && self.settings.screenshot.is_some()
                    && !self.overlay_screenshot_saved
                {
                    self.driver.backend.flush();
                    self.settings.screenshot.as_deref()
                } else {
                    None
                };
                let cursor_locked = (self.window_state.grab_mode == CursorGrabMode::Locked
                    || self
                        .secondary_windows
                        .values()
                        .any(|h| h.state.grab_mode == CursorGrabMode::Locked))
                    && !self.driver.cursor_released;
                let pres_start =
                    unbound_runtime::stage_profile::is_first_frame_pending().then(Instant::now);
                let presented = presenter.present_with_overlay(
                    window,
                    minimized,
                    overlay.as_mut(),
                    capture_path,
                    self.settings.last_main_thread_ms,
                    cursor_locked,
                );
                presented_with_hardware_vsync = presented && presenter.is_hardware_vsync_active();
                if let Some(start) = pres_start {
                    unbound_runtime::stage_profile::emit_first_frame_present(
                        start.elapsed().as_secs_f64() * 1000.0,
                    );
                } else {
                    unbound_runtime::stage_profile::maybe_emit_burst();
                }
                if capture_path.is_some() {
                    self.overlay_screenshot_saved = true;
                    self.settings.saved.store(true, Ordering::SeqCst);
                }
            } else if frozen
                && (self.settings.screenshot_requested
                    || self.settings.pending.load(Ordering::SeqCst) > 0)
            {
                presenter.poll_captures();
            } else {
                let pres_start =
                    unbound_runtime::stage_profile::is_first_frame_pending().then(Instant::now);
                let presented = presenter.present(window, minimized);
                presented_with_hardware_vsync = presented && presenter.is_hardware_vsync_active();
                if let Some(start) = pres_start {
                    unbound_runtime::stage_profile::emit_first_frame_present(
                        start.elapsed().as_secs_f64() * 1000.0,
                    );
                } else {
                    unbound_runtime::stage_profile::maybe_emit_burst();
                }
            }
        }
        // Apply any secondary OS window open/close/title commands emitted during the main pass
        // before presenting secondary windows so newly popped-out windows render immediately.
        self.process_overlay_window_commands(event_loop);
        if !self.secondary_windows.is_empty() && self.presenter.is_some() && self.overlay.is_some()
        {
            let cursor_locked = (self.window_state.grab_mode == CursorGrabMode::Locked
                || self
                    .secondary_windows
                    .values()
                    .any(|h| h.state.grab_mode == CursorGrabMode::Locked))
                && !self.driver.cursor_released;
            let main_present_mode = self.window_state.present_mode;
            let main_thread_ms = self.settings.last_main_thread_ms;
            self.secondary_winit_ids_scratch.clear();
            self.secondary_winit_ids_scratch
                .extend(self.secondary_windows.keys().copied());
            self.secondary_winit_ids_scratch
                .sort_by_key(|wid| self.secondary_windows.get(wid).map_or(u64::MAX, |h| h.id.0));
            let mut ids = std::mem::take(&mut self.secondary_winit_ids_scratch);
            for winit_id in ids.drain(..) {
                let Some(host) = self.secondary_windows.get_mut(&winit_id) else {
                    continue;
                };
                let (Some(presenter), Some(overlay)) =
                    (self.presenter.as_mut(), self.overlay.as_mut())
                else {
                    break;
                };
                presenter.set_secondary_present_mode(&mut host.surface, main_present_mode);
                let sec_minimized =
                    host.state.physical_width == 0 || host.state.physical_height == 0;
                let sec_capture_path = if frozen
                    && !host.screenshot_saved
                    && let Some(dir) = self.secondary_screenshot_dir.as_ref()
                {
                    Some(dir.join(format!("secondary-{}.png", host.id.0)))
                } else {
                    None
                };
                let sec_presented = presenter.present_secondary_with_overlay(
                    host.id,
                    &host.window,
                    &mut host.surface,
                    sec_minimized,
                    overlay.as_mut(),
                    sec_capture_path.as_deref(),
                    main_thread_ms,
                    cursor_locked,
                );
                presented_with_hardware_vsync |=
                    sec_presented && host.surface.is_hardware_vsync_active();
                if sec_capture_path.is_some() {
                    host.screenshot_saved = true;
                }
            }
            self.secondary_winit_ids_scratch = ids;
            self.process_overlay_window_commands(event_loop);
        }
        if should_exit || self.is_run_finished() {
            self.exit_app(event_loop);
            return;
        }
        let all_secondary_minimized = self
            .secondary_windows
            .values()
            .all(|h| h.state.physical_width == 0 || h.state.physical_height == 0);
        let all_minimized = minimized && all_secondary_minimized;
        // Pace the frame AFTER presentation so:
        // - `last_main_thread_ms` (`CPU main`) measures only real main-thread CPU work, not sleep.
        // - Swapchain presentation time (including `Fifo` / compositor latency) is accounted for
        //   inside the frame period instead of stacking after a pre-present sleep.
        // Gate on `all_minimized` (matching `about_to_wait`) so a visible detached Game View window
        // stays paced even when the main Editor window is minimized.
        if should_run_post_present_pacer(
            all_minimized,
            frozen,
            self.driver.inner.is_wall_clock_paced(),
        ) {
            let effective_vsync = effective_vsync_count(
                self.last_overlay_vsync,
                unbound_runtime::presentation::vsync_count(),
            );
            let target_fps = unbound_runtime::presentation::target_frame_rate();
            let host_refresh_hz = unbound_runtime::display::host_refresh_hz();
            let period = post_present_frame_period(
                effective_vsync,
                target_fps,
                host_refresh_hz,
                presented_with_hardware_vsync,
            );
            self.frame_pacer.pace(step_start, period);
        } else {
            self.frame_pacer.reset();
        }
    }

    fn is_run_finished(&self) -> bool {
        let Some(limit) = self.settings.frames else {
            return false;
        };
        let done = if self.settings.screenshot.is_some() {
            self.settings.saved.load(Ordering::SeqCst)
        } else {
            self.driver.frames >= limit
        };
        done && self.settings.pending.load(Ordering::SeqCst) == 0
    }

    /// Runs one game frame and applies host window/cursor/IME/presentation changes. Returns `true`
    /// when the game or window asked to exit immediately.
    fn drive(&mut self, event_loop: &ActiveEventLoop) -> bool {
        let just_pressed_escape = std::mem::take(&mut self.just_pressed_escape);
        let just_pressed_left_mouse = std::mem::take(&mut self.just_pressed_left_mouse);
        let scroll_events = std::mem::replace(&mut self.pending_scroll, Vec2::ZERO);

        if self.driver.stopped {
            self.pending_mouse_motion.clear();
            self.pending_events.clear();
            return true;
        }
        if let Some(limit) = self.settings.frames
            && self.driver.frames >= limit
        {
            self.pending_mouse_motion.clear();
            self.pending_events.clear();
            // Frozen on the last frame: request the screenshot once and wait for completion.
            if self.overlay.is_none()
                && self.settings.screenshot.is_some()
                && !self.settings.screenshot_requested
            {
                self.settings.screenshot_requested = true;
                let path = self.settings.screenshot.clone().unwrap();
                let saved = self.settings.saved.clone();
                self.captures
                    .request(path, move || saved.store(true, Ordering::SeqCst));
            }
            return false;
        }
        let Some(window) = self.window.clone() else {
            self.pending_mouse_motion.clear();
            self.pending_events.clear();
            return false;
        };
        let mut raw_motion_events = std::mem::take(&mut self.pending_mouse_motion);
        let mut window_events = std::mem::take(&mut self.pending_events);

        let now = Instant::now();
        let dt = self
            .driver
            .last
            .map_or(0.0, |last| (now - last).as_secs_f64());
        self.driver.last = Some(now);

        let mut set = input::KeySet::default();
        for key in self.pressed_keys.keys() {
            set.set(input::unity_key(*key));
        }
        #[cfg_attr(not(feature = "remote"), allow(unused_mut))]
        let mut mouse_buttons = self.pressed_mouse_buttons;
        for bit in 0..MOUSE_BUTTONS.len() {
            if mouse_buttons & (1 << bit) != 0 {
                set.set(input::MOUSE0 + bit as u16);
            }
        }
        self.driver.keys = set;
        #[cfg_attr(not(feature = "remote"), allow(unused_mut))]
        let mut scroll = scroll_events;

        self.driver.text.clear();
        self.driver.key_events.clear();
        #[cfg(target_os = "linux")]
        {
            let before = self.driver.key_events.len();
            host_keyboard::configuration_events(&mut self.driver.key_events);
            if self.driver.key_events.len() != before {
                self.driver.dead_key_pending = false;
            }
        }
        let pointer_window = host_pointer::PointerWindow::of(&window);
        // The input method is the window's own; a remote session's viewers type elsewhere.
        // On macOS 6000.0 (tests/projects/macime), host IME composition and Carbon TIS input-source
        // selection are active. On Linux X11 6000.0 (tests/projects/linuxime), the host attaches
        // without warnings while compositionString stays empty and imeIsSelected stays false, and
        // committed XIM/compose text flows through normal text events. Wayland, other OSes, and
        // unmeasured release families keep legacy composition explicitly unsupported with a warning.
        #[cfg(feature = "remote")]
        let has_remote = self.settings.remote.is_some();
        #[cfg(not(feature = "remote"))]
        let has_remote = false;
        let mac_ime_active =
            cfg!(target_os = "macos") && self.settings.ime_supported && !has_remote;
        let linux_x11_ime_active = cfg!(target_os = "linux")
            && self.settings.ime_supported
            && !has_remote
            && pointer_window.is_x11();
        if mac_ime_active {
            host_ime::initialize();
            unbound_runtime::ime::attach(true);
            host_ime::poll_selected();
        } else if linux_x11_ime_active {
            unbound_runtime::ime::attach(true);
        } else {
            unbound_runtime::ime::attach(false);
        }
        if cfg!(target_os = "macos") && self.driver.mac_pen_measured && !has_remote {
            host_pen::ensure_monitor();
            host_pen::drain_into(pointer_window, &mut self.driver.pen_events);
        } else {
            self.driver.pen_events.clear();
        }

        // Key and mouse button changes in the order they happened: several may fall between two
        // frames (a click within a frame is a press and a release). Also capture the last
        // `CursorMoved` event in physical pixels so unclamped coordinates (such as X11 drags
        // outside the window, where `cursor_position` is `None`) and locked-cursor displacement
        // around window center are preserved.
        let mut last_cursor_moved: Option<Vec2> = None;
        for event in window_events.drain(..) {
            match event {
                PendingWindowEvent::CursorMoved(pos) => {
                    last_cursor_moved = Some(pos);
                }
                PendingWindowEvent::KeyboardInput {
                    key_code,
                    logical_key,
                    pressed,
                    text,
                } => {
                    let unity_key = key_code.map_or(0, input::unity_key);
                    let start = self.driver.text.len() as i32;
                    if pressed && let Some(text) = &text {
                        self.driver.text.push_str(text);
                    }
                    let text_length = self.driver.text.len() as i32 - start;
                    self.driver.key_events.push(KeyEvent {
                        key: i32::from(unity_key),
                        pressed: i32::from(pressed),
                        text_start: start,
                        text_length,
                    });
                    #[cfg(target_os = "linux")]
                    {
                        match key_code {
                            Some(KeyCode::ShiftLeft) => self.driver.shift_left_down = pressed,
                            Some(KeyCode::ShiftRight) => self.driver.shift_right_down = pressed,
                            _ => {}
                        }
                        if linux_x11_ime_active && pressed {
                            if matches!(logical_key, Key::Dead(_)) {
                                // A double dead-key press can commit a standalone accent with
                                // non-empty text; only leave `dead_key_pending` armed when no text
                                // was committed.
                                self.driver.dead_key_pending =
                                    text.as_deref().is_none_or(str::is_empty);
                            } else if !key_code.is_some_and(is_modifier_key)
                                && self.driver.dead_key_pending
                            {
                                self.driver.dead_key_pending = false;
                                if let Some(composed) = &text
                                    && !composed.is_empty()
                                {
                                    let shifted =
                                        self.driver.shift_left_down || self.driver.shift_right_down;
                                    if let Some(raw_ch) =
                                        host_keyboard::uncomposed_char(unity_key, shifted)
                                    {
                                        let mut utf8 = [0u8; 4];
                                        let raw_str = raw_ch.encode_utf8(&mut utf8);
                                        if composed.as_str() != raw_str {
                                            let raw_start = self.driver.text.len() as i32;
                                            self.driver.text.push_str(raw_str);
                                            let raw_len = self.driver.text.len() as i32 - raw_start;
                                            self.driver.key_events.push(KeyEvent {
                                                key: KeyEvent::LEGACY_INPUT_OVERRIDE_KEY,
                                                pressed: 1,
                                                text_start: raw_start,
                                                text_length: raw_len,
                                            });
                                        }
                                    }
                                }
                            }
                        }
                    }
                    #[cfg(not(target_os = "linux"))]
                    let _ = logical_key;
                }
                PendingWindowEvent::MouseButton { bit, pressed } => {
                    let start = self.driver.text.len() as i32;
                    self.driver.key_events.push(KeyEvent {
                        key: i32::from(input::MOUSE0 + bit as u16),
                        pressed: i32::from(pressed),
                        text_start: start,
                        text_length: 0,
                    });
                }
                // Text the input method commits joins the frame's text (`Input.inputString`) and
                // comes as a text-only key event; the composition and whether it is enabled go to
                // `Input.compositionString` and `Input.imeIsSelected`.
                PendingWindowEvent::Ime(input) => {
                    use unbound_runtime::ime::{self, ImeEvent};
                    if linux_x11_ime_active {
                        // On Linux X11 6000.0 (tests/projects/linuxime), Input.compositionString
                        // stays empty and Input.imeIsSelected stays false; committed text from
                        // XIM/compose still reaches Input.inputString, IMGUI, UI Toolkit, and
                        // Input System.
                        if let Ime::Commit(value) = &input
                            && !value.is_empty()
                        {
                            #[cfg(target_os = "linux")]
                            {
                                self.driver.dead_key_pending = false;
                            }
                            let start = self.driver.text.len() as i32;
                            self.driver.text.push_str(value);
                            let text_length = self.driver.text.len() as i32 - start;
                            self.driver.key_events.push(KeyEvent {
                                key: 0,
                                pressed: 1,
                                text_start: start,
                                text_length,
                            });
                        }
                        continue;
                    }
                    let is_preedit = matches!(input, Ime::Preedit(..));
                    let is_commit = matches!(input, Ime::Commit(..));
                    let event = match &input {
                        Ime::Preedit(value, cursor) => ImeEvent::Preedit {
                            value,
                            cursor: *cursor,
                        },
                        Ime::Commit(value) => ImeEvent::Commit(value),
                        Ime::Enabled => ImeEvent::Enabled,
                        Ime::Disabled => ImeEvent::Disabled,
                    };
                    // On macOS, Carbon TIS (`host_ime`) drives `Input.imeIsSelected` independently
                    // of winit's `Ime::Enabled` / `Ime::Disabled` composition lifecycle.
                    let (added, composition_changed) =
                        ime::event_with_selection(event, &mut self.driver.text, !mac_ime_active);
                    // Composition changes emit a zero-character KeyDown event (matching Unity
                    // 6000.0.71f1 on macOS) so IMGUI and UI Toolkit text fields update their
                    // selection and composition preview.
                    if mac_ime_active && is_preedit && composition_changed {
                        let start = self.driver.text.len() as i32;
                        self.driver.key_events.push(KeyEvent {
                            key: KeyEvent::IME_COMPOSITION_KEY,
                            pressed: 1,
                            text_start: start,
                            text_length: 0,
                        });
                    }
                    // Committed text also comes as a text-only key event so IMGUI/uGUI/UI Toolkit
                    // text fields and the Input System receive it. On macOS 6000.0,
                    // NSTextInputClient insertText commits do not populate legacy Input.inputString
                    // (measured in tests/projects/macime).
                    if !added.is_empty() {
                        self.driver.key_events.push(KeyEvent {
                            key: if mac_ime_active {
                                KeyEvent::IME_COMMIT_KEY
                            } else {
                                0
                            },
                            pressed: 1,
                            text_start: added.start as i32,
                            text_length: added.len() as i32,
                        });
                    }
                    if mac_ime_active && is_commit {
                        host_ime::finish_external_commit(host_ime::ImeWindow::of(&window));
                    }
                }
                PendingWindowEvent::FocusLost => {
                    #[cfg(target_os = "linux")]
                    {
                        self.driver.dead_key_pending = false;
                        self.driver.shift_left_down = false;
                        self.driver.shift_right_down = false;
                    }
                }
            }
        }
        self.pending_events = window_events;

        // Resolve the active pointer/lock OS window (preferring a currently locked window, else
        // the window hosting the active viewport) so macOS pointer queries, X11 locked-cursor
        // recentering, and locked raw-motion suppression target popped-out Game/Scene windows.
        let active_pointer_winit = self
            .cursor_lock_window
            .or(self.active_viewport_window)
            .and_then(|id| self.secondary_id_to_winit.get(&id).copied())
            .filter(|wid| self.secondary_windows.contains_key(wid));
        let (active_pointer_win, active_pointer_state): (Arc<Window>, &WindowState) =
            if let Some(wid) = active_pointer_winit {
                let host = self.secondary_windows.get(&wid).expect("checked above");
                (host.window.clone(), &host.state)
            } else {
                (window.clone(), &self.window_state)
            };
        let active_pointer_window = host_pointer::PointerWindow::of(&active_pointer_win);

        // On measured macOS families (6000.0), query AppKit directly every frame so the pointer
        // tracks in-window, outside-window, post-warp (CGWarpMouseCursorPosition does not emit
        // NSEvents), and locked-cursor warps accurately (matches the macOS Unity 6000.0.71f1
        // Editor, tests/projects/initialpointer and tests/projects/inputplatform macos_warp.py).
        // Elsewhere, winit supplies the pointer while it is over the window, measured Linux X11
        // also accepts unclamped `CursorMoved` events delivered during X11 drags outside the
        // window, and AppKit supplies the unlocked pointer outside the window on unmeasured macOS.
        let linux_x11_measured = cfg!(target_os = "linux")
            && self.driver.linux_warp_measured
            && active_pointer_window.is_x11();
        let cursor_locked = active_pointer_state.grab_mode == CursorGrabMode::Locked;
        let host_position = if self.driver.mac_warp_measured {
            host_pointer::position(active_pointer_window)
        } else {
            None
        };
        let (resolved_mouse, pointer_known) = resolve_pointer_position(
            host_position,
            active_pointer_state.physical_cursor_position(),
            last_cursor_moved,
            linux_x11_measured,
            cursor_locked,
            || host_pointer::position(active_pointer_window),
        );
        if let Some(pos) = resolved_mouse {
            self.driver.mouse = pos;
        }

        // The remote viewers' input joins the window's.
        #[cfg_attr(not(feature = "remote"), allow(unused_mut))]
        let mut watched = false;
        #[cfg(feature = "remote")]
        if let Some(session) = &self.settings.remote {
            watched = session.watching();
            let events = session.take_input();
            self.driver.remote.update(events);
            let size = Vec2::new(
                self.window_state.physical_width() as f32,
                self.window_state.physical_height() as f32,
            );
            if let Some(pointer) = self.driver.remote.pointer
                && (self.driver.remote.active || self.driver.remote.buttons != 0)
            {
                self.driver.mouse = pointer * size;
            }
            mouse_buttons |= self.driver.remote.buttons;
            for bit in 0..5 {
                if self.driver.remote.buttons & (1 << bit) != 0 {
                    self.driver.keys.set(input::MOUSE0 + bit as u16);
                }
            }
            for code in 0..512u16 {
                if self.driver.remote.keys.contains(code) {
                    self.driver.keys.set(code);
                }
            }
            scroll += self.driver.remote.scroll;
            let events = std::mem::take(&mut self.driver.remote.key_events);
            for (key, pressed, text) in &events {
                let start = self.driver.text.len() as i32;
                if let Some(c) = text {
                    self.driver.text.push(*c);
                }
                let text_length = self.driver.text.len() as i32 - start;
                self.driver.key_events.push(KeyEvent {
                    key: i32::from(*key),
                    pressed: i32::from(*pressed),
                    text_start: start,
                    text_length,
                });
            }
            self.driver.remote.key_events = events;
        }

        let motion_seq = host_pointer::native_mouse_motion_count();
        let saw_native_motion = motion_seq != self.driver.locked_warp_motion_seq;
        self.driver.locked_warp_motion_seq = motion_seq;
        let mut raw_motion = accumulate_locked_raw_motion(
            raw_motion_events.drain(..),
            saw_native_motion,
            cursor_locked,
            &mut self.driver.pending_locked_warp_jump,
        );
        self.pending_mouse_motion = raw_motion_events;
        let linux_x11_locked_active = linux_x11_measured && cursor_locked;
        if linux_x11_locked_active {
            let size = (
                active_pointer_state.physical_width(),
                active_pointer_state.physical_height(),
            );
            let (cx, cy) = host_pointer::x11_locked_center(size.0, size.1);
            let center = Vec2::new(cx as f32, cy as f32);
            let resized_while_locked = self.driver.linux_locked_engaged
                && self
                    .driver
                    .linux_locked_size
                    .is_some_and(|prev| prev != size);
            if resized_while_locked {
                if let Some((ax, ay)) =
                    host_pointer::x11_recenter(active_pointer_window, size.0, size.1)
                {
                    self.driver.linux_locked_anchor = Some(Vec2::new(ax as f32, ay as f32));
                }
                self.driver.linux_locked_size = Some(size);
                raw_motion = Vec2::ZERO;
            } else {
                let anchor = self.driver.linux_locked_anchor.unwrap_or(center);
                // Under X11 `XGrabPointer` + root `XI_RawMotion`, X.Org delivers duplicate
                // `XI_RawMotion` events (doubling `DeviceEvent::MouseMotion`). Measure locked
                // motion from `CursorMoved` displacement around the landed re-center anchor before
                // re-centering (matches the Linux X11 Unity 6000.0.71f1 Editor,
                // `tests/projects/inputplatform` `linux_warp.py`).
                let cursor_pos = last_cursor_moved.map(|fallback| {
                    active_pointer_state
                        .physical_cursor_position()
                        .unwrap_or(fallback)
                });
                let physical_motion = linux_x11_locked_motion(cursor_pos, anchor);
                raw_motion = physical_motion;
                if physical_motion != Vec2::ZERO {
                    self.driver.linux_locked_engaged = true;
                    self.driver.linux_locked_size = Some(size);
                    if let Some((ax, ay)) =
                        host_pointer::x11_recenter(active_pointer_window, size.0, size.1)
                    {
                        self.driver.linux_locked_anchor = Some(Vec2::new(ax as f32, ay as f32));
                    }
                }
            }
            if let Some(warp_delta) = self.driver.pending_linux_locked_warp_delta.take() {
                raw_motion += warp_delta;
                self.driver.linux_locked_engaged = true;
                self.driver.linux_locked_size = Some(size);
            }
            if self.driver.linux_locked_engaged {
                self.driver.mouse = center;
            }
        } else if !cursor_locked {
            self.driver.linux_locked_engaged = false;
            self.driver.linux_locked_anchor = None;
            self.driver.linux_locked_size = None;
            self.driver.pending_linux_locked_warp_delta = None;
        }

        let applied_warp = self.driver.applied_warp.take();
        let mut screen_width = self.window_state.physical_width() as i32;
        let mut screen_height = self.window_state.physical_height() as i32;
        let mut eff_mouse_x = self.driver.mouse.x;
        let mut eff_mouse_y = self.driver.mouse.y;
        let mut eff_scroll_x = scroll.x;
        let mut eff_scroll_y = scroll.y;
        let mut eff_mouse_buttons = mouse_buttons;
        let mut eff_keys_ptr = self.driver.keys.0.as_ptr();
        let mut eff_text_ptr = self.driver.text.as_ptr();
        let mut eff_text_len = self.driver.text.len() as i32;
        let mut eff_key_events_ptr = self.driver.key_events.as_ptr();
        let mut eff_key_event_count = self.driver.key_events.len() as i32;

        let mut pass_pointer_for_overlay = true;
        let mut scene_view_input_for_overlay = false;
        let mut overlay_vsync: Option<bool> = None;
        let any_window_cursor_locked = self.window_state.grab_mode == CursorGrabMode::Locked
            || self
                .secondary_windows
                .values()
                .any(|h| h.state.grab_mode == CursorGrabMode::Locked);
        let overlay_cursor_locked = any_window_cursor_locked && !self.driver.cursor_released;

        if let Some(overlay) = self.overlay.as_mut() {
            let routing = overlay.viewport_routing(&window);
            self.active_viewport_window = routing.viewport_window;
            overlay_vsync = routing.vsync_override;
            scene_view_input_for_overlay = routing.scene_view_input && !overlay_cursor_locked;
            if routing.quit_requested {
                self.driver.quit_requested = true;
            }
            if routing.viewport_size_px.0 >= 64 && routing.viewport_size_px.1 >= 64 {
                screen_width = routing.viewport_size_px.0 as i32;
                screen_height = routing.viewport_size_px.1 as i32;
            }
            let active_mouse = if let Some(sec_id) = routing.viewport_window
                && let Some(&winit_id) = self.secondary_id_to_winit.get(&sec_id)
                && let Some(host) = self.secondary_windows.get(&winit_id)
            {
                if active_pointer_winit == Some(winit_id) {
                    self.driver.mouse
                } else {
                    host.state.cursor_position.unwrap_or(self.driver.mouse)
                }
            } else {
                self.driver.mouse
            };
            pass_pointer_for_overlay = routing.pass_pointer_to_engine || overlay_cursor_locked;
            if pass_pointer_for_overlay {
                if let Some([vx, vy, vw, vh]) = routing.viewport_rect_px {
                    let sx = screen_width.max(1) as f32 / vw.max(1.0);
                    let sy = screen_height.max(1) as f32 / vh.max(1.0);
                    eff_mouse_x =
                        ((active_mouse.x - vx) * sx).clamp(0.0, screen_width.max(1) as f32);
                    eff_mouse_y =
                        ((active_mouse.y - vy) * sy).clamp(0.0, screen_height.max(1) as f32);
                }
            } else {
                eff_mouse_buttons = 0;
                raw_motion = Vec2::ZERO;
                for bit in 0..MOUSE_BUTTONS.len() {
                    let code = input::MOUSE0 + bit as u16;
                    self.driver.keys.0[(code >> 3) as usize] &= !(1u8 << (code & 7));
                }
                self.driver.key_events.retain(|ev| {
                    ev.key < i32::from(input::MOUSE0) || ev.key >= i32::from(input::MOUSE0) + 5
                });
                eff_key_events_ptr = self.driver.key_events.as_ptr();
                eff_key_event_count = self.driver.key_events.len() as i32;
            }
            if !routing.pass_scroll_to_engine && !overlay_cursor_locked {
                eff_scroll_x = 0.0;
                eff_scroll_y = 0.0;
            }
            if !routing.pass_keyboard_to_engine {
                eff_text_ptr = std::ptr::null();
                eff_text_len = 0;
                if !pass_pointer_for_overlay {
                    eff_keys_ptr = self.empty_keys.0.as_ptr();
                    eff_key_events_ptr = std::ptr::null();
                    eff_key_event_count = 0;
                } else {
                    self.mouse_only_keys = input::KeySet::default();
                    for bit in 0..MOUSE_BUTTONS.len() {
                        if eff_mouse_buttons & (1 << bit) != 0 {
                            self.mouse_only_keys.set(input::MOUSE0 + bit as u16);
                        }
                    }
                    eff_keys_ptr = self.mouse_only_keys.0.as_ptr();
                    self.driver.key_events.retain(|ev| {
                        ev.key >= i32::from(input::MOUSE0) && ev.key < i32::from(input::MOUSE0) + 5
                    });
                    eff_key_events_ptr = self.driver.key_events.as_ptr();
                    eff_key_event_count = self.driver.key_events.len() as i32;
                }
            }
        }

        let (eff_pen_ptr, eff_pen_count) = if pass_pointer_for_overlay {
            (
                self.driver.pen_events.as_ptr(),
                self.driver.pen_events.len() as i32,
            )
        } else {
            (std::ptr::null(), 0)
        };

        let input = FrameInput {
            real_delta_time: dt,
            screen_width,
            screen_height,
            mouse_x: eff_mouse_x,
            mouse_y: eff_mouse_y,
            scroll_x: eff_scroll_x,
            scroll_y: eff_scroll_y,
            mouse_buttons: eff_mouse_buttons,
            // A game played from a browser has the focus there; in multi-window Editor mode, any
            // focused Editor OS window keeps the session focused.
            focused: i32::from(
                self.window_state.focused
                    || self.secondary_windows.values().any(|h| h.state.focused)
                    || watched,
            ),
            keys: eff_keys_ptr,
            text: eff_text_ptr,
            text_length: eff_text_len,
            quit_requested: i32::from(self.driver.quit_requested),
            key_events: eff_key_events_ptr,
            key_event_count: eff_key_event_count,
            // Desktop windowed host paces frames after swapchain presentation in `App::step`
            // so `last_main_thread_ms` excludes sleep and present latency does not stack on top
            // of a pre-present sleep.
            paced: 0,
            raw_motion_x: raw_motion.x,
            raw_motion_y: raw_motion.y,
            raw_motion: if linux_x11_locked_active {
                FrameInput::RAW_MOTION_LINUX_X11_LOCKED
            } else {
                1
            },
            display_version: unbound_runtime::display::version(),
            ime_version: unbound_runtime::ime::version(),
            pointer_known: i32::from(pointer_known),
            warp_applied: i32::from(applied_warp.is_some()),
            warp_x: applied_warp.map_or(0.0, |p| p.x),
            warp_y: applied_warp.map_or(0.0, |p| p.y),
            pen_events: eff_pen_ptr,
            pen_event_count: eff_pen_count,
            editor_flags: editor_flags_for_frame(scene_view_input_for_overlay, overlay_vsync),
            fixed_step: 0.0,
        };
        self.last_overlay_vsync = overlay_vsync;
        let frame_start = Instant::now();
        let keep_going = self.driver.inner.frame(&input);
        self.settings.last_main_thread_ms = frame_start.elapsed().as_secs_f32() * 1000.0;
        if keep_going && self.driver.mac_pen_measured {
            host_pen::schedule_appkit_drain(pointer_window);
        }

        // Presentation follows the Editor Game View VSync override when running with an Editor
        // overlay, and falls back to the game's QualitySettings.vSyncCount in standalone Player runs.
        let mode = desired_present_mode(
            overlay_vsync,
            unbound_runtime::presentation::vsync(),
            self.window_state.present_mode,
        );
        if self.window_state.present_mode != mode {
            self.window_state.present_mode = mode;
            if let Some(presenter) = self.presenter.as_mut() {
                presenter.set_present_mode(mode);
            }
        }

        if let Some(req) =
            unbound_runtime::presentation::changed_resolution(&mut self.driver.resolution_seen)
            && self.overlay.is_none()
        {
            match req.fullscreen_mode {
                0 | 1 => {
                    window.set_fullscreen(Some(winit::window::Fullscreen::Borderless(None)));
                }
                2 => {
                    window.set_fullscreen(None);
                    window.set_maximized(true);
                }
                _ => {
                    window.set_fullscreen(None);
                    window.set_maximized(false);
                    if req.width > 0 && req.height > 0 {
                        let _ = window.request_inner_size(PhysicalSize::new(req.width, req.height));
                    }
                }
            }
        }

        // Apply cursor lock/visibility/image and warps on the window hosting the active viewport
        // (main Editor window or popped-out Game/Scene secondary OS window).
        let desired_cursor_target = self
            .active_viewport_window
            .filter(|id| self.secondary_id_to_winit.contains_key(id));
        if self.cursor_lock_window != desired_cursor_target {
            let mut released_grab = false;
            if let Some(prev_sec_id) = self.cursor_lock_window
                && let Some(&prev_wid) = self.secondary_id_to_winit.get(&prev_sec_id)
                && let Some(prev_host) = self.secondary_windows.get_mut(&prev_wid)
                && prev_host.state.grab_mode != CursorGrabMode::None
            {
                set_grab_mode(
                    &prev_host.window,
                    &mut prev_host.state,
                    CursorGrabMode::None,
                );
                set_cursor_visible(&prev_host.window, &mut prev_host.state, true);
                released_grab = true;
            } else if self.cursor_lock_window.is_none()
                && self.window_state.grab_mode != CursorGrabMode::None
            {
                set_grab_mode(&window, &mut self.window_state, CursorGrabMode::None);
                set_cursor_visible(&window, &mut self.window_state, true);
                released_grab = true;
            }
            if released_grab {
                self.reset_locked_cursor_driver_state(true);
            }
            self.cursor_lock_window = desired_cursor_target;
        }
        let cursor_target_winit = desired_cursor_target
            .and_then(|id| self.secondary_id_to_winit.get(&id).copied())
            .filter(|wid| self.secondary_windows.contains_key(wid));
        let (cursor_window, cursor_window_state): (Arc<Window>, &mut WindowState) =
            if let Some(wid) = cursor_target_winit {
                let host = self.secondary_windows.get_mut(&wid).expect("checked above");
                (host.window.clone(), &mut host.state)
            } else {
                (window.clone(), &mut self.window_state)
            };
        let cursor_pointer_window = host_pointer::PointerWindow::of(&cursor_window);
        let cursor_linux_x11_measured = cfg!(target_os = "linux")
            && self.driver.linux_warp_measured
            && cursor_pointer_window.is_x11();

        if let Some(mut cursor) = unbound_runtime::cursor::changed(&mut self.driver.cursor_seen) {
            let warp = cursor.warp.take();
            let was_locked = cursor_window_state.grab_mode == CursorGrabMode::Locked;
            // A warp alone leaves the applied lock, visibility and image (and a pointer Escape
            // gave back) as they are.
            if warp.is_none() || self.driver.cursor.as_ref() != Some(&cursor) {
                apply_cursor(
                    &cursor_window,
                    event_loop,
                    &cursor,
                    cursor_window_state,
                    self.driver.mac_warp_measured,
                    cursor_linux_x11_measured,
                    &mut self.driver.cursor_images,
                );
                self.driver.cursor_released = false;
            }
            self.driver.cursor = Some(cursor);
            let locked = cursor_window_state.grab_mode == CursorGrabMode::Locked;
            if !locked {
                self.driver.pending_locked_warp_jump = None;
                self.driver.linux_locked_engaged = false;
                self.driver.linux_locked_anchor = None;
                self.driver.linux_locked_size = None;
                self.driver.pending_linux_locked_warp_delta = None;
            }
            if let Some(warp) = warp {
                let size = (
                    cursor_window_state.physical_width(),
                    cursor_window_state.physical_height(),
                );
                match warp_cursor(
                    &cursor_window,
                    cursor_window_state,
                    cursor_pointer_window,
                    warp,
                    self.driver.mac_warp_measured,
                    self.driver.linux_warp_measured,
                    was_locked,
                    locked,
                    self.driver.linux_locked_engaged,
                    self.driver.mouse,
                    &mut self.driver.warp_outside_warned,
                ) {
                    WarpAction::None => {}
                    WarpAction::MacApplied(outcome) => {
                        self.driver.applied_warp = Some(Vec2::new(
                            outcome.landed_pixels.0 as f32,
                            outcome.landed_pixels.1 as f32,
                        ));
                        if locked {
                            let jump = Vec2::new(
                                outcome.quartz_jump.0 as f32,
                                outcome.quartz_jump.1 as f32,
                            );
                            if jump != Vec2::ZERO {
                                let prev =
                                    self.driver.pending_locked_warp_jump.unwrap_or(Vec2::ZERO);
                                self.driver.pending_locked_warp_jump = Some(prev + jump);
                                self.driver.locked_warp_motion_seq =
                                    host_pointer::native_mouse_motion_count();
                            }
                        }
                    }
                    WarpAction::LinuxLockedDelta { delta, anchor } => {
                        let prev = self
                            .driver
                            .pending_linux_locked_warp_delta
                            .unwrap_or(Vec2::ZERO);
                        self.driver.pending_linux_locked_warp_delta = Some(prev + delta);
                        self.driver.linux_locked_engaged = true;
                        self.driver.linux_locked_anchor = Some(anchor);
                        self.driver.linux_locked_size = Some(size);
                    }
                    WarpAction::LinuxDeferUnlock(deferred) => {
                        // Ensure winit's X11 connection has completed `XUngrabPointer` on the
                        // server before warping over our separate X11 connection.
                        let _ = cursor_window.inner_position();
                        let _ = host_pointer::x11_warp(
                            deferred.window,
                            deferred.x,
                            deferred.y,
                            deferred.width,
                            deferred.height,
                            false,
                        );
                    }
                }
            } else if cursor_linux_x11_measured && locked && !was_locked {
                let size = (
                    cursor_window_state.physical_width(),
                    cursor_window_state.physical_height(),
                );
                if let Some((ax, ay)) =
                    host_pointer::x11_recenter(cursor_pointer_window, size.0, size.1)
                {
                    self.driver.linux_locked_anchor = Some(Vec2::new(ax as f32, ay as f32));
                }
                self.driver.linux_locked_engaged = true;
                self.driver.linux_locked_size = Some(size);
            }
        } else if let Some(cursor) = &self.driver.cursor
            && (cursor.lock != 0 || !cursor.visible)
        {
            // Escape gives the pointer back, a click in the window takes it again (the Editor's
            // game view does so).
            if !self.driver.cursor_released && just_pressed_escape {
                set_grab_mode(&cursor_window, cursor_window_state, CursorGrabMode::None);
                set_cursor_visible(&cursor_window, cursor_window_state, true);
                self.driver.cursor_released = true;
                self.driver.pending_locked_warp_jump = None;
                self.driver.linux_locked_engaged = false;
                self.driver.linux_locked_anchor = None;
                self.driver.linux_locked_size = None;
                self.driver.pending_linux_locked_warp_delta = None;
            } else if self.driver.cursor_released
                && just_pressed_left_mouse
                && pass_pointer_for_overlay
            {
                let mode = grab_mode(
                    cursor.lock,
                    self.driver.mac_warp_measured,
                    cursor_linux_x11_measured,
                );
                set_grab_mode(&cursor_window, cursor_window_state, mode);
                set_cursor_visible(
                    &cursor_window,
                    cursor_window_state,
                    cursor_visible(cursor, cursor_linux_x11_measured),
                );
                self.driver.cursor_released = false;
                if cursor_linux_x11_measured
                    && cursor_window_state.grab_mode == CursorGrabMode::Locked
                {
                    let size = (
                        cursor_window_state.physical_width(),
                        cursor_window_state.physical_height(),
                    );
                    if let Some((ax, ay)) =
                        host_pointer::x11_recenter(cursor_pointer_window, size.0, size.1)
                    {
                        self.driver.linux_locked_anchor = Some(Vec2::new(ax as f32, ay as f32));
                    }
                    self.driver.linux_locked_engaged = true;
                    self.driver.linux_locked_size = Some(size);
                }
            }
        }

        // The game's IME request (`Input.imeCompositionMode`, `Input.compositionCursorPos` in
        // window pixels from the top left; winit places the input method's windows in the system's
        // logical pixels).
        if let Some(request) = unbound_runtime::ime::take_request()
            && !has_remote
        {
            let position =
                Vec2::from(request.position) / self.window_state.base_scale_factor as f32;
            // On Linux X11 without an external XIM server (unset / `@im=local` / `@im=none`),
            // leave winit's `ime_allowed` off so xkbcommon handles dead-key compose locally while
            // preserving physical key events for legacy `Input.inputString`
            // (tests/projects/linuxime). With a configured external XIM server, forward
            // `request.enabled` and `ime_position` to XIM.
            #[cfg(target_os = "linux")]
            let desired_enabled = if linux_x11_ime_active && !self.driver.linux_external_xim {
                false
            } else {
                request.enabled
            };
            #[cfg(not(target_os = "linux"))]
            let desired_enabled = request.enabled;
            if self.window_state.ime_enabled != desired_enabled {
                let disabling = self.window_state.ime_enabled && !desired_enabled;
                self.window_state.ime_enabled = desired_enabled;
                window.set_ime_allowed(desired_enabled);
                if disabling && mac_ime_active {
                    host_ime::discard_marked_text(host_ime::ImeWindow::of(&window));
                }
            }
            if self.window_state.ime_position != position {
                self.window_state.ime_position = position;
                window.set_ime_cursor_area(
                    LogicalPosition::new(position.x, position.y),
                    PhysicalSize::new(10, 10),
                );
            }
        }

        self.driver.frames += 1;
        #[cfg(feature = "remote")]
        if let Some(session) = &self.settings.remote {
            remote::capture(&self.captures, session, &self.settings.remote_capture);
        }
        let frame = self.driver.frames;
        for (_, path) in self
            .settings
            .snapshots
            .iter()
            .filter(|(at, _)| *at == frame)
        {
            let pending = self.settings.pending.clone();
            pending.fetch_add(1, Ordering::SeqCst);
            self.captures.request(path.clone(), move || {
                pending.fetch_sub(1, Ordering::SeqCst);
            });
        }
        if self.overlay.is_none()
            && let Some(limit) = self.settings.frames
            && self.driver.frames >= limit
            && self.settings.screenshot.is_some()
            && !self.settings.screenshot_requested
        {
            self.settings.screenshot_requested = true;
            let path = self.settings.screenshot.clone().unwrap();
            let saved = self.settings.saved.clone();
            self.captures
                .request(path, move || saved.store(true, Ordering::SeqCst));
        }
        !keep_going || self.driver.quit_requested
    }

    /// Publishes the display the window is on for `Screen.currentResolution` & co
    /// (`unbound_runtime::display`): the monitor the window system places the window on, else the
    /// primary monitor. These APIs describe the host desktop, including in a remote session.
    /// Republished when the window changes monitor or the monitor's description changes.
    fn publish_display(&mut self, event_loop: &ActiveEventLoop) {
        use unbound_runtime::display::{self, Display, DisplaySnapshot};
        use wgpu::rwh::HasWindowHandle as _;
        let Some(window) = &self.window else {
            return;
        };
        let host_changed = host_display::changed();
        let is_x11 = host_pointer::PointerWindow::of(window).is_x11();
        let monitor_known = self
            .published_monitor
            .as_ref()
            .is_some_and(|published| published.handle.is_some());
        let poll_tick = self.display_poll_tick;
        self.display_poll_tick = self.display_poll_tick.wrapping_add(1);
        if !should_query_monitor(
            self.display_dirty,
            host_changed,
            is_x11,
            monitor_known,
            poll_tick,
        ) {
            return;
        }
        self.display_dirty = false;
        let found = window
            .current_monitor()
            .or_else(|| event_loop.primary_monitor());
        let key = PublishedMonitor {
            size: found.as_ref().map(|m| {
                let s = m.size();
                (s.width, s.height)
            }),
            refresh_rate_millihertz: found
                .as_ref()
                .and_then(MonitorHandle::refresh_rate_millihertz),
            handle: found,
        };
        if self.published_monitor.as_ref() == Some(&key) && !host_changed {
            return;
        }
        self.published_monitor = Some(key);
        let view = window
            .window_handle()
            .ok()
            .and_then(|handle| match handle.as_raw() {
                #[cfg(target_os = "macos")]
                wgpu::rwh::RawWindowHandle::AppKit(appkit) => Some(appkit.ns_view),
                _ => None,
            });
        let Some(monitor) = self
            .published_monitor
            .as_ref()
            .and_then(|published| published.handle.as_ref())
        else {
            // Before the window system reports its monitors, the window itself tells its screen
            // (macOS), so the display known at startup is not dropped.
            if view.is_some()
                && let Ok(snapshot) = host_display::snapshot(None, host_display::WindowView(view))
            {
                display::publish(Display::Known(snapshot));
                return;
            }
            display::publish(Display::Unavailable(
                "the window system reports no monitor".into(),
            ));
            return;
        };
        let monitor_name = monitor.name();
        match host_display::snapshot(monitor_name.as_deref(), host_display::WindowView(view)) {
            Ok(snapshot) => {
                host_display::watch();
                display::publish(Display::Known(snapshot));
                return;
            }
            Err(error) => tracing::warn!("Screen display details unavailable: {error:#}"),
        }
        let size = monitor.size();
        let refresh = monitor.refresh_rate_millihertz();
        let details = host_display::Details {
            refresh_numerator: refresh.unwrap_or(0),
            refresh_denominator: if refresh.is_some() { 1000 } else { 1 },
            ..Default::default()
        };
        let mut hasher = std::collections::hash_map::DefaultHasher::new();
        use std::hash::{Hash as _, Hasher as _};
        monitor_name.hash(&mut hasher);
        (size.width, size.height).hash(&mut hasher);
        let pos = monitor.position();
        (pos.x, pos.y).hash(&mut hasher);
        display::publish(Display::Known(DisplaySnapshot {
            dpi: details.dpi,
            info_refresh_numerator: details.refresh_numerator,
            info_refresh_denominator: details.refresh_denominator.max(1),
            work_area: details
                .work_area
                .unwrap_or([0, 0, size.width as i32, size.height as i32]),
            id: hasher.finish(),
            name: monitor_name,
            width: size.width,
            height: size.height,
            refresh_rate_millihertz: refresh,
            refresh_ratio: None,
            points: None,
            scale_factor: monitor.scale_factor(),
            modes: collect_monitor_video_modes(monitor, size, refresh),
        }));
    }
}

/// Enumerates a monitor's reported video modes, catching panics from winit's Windows backend
/// when a display driver (RDP, virtual display, headless, or Wine) returns a `DEVMODEW` without
/// all fields winit asserts on. Falls back to the monitor's current mode so startup never aborts.
fn collect_monitor_video_modes(
    monitor: &MonitorHandle,
    current_size: PhysicalSize<u32>,
    current_refresh: Option<u32>,
) -> Vec<unbound_runtime::display::DisplayMode> {
    collect_video_modes_guarded(
        || {
            monitor
                .video_modes()
                .map(|mode| {
                    let mode_size = mode.size();
                    unbound_runtime::display::DisplayMode {
                        width: mode_size.width,
                        height: mode_size.height,
                        refresh_rate_millihertz: mode.refresh_rate_millihertz(),
                        refresh_ratio: None,
                    }
                })
                .collect()
        },
        current_size.width,
        current_size.height,
        current_refresh,
    )
}

fn collect_video_modes_guarded<F>(
    enumerate: F,
    fallback_width: u32,
    fallback_height: u32,
    fallback_refresh_millihertz: Option<u32>,
) -> Vec<unbound_runtime::display::DisplayMode>
where
    F: FnOnce() -> Vec<unbound_runtime::display::DisplayMode>,
{
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(enumerate)) {
        Ok(modes) => modes,
        Err(payload) => {
            static WARNED: AtomicBool = AtomicBool::new(false);
            if !WARNED.swap(true, Ordering::Relaxed) {
                let reason = payload
                    .downcast_ref::<&str>()
                    .copied()
                    .or_else(|| payload.downcast_ref::<String>().map(String::as_str))
                    .unwrap_or("unknown panic");
                tracing::warn!(
                    "Monitor video mode enumeration panicked ({reason}); falling back to current monitor mode"
                );
            }
            if fallback_width > 0 && fallback_height > 0 {
                vec![unbound_runtime::display::DisplayMode {
                    width: fallback_width,
                    height: fallback_height,
                    refresh_rate_millihertz: fallback_refresh_millihertz.unwrap_or(0),
                    refresh_ratio: None,
                }]
            } else {
                Vec::new()
            }
        }
    }
}

/// How often (in frames) non-X11 window backends (Wayland, macOS) re-check `current_monitor()`,
/// matching `host_display`'s screen geometry polling cadence.
const MONITOR_POLL_FRAMES: u32 = 30;

/// Whether `publish_display` should query `window.current_monitor()` on this frame.
/// X11 stays event-driven (`display_dirty || host_changed`); Wayland and macOS retry immediately
/// while no monitor handle has been discovered yet (Wayland reports a monitor only after the first
/// buffer commit) and periodically every [`MONITOR_POLL_FRAMES`] frames to catch monitor or
/// refresh-rate changes that do not emit a `WindowEvent`.
fn should_query_monitor(
    display_dirty: bool,
    host_changed: bool,
    is_x11: bool,
    monitor_known: bool,
    poll_tick: u32,
) -> bool {
    if display_dirty || host_changed {
        return true;
    }
    if is_x11 {
        return false;
    }
    !monitor_known || poll_tick.is_multiple_of(MONITOR_POLL_FRAMES)
}

#[cfg(target_os = "linux")]
fn is_modifier_key(key: KeyCode) -> bool {
    matches!(
        key,
        KeyCode::ShiftLeft
            | KeyCode::ShiftRight
            | KeyCode::ControlLeft
            | KeyCode::ControlRight
            | KeyCode::AltLeft
            | KeyCode::AltRight
            | KeyCode::SuperLeft
            | KeyCode::SuperRight
            | KeyCode::CapsLock
            | KeyCode::NumLock
    )
}

fn attempt_grab(window: &Window, mode: CursorGrabMode) -> Result<(), winit::error::ExternalError> {
    match mode {
        CursorGrabMode::None => window.set_cursor_grab(CursorGrabMode::None),
        CursorGrabMode::Confined => window
            .set_cursor_grab(CursorGrabMode::Confined)
            .or_else(|_| window.set_cursor_grab(CursorGrabMode::None)),
        CursorGrabMode::Locked => window
            .set_cursor_grab(CursorGrabMode::Locked)
            .or_else(|_| window.set_cursor_grab(CursorGrabMode::Confined)),
    }
}

fn set_grab_mode(window: &Window, state: &mut WindowState, mode: CursorGrabMode) {
    if let Err(error) = attempt_grab(window, mode) {
        tracing::warn!("could not set cursor grab mode {mode:?}: {error}");
    } else {
        state.grab_mode = mode;
    }
}

fn set_cursor_visible(window: &Window, state: &mut WindowState, visible: bool) {
    if state.cursor_visible != visible {
        window.set_cursor_visible(visible);
        state.cursor_visible = visible;
    }
}

/// Hardware cursor visibility: per Unity 6000.0 `CursorLockMode.Locked` documentation, a locked
/// cursor is hidden regardless of `Cursor.visible`; applied on measured Linux X11 6000.0 while
/// unmeasured releases and Wayland retain `cursor.visible`.
fn cursor_visible(cursor: &unbound_runtime::cursor::CursorState, linux_x11_measured: bool) -> bool {
    cursor.visible && !(cfg!(target_os = "linux") && linux_x11_measured && cursor.lock == 1)
}

/// The game's cursor on the window: Unity's lock modes as grab modes (X11 confines a locked
/// cursor: its raw motion still reaches the game), the visibility, the image and its hotspot.
#[allow(clippy::too_many_arguments)]
fn apply_cursor(
    window: &Window,
    event_loop: &ActiveEventLoop,
    cursor: &unbound_runtime::cursor::CursorState,
    window_state: &mut WindowState,
    mac_warp_measured: bool,
    linux_warp_measured: bool,
    cursor_images: &mut CursorImages,
) {
    set_grab_mode(
        window,
        window_state,
        grab_mode(cursor.lock, mac_warp_measured, linux_warp_measured),
    );
    set_cursor_visible(
        window,
        window_state,
        cursor_visible(cursor, linux_warp_measured),
    );
    let icon: Cursor = match &cursor.image {
        None => CursorIcon::Default.into(),
        Some(image) => match cursor_images.get_or_create(image, |img| {
            let width = u16::try_from(img.width)
                .map_err(|_| format!("cursor width {} exceeds u16::MAX", img.width))?;
            let height = u16::try_from(img.height)
                .map_err(|_| format!("cursor height {} exceeds u16::MAX", img.height))?;
            let source = CustomCursor::from_rgba(
                img.rgba.clone(),
                width,
                height,
                img.hotspot.0,
                img.hotspot.1,
            )
            .map_err(|e| e.to_string())?;
            Ok(event_loop.create_custom_cursor(source))
        }) {
            Ok(custom) => custom.into(),
            Err(error) => {
                tracing::warn!("invalid custom cursor image: {error}");
                CursorIcon::Default.into()
            }
        },
    };
    window.set_cursor(icon);
}

/// One system cursor per distinct cursor image (picture and hotspot): a cursor set again (a
/// texture cursor hovered again, an animated cursor's frames cycled) reuses its handle, so the
/// cache holds one entry per distinct cursor and does not grow when cursors repeat.
struct CursorImages<T = CustomCursor> {
    images: HashMap<unbound_runtime::cursor::CursorImage, T>,
}

impl<T> Default for CursorImages<T> {
    fn default() -> Self {
        Self {
            images: HashMap::new(),
        }
    }
}

impl<T: Clone> CursorImages<T> {
    fn get_or_create(
        &mut self,
        image: &unbound_runtime::cursor::CursorImage,
        create: impl FnOnce(&unbound_runtime::cursor::CursorImage) -> Result<T, String>,
    ) -> Result<T, String> {
        if let Some(existing) = self.images.get(image) {
            return Ok(existing.clone());
        }
        let created = create(image)?;
        self.images.insert(image.clone(), created.clone());
        Ok(created)
    }
}

/// Sums a frame's raw mouse-motion events and removes a macOS Quartz warp-induced displacement
/// once when at least one motion event arrives while locked — whether reported via winit's
/// `DeviceEvent::MouseMotion` stream (including multi-event zero-sum frames) or observed directly
/// on macOS AppKit via `saw_native_motion` (a single zero-delta `NSEvent` dropped by winit) —
/// preserving any genuine physical mouse motion in the frame.
fn accumulate_locked_raw_motion(
    events: impl IntoIterator<Item = Vec2>,
    saw_native_motion: bool,
    locked: bool,
    pending_warp_jump: &mut Option<Vec2>,
) -> Vec2 {
    let mut delta = Vec2::ZERO;
    let mut saw_event = saw_native_motion;
    for event_delta in events {
        delta += event_delta;
        saw_event = true;
    }
    if !locked {
        *pending_warp_jump = None;
        return delta;
    }
    if saw_event && let Some(jump) = pending_warp_jump.take() {
        return delta - jump;
    }
    delta
}

/// Resolves the frame's pointer position and whether the host currently knows it:
/// 1. Measured macOS live AppKit query (`host_position`),
/// 2. Winit's in-window cursor position (`window_cursor`),
/// 3. On measured Linux X11 only, unclamped `CursorMoved` (e.g. X11 implicit button-grab drag
///    outside the window where `window_cursor` is `None`),
/// 4. Unlocked host fallback (`unlocked_host_position`, AppKit on unmeasured macOS).
fn resolve_pointer_position(
    host_position: Option<(f64, f64)>,
    window_cursor: Option<Vec2>,
    last_cursor_moved: Option<Vec2>,
    linux_x11_measured: bool,
    cursor_locked: bool,
    unlocked_host_position: impl FnOnce() -> Option<(f64, f64)>,
) -> (Option<Vec2>, bool) {
    if let Some((x, y)) = host_position {
        (Some(Vec2::new(x as f32, y as f32)), true)
    } else if let Some(position) = window_cursor {
        (Some(position), true)
    } else if linux_x11_measured && let Some(position) = last_cursor_moved {
        (Some(position), true)
    } else if !cursor_locked && let Some((x, y)) = unlocked_host_position() {
        (Some(Vec2::new(x as f32, y as f32)), true)
    } else {
        (None, false)
    }
}

/// Computes locked physical mouse motion on Linux X11 from the frame's last `CursorMoved` position
/// relative to the landed re-center anchor, returning `Vec2::ZERO` when no motion event arrived or
/// when the event is the synthetic re-centering warp at `anchor`.
fn linux_x11_locked_motion(cursor_moved: Option<Vec2>, anchor: Vec2) -> Vec2 {
    match cursor_moved {
        Some(pos) => pos - anchor,
        None => Vec2::ZERO,
    }
}

/// Host-side outcome of applying a `Mouse.WarpCursorPosition` request.
#[derive(Clone, Copy, Debug, PartialEq)]
enum WarpAction {
    None,
    MacApplied(host_pointer::WarpOutcome),
    LinuxLockedDelta { delta: Vec2, anchor: Vec2 },
    LinuxDeferUnlock(DeferredX11Warp),
}

impl std::fmt::Debug for DeferredX11Warp {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("DeferredX11Warp")
            .field("x", &self.x)
            .field("y", &self.y)
            .field("width", &self.width)
            .field("height", &self.height)
            .finish()
    }
}

impl PartialEq for DeferredX11Warp {
    fn eq(&self, other: &Self) -> bool {
        self.x == other.x
            && self.y == other.y
            && self.width == other.width
            && self.height == other.height
    }
}

/// `Mouse.WarpCursorPosition`: Unity's screen coordinates (window pixels from the bottom left).
/// On measured macOS families (`mac_warp_measured && warp.mac_measured`), warps directly through
/// AppKit/CoreGraphics so coordinates outside the window and locked cursors are honored without
/// re-associating a locked cursor (disassociating first on a same-frame lock + warp, and
/// cancelling Quartz's local-event suppression on unlocked warps), returning the host-confirmed
/// post-warp position and Quartz displacement. On measured Linux X11 families
/// (`linux_warp_measured && warp.linux_measured`), warps directly through X11 with floor
/// coordinates (including outside-window targets without warning), synchronizes pointer ungrab
/// on a same-frame unlock before warping, and computes the root-clamped delta while keeping a
/// locked cursor centered. Elsewhere (Wayland and unmeasured release families), winit moves the
/// system's cursor only to a position inside the window; one outside is reported (once) and not
/// applied.
#[allow(clippy::too_many_arguments)]
fn warp_cursor(
    window: &Window,
    window_state: &mut WindowState,
    pointer_window: host_pointer::PointerWindow,
    warp: unbound_runtime::cursor::CursorWarp,
    mac_warp_measured: bool,
    linux_warp_measured: bool,
    was_locked: bool,
    locked: bool,
    linux_locked_engaged: bool,
    current_mouse: Vec2,
    warned: &mut bool,
) -> WarpAction {
    warp_cursor_with(
        window_state,
        pointer_window,
        warp,
        mac_warp_measured,
        linux_warp_measured,
        was_locked,
        locked,
        linux_locked_engaged,
        current_mouse,
        warned,
        |x, y| {
            if let Err(error) = window.set_cursor_position(PhysicalPosition::new(x, y)) {
                tracing::error!("could not set cursor position: {error}");
            }
        },
        |x, y, was_locked, locked| host_pointer::warp(pointer_window, x, y, was_locked, locked),
        |x, y, width, height, locked| {
            host_pointer::x11_warp(pointer_window, x, y, width, height, locked)
        },
    )
}

#[allow(clippy::too_many_arguments)]
fn warp_cursor_with(
    window: &mut WindowState,
    pointer_window: host_pointer::PointerWindow,
    warp: unbound_runtime::cursor::CursorWarp,
    mac_warp_measured: bool,
    linux_warp_measured: bool,
    was_locked: bool,
    locked: bool,
    linux_locked_engaged: bool,
    current_mouse: Vec2,
    warned: &mut bool,
    set_window_cursor: impl FnOnce(f64, f64),
    mac_host_warp: impl FnOnce(f64, f64, bool, bool) -> Option<Option<host_pointer::WarpOutcome>>,
    linux_host_warp: impl FnOnce(
        f64,
        f64,
        u32,
        u32,
        bool,
    ) -> Option<Option<host_pointer::X11WarpOutcome>>,
) -> WarpAction {
    let [x, y] = warp.position;
    if mac_warp_measured && warp.mac_measured {
        match mac_host_warp(x, y, was_locked, locked) {
            Some(Some(outcome)) => return WarpAction::MacApplied(outcome),
            Some(None) => return WarpAction::None,
            None => {}
        }
    }
    if linux_warp_measured && warp.linux_measured {
        let width = window.physical_width();
        let height = window.physical_height();
        if !locked && was_locked && pointer_window.is_x11() {
            return WarpAction::LinuxDeferUnlock(DeferredX11Warp {
                window: pointer_window,
                x,
                y,
                width,
                height,
            });
        }
        match linux_host_warp(x, y, width, height, locked) {
            Some(Some(outcome)) => {
                if locked {
                    let origin = if was_locked && linux_locked_engaged {
                        outcome.center_in_window
                    } else {
                        (
                            current_mouse.x.floor() as i32,
                            current_mouse.y.floor() as i32,
                        )
                    };
                    let delta = Vec2::new(
                        (outcome.target_in_window.0 - origin.0) as f32,
                        (outcome.target_in_window.1 - origin.1) as f32,
                    );
                    let anchor = Vec2::new(
                        outcome.anchor_in_window.0 as f32,
                        outcome.anchor_in_window.1 as f32,
                    );
                    return WarpAction::LinuxLockedDelta { delta, anchor };
                }
                return WarpAction::None;
            }
            Some(None) => return WarpAction::None,
            None => {}
        }
    }
    let width = f64::from(window.physical_width());
    let height = f64::from(window.physical_height());
    let target = (x, height - y);
    if target.0 >= 0.0 && target.1 >= 0.0 && target.0 < width && target.1 < height {
        window.set_physical_cursor_position(Some(target));
        set_window_cursor(target.0, target.1);
    } else if !*warned {
        *warned = true;
        tracing::warn!(
            "Mouse.WarpCursorPosition({x}, {y}) lies outside the {width}x{height} window: \
             Unbound moves the cursor only within the window, this warp and later ones outside it are ignored"
        );
    }
    WarpAction::None
}

/// Packs Editor host per-frame flags for [`FrameInput::editor_flags`].
fn editor_flags_for_frame(scene_view_input: bool, overlay_vsync: Option<bool>) -> u32 {
    let mut flags = 0;
    if scene_view_input {
        flags |= FrameInput::EDITOR_FLAG_SCENE_VIEW_INPUT;
    }
    if let Some(vsync) = overlay_vsync {
        flags |= FrameInput::EDITOR_FLAG_VSYNC_OVERRIDE;
        if vsync {
            flags |= FrameInput::EDITOR_FLAG_VSYNC_ENABLED;
        }
    }
    flags
}

/// Resolves the swapchain [`render::PresentMode`] from an optional Editor overlay override
/// and the runtime's `QualitySettings.vSyncCount` preference.
///
/// - Standalone `unbound run` (`overlay_vsync == None`) honors `runtime_vsync`
///   (`QualitySettings.vSyncCount`), preserving `current` when `runtime_vsync` is `None`.
/// - Editor GUI (`overlay_vsync == Some(vsync)`) follows the Editor Game View VSync toggle
///   (matching Unity 6000.0 Editor, where Game View VSync is independent of
///   `QualitySettings.vSyncCount` and defaults to OFF during Play Mode).
fn desired_present_mode(
    overlay_vsync: Option<bool>,
    runtime_vsync: Option<bool>,
    current: render::PresentMode,
) -> render::PresentMode {
    match overlay_vsync.or(runtime_vsync) {
        Some(true) => render::PresentMode::AutoVsync,
        Some(false) => render::PresentMode::AutoNoVsync,
        None => current,
    }
}

/// Whether post-present wall-clock pacing runs on this step: disabled only when every OS window
/// is minimized (so `about_to_wait` sleeps via `ControlFlow::WaitUntil`), the `--frames` limit has
/// frozen stepping, or `--fixed-fps` disabled wall-clock pacing.
pub(crate) fn should_run_post_present_pacer(
    all_windows_minimized: bool,
    frozen: bool,
    wall_clock_paced: bool,
) -> bool {
    !all_windows_minimized && !frozen && wall_clock_paced
}

/// Resolves the effective VSync divisor for desktop frame pacing.
///
/// - Editor GUI (`overlay_vsync == Some(vsync)`) follows the Editor Game View VSync override
///   (`true` -> `1`, `false` -> `0`), matching Unity 6000.0.71f1 Editor where Game View VSync is
///   independent of `QualitySettings.vSyncCount`.
/// - Standalone players (`overlay_vsync == None`) honor `QualitySettings.vSyncCount` (defaulting
///   to `1` before the game reports a value).
pub(crate) fn effective_vsync_count(
    overlay_vsync: Option<bool>,
    runtime_vsync_count: Option<i32>,
) -> i32 {
    match overlay_vsync {
        Some(true) => 1,
        Some(false) => 0,
        None => runtime_vsync_count.unwrap_or(1).max(0),
    }
}

/// Computes the post-present software pacing period for desktop windowed hosts.
///
/// Matches Unity 6000.0.71f1:
/// - `effective_vsync_count == 0` (Game View VSync OFF in Editor Play Mode, or
///   `QualitySettings.vSyncCount == 0` in Standalone): `Application.targetFrameRate > 0` paces to
///   `1 / targetFrameRate`; `<= 0` runs uncapped (`None`).
/// - `effective_vsync_count == 1`: ignores `Application.targetFrameRate` and relies on hardware
///   swapchain VSync (`Fifo` / `FifoRelaxed`) when a synchronized present occurred (`None`), so
///   software sleep never fights VBlank or misses refresh deadlines. Falls back to
///   `1 / host_refresh_hz` only when presentation did not synchronize (e.g. occluded window).
/// - `effective_vsync_count >= 2` (Standalone `vSyncCount = 2..=4`): wakes 5% before the Nth
///   display refresh (`effective_vsync_count / host_refresh_hz * 0.95`) so the subsequent `Fifo`
///   present locks cleanly onto every Nth VBlank.
pub(crate) fn post_present_frame_period(
    effective_vsync_count: i32,
    target_frame_rate: i32,
    host_refresh_hz: f64,
    presented_with_hardware_vsync: bool,
) -> Option<Duration> {
    let refresh = if host_refresh_hz.is_finite() && host_refresh_hz >= 1.0 {
        host_refresh_hz
    } else {
        60.0
    };
    if effective_vsync_count <= 0 {
        return (target_frame_rate > 0)
            .then(|| Duration::from_secs_f64(1.0 / f64::from(target_frame_rate)));
    }
    if effective_vsync_count == 1 {
        if presented_with_hardware_vsync {
            return None;
        }
        return Some(Duration::from_secs_f64(1.0 / refresh));
    }
    Some(Duration::from_secs_f64(
        f64::from(effective_vsync_count) / refresh * 0.95,
    ))
}

/// Post-present wall-clock frame pacer for desktop windowed hosts.
#[derive(Debug, Default)]
pub(crate) struct FramePacer {
    next_frame_at: Option<Instant>,
    last_period: Option<Duration>,
}

impl FramePacer {
    pub(crate) fn reset(&mut self) {
        self.next_frame_at = None;
        self.last_period = None;
    }

    /// Computes the next frame deadline (if any) for a step that began at `step_start` and
    /// finished presentation at `now` under `period`.
    pub(crate) fn compute_deadline(
        &mut self,
        step_start: Instant,
        now: Instant,
        period: Option<Duration>,
    ) -> Option<Instant> {
        let Some(period) = period.filter(|p| !p.is_zero()) else {
            self.reset();
            return None;
        };
        let scheduled = if self.last_period == Some(period) {
            match self.next_frame_at {
                Some(prev) => prev + period,
                None => step_start + period,
            }
        } else {
            // Mode or target frame rate changed: anchor cleanly to this step's start.
            step_start + period
        };
        self.last_period = Some(period);
        if now >= scheduled {
            // A late frame (or a hardware-synced present whose period matched/exceeded `period`)
            // re-anchors to `now` rather than racing to catch up or stacking another full sleep.
            self.next_frame_at = Some(now);
            None
        } else {
            self.next_frame_at = Some(scheduled);
            Some(scheduled)
        }
    }

    /// Sleeps until the scheduled next-frame deadline using a coarse OS sleep plus a short
    /// spin-yield tail for sub-millisecond pacing precision.
    pub(crate) fn pace(&mut self, step_start: Instant, period: Option<Duration>) {
        const SLEEP_MARGIN: Duration = Duration::from_micros(1500);
        const MIN_SLEEP: Duration = Duration::from_micros(2000);
        let now = Instant::now();
        let Some(deadline) = self.compute_deadline(step_start, now, period) else {
            return;
        };
        let wait = deadline.saturating_duration_since(now);
        if wait > MIN_SLEEP {
            std::thread::sleep(wait - SLEEP_MARGIN);
        }
        while Instant::now() < deadline {
            std::thread::yield_now();
        }
    }
}

/// Unity's `CursorLockMode` as a grab mode. On measured macOS (`mac_warp_measured`) and Linux X11
/// (`linux_warp_measured`) Editor Play mode families, cursor confinement is unsupported (Unity
/// 6000.0 `Cursor.lockState`: standalone Windows/Linux players only), so `Confined` maps to
/// `CursorGrabMode::None`; unmeasured releases retain `CursorGrabMode::Confined`.
fn grab_mode(lock: i32, mac_warp_measured: bool, linux_warp_measured: bool) -> CursorGrabMode {
    match lock {
        1 => CursorGrabMode::Locked,
        2 => {
            #[cfg(target_os = "macos")]
            if mac_warp_measured {
                return CursorGrabMode::None;
            }
            #[cfg(target_os = "linux")]
            if linux_warp_measured {
                return CursorGrabMode::None;
            }
            let _ = (mac_warp_measured, linux_warp_measured);
            CursorGrabMode::Confined
        }
        _ => CursorGrabMode::None,
    }
}

/// The window size the host gives a window asked for at `width` x `height` pixels: on macOS a
/// titled window's content is kept within the main screen's usable area, so a larger request
/// gets that; elsewhere the request itself. Called before the window opens, so scripts see the
/// window's size from the first callback (engine consistency: tests/projects/macdisplay's
/// oversized window).
pub fn fitted_window_size(width: i32, height: i32) -> (i32, i32) {
    match host_display::largest_window_content() {
        Some((largest_width, largest_height)) => {
            (width.min(largest_width), height.min(largest_height))
        }
        None => (width, height),
    }
}

/// Makes host display answers available to Awake/OnEnable before the window is created.
/// If no display can be queried, keep the explicit unavailable answer until window discovery.
pub fn initialize_display() {
    match host_display::snapshot(None, host_display::WindowView::default()) {
        Ok(display) => {
            unbound_runtime::display::publish(unbound_runtime::display::Display::Known(display));
            host_display::watch();
        }
        Err(error) => unbound_runtime::display::publish(
            unbound_runtime::display::Display::Unavailable(format!("{error:#}")),
        ),
    }
}

#[cfg(all(test, target_os = "macos"))]
mod window_size_tests {
    use super::*;

    /// A request the main screen holds is kept; a larger one gets the largest content AppKit
    /// gives a window there.
    #[test]
    fn a_window_larger_than_the_screen_is_fitted_to_it() {
        let (width, height) =
            host_display::largest_window_content().expect("macOS reports its main screen");
        assert!(width > 0 && height > 0);
        assert_eq!(
            fitted_window_size(320, 180),
            (320.min(width), 180.min(height))
        );
        assert_eq!(fitted_window_size(100_000, 100_000), (width, height));
        assert_eq!(fitted_window_size(100_000, 180), (width, 180.min(height)));
    }
}

#[cfg(test)]
mod present_mode_tests {
    use super::{desired_present_mode, editor_flags_for_frame, render::PresentMode};
    use unbound_runtime::FrameInput;

    #[test]
    fn editor_flags_pack_scene_view_input_and_vsync_override() {
        assert_eq!(editor_flags_for_frame(false, None), 0);
        assert_eq!(
            editor_flags_for_frame(true, None),
            FrameInput::EDITOR_FLAG_SCENE_VIEW_INPUT
        );
        assert_eq!(
            editor_flags_for_frame(false, Some(false)),
            FrameInput::EDITOR_FLAG_VSYNC_OVERRIDE
        );
        assert_eq!(
            editor_flags_for_frame(false, Some(true)),
            FrameInput::EDITOR_FLAG_VSYNC_OVERRIDE | FrameInput::EDITOR_FLAG_VSYNC_ENABLED
        );
        assert_eq!(
            editor_flags_for_frame(true, Some(true)),
            FrameInput::EDITOR_FLAG_SCENE_VIEW_INPUT
                | FrameInput::EDITOR_FLAG_VSYNC_OVERRIDE
                | FrameInput::EDITOR_FLAG_VSYNC_ENABLED
        );
    }

    #[test]
    fn standalone_player_honors_quality_settings_vsync_count() {
        // Control: standalone `unbound run` has overlay_vsync == None and must still honor
        // QualitySettings.vSyncCount.
        assert_eq!(
            desired_present_mode(None, Some(true), PresentMode::AutoNoVsync),
            PresentMode::AutoVsync
        );
        assert_eq!(
            desired_present_mode(None, Some(false), PresentMode::AutoVsync),
            PresentMode::AutoNoVsync
        );
        assert_eq!(
            desired_present_mode(None, None, PresentMode::AutoVsync),
            PresentMode::AutoVsync
        );
        assert_eq!(
            desired_present_mode(None, None, PresentMode::AutoNoVsync),
            PresentMode::AutoNoVsync
        );
    }

    #[test]
    fn editor_overlay_vsync_overrides_quality_settings() {
        // Game View VSync OFF (default in Unity 6000.0 Editor) overrides QualitySettings.vSyncCount = 1.
        assert_eq!(
            desired_present_mode(Some(false), Some(true), PresentMode::AutoVsync),
            PresentMode::AutoNoVsync
        );
        // Toggling Game View VSync ON overrides QualitySettings.vSyncCount = 0.
        assert_eq!(
            desired_present_mode(Some(true), Some(false), PresentMode::AutoNoVsync),
            PresentMode::AutoVsync
        );
        assert_eq!(
            desired_present_mode(Some(false), None, PresentMode::AutoVsync),
            PresentMode::AutoNoVsync
        );
        assert_eq!(
            desired_present_mode(Some(true), None, PresentMode::AutoNoVsync),
            PresentMode::AutoVsync
        );
    }

    #[test]
    fn effective_vsync_count_separates_editor_override_from_standalone_quality_settings() {
        use super::effective_vsync_count;

        // Editor Game View VSync OFF overrides any QualitySettings.vSyncCount -> 0.
        assert_eq!(effective_vsync_count(Some(false), Some(1)), 0);
        assert_eq!(effective_vsync_count(Some(false), Some(2)), 0);
        assert_eq!(effective_vsync_count(Some(false), None), 0);

        // Editor Game View VSync ON overrides any QualitySettings.vSyncCount -> 1.
        assert_eq!(effective_vsync_count(Some(true), Some(0)), 1);
        assert_eq!(effective_vsync_count(Some(true), Some(2)), 1);
        assert_eq!(effective_vsync_count(Some(true), None), 1);

        // Control: standalone player (`None`) honors QualitySettings.vSyncCount directly.
        assert_eq!(effective_vsync_count(None, Some(0)), 0);
        assert_eq!(effective_vsync_count(None, Some(1)), 1);
        assert_eq!(effective_vsync_count(None, Some(2)), 2);
        assert_eq!(effective_vsync_count(None, Some(4)), 4);
        assert_eq!(effective_vsync_count(None, None), 1);
        assert_eq!(effective_vsync_count(None, Some(-2)), 0);
    }

    #[test]
    fn post_present_frame_period_matches_unity_editor_and_standalone_contracts() {
        use super::post_present_frame_period;
        use std::time::Duration;

        // VSync OFF (effective_vsync_count == 0): Application.targetFrameRate governs pacing.
        let p60 = post_present_frame_period(0, 60, 120.0, false).expect("60 FPS period");
        assert!((p60.as_secs_f64() - 1.0 / 60.0).abs() < 1e-6);
        // Even on a Fifo fallback surface, targetFrameRate=60 still requests 1/60s post-present.
        let p60_fifo = post_present_frame_period(0, 60, 120.0, true).expect("60 FPS Fifo period");
        assert!((p60_fifo.as_secs_f64() - 1.0 / 60.0).abs() < 1e-6);

        let p30 = post_present_frame_period(0, 30, 60.0, false).expect("30 FPS period");
        assert!((p30.as_secs_f64() - 1.0 / 30.0).abs() < 1e-6);

        // Uncapped when VSync OFF and targetFrameRate <= 0.
        assert_eq!(post_present_frame_period(0, -1, 120.0, false), None);
        assert_eq!(post_present_frame_period(0, 0, 60.0, false), None);

        // VSync ON (effective_vsync_count == 1): hardware VSync owns 1x refresh (ignores
        // targetFrameRate = 60, matching Unity 6000.0.71f1 Editor Game View VSync ON on 120 Hz).
        assert_eq!(post_present_frame_period(1, 60, 120.0, true), None);
        assert_eq!(post_present_frame_period(1, -1, 60.0, true), None);

        // Control: when VSync ON could not present with hardware VSync (e.g. occluded window),
        // software fallback paces to display refresh so the loop does not spin uncapped.
        let occluded_120 = post_present_frame_period(1, 60, 120.0, false).expect("120 Hz fallback");
        assert!((occluded_120.as_secs_f64() - 1.0 / 120.0).abs() < 1e-6);
        let occluded_60 = post_present_frame_period(1, -1, 60.0, false).expect("60 Hz fallback");
        assert!((occluded_60.as_secs_f64() - 1.0 / 60.0).abs() < 1e-6);
        let occluded_invalid =
            post_present_frame_period(1, -1, f64::NAN, false).expect("invalid Hz fallback");
        assert_eq!(occluded_invalid, Duration::from_secs_f64(1.0 / 60.0));

        // Standalone vSyncCount = 2 divides host refresh (2 / 120 * 0.95) and ignores targetFrameRate.
        let div2 = post_present_frame_period(2, 30, 120.0, true).expect("vSyncCount=2 period");
        assert!((div2.as_secs_f64() - 2.0 / 120.0 * 0.95).abs() < 1e-6);
    }

    #[test]
    fn frame_pacer_accounts_for_swapchain_present_latency_without_drifting_to_41fps() {
        use super::FramePacer;
        use std::time::{Duration, Instant};

        let mut pacer = FramePacer::default();
        let period = Duration::from_secs_f64(1.0 / 60.0); // 16.667 ms
        let cpu_work = Duration::from_micros(1_400); // 1.4 ms
        let present_wait = Duration::from_micros(8_333); // 8.33 ms (120 Hz Fifo / compositor)

        let base = Instant::now();
        let mut cursor = base;
        for frame in 0..10 {
            let step_start = cursor;
            let after_present = step_start + cpu_work + present_wait;
            let deadline = pacer
                .compute_deadline(step_start, after_present, Some(period))
                .expect("post-present sleep required to reach 16.667 ms");
            let sleep_dur = deadline.saturating_duration_since(after_present);
            let total_frame = deadline.saturating_duration_since(step_start);

            // Total frame interval stays locked at 16.667 ms (60.0 FPS), NOT 24.0 ms (41.6 FPS),
            // and sleep is only the remaining ~6.93 ms after subtracting both CPU work and present!
            assert!(
                (total_frame.as_secs_f64() - period.as_secs_f64()).abs() < 1e-5,
                "frame {frame}: total_frame={total_frame:?} expected {period:?}"
            );
            assert!(
                (sleep_dur.as_secs_f64() - (period - cpu_work - present_wait).as_secs_f64()).abs()
                    < 1e-5,
                "frame {frame}: sleep_dur={sleep_dur:?}"
            );
            cursor = deadline;
        }

        // Control: 60 Hz Fifo surface where present already takes 16.70 ms >= 16.667 ms must sleep
        // 0 ms instead of double-waiting down to 30 FPS.
        let mut fifo60 = FramePacer::default();
        let mut t = base;
        let present_60hz = Duration::from_micros(16_700);
        for _ in 0..5 {
            let after = t + present_60hz;
            assert_eq!(fifo60.compute_deadline(t, after, Some(period)), None);
            t = after;
        }

        // Late-frame spike (28 ms) re-anchors without a catch-up burst on the following frame.
        let spike_start = cursor;
        let spike_end = spike_start + Duration::from_millis(28);
        assert_eq!(
            pacer.compute_deadline(spike_start, spike_end, Some(period)),
            None
        );
        let recovered = pacer
            .compute_deadline(spike_end, spike_end + cpu_work, Some(period))
            .expect("recovered frame sleeps to one period after spike_end");
        assert!(
            (recovered.saturating_duration_since(spike_end).as_secs_f64() - period.as_secs_f64())
                .abs()
                < 1e-5
        );

        // Switching to uncapped (`None`) resets schedule; switching to 30 FPS re-anchors cleanly.
        assert_eq!(pacer.compute_deadline(recovered, recovered, None), None);
        let p30 = Duration::from_secs_f64(1.0 / 30.0);
        let next30 = pacer
            .compute_deadline(recovered, recovered + cpu_work, Some(p30))
            .expect("30 FPS re-anchor");
        assert!(
            (next30.saturating_duration_since(recovered).as_secs_f64() - p30.as_secs_f64()).abs()
                < 1e-5
        );
    }

    #[test]
    fn frame_pacer_wall_clock_hits_60fps_with_present_latency_and_excludes_sleep_from_cpu_main() {
        use super::FramePacer;
        use std::time::{Duration, Instant};

        let mut pacer = FramePacer::default();
        let period = Duration::from_secs_f64(1.0 / 60.0);
        let mut max_cpu_ms = 0.0_f64;
        let start_all = Instant::now();
        let frames = 6;
        for _ in 0..frames {
            let step_start = Instant::now();
            // Simulate lightweight main-thread CPU work (~1 ms, no pacing sleep inside).
            let cpu_t0 = Instant::now();
            std::thread::sleep(Duration::from_millis(1));
            let cpu_ms = cpu_t0.elapsed().as_secs_f64() * 1000.0;
            max_cpu_ms = max_cpu_ms.max(cpu_ms);
            // Simulate swapchain present latency (~5 ms) AFTER CPU work and BEFORE pacer.
            std::thread::sleep(Duration::from_millis(5));
            pacer.pace(step_start, Some(period));
        }
        let avg_ms = start_all.elapsed().as_secs_f64() * 1000.0 / f64::from(frames);
        // Average frame time must stay near 16.67 ms (~60 FPS), not stack sleep + present (~22+ ms).
        assert!(
            (14.5..=21.0).contains(&avg_ms),
            "expected ~16.67 ms average frame period, got {avg_ms:.2} ms"
        );
        // CPU main excludes pacing sleep (~1 ms, well below the 16.67 ms frame period).
        assert!(
            max_cpu_ms < 10.0,
            "expected CPU main to exclude pacing sleep, got {max_cpu_ms:.2} ms"
        );
    }

    #[test]
    fn post_present_pacer_gate_respects_secondary_windows_frozen_and_fixed_fps() {
        use super::should_run_post_present_pacer;

        // Visible main or secondary OS window runs pacer when not frozen and wall-clock paced.
        assert!(should_run_post_present_pacer(false, false, true));
        // Control: all OS windows minimized, frozen capture frame, or --fixed-fps disables pacer.
        assert!(!should_run_post_present_pacer(true, false, true));
        assert!(!should_run_post_present_pacer(false, true, true));
        assert!(!should_run_post_present_pacer(false, false, false));
    }
}

#[cfg(test)]
mod cursor_image_tests {
    use super::*;
    use unbound_runtime::cursor::CursorImage;

    fn picture(value: u8, hotspot: (u16, u16)) -> CursorImage {
        CursorImage {
            width: 2,
            height: 1,
            rgba: vec![value; 8],
            hotspot,
        }
    }

    #[test]
    fn a_cursor_set_again_reuses_its_image() {
        let mut next = 0usize;
        let mut cache = CursorImages::<usize>::default();
        let first = cache
            .get_or_create(&picture(1, (0, 0)), |_| {
                next += 1;
                Ok(next)
            })
            .unwrap();
        let second = cache
            .get_or_create(&picture(1, (0, 0)), |_| {
                next += 1;
                Ok(next)
            })
            .unwrap();
        assert_eq!(first, second);
        assert_eq!(next, 1);
    }

    #[test]
    fn another_hotspot_gets_its_own_image() {
        let mut next = 0usize;
        let mut cache = CursorImages::<usize>::default();
        let a = cache
            .get_or_create(&picture(1, (0, 0)), |_| {
                next += 1;
                Ok(next)
            })
            .unwrap();
        let b = cache
            .get_or_create(&picture(1, (1, 0)), |_| {
                next += 1;
                Ok(next)
            })
            .unwrap();
        assert_ne!(a, b);
    }

    #[test]
    fn a_cycle_of_cursors_adds_no_image_after_its_first_round() {
        let mut next = 0usize;
        let mut cache = CursorImages::<usize>::default();
        for _round in 0..3 {
            for value in 0..40u8 {
                cache
                    .get_or_create(&picture(value, (0, 0)), |_| {
                        next += 1;
                        Ok(next)
                    })
                    .unwrap();
            }
        }
        assert_eq!(next, 40);
    }
}

#[cfg(test)]
mod warp_cursor_tests {
    use super::*;
    use host_pointer::{PointerWindow, WarpOutcome, X11WarpOutcome};
    use unbound_runtime::cursor::CursorWarp;

    fn test_window() -> WindowState {
        WindowState::new(640, 360, 1.0)
    }

    #[test]
    fn unmeasured_family_uses_window_path_and_ignores_outside_warps() {
        let mut window = test_window();
        let mut warned = false;
        let mut mac_called = false;
        let mut linux_called = false;
        let mut last_set = None;

        // In-window warp goes through the window cursor position (top-left Y).
        let applied = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [120.0, 80.0],
                mac_measured: true,
                linux_measured: true,
            },
            false,
            false,
            false,
            false,
            false,
            Vec2::ZERO,
            &mut warned,
            |x, y| last_set = Some((x, y)),
            |_, _, _, _| {
                mac_called = true;
                Some(Some(WarpOutcome {
                    landed_pixels: (120.0, 280.0),
                    quartz_jump: (0.0, 0.0),
                }))
            },
            |_, _, _, _, _| {
                linux_called = true;
                Some(Some(X11WarpOutcome {
                    target_in_window: (120, 280),
                    center_in_window: (320, 180),
                    anchor_in_window: (320, 180),
                }))
            },
        );
        assert_eq!(applied, WarpAction::None);
        assert!(!mac_called && !linux_called);
        assert!(!warned);
        assert_eq!(last_set, Some((120.0, 280.0)));
        assert_eq!(
            window.physical_cursor_position(),
            Some(Vec2::new(120.0, 280.0))
        );

        // Outside-window warp is ignored and warns once; window cursor position stays unchanged.
        last_set = None;
        let applied_out = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [-40.0, 80.0],
                mac_measured: true,
                linux_measured: true,
            },
            false,
            false,
            false,
            false,
            false,
            Vec2::ZERO,
            &mut warned,
            |x, y| last_set = Some((x, y)),
            |_, _, _, _| {
                mac_called = true;
                Some(Some(WarpOutcome {
                    landed_pixels: (-40.0, 280.0),
                    quartz_jump: (0.0, 0.0),
                }))
            },
            |_, _, _, _, _| {
                linux_called = true;
                Some(Some(X11WarpOutcome {
                    target_in_window: (-40, 280),
                    center_in_window: (320, 180),
                    anchor_in_window: (320, 180),
                }))
            },
        );
        assert_eq!(applied_out, WarpAction::None);
        assert!(!mac_called && !linux_called);
        assert!(warned);
        assert_eq!(last_set, None);
        assert_eq!(
            window.physical_cursor_position(),
            Some(Vec2::new(120.0, 280.0))
        );
    }

    #[test]
    fn measured_macos_path_warps_outside_window_and_forwards_lock_transition() {
        let mut window = test_window();
        let mut warned = false;
        let mut seen = None;

        let applied = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [-40.0, 400.0],
                mac_measured: true,
                linux_measured: false,
            },
            true,
            false,
            false,
            true,
            false,
            Vec2::ZERO,
            &mut warned,
            |_, _| panic!("measured macOS warp should not use winit cursor position"),
            |x, y, was_locked, locked| {
                seen = Some((x, y, was_locked, locked));
                Some(Some(WarpOutcome {
                    landed_pixels: (-40.0, -40.0),
                    quartz_jump: (-120.0, -15.0),
                }))
            },
            |_, _, _, _, _| None,
        );
        assert_eq!(seen, Some((-40.0, 400.0, false, true)));
        assert_eq!(
            applied,
            WarpAction::MacApplied(WarpOutcome {
                landed_pixels: (-40.0, -40.0),
                quartz_jump: (-120.0, -15.0),
            })
        );
        assert!(!warned);
        // Never touches the window cursor position (which would re-associate a locked cursor on macOS).
        assert_eq!(window.physical_cursor_position(), None);
    }

    #[test]
    fn measured_linux_x11_path_warps_outside_window_and_handles_lock_transitions() {
        let mut window = test_window();
        let mut warned = false;
        let mut seen = None;

        // Unlocked outside-window warp goes directly through X11 without warning or winit mutation.
        let unlocked = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [-40.0, 80.0],
                mac_measured: false,
                linux_measured: true,
            },
            false,
            true,
            false,
            false,
            false,
            Vec2::new(120.0, 280.0),
            &mut warned,
            |_, _| panic!("measured X11 warp should not use winit cursor position"),
            |_, _, _, _| None,
            |x, y, w, h, locked| {
                seen = Some((x, y, w, h, locked));
                Some(Some(X11WarpOutcome {
                    target_in_window: (-40, 280),
                    center_in_window: (320, 180),
                    anchor_in_window: (320, 180),
                }))
            },
        );
        assert_eq!(seen, Some((-40.0, 80.0, 640, 360, false)));
        assert_eq!(unlocked, WarpAction::None);
        assert!(!warned);
        assert_eq!(window.physical_cursor_position(), None);

        // Same-frame lock + warp computes delta from pre-lock cursor position (120, 280) to (220, 220).
        let same_frame_lock = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [220.0, 140.0],
                mac_measured: false,
                linux_measured: true,
            },
            false,
            true,
            false,
            true,
            false,
            Vec2::new(120.0, 280.0),
            &mut warned,
            |_, _| panic!("measured X11 warp should not use winit cursor position"),
            |_, _, _, _| None,
            |_, _, _, _, locked| {
                assert!(locked);
                Some(Some(X11WarpOutcome {
                    target_in_window: (220, 220),
                    center_in_window: (320, 180),
                    anchor_in_window: (320, 180),
                }))
            },
        );
        assert_eq!(
            same_frame_lock,
            WarpAction::LinuxLockedDelta {
                delta: Vec2::new(100.0, -60.0),
                anchor: Vec2::new(320.0, 180.0),
            }
        );

        // Settled locked outside-window warp computes delta from window center (320, 180) to (-30, 270)
        // and preserves the root-clamped anchor when the window center lies off-screen.
        let settled_locked = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [-30.0, 90.0],
                mac_measured: false,
                linux_measured: true,
            },
            false,
            true,
            true,
            true,
            true,
            Vec2::new(320.0, 180.0),
            &mut warned,
            |_, _| panic!("measured X11 warp should not use winit cursor position"),
            |_, _, _, _| None,
            |_, _, _, _, locked| {
                assert!(locked);
                Some(Some(X11WarpOutcome {
                    target_in_window: (-30, 270),
                    center_in_window: (320, 180),
                    anchor_in_window: (100, 180),
                }))
            },
        );
        assert_eq!(
            settled_locked,
            WarpAction::LinuxLockedDelta {
                delta: Vec2::new(-350.0, 90.0),
                anchor: Vec2::new(100.0, 180.0),
            }
        );
        assert!(!warned);

        // Same-frame unlock + outside-window warp on X11 returns LinuxDeferUnlock so the caller
        // synchronizes X11 pointer ungrab before warping.
        #[cfg(target_os = "linux")]
        {
            let deferred = warp_cursor_with(
                &mut window,
                PointerWindow::X11(42),
                CursorWarp {
                    position: [-40.0, 80.0],
                    mac_measured: false,
                    linux_measured: true,
                },
                false,
                true,
                true,
                false,
                true,
                Vec2::new(320.0, 180.0),
                &mut warned,
                |_, _| panic!("same-frame unlock warp should use LinuxDeferUnlock"),
                |_, _, _, _| None,
                |_, _, _, _, _| panic!("same-frame unlock warp should return LinuxDeferUnlock"),
            );
            assert_eq!(
                deferred,
                WarpAction::LinuxDeferUnlock(DeferredX11Warp {
                    window: PointerWindow::X11(42),
                    x: -40.0,
                    y: 80.0,
                    width: 640,
                    height: 360,
                })
            );
        }
    }

    #[test]
    fn host_returning_none_falls_back_to_window_path() {
        let mut window = test_window();
        let mut warned = false;
        let mut last_set = None;

        let applied = warp_cursor_with(
            &mut window,
            PointerWindow::None,
            CursorWarp {
                position: [200.0, 100.0],
                mac_measured: true,
                linux_measured: true,
            },
            true,
            true,
            false,
            false,
            false,
            Vec2::ZERO,
            &mut warned,
            |x, y| last_set = Some((x, y)),
            |_, _, _, _| None,
            |_, _, _, _, _| None,
        );
        assert_eq!(applied, WarpAction::None);
        assert!(!warned);
        assert_eq!(last_set, Some((200.0, 260.0)));
        assert_eq!(
            window.physical_cursor_position(),
            Some(Vec2::new(200.0, 260.0))
        );
    }

    #[test]
    fn locked_raw_motion_subtracts_quartz_warp_jump_once_including_zero_sum_and_zero_delta_events()
    {
        let mut pending = Some(Vec2::new(120.0, -15.0));

        // Frame with no motion events keeps pending jump until a host motion event arrives.
        assert_eq!(
            accumulate_locked_raw_motion(std::iter::empty(), false, true, &mut pending),
            Vec2::ZERO
        );
        assert_eq!(pending, Some(Vec2::new(120.0, -15.0)));

        // First motion event carries warp jump (120, -15) + physical motion (12, -7) = (132, -22).
        assert_eq!(
            accumulate_locked_raw_motion([Vec2::new(132.0, -22.0)], true, true, &mut pending),
            Vec2::new(12.0, -7.0)
        );
        assert_eq!(pending, None);

        // Subsequent motion events pass through unchanged.
        assert_eq!(
            accumulate_locked_raw_motion([Vec2::new(5.0, -3.0)], true, true, &mut pending),
            Vec2::new(5.0, -3.0)
        );

        // Zero-sum motion frame (+132, 0) followed by (-132, 0) with pending (+120, 0) warp jump:
        // consumes the warp correction on that frame and reports (-120, 0) physical motion,
        // leaving the following frame's motion untouched.
        pending = Some(Vec2::new(120.0, 0.0));
        assert_eq!(
            accumulate_locked_raw_motion(
                [Vec2::new(132.0, 0.0), Vec2::new(-132.0, 0.0)],
                true,
                true,
                &mut pending,
            ),
            Vec2::new(-120.0, 0.0)
        );
        assert_eq!(pending, None);
        assert_eq!(
            accumulate_locked_raw_motion([Vec2::new(5.0, -3.0)], true, true, &mut pending),
            Vec2::new(5.0, -3.0)
        );

        // Single zero-delta native NSEvent (physical motion cancelled the warp jump inside one
        // event, so winit dropped DeviceEvent::MouseMotion, while the AppKit monitor observed the
        // native event): consumes pending jump and reports the true physical motion (-120, 15),
        // leaving the next movement untouched.
        pending = Some(Vec2::new(120.0, -15.0));
        assert_eq!(
            accumulate_locked_raw_motion(std::iter::empty(), true, true, &mut pending),
            Vec2::new(-120.0, 15.0)
        );
        assert_eq!(pending, None);
        assert_eq!(
            accumulate_locked_raw_motion([Vec2::new(7.0, -4.0)], true, true, &mut pending),
            Vec2::new(7.0, -4.0)
        );

        // Unlocking clears any unconsumed pending warp jump.
        pending = Some(Vec2::new(50.0, 40.0));
        assert_eq!(
            accumulate_locked_raw_motion([Vec2::new(4.0, 2.0)], true, false, &mut pending),
            Vec2::new(4.0, 2.0)
        );
        assert_eq!(pending, None);
    }

    #[test]
    fn linux_x11_locked_motion_computes_center_displacement_and_ignores_recenter() {
        let center = Vec2::new(600.0, 340.0);
        // No CursorMoved event this frame -> zero motion.
        assert_eq!(linux_x11_locked_motion(None, center), Vec2::ZERO);
        // Synthetic re-centering CursorMoved at exact center -> zero motion.
        assert_eq!(linux_x11_locked_motion(Some(center), center), Vec2::ZERO);
        // Relative motion (+15, -8) from center -> exact 1x displacement.
        assert_eq!(
            linux_x11_locked_motion(Some(Vec2::new(615.0, 332.0)), center),
            Vec2::new(15.0, -8.0)
        );
        // Negative X, positive Y displacement.
        assert_eq!(
            linux_x11_locked_motion(Some(Vec2::new(593.0, 344.0)), center),
            Vec2::new(-7.0, 4.0)
        );
        // Partially off-screen window whose center clamped to anchor (100, 180):
        // synthetic re-center at anchor produces zero phantom motion, real motion measures from anchor.
        let clamped_anchor = Vec2::new(100.0, 180.0);
        assert_eq!(
            linux_x11_locked_motion(Some(clamped_anchor), clamped_anchor),
            Vec2::ZERO
        );
        assert_eq!(
            linux_x11_locked_motion(Some(Vec2::new(115.0, 172.0)), clamped_anchor),
            Vec2::new(15.0, -8.0)
        );
    }

    #[test]
    fn resolve_pointer_position_gates_unclamped_cursor_moved_to_measured_linux_x11() {
        // Unmeasured macOS (CursorMoved inside then CursorLeft -> window_cursor=None):
        // must fall through to AppKit unlocked host position instead of stale last_cursor_moved.
        assert_eq!(
            resolve_pointer_position(
                None,
                None,
                Some(Vec2::new(639.0, 100.0)),
                false,
                false,
                || Some((710.0, 100.0)),
            ),
            (Some(Vec2::new(710.0, 100.0)), true)
        );
        // Unmeasured Linux or Wayland (linux_x11_measured=false, no host fallback):
        // ignores unclamped last_cursor_moved and keeps pointer_known=false.
        assert_eq!(
            resolve_pointer_position(
                None,
                None,
                Some(Vec2::new(1550.0, 400.0)),
                false,
                false,
                || None,
            ),
            (None, false)
        );
        // Measured Linux X11: honors unclamped last_cursor_moved during outside-window drag.
        assert_eq!(
            resolve_pointer_position(
                None,
                None,
                Some(Vec2::new(1550.0, 400.0)),
                true,
                false,
                || None,
            ),
            (Some(Vec2::new(1550.0, 400.0)), true)
        );
        // Measured macOS live host_position always takes priority.
        assert_eq!(
            resolve_pointer_position(
                Some((-40.0, -40.0)),
                Some(Vec2::new(100.0, 100.0)),
                Some(Vec2::new(200.0, 200.0)),
                false,
                false,
                || None,
            ),
            (Some(Vec2::new(-40.0, -40.0)), true)
        );
    }

    #[test]
    fn cursor_visible_hides_hardware_cursor_while_locked_on_measured_linux_x11() {
        let mk = |visible, lock| unbound_runtime::cursor::CursorState {
            visible,
            lock,
            image: None,
            warp: None,
        };
        assert!(cursor_visible(&mk(true, 0), true));
        assert!(!cursor_visible(&mk(false, 0), true));
        assert!(cursor_visible(&mk(true, 2), true));
        assert!(!cursor_visible(&mk(false, 1), true));
        // Unmeasured releases / Wayland keep cursor.visible directly.
        assert!(cursor_visible(&mk(true, 1), false));
        #[cfg(target_os = "linux")]
        assert!(!cursor_visible(&mk(true, 1), true));
        #[cfg(not(target_os = "linux"))]
        assert!(cursor_visible(&mk(true, 1), true));
    }

    #[test]
    fn physical_cursor_position_rejects_out_of_bounds_and_post_resize_coordinates() {
        let mut window = test_window();
        assert_eq!(window.physical_cursor_position(), None);

        // Origin and interior coordinates are in bounds.
        window.set_physical_cursor_position(Some((0.0, 0.0)));
        assert_eq!(window.physical_cursor_position(), Some(Vec2::new(0.0, 0.0)));
        window.set_physical_cursor_position(Some((639.0, 359.0)));
        assert_eq!(
            window.physical_cursor_position(),
            Some(Vec2::new(639.0, 359.0))
        );

        // Upper boundary and outside-window / negative coordinates return None.
        for outside in [
            (640.0, 0.0),
            (0.0, 360.0),
            (-1.0, 100.0),
            (100.0, -0.5),
            (1550.0, 400.0),
        ] {
            window.set_physical_cursor_position(Some(outside));
            assert_eq!(
                window.physical_cursor_position(),
                None,
                "expected {outside:?} outside 640x360 to return None"
            );
        }

        // Shrinking the window invalidates a previously in-bounds stored cursor position.
        window.set_physical_cursor_position(Some((500.0, 300.0)));
        assert_eq!(
            window.physical_cursor_position(),
            Some(Vec2::new(500.0, 300.0))
        );
        window.physical_width = 320;
        window.physical_height = 240;
        assert_eq!(window.physical_cursor_position(), None);
    }

    #[test]
    fn should_query_monitor_gates_x11_and_polls_wayland_and_macos() {
        // X11 only queries on window events or host display changes (never periodic polling).
        assert!(should_query_monitor(true, false, true, false, 0));
        assert!(should_query_monitor(false, true, true, true, 1));
        assert!(!should_query_monitor(false, false, true, false, 0));
        assert!(!should_query_monitor(false, false, true, true, 30));

        // Wayland / macOS retry immediately while no monitor handle has been discovered yet
        // (e.g. after Wayland's initial buffer commit), then poll every MONITOR_POLL_FRAMES.
        assert!(should_query_monitor(false, false, false, false, 1));
        assert!(!should_query_monitor(false, false, false, true, 1));
        assert!(!should_query_monitor(false, false, false, true, 29));
        assert!(should_query_monitor(
            false,
            false,
            false,
            true,
            MONITOR_POLL_FRAMES
        ));
        assert!(should_query_monitor(true, false, false, true, 5));
        assert!(should_query_monitor(false, true, false, true, 5));
    }

    #[test]
    fn confined_grab_mode_matches_platform_and_compat_support() {
        assert_eq!(grab_mode(0, true, true), CursorGrabMode::None);
        assert_eq!(grab_mode(1, true, true), CursorGrabMode::Locked);
        assert_eq!(grab_mode(0, false, false), CursorGrabMode::None);
        assert_eq!(grab_mode(1, false, false), CursorGrabMode::Locked);
        // Unmeasured releases keep the existing Confined mapping everywhere.
        assert_eq!(grab_mode(2, false, false), CursorGrabMode::Confined);
        #[cfg(target_os = "macos")]
        assert_eq!(grab_mode(2, true, false), CursorGrabMode::None);
        #[cfg(target_os = "linux")]
        assert_eq!(grab_mode(2, false, true), CursorGrabMode::None);
        #[cfg(not(any(target_os = "macos", target_os = "linux")))]
        assert_eq!(grab_mode(2, true, true), CursorGrabMode::Confined);
    }

    #[test]
    fn collect_video_modes_guarded_returns_modes_and_recovers_from_panic() {
        use unbound_runtime::display::DisplayMode;

        let expected = vec![DisplayMode {
            width: 1920,
            height: 1080,
            refresh_rate_millihertz: 60_000,
            refresh_ratio: None,
        }];
        let ok = collect_video_modes_guarded(|| expected.clone(), 1280, 720, Some(60_000));
        assert_eq!(ok, expected);

        let fallback = collect_video_modes_guarded(
            || panic!("assertion failed: has_flag(mode.dmFields, REQUIRED_FIELDS)"),
            1600,
            900,
            Some(60_000),
        );
        assert_eq!(
            fallback,
            vec![DisplayMode {
                width: 1600,
                height: 900,
                refresh_rate_millihertz: 60_000,
                refresh_ratio: None,
            }]
        );

        let empty = collect_video_modes_guarded(|| panic!("driver failed"), 0, 0, None);
        assert!(empty.is_empty());
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn headless_renderer_drop_drains_render_thread_and_persists_metal_pso_shards() {
        use wgpu::hal::api::Metal;

        struct TempDir(PathBuf);
        impl Drop for TempDir {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.0);
            }
        }

        let _gpu = render::gpu_test_lock();
        let tmp = TempDir(
            std::env::temp_dir().join(format!("unbound-headless-pso-test-{}", std::process::id())),
        );
        let _ = std::fs::remove_dir_all(&tmp.0);
        std::fs::create_dir_all(&tmp.0).expect("create temp dir");

        let make_resources = || {
            let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
                backends: wgpu::Backends::METAL,
                flags: wgpu::InstanceFlags::default(),
                memory_budget_thresholds: wgpu::MemoryBudgetThresholds::default(),
                display: None,
                backend_options: wgpu::BackendOptions::default(),
            });
            let adapter =
                render::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                    power_preference: wgpu::PowerPreference::HighPerformance,
                    compatible_surface: None,
                    force_fallback_adapter: false,
                    apply_limit_buckets: false,
                }))
                .expect("Metal adapter");
            let adapter_info = adapter.get_info();
            let (device, queue) =
                render::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                    label: Some("headless-pso-test"),
                    required_features: wgpu::Features::empty(),
                    required_limits: adapter.limits(),
                    experimental_features: wgpu::ExperimentalFeatures::disabled(),
                    memory_hints: wgpu::MemoryHints::MemoryUsage,
                    trace: wgpu::Trace::Off,
                }))
                .expect("Metal device");
            render::device::RenderResources {
                device,
                queue,
                adapter_info,
                adapter,
                instance,
                pipeline_cache: None,
            }
        };

        let list_shards = |dir: &std::path::Path| -> Vec<PathBuf> {
            std::fs::read_dir(dir)
                .unwrap()
                .filter_map(|e| e.ok())
                .map(|e| e.path())
                .filter(|p| p.extension().and_then(|e| e.to_str()) == Some("binarchive"))
                .collect()
        };

        // Cold headless run: keep `backend` (and its render thread + device clone) alive past
        // `drop(headless)` just like `unbound_runtime::state::BACKEND`, verifying `HeadlessRenderer`
        // flushes the render thread and writes `.binarchive` shards on drop.
        {
            let resources = make_resources();
            let hal = unsafe { resources.device.as_hal::<Metal>() }.expect("Metal HAL");
            assert_eq!(hal.configure_binary_archive(tmp.0.clone()).unwrap(), 0);
            let backend = Arc::new(GpuBackend::new());
            let captures = render::install_renderer(&resources, &backend, &[], None, true);
            let headless = HeadlessRenderer {
                backend: Arc::clone(&backend),
                resources: resources.clone(),
                captures,
                summary_logged: false,
            };

            let mut batch = unbound_render::commands::CommandBatch::new();
            batch.push(unbound_render::commands::Command::BeginFrame {
                screen_width: 64,
                screen_height: 64,
                color_space: 0,
                fixed_game_view: false,
            });
            batch.push(unbound_render::commands::Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: unbound_render::commands::ArenaRange::EMPTY,
            });
            batch.push(unbound_render::commands::Command::Viewport([
                0.0, 0.0, 0.5, 0.5,
            ]));
            batch.push(unbound_render::commands::Command::Clear {
                flags: 1,
                color: [0.2, 0.4, 0.6, 1.0],
                depth: 1.0,
                stencil: 0,
            });
            batch.push(unbound_render::commands::Command::EndFrame);
            use unbound_render::protocol::RenderBackend as _;
            backend.submit_commands(batch);

            drop(headless);
            assert!(
                !list_shards(&tmp.0).is_empty(),
                "HeadlessRenderer::drop must drain the render thread and persist Metal PSO shards"
            );
            // Keep `backend` and `resources` alive until after the assertion.
            drop(backend);
            drop(resources);
        }

        // Warm headless run: fresh Metal device reloads shards (> 0) from disk.
        {
            let resources = make_resources();
            let hal = unsafe { resources.device.as_hal::<Metal>() }.expect("Metal HAL");
            let loaded = hal.configure_binary_archive(tmp.0.clone()).unwrap();
            assert!(
                loaded > 0,
                "warm headless run must reload persisted Metal PSO shards (got {loaded})"
            );
        }
    }

    #[test]
    fn x11_borderless_avoids_workarea_decoration_clamp_without_affecting_normal_windows() {
        let gnome_1080p_workarea = [0, 32, 1920, 960];
        // Portrait 540x960 fits in 1920x960 undecorated, but a decorated titlebar would exceed
        // 960px and be clamped by the WM (e.g. to 540x923).
        assert!(x11_window_needs_borderless(
            540,
            960,
            gnome_1080p_workarea,
            1.0
        ));
        // Landscape 1280x720 and 960x540 fit comfortably with decorations: keep titlebar.
        assert!(!x11_window_needs_borderless(
            1280,
            720,
            gnome_1080p_workarea,
            1.0
        ));
        assert!(!x11_window_needs_borderless(
            960,
            540,
            gnome_1080p_workarea,
            1.0
        ));
        // Exact boundary: 960 - 48 = 912 fits with decorations; 913 triggers borderless.
        assert!(!x11_window_needs_borderless(
            540,
            912,
            gnome_1080p_workarea,
            1.0
        ));
        assert!(x11_window_needs_borderless(
            540,
            913,
            gnome_1080p_workarea,
            1.0
        ));
        // HiDPI 2x scales the decoration margin (96px vertical): 1920 - 96 = 1824.
        let hidpi_workarea = [0, 64, 3840, 1920];
        assert!(!x11_window_needs_borderless(540, 1824, hidpi_workarea, 2.0));
        assert!(x11_window_needs_borderless(540, 1825, hidpi_workarea, 2.0));
        // Control: requested size exceeding work area entirely cannot be rescued by dropping
        // decorations alone.
        assert!(!x11_window_needs_borderless(
            540,
            1080,
            gnome_1080p_workarea,
            1.0
        ));
        // Control: empty or negative work area never forces borderless.
        assert!(!x11_window_needs_borderless(540, 960, [0, 0, 0, 0], 1.0));
        assert!(!x11_window_needs_borderless(
            540,
            960,
            [0, 0, -1, 960],
            f64::NAN
        ));
    }
}
