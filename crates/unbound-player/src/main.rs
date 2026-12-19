//! `unbound-player`: slim self-contained native desktop standalone player binary.
//!
//! Auto-discovers its sibling data directory (`<ExeDir>/<ExeStem>_Data/`, macOS
//! `<ExeDir>/../Resources/Data/`, or `<ExeDir>/Data/`), decodes `<Data>/boot.ubc` (`UBC1`),
//! loads precompiled `<Data>/shaders.ushader`, boots CoreCLR from bundled `<Data>/dotnet/`,
//! and runs gameplay directly without any wrapper script, Unity Editor install, or `.NET SDK`.

#![cfg_attr(all(windows, not(debug_assertions)), windows_subsystem = "windows")]

use anyhow::{Context, Result, bail};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::Arc,
    time::Instant,
};
use tracing_subscriber::EnvFilter;
use unbound_app::{AppOptions, backend::GpuBackend};
use unbound_compat::{GraphicsDevice, RenderingThreadingMode};
use unbound_runtime::{
    FrameInput,
    render_protocol::{NullBackend, RenderBackend},
    standalone_pack::{DesktopBootConfig, StandaloneGame, StandalonePack},
};
use unbound_shaders::{
    bundle::PrecompiledShaderIndex, materials::Resolver, shaderlab::SelectionRules,
};

#[cfg(all(unix, not(target_os = "macos")))]
#[global_allocator]
static ALLOCATOR: tikv_jemallocator::Jemalloc = tikv_jemallocator::Jemalloc;

/// Bound standalone player arena count and dirty-page decay so transient scene/asset load spikes
/// return freed pages to the OS promptly instead of retaining them across 64 arenas for 10 s.
/// Runtime `_RJEM_MALLOC_CONF` environment overrides continue to take precedence.
#[cfg(all(unix, not(target_os = "macos")))]
#[repr(transparent)]
struct JemallocConfPtr(*const std::ffi::c_char);

#[cfg(all(unix, not(target_os = "macos")))]
unsafe impl Sync for JemallocConfPtr {}

#[cfg(all(unix, not(target_os = "macos")))]
#[unsafe(export_name = "_rjem_malloc_conf")]
#[used]
static MALLOC_CONF: JemallocConfPtr =
    JemallocConfPtr(c"narenas:4,dirty_decay_ms:500,muzzy_decay_ms:0".as_ptr());

#[derive(Debug, Clone, Default, PartialEq)]
struct PlayerCli {
    data_dir: Option<PathBuf>,
    batchmode: bool,
    nographics: bool,
    screen_width: Option<u32>,
    screen_height: Option<u32>,
    screen_fullscreen: Option<bool>,
    log_file: Option<String>,
    force_vulkan: bool,
    force_glcore: bool,
    force_gfx_mt: bool,
    frames: Option<u32>,
    screenshot: Option<PathBuf>,
    fixed_fps: Option<f64>,
    persistent_data_path: Option<PathBuf>,
    player_prefs: Option<PathBuf>,
    /// Cleaned command line (macOS `-psn_*` stripped) forwarded to managed code.
    command_line: Vec<String>,
}

fn parse_cli(raw_args: &[String]) -> Result<PlayerCli> {
    let mut cli = PlayerCli::default();
    let mut cleaned = Vec::with_capacity(raw_args.len());
    for (idx, arg) in raw_args.iter().enumerate() {
        // Strip macOS LaunchServices process serial number (`-psn_*`) when launched via Finder/`open`.
        if idx > 0 && arg.starts_with("-psn_") {
            continue;
        }
        cleaned.push(arg.clone());
    }
    cli.command_line = cleaned.clone();

    let mut i = 1usize;
    while i < cleaned.len() {
        let arg = cleaned[i].as_str();
        let next_val = |idx: &mut usize, flag: &str| -> Result<String> {
            *idx += 1;
            cleaned
                .get(*idx)
                .cloned()
                .with_context(|| format!("missing value for {flag}"))
        };
        match arg {
            "-batchmode" | "--batchmode" => cli.batchmode = true,
            "-nographics" | "--nographics" => cli.nographics = true,
            "-force-vulkan" | "--force-vulkan" => cli.force_vulkan = true,
            "-force-glcore" | "--force-glcore" => cli.force_glcore = true,
            "-force-gfx-mt" | "--force-gfx-mt" => cli.force_gfx_mt = true,
            "-screen-width" | "--screen-width" => {
                let v = next_val(&mut i, arg)?;
                cli.screen_width = Some(v.parse::<u32>().context("invalid -screen-width")?);
            }
            "-screen-height" | "--screen-height" => {
                let v = next_val(&mut i, arg)?;
                cli.screen_height = Some(v.parse::<u32>().context("invalid -screen-height")?);
            }
            "--size" | "-size" => {
                let v = next_val(&mut i, arg)?;
                let (w_str, h_str) = v
                    .split_once('x')
                    .or_else(|| v.split_once('X'))
                    .with_context(|| format!("invalid {arg} value '{v}' (expected WxH)"))?;
                cli.screen_width = Some(w_str.parse::<u32>().context("invalid --size width")?);
                cli.screen_height = Some(h_str.parse::<u32>().context("invalid --size height")?);
                if cli.screen_fullscreen.is_none() {
                    cli.screen_fullscreen = Some(false);
                }
            }
            "-screen-fullscreen" | "--screen-fullscreen" => {
                let v = next_val(&mut i, arg)?;
                cli.screen_fullscreen = Some(match v.trim().to_ascii_lowercase().as_str() {
                    "1" | "true" | "yes" | "on" => true,
                    "0" | "false" | "no" | "off" => false,
                    _ => bail!("invalid -screen-fullscreen value '{v}' (expected 0 or 1)"),
                });
            }
            "-logFile" | "--log-file" | "-logfile" => {
                cli.log_file = Some(next_val(&mut i, arg)?);
            }
            "--data-dir" => {
                cli.data_dir = Some(PathBuf::from(next_val(&mut i, arg)?));
            }
            "--frames" => {
                let v = next_val(&mut i, arg)?;
                cli.frames = Some(v.parse::<u32>().context("invalid --frames")?);
            }
            "--screenshot" => {
                cli.screenshot = Some(PathBuf::from(next_val(&mut i, arg)?));
            }
            "--fixed-fps" => {
                let v = next_val(&mut i, arg)?;
                cli.fixed_fps = Some(v.parse::<f64>().context("invalid --fixed-fps")?);
            }
            "--persistent-data-path" => {
                cli.persistent_data_path = Some(PathBuf::from(next_val(&mut i, arg)?));
            }
            "--player-prefs" => {
                cli.player_prefs = Some(PathBuf::from(next_val(&mut i, arg)?));
            }
            _ => {}
        }
        i += 1;
    }
    Ok(cli)
}

/// Resolves the player's `<Data>` directory from the executable path following Unity conventions:
/// - macOS `.app`: `<ExeDir>/../Resources/Data` -> `<ExeDir>/<ExeStem>_Data` -> `<ExeDir>/Data`
/// - Linux / Windows: `<ExeDir>/<ExeStem>_Data` -> `<ExeDir>/Data`
fn discover_data_dir(exe: &Path, explicit: Option<&Path>) -> Result<PathBuf> {
    if let Some(dir) = explicit {
        if dir.join("boot.ubc").is_file() {
            return Ok(fs::canonicalize(dir).unwrap_or_else(|_| dir.to_path_buf()));
        }
        bail!(
            "explicit --data-dir '{}' does not contain boot.ubc",
            dir.display()
        );
    }

    let mut candidates = Vec::new();
    let mut push_for_exe = |path: &Path| {
        let Some(dir) = path.parent() else {
            return;
        };
        if cfg!(target_os = "macos") {
            candidates.push(dir.join("../Resources/Data"));
        }
        if let Some(stem) = path.file_stem().and_then(|s| s.to_str())
            && !stem.is_empty()
        {
            candidates.push(dir.join(format!("{stem}_Data")));
        }
        candidates.push(dir.join("Data"));
        if !cfg!(target_os = "macos") {
            candidates.push(dir.join("../Resources/Data"));
        }
    };

    push_for_exe(exe);
    if let Ok(canon) = fs::canonicalize(exe)
        && canon != exe
    {
        push_for_exe(&canon);
    }

    for cand in &candidates {
        if cand.join("boot.ubc").is_file() {
            return Ok(fs::canonicalize(cand).unwrap_or_else(|_| cand.clone()));
        }
    }

    let searched: Vec<String> = candidates.iter().map(|p| p.display().to_string()).collect();
    bail!(
        "could not locate standalone player Data directory (boot.ubc) next to '{}'; searched: {}",
        exe.display(),
        searched.join(", ")
    )
}

/// Computes `Application.persistentDataPath` matching Unity standalone desktop conventions:
/// - Linux: `$XDG_CONFIG_HOME/unity3d/<Company>/<Product>` or `$HOME/.config/unity3d/<Company>/<Product>`
/// - macOS: `$HOME/Library/Application Support/<Company>/<Product>`
/// - Windows: `%USERPROFILE%/AppData/LocalLow/<Company>/<Product>`
fn default_persistent_data_path(company: &str, product: &str) -> PathBuf {
    let company = if company.trim().is_empty() {
        "DefaultCompany"
    } else {
        company.trim()
    };
    let product = if product.trim().is_empty() {
        "UnboundPlayer"
    } else {
        product.trim()
    };

    #[cfg(target_os = "macos")]
    {
        if let Some(home) = std::env::var_os("HOME").filter(|h| !h.is_empty()) {
            return PathBuf::from(home)
                .join("Library/Application Support")
                .join(company)
                .join(product);
        }
    }
    #[cfg(target_os = "windows")]
    {
        if let Some(profile) = std::env::var_os("USERPROFILE").filter(|h| !h.is_empty()) {
            return PathBuf::from(profile)
                .join("AppData")
                .join("LocalLow")
                .join(company)
                .join(product);
        }
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        if let Some(xdg) = std::env::var_os("XDG_CONFIG_HOME").filter(|h| !h.is_empty()) {
            return PathBuf::from(xdg)
                .join("unity3d")
                .join(company)
                .join(product);
        }
        if let Some(home) = std::env::var_os("HOME").filter(|h| !h.is_empty()) {
            return PathBuf::from(home)
                .join(".config/unity3d")
                .join(company)
                .join(product);
        }
    }
    std::env::temp_dir()
        .join("unity3d")
        .join(company)
        .join(product)
}

fn init_logging(log_file: Option<&str>) {
    let filter = EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info"));
    if let Some(target) = log_file {
        let trimmed = target.trim();
        if trimmed == "-" {
            let _ = tracing_subscriber::fmt()
                .with_env_filter(filter)
                .with_target(false)
                .try_init();
            return;
        }
        if !trimmed.is_empty() {
            let path = PathBuf::from(trimmed);
            if let Some(parent) = path.parent() {
                let _ = fs::create_dir_all(parent);
            }
            if let Ok(file) = fs::OpenOptions::new()
                .create(true)
                .write(true)
                .truncate(true)
                .open(&path)
            {
                let writer = std::sync::Mutex::new(file);
                let _ = tracing_subscriber::fmt()
                    .with_env_filter(filter)
                    .with_target(false)
                    .with_ansi(false)
                    .with_writer(writer)
                    .try_init();
                return;
            }
        }
    }
    let _ = tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_target(false)
        .with_writer(std::io::stderr)
        .try_init();
}

fn select_graphics_device(cli: &PlayerCli) -> (GraphicsDevice, RenderingThreadingMode) {
    let device = if cfg!(target_os = "macos") {
        GraphicsDevice::Metal
    } else if cli.force_glcore {
        GraphicsDevice::OpenGLCore
    } else if cli.force_vulkan {
        GraphicsDevice::Vulkan
    } else {
        // Standalone Linux & Windows precompile shaders for Vulkan/WGSL by default.
        GraphicsDevice::Vulkan
    };
    let threading = if cli.force_gfx_mt && device != GraphicsDevice::OpenGLCore {
        RenderingThreadingMode::MultiThreaded
    } else {
        RenderingThreadingMode::Direct
    };
    (device, threading)
}

fn graphics_device_unity_name(device: GraphicsDevice) -> &'static str {
    match device {
        GraphicsDevice::Vulkan => "Vulkan",
        GraphicsDevice::OpenGLCore => "OpenGLCore",
        GraphicsDevice::Metal => "Metal",
    }
}

fn headless_frame_input(dt: f64, width: u32, height: u32) -> FrameInput {
    FrameInput {
        real_delta_time: dt.max(1.0 / 60.0),
        screen_width: width as i32,
        screen_height: height as i32,
        mouse_x: 0.0,
        mouse_y: 0.0,
        scroll_x: 0.0,
        scroll_y: 0.0,
        mouse_buttons: 0,
        focused: 1,
        keys: std::ptr::null(),
        text: std::ptr::null(),
        text_length: 0,
        quit_requested: 0,
        key_events: std::ptr::null(),
        key_event_count: 0,
        paced: 0,
        raw_motion_x: 0.0,
        raw_motion_y: 0.0,
        raw_motion: 0,
        display_version: 0,
        ime_version: 0,
        fixed_step: 0.0,
        pointer_known: 0,
        warp_applied: 0,
        warp_x: 0.0,
        warp_y: 0.0,
        pen_events: std::ptr::null(),
        pen_event_count: 0,
        editor_flags: 0,
    }
}

fn load_window_icon(data_dir: &Path) -> Option<(u32, u32, Vec<u8>)> {
    let icon_path = data_dir.join("app_icon.png");
    let bytes = fs::read(icon_path).ok()?;
    let img = image::load_from_memory(&bytes).ok()?.into_rgba8();
    let (w, h) = img.dimensions();
    if w == 0 || h == 0 {
        return None;
    }
    Some((w, h, img.into_raw()))
}

fn has_desktop_display() -> bool {
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        std::env::var_os("DISPLAY").is_some_and(|v| !v.is_empty())
            || std::env::var_os("WAYLAND_DISPLAY").is_some_and(|v| !v.is_empty())
    }
    #[cfg(not(all(unix, not(target_os = "macos"))))]
    {
        true
    }
}

fn absolutize_cli_path(cwd: &Path, path: PathBuf) -> PathBuf {
    if path.is_absolute() {
        path
    } else {
        cwd.join(path)
    }
}

fn run() -> Result<i32> {
    let started = Instant::now();
    let initial_cwd = std::env::current_dir().unwrap_or_else(|_| PathBuf::from("."));
    let raw_args: Vec<String> = std::env::args().collect();
    let mut cli = parse_cli(&raw_args)?;
    if let Some(p) = cli.screenshot.take() {
        cli.screenshot = Some(absolutize_cli_path(&initial_cwd, p));
    }
    if let Some(p) = cli.persistent_data_path.take() {
        cli.persistent_data_path = Some(absolutize_cli_path(&initial_cwd, p));
    }
    if let Some(p) = cli.player_prefs.take() {
        cli.player_prefs = Some(absolutize_cli_path(&initial_cwd, p));
    }
    if let Some(p) = cli.data_dir.take() {
        cli.data_dir = Some(absolutize_cli_path(&initial_cwd, p));
    }
    if let Some(ref lf) = cli.log_file
        && !lf.is_empty()
        && lf != "-"
    {
        let p = Path::new(lf);
        if !p.is_absolute() {
            cli.log_file = Some(initial_cwd.join(p).to_string_lossy().into_owned());
        }
    }
    init_logging(cli.log_file.as_deref());

    let exe = std::env::current_exe().context("locating player executable")?;
    let data_dir = discover_data_dir(&exe, cli.data_dir.as_deref())?;

    let boot_path = data_dir.join("boot.ubc");
    let boot_bytes =
        fs::read(&boot_path).with_context(|| format!("reading {}", boot_path.display()))?;
    let mut boot_cfg = DesktopBootConfig::decode_ubc1(&boot_bytes)
        .with_context(|| format!("decoding {}", boot_path.display()))?;

    let unity_version: unbound_compat::UnityVersion = boot_cfg
        .unity_version
        .parse()
        .unwrap_or_else(|_| unbound_compat::DEFAULT_RELEASE.parse().unwrap());
    let family = unity_version.measured_family();
    let shader_rules = match family {
        Some(unbound_compat::MeasuredFamily::Unity6000_0) => {
            Some(unbound_compat::ShaderKeywordRules::Unity6000_0)
        }
        None => None,
    };
    let selection_rules = match family {
        Some(unbound_compat::MeasuredFamily::Unity6000_0) => Some(SelectionRules::Unity6000_0),
        None => None,
    };

    let (gfx_device, threading) = select_graphics_device(&cli);
    unbound_runtime::graphics_device::set(gfx_device);
    if threading == RenderingThreadingMode::MultiThreaded {
        unbound_runtime::graphics_device::set_forced_threading(threading);
    }

    let width = cli
        .screen_width
        .unwrap_or_else(|| boot_cfg.default_screen_width.max(1) as u32)
        .max(1);
    let height = cli
        .screen_height
        .unwrap_or_else(|| boot_cfg.default_screen_height.max(1) as u32)
        .max(1);
    let fullscreen_mode = if cli.screenshot.is_some() {
        3u8 // Windowed for deterministic screenshot sizing
    } else if let Some(fs) = cli.screen_fullscreen {
        if fs { 1u8 } else { 3u8 }
    } else {
        boot_cfg.fullscreen_mode.min(3)
    };
    boot_cfg.fullscreen_mode = fullscreen_mode;

    let persistent_dir = cli.persistent_data_path.clone().unwrap_or_else(|| {
        default_persistent_data_path(&boot_cfg.company_name, &boot_cfg.product_name)
    });
    let _ = fs::create_dir_all(&persistent_dir);

    let player_prefs_path = cli
        .player_prefs
        .as_ref()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();

    // Populate runtime paths into the in-memory UBC1 boot config passed to Unbound.PlayerHost.
    boot_cfg.data_dir = data_dir.to_string_lossy().into_owned();
    boot_cfg.managed_dir = data_dir.join("managed").to_string_lossy().into_owned();
    boot_cfg.facade_dir = data_dir.join("facades").to_string_lossy().into_owned();
    boot_cfg.assemblies_dir = data_dir.join("Assemblies").to_string_lossy().into_owned();
    boot_cfg.plugins_dir = data_dir.join("Plugins").to_string_lossy().into_owned();
    boot_cfg.streaming_assets_dir = data_dir
        .join("StreamingAssets")
        .to_string_lossy()
        .into_owned();
    boot_cfg.persistent_data_path = persistent_dir.to_string_lossy().into_owned();
    boot_cfg.player_prefs_path = player_prefs_path;
    boot_cfg.graphics_device = if cli.nographics {
        "Null".to_string()
    } else {
        graphics_device_unity_name(gfx_device).to_string()
    };
    boot_cfg.rendering_threading_mode = threading.name().to_string();
    boot_cfg.screen_width = width as i32;
    boot_cfg.screen_height = height as i32;
    boot_cfg.batch_mode = cli.batchmode;
    boot_cfg.command_line = cli.command_line.clone();

    // Open precompiled shaders (`<Data>/shaders.ushader`) lazily: only the compact metadata TOC
    // stays resident in RAM; individual variant WGSL payloads are decompressed on demand.
    let shader_bundle_path = data_dir.join("shaders.ushader");
    let (precompiled_index, resolver) = if shader_bundle_path.is_file() {
        let (index, shader_index) =
            PrecompiledShaderIndex::open_file(&shader_bundle_path, selection_rules)
                .with_context(|| format!("opening {}", shader_bundle_path.display()))?;
        (Some(Arc::new(index)), Some(Resolver::new(shader_index)))
    } else {
        (None, None)
    };

    let pack = Arc::new(StandalonePack::open(&data_dir, precompiled_index.clone())?);

    // 1. Headless no-graphics path (`-nographics`).
    if cli.nographics {
        let backend: Arc<dyn RenderBackend> = Arc::new(NullBackend);
        let mut game = StandaloneGame::start(pack, &boot_cfg, backend, cli.fixed_fps)?;
        let limit = cli.frames.or_else(|| (!cli.batchmode).then_some(5));
        let mut last = Instant::now();
        let mut ran = 0u32;
        while limit.is_none_or(|max| ran < max) {
            let now = Instant::now();
            let dt = now.duration_since(last).as_secs_f64();
            last = now;
            let input = headless_frame_input(dt, width, height);
            ran = ran.saturating_add(1);
            if !game.frame(&input) {
                break;
            }
        }
        let code = game.exit_code().unwrap_or(0);
        game.shutdown();
        return Ok(code);
    }

    // 2. GPU-backed standalone execution (windowed or headless GPU offscreen).
    let use_headless_gpu = cli.batchmode || !has_desktop_display();
    let gpu_ready =
        unbound_app::start_device_with_forced(gfx_device, cli.force_vulkan || cli.force_glcore);
    if !gpu_ready && use_headless_gpu {
        bail!("no GPU device available for standalone player rendering");
    }
    unbound_app::provide_plugin_interfaces(gfx_device);

    let gpu_backend = match resolver {
        Some(res) => Arc::new(GpuBackend::with_resolver(res, shader_rules)),
        None => Arc::new(GpuBackend::with_shader_roots_and_rules(
            Vec::new(),
            shader_rules,
        )),
    };
    let render_backend: Arc<dyn RenderBackend> = gpu_backend.clone();

    if use_headless_gpu {
        let mut headless = unbound_app::init_headless_renderer_with_precompiled(
            &gpu_backend,
            &[],
            None,
            precompiled_index,
            family == Some(unbound_compat::MeasuredFamily::Unity6000_0),
        )?;
        let mut game = StandaloneGame::start(pack, &boot_cfg, render_backend, cli.fixed_fps)?;
        tracing::info!(
            "standalone player ready in {:.1}ms (headless GPU, {}x{})",
            started.elapsed().as_secs_f64() * 1000.0,
            width,
            height
        );
        let limit = cli.frames.or_else(|| {
            if cli.screenshot.is_some() {
                Some(5)
            } else if cli.batchmode {
                None
            } else {
                Some(1)
            }
        });
        let mut last = Instant::now();
        let mut ran = 0u32;
        while limit.is_none_or(|max| ran < max) {
            let now = Instant::now();
            let dt = now.duration_since(last).as_secs_f64();
            last = now;
            let input = headless_frame_input(dt, width, height);
            ran = ran.saturating_add(1);
            if !game.frame(&input) {
                break;
            }
        }
        gpu_backend.flush();
        if let Some(ref shot) = cli.screenshot {
            if let Some(parent) = shot.parent() {
                let _ = fs::create_dir_all(parent);
            }
            headless.capture_png(width, height, shot)?;
        }
        headless.flush_caches();
        let code = game.exit_code().unwrap_or(0);
        game.shutdown();
        return Ok(code);
    }

    unbound_app::initialize_display();
    unbound_app::initialize_keyboard();
    unbound_app::initialize_ime();

    let game = StandaloneGame::start(pack, &boot_cfg, render_backend, cli.fixed_fps)?;
    tracing::info!(
        "standalone player ready in {:.1}ms ({}x{}, fullscreenMode={})",
        started.elapsed().as_secs_f64() * 1000.0,
        width,
        height,
        fullscreen_mode
    );

    let frames = cli.frames.or_else(|| cli.screenshot.as_ref().map(|_| 5u32));
    let measured_6000 = family == Some(unbound_compat::MeasuredFamily::Unity6000_0);
    let options = AppOptions {
        title: boot_cfg.product_name.clone(),
        width,
        height,
        screenshot: cli.screenshot,
        frames,
        snapshots: Vec::new(),
        shader_roots: Vec::new(),
        shader_compiler: None,
        precompiled_shaders: precompiled_index,
        fullscreen_mode: Some(fullscreen_mode),
        resizable: boot_cfg.resizable_window,
        window_icon: load_window_icon(&data_dir),
        mac_warp_measured: measured_6000,
        mac_pen_measured: measured_6000,
        linux_warp_measured: measured_6000,
        ime_supported: measured_6000,
        metal_packed_measured: measured_6000,
        ..AppOptions::default()
    };
    let code = unbound_app::run_returning_exit_code(Box::new(game), gpu_backend, options)?;
    Ok(code)
}

fn main() {
    match run() {
        Ok(code) => {
            if code != 0 {
                std::process::exit(code);
            }
        }
        Err(err) => {
            eprintln!("error: {err:#}");
            std::process::exit(1);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cli_parses_unity_standalone_flags_and_strips_macos_psn() {
        let args: Vec<String> = [
            "/Applications/SampleGame.app/Contents/MacOS/SampleGame",
            "-psn_0_123456",
            "-batchmode",
            "-screen-width",
            "1920",
            "-screen-height",
            "1080",
            "-screen-fullscreen",
            "0",
            "-logFile",
            "-",
            "--frames",
            "10",
            "--screenshot",
            "/tmp/out.png",
        ]
        .into_iter()
        .map(String::from)
        .collect();

        let cli = parse_cli(&args).unwrap();
        assert!(cli.batchmode);
        assert!(!cli.nographics);
        assert_eq!(cli.screen_width, Some(1920));
        assert_eq!(cli.screen_height, Some(1080));
        assert_eq!(cli.screen_fullscreen, Some(false));
        assert_eq!(cli.log_file.as_deref(), Some("-"));
        assert_eq!(cli.frames, Some(10));
        assert_eq!(cli.screenshot, Some(PathBuf::from("/tmp/out.png")));
        assert!(
            !cli.command_line.iter().any(|a| a.starts_with("-psn_")),
            "macOS LaunchServices -psn_* must be stripped"
        );
    }

    #[test]
    fn cli_parses_size_flag_as_windowed_dimensions() {
        let args: Vec<String> = ["./MyGame", "--size", "1280x720", "--force-vulkan"]
            .into_iter()
            .map(String::from)
            .collect();
        let cli = parse_cli(&args).unwrap();
        assert_eq!(cli.screen_width, Some(1280));
        assert_eq!(cli.screen_height, Some(720));
        assert_eq!(cli.screen_fullscreen, Some(false));
        assert!(cli.force_vulkan);
    }

    #[test]
    fn discover_data_dir_prefers_exe_stem_data_then_fallback() {
        let base = std::env::temp_dir().join(format!(
            "unbound-player-discover-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);
        let exe = base.join("MyGame");
        let stem_data = base.join("MyGame_Data");
        let fallback_data = base.join("Data");
        fs::create_dir_all(&fallback_data).unwrap();
        fs::write(fallback_data.join("boot.ubc"), b"UBC1").unwrap();

        let found_fallback = discover_data_dir(&exe, None).unwrap();
        assert_eq!(found_fallback, fs::canonicalize(&fallback_data).unwrap());

        fs::create_dir_all(&stem_data).unwrap();
        fs::write(stem_data.join("boot.ubc"), b"UBC1").unwrap();
        let found_stem = discover_data_dir(&exe, None).unwrap();
        assert_eq!(found_stem, fs::canonicalize(&stem_data).unwrap());

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn default_persistent_data_path_contains_company_and_product() {
        let p = default_persistent_data_path("Unbound", "SampleGame");
        let s = p.to_string_lossy().replace('\\', "/");
        assert!(
            s.ends_with("/Unbound/SampleGame"),
            "unexpected persistentDataPath: {s}"
        );
    }
}
