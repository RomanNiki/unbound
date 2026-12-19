//! A running game: the managed engine's start, frame and shutdown entry points.
use crate::{
    config::GameOptions,
    native_api,
    render_protocol::RenderBackend,
    scripted::{self, ScriptedInput},
    state,
    watch::{Changes, ProjectWatcher},
};
use anyhow::{Result, bail};
use serde_json::Value as Json;
use std::{
    collections::BTreeMap,
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering},
    },
    time::Instant,
};

/// Set when an edit cannot be patched into the running game: the session stops and the caller
/// starts the game again with the new code, as the Editor's "Stop Playing and Recompile" does.
static RESTART: AtomicBool = AtomicBool::new(false);

/// Set with [`RESTART`] when an `[InitializeOnLoad]` startup script requested script compilation
/// (for example via `PlayerSettings.SetScriptingDefineSymbols`) before Play mode began, so the
/// relaunched session compiles once with the updated defines before running startup imports and
/// entering Play mode.
static STARTUP_COMPILE_RESTART: AtomicBool = AtomicBool::new(false);

/// Whether the game stopped so that it can be started again with edited code.
pub fn restart_requested() -> bool {
    RESTART.load(Ordering::SeqCst)
}

/// Whether the pending restart was triggered before Play mode entry by a startup compilation
/// request (rather than a mid-play edit/reload).
pub fn startup_compile_restart_requested() -> bool {
    STARTUP_COMPILE_RESTART.load(Ordering::SeqCst)
}

/// Set with [`RESTART`] when the edit could not be patched in because scripts were compiled with
/// optimizations: the next session compiles them in Debug, so that later edits patch in place.
static RESTART_IN_DEBUG: AtomicBool = AtomicBool::new(false);

/// Whether the restarted game should compile its scripts in Debug (see [`RESTART_IN_DEBUG`]).
pub fn restart_in_debug() -> bool {
    RESTART_IN_DEBUG.load(Ordering::SeqCst)
}

/// Set when scripts ask for a compilation (`CompilationPipeline.RequestScriptCompilation`, new
/// scripting defines for the active build target): the next change check compiles the scripts and
/// reloads them whatever changed, as the Editor does (tests/projects/compileevents).
static COMPILE_REQUESTED: AtomicBool = AtomicBool::new(false);

/// Set when scripts ask for a domain reload without recompilation (`EditorUtility.RequestScriptReload`,
/// or when `EditorApplication.UnlockReloadAssemblies` releases the last lock with a pending script
/// reload request; tests/projects/scriptreload).
static SCRIPT_RELOAD_REQUESTED: AtomicBool = AtomicBool::new(false);

/// Bit 0 of [`play_state_flags`]: managed `EditorSession.IsPlaying` is true.
pub const FRAME_STATUS_PLAYING: u8 = 1 << 0;
/// Bit 1 of [`play_state_flags`]: managed `EditorApplication.isPaused` is true.
pub const FRAME_STATUS_PAUSED: u8 = 1 << 1;
/// Bit 2 of [`play_state_flags`]: managed `EditorSession.IsEnteringPlayMode` is true.
pub const FRAME_STATUS_ENTERING_PLAY: u8 = 1 << 2;
const FRAME_STATUS_MASK: i32 = 0x07;
const FRAME_STATUS_HIERARCHY_CHANGED_BIT: i32 = 1 << 4;
const FRAME_STATUS_HAS_CUSTOM_WINDOWS_BIT: i32 = 1 << 5;

/// Latest zero-alloc Play/Pause/EnteringPlay bitmask returned by managed `Unbound.Host.Game.Frame`.
static PLAY_STATE_FLAGS: AtomicU8 = AtomicU8::new(0);
/// Monotonic revision incremented whenever managed `Game.Frame` reports a structural scene/hierarchy
/// mutation (bit 4), allowing the Editor GUI to skip all hierarchy reads on steady Play frames.
static HIERARCHY_REVISION: AtomicU64 = AtomicU64::new(1);
/// Whether at least one custom C# `EditorWindow` is currently open (bit 5 of `Game.Frame`).
static HAS_CUSTOM_WINDOWS: AtomicBool = AtomicBool::new(false);

/// Returns the latest zero-alloc Play/Pause/EnteringPlay state bitmask reported by
/// managed `Game.Frame` ([`FRAME_STATUS_PLAYING`], [`FRAME_STATUS_PAUSED`],
/// [`FRAME_STATUS_ENTERING_PLAY`]).
pub fn play_state_flags() -> u8 {
    PLAY_STATE_FLAGS.load(Ordering::Acquire)
}

/// Returns the monotonic structural hierarchy revision observed from managed `Game.Frame`.
pub fn hierarchy_revision() -> u64 {
    HIERARCHY_REVISION.load(Ordering::Acquire)
}

/// Returns whether managed `UnityEditor.EditorWindow.OpenWindows` is currently non-empty.
pub fn has_custom_editor_windows() -> bool {
    HAS_CUSTOM_WINDOWS.load(Ordering::Acquire)
}

/// Decodes the integer returned by managed `Unbound.Host.Game.Frame`:
/// - When bit 0 is set, returns `(true, exit_code, 0)`.
/// - Otherwise returns `(false, 0, play_state_flags)` from bits 1..3.
pub(crate) fn decode_frame_status(status: i32) -> (bool, i32, u8) {
    if (status & 1) != 0 {
        (true, status >> 8, 0)
    } else {
        (false, 0, ((status >> 1) & FRAME_STATUS_MASK) as u8)
    }
}

/// Decodes the non-quit Editor GUI auxiliary bits (bit 4: structural hierarchy changed,
/// bit 5: custom EditorWindows open) from managed `Game.Frame`'s return value.
pub(crate) fn decode_frame_gui_flags(status: i32) -> (bool, bool) {
    if (status & 1) != 0 {
        (false, false)
    } else {
        (
            (status & FRAME_STATUS_HIERARCHY_CHANGED_BIT) != 0,
            (status & FRAME_STATUS_HAS_CUSTOM_WINDOWS_BIT) != 0,
        )
    }
}

/// The scripting defines scripts set in this run (`PlayerSettings.SetScriptingDefineSymbols`), by the
/// key ProjectSettings stores them under. They replace the project's for the run's compilations
/// and are handed to a relaunched session ([`DEFINES_VARIABLE`]); the project's files are not
/// written.
static DEFINE_OVERRIDES: Mutex<BTreeMap<String, Vec<String>>> = Mutex::new(BTreeMap::new());

/// The environment variable a relaunched session reads the run's scripting defines from (JSON, by
/// group key).
pub const DEFINES_VARIABLE: &str = "UNBOUND_SCRIPTING_DEFINES";

/// Set for a session that relaunched for a script edit or `EditorUtility.RequestScriptReload`
/// (read once by the managed editor domain load and startup SessionState handoff).
pub const SCRIPT_RELOAD_VARIABLE: &str = "UNBOUND_SCRIPT_RELOAD";

/// Counts consecutive pre-Play-mode relaunches triggered when `[InitializeOnLoad]` scripts request
/// compilation (bounded to avoid infinite loops if a script requests compilation unconditionally).
pub const STARTUP_COMPILE_RELAUNCHES_VARIABLE: &str = "UNBOUND_STARTUP_COMPILE_RELAUNCHES";
const MAX_STARTUP_COMPILE_RELAUNCHES: u32 = 3;

/// The environment variable a relaunched session reads the path of its inherited
/// `UnityEditor.SessionState` snapshot file from (read and unlinked once at startup).
pub const SESSION_STATE_FILE_VARIABLE: &str = "UNBOUND_SESSION_STATE_FILE";

/// Serialized `UnityEditor.SessionState` captured before a reload restart for the relaunched
/// session ([`SESSION_STATE_FILE_VARIABLE`]).
static SESSION_STATE_SNAPSHOT: Mutex<Option<String>> = Mutex::new(None);

/// Whether the inherited `SessionState` handoff file has already been consumed by this process.
static SESSION_STATE_CONSUMED: AtomicBool = AtomicBool::new(false);

/// A reload a locked session deferred (`EditorApplication.UnlockReloadAssemblies`): the session
/// stops for its restart (in Debug when the deferred edit was refused for optimized code).
pub(crate) fn request_restart(optimized: bool) {
    if optimized && std::env::var("UNBOUND_CODE_OPTIMIZATION").as_deref() != Ok("release") {
        RESTART_IN_DEBUG.store(true, Ordering::SeqCst);
    }
    RESTART.store(true, Ordering::SeqCst);
}

pub(crate) fn request_compilation() {
    COMPILE_REQUESTED.store(true, Ordering::SeqCst);
}

pub(crate) fn has_pending_compile_request() -> bool {
    COMPILE_REQUESTED.load(Ordering::SeqCst)
}

pub(crate) fn can_startup_compile_restart() -> bool {
    can_startup_compile_restart_from(
        std::env::var(STARTUP_COMPILE_RELAUNCHES_VARIABLE)
            .ok()
            .as_deref(),
    )
}

fn can_startup_compile_restart_from(relaunches: Option<&str>) -> bool {
    let count: u32 = relaunches.and_then(|v| v.parse().ok()).unwrap_or(0);
    count < MAX_STARTUP_COMPILE_RELAUNCHES
}

/// Requests an immediate pre-Play-mode restart when startup `[InitializeOnLoad]` scripts asked for
/// script compilation (for example after adding scripting defines), up to
/// [`MAX_STARTUP_COMPILE_RELAUNCHES`] consecutive relaunches. Always drains `COMPILE_REQUESTED`
/// when the cap is reached so the capped session enters and stays in Play mode instead of
/// restarting on frame 1 and resetting the relaunch counter.
pub(crate) fn request_startup_compile_restart(session_state: Option<String>) -> bool {
    request_startup_compile_restart_with_limit(session_state, can_startup_compile_restart())
}

fn request_startup_compile_restart_with_limit(
    session_state: Option<String>,
    allowed: bool,
) -> bool {
    let had_pending = COMPILE_REQUESTED.swap(false, Ordering::SeqCst);
    if !had_pending || !allowed {
        return false;
    }
    if let Some(snapshot) = session_state
        && !snapshot.is_empty()
    {
        *SESSION_STATE_SNAPSHOT.lock().unwrap() = Some(snapshot);
    }
    STARTUP_COMPILE_RESTART.store(true, Ordering::SeqCst);
    RESTART.store(true, Ordering::SeqCst);
    true
}

pub(crate) fn request_script_reload() {
    SCRIPT_RELOAD_REQUESTED.store(true, Ordering::SeqCst);
}

pub(crate) fn set_scripting_defines(group: &str, defines: &str) {
    let key = unbound_project::settings::defines_key(group).to_string();
    let list = unbound_project::settings::parse_defines(defines);
    DEFINE_OVERRIDES.lock().unwrap().insert(key, list);
}

/// The run's scripting defines for a relaunched session, as [`DEFINES_VARIABLE`] holds them; `None`
/// when scripts set none.
pub fn scripting_define_overrides() -> Option<String> {
    let overrides = DEFINE_OVERRIDES.lock().unwrap();
    (!overrides.is_empty()).then(|| serde_json::to_string(&*overrides).unwrap_or_default())
}

/// Takes the `UnityEditor.SessionState` snapshot captured before a reload restart, if non-empty.
pub fn take_session_state_snapshot() -> Option<String> {
    SESSION_STATE_SNAPSHOT.lock().unwrap().take()
}

/// Reads and unlinks the inherited `UnityEditor.SessionState` handoff file once on startup of a
/// relaunched session (`UNBOUND_SCRIPT_RELOAD=1`). Fresh independent invocations ignore any
/// stray variable so `SessionState` always starts empty.
pub(crate) fn take_inherited_session_state() -> Option<String> {
    if SESSION_STATE_CONSUMED.swap(true, Ordering::SeqCst) {
        return None;
    }
    take_inherited_session_state_from(
        std::env::var(SCRIPT_RELOAD_VARIABLE).ok().as_deref(),
        std::env::var(STARTUP_COMPILE_RELAUNCHES_VARIABLE)
            .ok()
            .as_deref(),
        std::env::var_os(SESSION_STATE_FILE_VARIABLE).map(std::path::PathBuf::from),
    )
}

fn take_inherited_session_state_from(
    script_reload: Option<&str>,
    startup_compile_relaunches: Option<&str>,
    file: Option<std::path::PathBuf>,
) -> Option<String> {
    let from_startup_compile = startup_compile_relaunches
        .and_then(|v| v.parse::<u32>().ok())
        .is_some_and(|n| n > 0);
    if script_reload != Some("1") && !from_startup_compile {
        return None;
    }
    let path = file?;
    let result = std::fs::read_to_string(&path);
    let _ = std::fs::remove_file(&path);
    match result {
        Ok(text) if !text.is_empty() => Some(text),
        Ok(_) => None,
        Err(error) => {
            tracing::warn!(
                "{SESSION_STATE_FILE_VARIABLE} ({}): {error}",
                path.display()
            );
            None
        }
    }
}

/// Applies the run's scripting defines (those of the session this one relaunched included) to the
/// project's settings.
fn apply_define_overrides(settings: &mut unbound_project::Settings) {
    let mut overrides = DEFINE_OVERRIDES.lock().unwrap();
    if let Ok(inherited) = std::env::var(DEFINES_VARIABLE) {
        match serde_json::from_str::<BTreeMap<String, Vec<String>>>(&inherited) {
            Ok(inherited) => {
                for (key, list) in inherited {
                    overrides.entry(key).or_insert(list);
                }
            }
            Err(error) => tracing::warn!("{DEFINES_VARIABLE}: {error}"),
        }
    }
    for (key, list) in overrides.iter() {
        settings.set_defines(key, list.clone());
    }
}
use unbound_host::ManagedRuntime;
use unbound_project::Project;

/// Input sampled for one frame; the layout matches `FrameInput` in the managed engine.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct FrameInput {
    pub real_delta_time: f64,
    pub screen_width: i32,
    pub screen_height: i32,
    pub mouse_x: f32,
    pub mouse_y: f32,
    pub scroll_x: f32,
    pub scroll_y: f32,
    pub mouse_buttons: u32,
    pub focused: i32,
    pub keys: *const u8,
    pub text: *const u8,
    pub text_length: i32,
    pub quit_requested: i32,
    /// The frame's key presses (repeats included) and releases, and the mouse buttons' (as
    /// `KeyCode.Mouse0` on), in the order they happened since the last frame.
    pub key_events: *const KeyEvent,
    pub key_event_count: i32,
    /// 1 when frames follow the wall clock in a window: the engine then keeps
    /// `Application.targetFrameRate` (scripted `--fixed-fps` and headless runs go flat out).
    pub paced: i32,
    /// The mouse's raw motion since the last frame (device units, right and down), when
    /// `raw_motion` is non-zero: what a locked cursor reports. `1` is generic raw motion;
    /// `RAW_MOTION_LINUX_X11_LOCKED` (`2`) marks measured Linux X11 locked motion (whose legacy
    /// `Input.mousePositionDelta` scales by 0.25 while Input System `Mouse.delta` stays 1.0).
    pub raw_motion_x: f32,
    pub raw_motion_y: f32,
    pub raw_motion: i32,
    /// Changes only when the host display description changes.
    pub display_version: u64,
    pub ime_version: u64,
    /// Under `--fixed-fps`, the frame's step in seconds (also in the first frame, whose
    /// `real_delta_time` is 0); 0 when frames follow the wall clock. The engine's real-time clock
    /// then follows the fixed frames too.
    pub fixed_step: f64,
    /// 1 when `mouse_x`/`mouse_y` are where the system pointer is now; 0 when the host has no
    /// current position for it, whatever the reason (headless, a Linux window before the pointer
    /// moves or while it is outside, a locked cursor).
    pub pointer_known: i32,
    /// 1 when the host applied a measured cursor warp after the previous frame; `warp_x` and
    /// `warp_y` give the post-warp pointer position in window physical pixels from the top left so
    /// input backends exclude the warp jump while preserving physical mouse motion since the warp.
    pub warp_applied: i32,
    pub warp_x: f32,
    pub warp_y: f32,
    /// macOS Cocoa tablet proximity and point events sampled since the last frame.
    pub pen_events: *const PenEvent,
    pub pen_event_count: i32,
    /// Editor host routing flags (e.g. [`FrameInput::EDITOR_FLAG_SCENE_VIEW_INPUT`]); fits in the
    /// struct's tail padding so `size_of::<FrameInput>()` remains 152 bytes.
    pub editor_flags: u32,
}

impl FrameInput {
    /// Marks measured Linux X11 locked-cursor motion (`tests/projects/inputplatform` `linux_warp.py`).
    pub const RAW_MOTION_LINUX_X11_LOCKED: i32 = 2;
    /// Set by the Editor host when the Scene View owns pointer/scroll/keyboard input on this frame
    /// (including during Play Mode and Paused Play Mode), so Scene View navigation/picking/gizmos
    /// run without leaking input to the playing Game's `Input` / `InputSystem`.
    pub const EDITOR_FLAG_SCENE_VIEW_INPUT: u32 = 1 << 0;
    /// Set by the Editor GUI host when the Game View VSync toggle owns frame pacing instead of
    /// `QualitySettings.vSyncCount` (matching Unity 6000.0 Editor).
    pub const EDITOR_FLAG_VSYNC_OVERRIDE: u32 = 1 << 1;
    /// When [`Self::EDITOR_FLAG_VSYNC_OVERRIDE`] is set: `1` enables display-refresh VSync pacing
    /// (Edit Mode, Paused Play Mode, or Game View VSync ON); `0` runs uncapped (Game View VSync OFF).
    pub const EDITOR_FLAG_VSYNC_ENABLED: u32 = 1 << 2;
}

/// A macOS Cocoa tablet proximity or point event; the layout matches `PenEvent` in the managed
/// engine.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct PenEvent {
    /// `KIND_PROXIMITY` (`1`) or `KIND_POINT` (`2`).
    pub kind: i32,
    /// For proximity: non-zero when entering proximity. For point: AppKit tablet `buttonMask`.
    pub flags: u32,
    /// For proximity: non-zero when the pointing device is an eraser (`NSPointingDeviceTypeEraser`).
    /// For point: display index (`0` for primary).
    pub extra: i32,
    /// Point position in window physical pixels from the top left (same convention as
    /// `FrameInput::mouse_x`/`mouse_y`).
    pub pos_x: f32,
    pub pos_y: f32,
    /// Scaled tablet motion delta in Unity screen coordinates (`deltaX * 0.25`, `deltaY * -0.25`).
    pub delta_x: f32,
    pub delta_y: f32,
    /// Tablet tilt in Unity Input System coordinates (`tilt.x`, `-tilt.y`).
    pub tilt_x: f32,
    pub tilt_y: f32,
    /// Tablet pressure (`0..1`).
    pub pressure: f32,
    /// Normalized tablet rotation (`rotation / 360.0`).
    pub twist: f32,
}

impl PenEvent {
    pub const KIND_PROXIMITY: i32 = 1;
    pub const KIND_POINT: i32 = 2;
}

/// A key press or release; the layout matches `KeyEvent` in the managed engine.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct KeyEvent {
    /// The Unity `KeyCode` (0 when the key has none).
    pub key: i32,
    /// 1 when pressed (or repeated), 0 when released.
    pub pressed: i32,
    /// The text the press typed: a range of `FrameInput::text`.
    pub text_start: i32,
    pub text_length: i32,
}

impl KeyEvent {
    /// A host keymap notification in the input event stream. Negative keys are reserved for
    /// input metadata and are ignored by the legacy Input Manager.
    pub const CONFIGURATION_CHANGED: Self = Self {
        key: -1,
        pressed: 0,
        text_start: 0,
        text_length: 0,
    };

    /// Committed IME text whose bytes sit in `FrameInput::text` for IMGUI and the Input System
    /// without joining `Input.inputString` (measured on macOS 6000.0).
    pub const IME_COMMIT_KEY: i32 = -2;

    /// IME composition update notification for IMGUI (`KeyDown` with `KeyCode.None` and `'\0'`),
    /// distinct from unmapped physical keys (`key == 0`), measured on macOS 6000.0.
    pub const IME_COMPOSITION_KEY: i32 = -3;

    /// Replaces the preceding key event's composed text slice in legacy `Input.inputString` with
    /// the uncomposed X11 key text (measured on Linux X11 6000.0, `tests/projects/linuxime`),
    /// while IMGUI and the Input System keep the composed text.
    pub const LEGACY_INPUT_OVERRIDE_KEY: i32 = -4;
}

type StartFn = unsafe extern "system" fn(*const native_api::NativeApi, *const u8, i32) -> i32;
/// The managed frame may rewrite the input (it maps the window's pixels to the Game view's
/// rendering pixels before its readers).
type FrameFn = unsafe extern "system" fn(*mut FrameInput) -> i32;
type ShutdownFn = unsafe extern "system" fn();

pub struct Game {
    pub runtime: ManagedRuntime,
    project: Project,
    options: GameOptions,
    watcher: Option<ProjectWatcher>,
    frame: FrameFn,
    shutdown: ShutdownFn,
    editor_gui_ffi: OnceLock<crate::editor_gui_ffi::EditorGuiFfi>,
    /// The API table must stay where the managed side saw it.
    _api: Box<native_api::NativeApi>,
    pub keys: [u8; 64],
    stopped: bool,
    /// Scripted taps: (frame, x, y) in window pixels from the top left.
    taps: Vec<(u64, f32, f32)>,
    /// Scripted typing: (frame, text).
    typing: Vec<(u64, String)>,
    /// Scripted input changes: (frame, change).
    script: Vec<(u64, ScriptedInput)>,
    /// Where the script last put the pointer: it stays there until the window's (or a remote
    /// viewer's) pointer moves, as a real pointer would be taken over.
    pointer: Option<(f32, f32)>,
    /// The window's pointer when the script last put its own.
    pointer_window: (f32, f32),
    /// The keys and mouse buttons the script holds, as `FrameInput::keys` bits.
    held: [u8; 64],
    /// The focus the script gave the window, once it has (it then decides the focus).
    focus: Option<bool>,
    /// Game time per frame when fixed, instead of the wall clock's.
    fixed_delta: Option<f64>,
    frames: u64,
    /// The exit code the game quit with (`Application.Quit(code)`, `EditorApplication.Exit`).
    exit_code: Option<i32>,
    /// Cached plugin scan results reused across incremental `edit_compile_and_reload` calls when
    /// no `.dll` asset or package manifest changed.
    cached_plugins: Vec<unbound_project::plugins::Plugin>,
    /// Cached `ScannedScript` entries for immutable packages (built-in/registry/git/tarball),
    /// merged with mutable-root scripts from `AssetDb` on incremental reloads.
    readonly_package_scripts: Vec<unbound_project::assemblies::ScannedScript>,
    /// Metadata stamps of package/version files used to detect when `Project::open_with_options`
    /// must re-resolve packages during `edit_compile_and_reload`.
    packages_manifest_stamp: Vec<(std::path::PathBuf, Option<(u64, std::time::SystemTime)>)>,
    /// Metadata stamps of `.dll` plugin binaries and their `.meta` files in `AssetDb` used to
    /// detect plugin additions, removals, in-place overwrites, or `PluginImporter` edits regardless
    /// of prior `AssetDatabase.Refresh()` calls.
    plugin_dll_stamp: Vec<(
        String,
        Option<(u64, std::time::SystemTime)>,
        Option<(u64, std::time::SystemTime)>,
    )>,
}

fn file_stamp(path: &std::path::Path) -> Option<(u64, std::time::SystemTime)> {
    std::fs::metadata(path)
        .ok()
        .and_then(|m| Some((m.len(), m.modified().ok()?)))
}

fn packages_manifest_stamp(
    project: &Project,
) -> Vec<(std::path::PathBuf, Option<(u64, std::time::SystemTime)>)> {
    let mut paths = vec![
        project.root.join("Packages/manifest.json"),
        project.root.join("Packages/packages-lock.json"),
        project.root.join("ProjectSettings/ProjectVersion.txt"),
        project.root.join("Packages"),
        project
            .unbound_dir()
            .join(unbound_project::packages::PROJECT_PROVIDER_CONFIG),
    ];
    let mut pkg_jsons: Vec<std::path::PathBuf> = project
        .packages
        .iter()
        .filter(|p| {
            matches!(
                p.source,
                unbound_project::PackageSource::Embedded | unbound_project::PackageSource::Local
            )
        })
        .map(|p| p.root.join("package.json"))
        .collect();
    pkg_jsons.sort();
    paths.extend(pkg_jsons);
    paths
        .into_iter()
        .map(|path| {
            let meta = file_stamp(&path);
            (path, meta)
        })
        .collect()
}

fn plugin_dll_stamp(
    db: &unbound_project::AssetDb,
) -> Vec<(
    String,
    Option<(u64, std::time::SystemTime)>,
    Option<(u64, std::time::SystemTime)>,
)> {
    let mut entries: Vec<(
        String,
        Option<(u64, std::time::SystemTime)>,
        Option<(u64, std::time::SystemTime)>,
    )> = db
        .iter()
        .filter(|asset| asset.path.to_ascii_lowercase().ends_with(".dll"))
        .map(|asset| {
            let mut meta_os = asset.file.as_os_str().to_os_string();
            meta_os.push(".meta");
            let meta_path = std::path::PathBuf::from(meta_os);
            (
                asset.path.clone(),
                file_stamp(&asset.file),
                file_stamp(&meta_path),
            )
        })
        .collect();
    entries.sort_by(|a, b| a.0.cmp(&b.0));
    entries
}

fn filter_readonly_package_scripts(
    project: &Project,
    scripts: &[unbound_project::assemblies::ScannedScript],
) -> Vec<unbound_project::assemblies::ScannedScript> {
    scripts
        .iter()
        .filter(|s| {
            s.root_index > 0
                && project.packages.get(s.root_index - 1).is_some_and(|p| {
                    !matches!(
                        p.source,
                        unbound_project::PackageSource::Embedded
                            | unbound_project::PackageSource::Local
                    )
                })
        })
        .cloned()
        .collect()
}

/// The key events and text of typing `text`, as a keyboard would send them: each character's key
/// pressed with the text it types, then released.
fn typing_events(text: &str) -> (Vec<KeyEvent>, String) {
    let mut events = Vec::new();
    let mut typed = String::new();
    for c in text.chars() {
        let (key, sent) = match c {
            '\n' => (13, '\r'),
            '\u{8}' => (8, '\u{8}'),
            'a'..='z' | '0'..='9' | ' ' => (c as i32, c),
            'A'..='Z' => (c.to_ascii_lowercase() as i32, c),
            _ => (0, c),
        };
        let start = typed.len() as i32;
        typed.push(sent);
        events.push(KeyEvent {
            key,
            pressed: 1,
            text_start: start,
            text_length: typed.len() as i32 - start,
        });
        events.push(KeyEvent {
            key,
            pressed: 0,
            text_start: 0,
            text_length: 0,
        });
    }
    (events, typed)
}

/// How long a scripted tap holds the button, in frames.
const TAP_FRAMES: u64 = 3;

impl Game {
    /// Compiles and configures the project, then starts it in the managed engine (runtime
    /// initializers and the first scene run here).
    pub fn start(project: &Project, options: &GameOptions) -> Result<Self> {
        Self::start_with_backend(project, options, None)
    }

    /// As [`Game::start`], with the renderer that executes the render protocol installed before
    /// the game starts (the first scene uploads its meshes and textures while it loads).
    /// Without one, frames go to the [`NullBackend`](crate::render_protocol::NullBackend).
    pub fn start_with_backend(
        project: &Project,
        options: &GameOptions,
        backend: Option<Arc<dyn RenderBackend>>,
    ) -> Result<Self> {
        let mut project = project.clone();
        apply_define_overrides(&mut project.settings);
        let scan_start = crate::stage_profile::is_enabled().then(Instant::now);
        let asset_watcher = state::start_asset_watcher(&project);
        let (mut plugins, db, scripts) = crate::prepare_plugins_and_scan(&project);
        let scan_dur_ms = scan_start.map_or(0.0, |s| s.elapsed().as_secs_f64() * 1000.0);
        let runtime_start = crate::stage_profile::is_enabled().then(Instant::now);
        let runtime = ManagedRuntime::start()?;
        let runtime_start_ms = runtime_start.map_or(0.0, |s| s.elapsed().as_secs_f64() * 1000.0);
        let db_start = crate::stage_profile::is_enabled().then(Instant::now);
        let runtime_state = state::initialize_with_db_and_watcher(&project, db, asset_watcher)?;
        if let Some(s) = db_start {
            crate::stage_profile::emit_phase(
                "asset_index_init",
                scan_dur_ms + s.elapsed().as_secs_f64() * 1000.0,
                "",
            );
        }
        // Play-mode sessions pack the atlases (sprite_atlases); an Edit-mode session can enter
        // Play mode (EditorApplication.EnterPlaymode) with the sprites it loaded unpacked.
        if options.edit_mode
            && let Some(atlases) = &runtime_state.play_mode_atlases
        {
            tracing::warn!("{}", atlases.edit_mode_message());
        }
        let normal_maps_xyz = project
            .settings
            .shader_defines(&options.target, crate::graphics_device::get())
            .contains(&"UNITY_NO_DXT5nm");
        state::set_build_target(
            &options.target,
            normal_maps_xyz,
            project.settings.lighting_encodings(&options.target),
        );
        state::configure_shader_declarations(&project, &options.target);
        if let Some(backend) = backend {
            state::set_backend(backend);
        }
        let db = runtime_state.db();
        let pre_start_dll_stamp = plugin_dll_stamp(&db);
        let config = crate::config::prepare_with_scan(
            &project,
            &runtime,
            options,
            &plugins,
            Some(&db),
            Some(&scripts),
        )?;
        let runtime_bind_start = crate::stage_profile::is_enabled().then(Instant::now);
        let (start, frame, shutdown) = unsafe {
            (
                runtime.function::<StartFn>("Unbound.Host.Game, Unbound.Host", "Start")?,
                runtime.function::<FrameFn>("Unbound.Host.Game, Unbound.Host", "Frame")?,
                runtime.function::<ShutdownFn>("Unbound.Host.Game, Unbound.Host", "Shutdown")?,
            )
        };
        if let Some(s) = runtime_bind_start {
            crate::stage_profile::emit_phase(
                "runtime_init",
                runtime_start_ms + s.elapsed().as_secs_f64() * 1000.0,
                "",
            );
        }
        let api = Box::new(native_api::api());
        let config = serde_json::to_vec(&config)?;
        let began = Instant::now();
        let status = unsafe { start(&*api, config.as_ptr(), config.len() as i32) };
        if status != 0 {
            bail!("the game failed to start (see the log above)");
        }
        tracing::info!("game started in {:.2?}", began.elapsed());
        PLAY_STATE_FLAGS.store(0, Ordering::Release);
        HAS_CUSTOM_WINDOWS.store(false, Ordering::Release);
        HIERARCHY_REVISION.fetch_add(1, Ordering::AcqRel);
        state::save_import_cache();
        let readonly_package_scripts = filter_readonly_package_scripts(&project, &scripts);
        let packages_manifest_stamp = packages_manifest_stamp(&project);
        let post_start_dll_stamp = plugin_dll_stamp(&state::state().db());
        if post_start_dll_stamp != pre_start_dll_stamp {
            plugins = crate::prepare_plugins(&project);
        }
        let plugin_dll_stamp = post_start_dll_stamp;
        Ok(Self {
            runtime,
            options: options.clone(),
            project,
            watcher: None,
            frame,
            shutdown,
            editor_gui_ffi: OnceLock::new(),
            _api: api,
            keys: [0; 64],
            stopped: false,
            taps: Vec::new(),
            typing: Vec::new(),
            script: Vec::new(),
            pointer: None,
            pointer_window: (0.0, 0.0),
            held: [0; 64],
            focus: None,
            fixed_delta: None,
            frames: 0,
            exit_code: None,
            cached_plugins: plugins,
            readonly_package_scripts,
            packages_manifest_stamp,
            plugin_dll_stamp,
        })
    }

    /// Starts watching the project's sources: [`Game::apply_changes`] then picks up edits.
    pub fn watch(&mut self) -> Result<()> {
        let mut roots = vec![self.project.assets.clone()];
        for package in &self.project.packages {
            if matches!(
                package.source,
                unbound_project::PackageSource::Embedded | unbound_project::PackageSource::Local
            ) {
                roots.push(package.root.clone());
            }
        }
        self.watcher = Some(ProjectWatcher::new(&roots)?);
        tracing::info!(
            "watching {} for changes",
            roots
                .iter()
                .map(|r| r.display().to_string())
                .collect::<Vec<_>>()
                .join(", ")
        );
        Ok(())
    }

    /// Applies the edits made since the last call: scripts are recompiled and patched in.
    /// Call between frames.
    /// Also runs a compilation or script reload scripts asked for (without watching too).
    pub fn apply_changes(&mut self) {
        let requested = COMPILE_REQUESTED.swap(false, Ordering::SeqCst);
        let reload_requested = SCRIPT_RELOAD_REQUESTED.swap(false, Ordering::SeqCst);
        let changes = match self.watcher.as_mut() {
            Some(watcher) => watcher.poll(),
            None => Changes::default(),
        };
        if !changes.is_empty() || requested {
            if let Err(error) = self.apply(&changes, requested) {
                tracing::error!("applying changes: {error:#}");
            }
        }
        if reload_requested && !restart_requested() {
            match self
                .runtime
                .call::<_, Json>("process-script-reload", &serde_json::json!({}))
            {
                Ok(response) => match response["status"].as_str().unwrap_or("") {
                    "restart-required" => {
                        tracing::info!(
                            "reloading scripts due to EditorUtility.RequestScriptReload"
                        );
                        RESTART.store(true, Ordering::SeqCst);
                    }
                    "locked" | "blocked-by-editing" | "edit-mode-ignored" | "quitting" | "none" => {
                    }
                    other => tracing::warn!("script reload: {other}"),
                },
                Err(error) => tracing::error!("processing script reload: {error:#}"),
            }
        }
    }

    /// `requested`: scripts asked for a compilation, which reloads them even when nothing changed.
    fn apply(&mut self, changes: &Changes, requested: bool) -> Result<()> {
        if !changes.scripts.is_empty() || changes.graph || requested {
            let started = Instant::now();
            apply_define_overrides(&mut self.project.settings);
            let graph = self
                .project
                .script_graph(self.options.mode, &self.options.target)?;
            // The same assemblies as the initial compile (editor ones in Editor Play mode).
            let editor = self.options.mode == unbound_compat::CompileMode::EditorPlayMode;
            let mut request = self.project.compile_request(
                &graph,
                self.options.mode,
                editor,
                self.options.code_optimization,
            );
            request.path_map = crate::view::compile_path_map(&self.project);
            let response: Json = self.runtime.call(
                "hot-reload",
                &serde_json::json!({ "compile": request, "reload": requested }),
            )?;
            let status = response["status"].as_str().unwrap_or("");
            match status {
                "applied" => {
                    let changes: Vec<&str> = response["changes"]
                        .as_array()
                        .into_iter()
                        .flatten()
                        .filter_map(|c| c.as_str())
                        .collect();
                    tracing::info!(
                        "code patched in {:.0?} ({} member edits): {}",
                        started.elapsed(),
                        changes.len(),
                        changes
                            .iter()
                            .take(6)
                            .copied()
                            .collect::<Vec<_>>()
                            .join(", ")
                    );
                }
                "unchanged" => {
                    tracing::info!("no code change to apply ({:.0?})", started.elapsed())
                }
                "compile-errors" => {
                    for assembly in response["compile"]["assemblies"]
                        .as_array()
                        .into_iter()
                        .flatten()
                    {
                        if assembly["status"] != "failed" {
                            continue;
                        }
                        for error in assembly["errors"].as_array().into_iter().flatten().take(10) {
                            tracing::error!(
                                "{}({},{}): {}: {}",
                                error["file"].as_str().unwrap_or(""),
                                error["line"],
                                error["column"],
                                error["id"].as_str().unwrap_or(""),
                                error["message"].as_str().unwrap_or("")
                            );
                        }
                    }
                    tracing::warn!(
                        "the game keeps running its previous code until the errors are fixed"
                    );
                }
                "restart-required" => {
                    tracing::warn!(
                        "this edit cannot be patched into the running game ({}); restarting it",
                        response["reason"].as_str().unwrap_or("")
                    );
                    // Release code is never patched; unless Release was asked for explicitly, the
                    // restarted session is Debug, so this is the only edit that restarts.
                    if response["optimized"].as_bool() == Some(true)
                        && std::env::var("UNBOUND_CODE_OPTIMIZATION").as_deref() != Ok("release")
                    {
                        tracing::info!(
                            "scripts are compiled in Debug from now on, so that later edits are patched in"
                        );
                        RESTART_IN_DEBUG.store(true, Ordering::SeqCst);
                    }
                    RESTART.store(true, Ordering::SeqCst);
                }
                "reload-deferred" => tracing::info!(
                    "the scripts reload when EditorApplication.UnlockReloadAssemblies is called ({})",
                    response["reason"].as_str().unwrap_or("")
                ),
                other => tracing::warn!("hot reload: {other}"),
            }
        }
        if !changes.content.is_empty() {
            let list: Vec<String> = changes
                .content
                .iter()
                .filter_map(|p| p.strip_prefix(&self.project.root).ok())
                .map(|p| p.display().to_string())
                .collect();
            tracing::info!("content changed: {}", list.join(", "));
        }
        Ok(())
    }

    /// Runs one frame; false when the game asked to quit.
    pub fn frame(&mut self, input: &FrameInput) -> bool {
        let frame = self.frames;
        self.frames += 1;
        let tap = self
            .taps
            .iter()
            .find(|(at, _, _)| frame >= *at && frame <= at + TAP_FRAMES)
            .copied();
        let mut scripted = *input;
        let window_pointer = (input.mouse_x, input.mouse_y);
        if self.pointer.is_some() && window_pointer != self.pointer_window {
            self.pointer = None;
        }
        if let Some(delta) = self.fixed_delta {
            if frame > 0 {
                scripted.real_delta_time = delta;
            }
            scripted.paced = 0;
            scripted.fixed_step = delta;
        }
        // The window's key events and text, then the script's.
        let mut events: Vec<KeyEvent> = if input.key_events.is_null() {
            Vec::new()
        } else {
            unsafe {
                std::slice::from_raw_parts(input.key_events, input.key_event_count.max(0) as usize)
            }
            .to_vec()
        };
        let mut text: Vec<u8> = if input.text.is_null() {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(input.text, input.text_length.max(0) as usize) }
                .to_vec()
        };
        for (_, change) in self.script.iter().filter(|(at, _)| *at == frame) {
            match *change {
                ScriptedInput::Move(x, y) => {
                    self.pointer = Some((x, y));
                    self.pointer_window = window_pointer;
                }
                ScriptedInput::Scroll(x, y) => {
                    scripted.scroll_x += x;
                    scripted.scroll_y += y;
                }
                ScriptedInput::Motion(dx, dy) => {
                    let (x, y) = self.pointer.unwrap_or(window_pointer);
                    self.pointer = Some((x + dx, y + dy));
                    self.pointer_window = window_pointer;
                }
                ScriptedInput::Focus(focused) => self.focus = Some(focused),
                ScriptedInput::KeyboardConfiguration => {
                    events.push(KeyEvent::CONFIGURATION_CHANGED)
                }
                ScriptedInput::Key { code, down } => {
                    let (byte, bit) = (code as usize / 8, 1u8 << (code % 8));
                    if down {
                        self.held[byte] |= bit;
                    } else {
                        self.held[byte] &= !bit;
                    }
                    let start = text.len() as i32;
                    let shifted = [303u16, 304]
                        .iter()
                        .any(|&shift| self.held[shift as usize / 8] & (1 << (shift % 8)) != 0);
                    if down && let Some(c) = scripted::key_text(code) {
                        // Shift types capitals.
                        let c = if shifted { c.to_ascii_uppercase() } else { c };
                        text.extend_from_slice(c.to_string().as_bytes());
                    }
                    events.push(KeyEvent {
                        key: code as i32,
                        pressed: i32::from(down),
                        text_start: start,
                        text_length: text.len() as i32 - start,
                    });
                }
            }
        }
        for (_, typed_text) in self.typing.iter().filter(|(at, _)| *at == frame) {
            let (typed_events, typed) = typing_events(typed_text);
            let offset = text.len() as i32;
            text.extend_from_slice(typed.as_bytes());
            events.extend(typed_events.into_iter().map(|e| KeyEvent {
                text_start: e.text_start + offset,
                ..e
            }));
        }
        if !self.script.is_empty() {
            self.script.retain(|(at, _)| *at > frame);
        }
        if !self.typing.is_empty() {
            self.typing.retain(|(at, _)| *at > frame);
        }
        if let Some((at, x, y)) = tap {
            // The release stays where the press was, or the UI would see no click; the pointer
            // stays there after, as a real one would.
            self.pointer = Some((x, y));
            self.pointer_window = window_pointer;
            if frame < at + TAP_FRAMES {
                scripted.mouse_buttons |= 1;
            }
        }
        if let Some((x, y)) = self.pointer {
            scripted.mouse_x = x;
            scripted.mouse_y = y;
            // The script moves the pointer: its moves are the motion.
            scripted.raw_motion = 0;
        }
        if let Some(focused) = self.focus {
            scripted.focused = i32::from(focused);
        }
        // Held keys and buttons join the window's.
        let mut keys = self.held;
        if !input.keys.is_null() {
            let window = unsafe { std::slice::from_raw_parts(input.keys, 64) };
            for (k, w) in keys.iter_mut().zip(window) {
                *k |= w;
            }
        }
        for button in 0..7u16 {
            let code = scripted::MOUSE0 + button;
            if self.held[code as usize / 8] & (1 << (code % 8)) != 0 {
                scripted.mouse_buttons |= 1 << button;
            }
        }
        scripted.keys = keys.as_ptr();
        scripted.key_events = events.as_ptr();
        scripted.key_event_count = events.len() as i32;
        scripted.text = text.as_ptr();
        scripted.text_length = text.len() as i32;
        let status = unsafe { (self.frame)(&mut scripted) };
        let (quit, exit_code, play_flags) = decode_frame_status(status);
        if quit {
            // Bit 0: quit; the exit code above it.
            self.exit_code = Some(exit_code);
            return false;
        }
        let (hierarchy_changed, has_custom_windows) = decode_frame_gui_flags(status);
        if hierarchy_changed {
            HIERARCHY_REVISION.fetch_add(1, Ordering::AcqRel);
        }
        HAS_CUSTOM_WINDOWS.store(has_custom_windows, Ordering::Release);
        PLAY_STATE_FLAGS.store(play_flags, Ordering::Release);
        true
    }

    /// Lazily binds and returns the direct binary/native Editor GUI FFI table (zero JSON).
    pub fn editor_gui_ffi(&self) -> Result<&crate::editor_gui_ffi::EditorGuiFfi> {
        if let Some(ffi) = self.editor_gui_ffi.get() {
            return Ok(ffi);
        }
        let bound = crate::editor_gui_ffi::EditorGuiFfi::bind(&self.runtime)?;
        let _ = self.editor_gui_ffi.set(bound);
        Ok(self
            .editor_gui_ffi
            .get()
            .expect("editor_gui_ffi initialized"))
    }

    /// Number of frames executed so far.
    pub fn frame_count(&self) -> u32 {
        self.frames as u32
    }

    /// Invokes a managed host control method with raw JSON request/response bytes.
    pub fn call_managed_raw(&self, method: &str, body: &[u8]) -> Result<Vec<u8>> {
        self.runtime.call_raw(method, body)
    }

    /// Invokes a managed host control method with typed JSON request/response payloads.
    pub fn call_managed_json<Req: serde::Serialize, Resp: serde::de::DeserializeOwned>(
        &self,
        method: &str,
        req: &Req,
    ) -> Result<Resp> {
        self.runtime.call(method, req)
    }

    /// Runs a single headless frame with zero hardware input, merged with any queued scripted or
    /// live inputs inside [`Game::frame`]. Returns `false` when the game asked to quit.
    pub fn step_headless_frame(&mut self, width: i32, height: i32) -> bool {
        let fixed_step = self.fixed_delta.unwrap_or(0.0);
        let dt = if self.frames == 0 {
            0.0
        } else if let Some(delta) = self.fixed_delta {
            delta
        } else {
            1.0 / 60.0
        };
        let input = FrameInput {
            real_delta_time: dt,
            screen_width: width,
            screen_height: height,
            mouse_x: 0.0,
            mouse_y: 0.0,
            scroll_x: 0.0,
            scroll_y: 0.0,
            mouse_buttons: 0,
            focused: 1,
            keys: self.keys.as_ptr(),
            text: std::ptr::null(),
            text_length: 0,
            quit_requested: 0,
            key_events: std::ptr::null(),
            key_event_count: 0,
            paced: 0,
            raw_motion_x: 0.0,
            raw_motion_y: 0.0,
            raw_motion: 0,
            display_version: crate::display::version(),
            ime_version: crate::ime::version(),
            pointer_known: 0,
            warp_applied: 0,
            warp_x: 0.0,
            warp_y: 0.0,
            pen_events: std::ptr::null(),
            pen_event_count: 0,
            editor_flags: 0,
            fixed_step,
        };
        self.frame(&input)
    }

    /// Queues a pointer move (window pixels from top-left) at `self.frames + frame_offset`.
    pub fn inject_mouse_move(&mut self, frame_offset: u32, x: f32, y: f32) {
        let target = self.frames.saturating_add(u64::from(frame_offset));
        self.script.push((target, ScriptedInput::Move(x, y)));
    }

    /// Queues a mouse button press/release (`0 => Mouse0`, `1 => Mouse1`, ..., `6 => Mouse6`)
    /// at `self.frames + frame_offset`.
    pub fn inject_mouse_button(&mut self, frame_offset: u32, button: u8, down: bool) {
        if button > 6 {
            tracing::warn!("ignoring out-of-range mouse button {button} (expected 0..=6)");
            return;
        }
        let target = self.frames.saturating_add(u64::from(frame_offset));
        self.script.push((
            target,
            ScriptedInput::Key {
                code: scripted::MOUSE0 + u16::from(button),
                down,
            },
        ));
    }

    /// Queues a mouse wheel scroll delta at `self.frames + frame_offset`.
    pub fn inject_mouse_scroll(&mut self, frame_offset: u32, dx: f32, dy: f32) {
        let target = self.frames.saturating_add(u64::from(frame_offset));
        self.script.push((target, ScriptedInput::Scroll(dx, dy)));
    }

    /// Queues a Unity `KeyCode` press/release by name at `self.frames + frame_offset`.
    pub fn inject_key(&mut self, frame_offset: u32, key_name: &str, down: bool) -> Result<()> {
        let code = scripted::key_code(key_name.trim()).ok_or_else(|| {
            anyhow::anyhow!(
                "unknown key `{key_name}` (expected a Unity KeyCode name, e.g. W, Space, LeftArrow, Mouse0)"
            )
        })?;
        let target = self.frames.saturating_add(u64::from(frame_offset));
        self.script
            .push((target, ScriptedInput::Key { code, down }));
        Ok(())
    }

    /// Queues typed text at `self.frames + frame_offset` (key press + release per character).
    pub fn inject_text(&mut self, frame_offset: u32, text: &str) {
        let target = self.frames.saturating_add(u64::from(frame_offset));
        self.typing.push((target, text.to_string()));
    }

    /// Polls the active project file watcher, returning settled changes if any occurred.
    pub fn poll_watcher_changes(&mut self) -> Option<Changes> {
        let changes = self.watcher.as_mut()?.poll();
        (!changes.is_empty()).then_some(changes)
    }

    /// Consumes and returns `(compile_requested, script_reload_requested)` set by scripts
    /// (`CompilationPipeline.RequestScriptCompilation`, `EditorUtility.RequestScriptReload`).
    pub fn take_pending_compile_request(&self) -> (bool, bool) {
        (
            COMPILE_REQUESTED.swap(false, Ordering::SeqCst),
            SCRIPT_RELOAD_REQUESTED.swap(false, Ordering::SeqCst),
        )
    }

    /// Refreshes the native asset table, rescans the project's script graph, builds the
    /// compilation request and assembly metadata, and invokes managed `mcp-compile-reload`.
    pub fn edit_compile_and_reload(&mut self, reload: bool, force: bool) -> Result<Json> {
        let profile = std::env::var_os("UNBOUND_PLAY_MODE_PROFILE").is_some_and(|v| v == "1");
        let t_all = Instant::now();
        let _ = state::refresh_assets();
        let ms_refresh = t_all.elapsed().as_secs_f64() * 1000.0;
        let t0 = Instant::now();
        let current_stamp = packages_manifest_stamp(&self.project);
        let packages_changed = current_stamp != self.packages_manifest_stamp;
        let db = state::state().db();
        let current_dll_stamp = plugin_dll_stamp(&db);
        let mut dll_changed = false;
        let mut scanned: Vec<unbound_project::assemblies::ScannedScript>;
        if packages_changed {
            self.project =
                Project::open_with_options(&self.project.root, &self.project.open_options)?;
            apply_define_overrides(&mut self.project.settings);
            let (plugins, _, full_scripts) = crate::prepare_plugins_and_scan(&self.project);
            self.readonly_package_scripts =
                filter_readonly_package_scripts(&self.project, &full_scripts);
            self.cached_plugins = plugins;
            self.packages_manifest_stamp = packages_manifest_stamp(&self.project);
            self.plugin_dll_stamp = current_dll_stamp;
            scanned = full_scripts;
        } else {
            self.project.settings = unbound_project::Settings::read(&self.project.root)?;
            apply_define_overrides(&mut self.project.settings);
            if current_dll_stamp != self.plugin_dll_stamp {
                dll_changed = true;
                self.cached_plugins = crate::prepare_plugins(&self.project);
                self.plugin_dll_stamp = current_dll_stamp;
            }
            scanned = self.project.mutable_scripts_from_db(&db);
            scanned.extend(self.readonly_package_scripts.iter().cloned());
            scanned.sort_by(|a, b| {
                a.root_index
                    .cmp(&b.root_index)
                    .then_with(|| a.relative.cmp(&b.relative))
            });
        }
        let ms_scan = t0.elapsed().as_secs_f64() * 1000.0;
        let t0 = Instant::now();
        let graph = self.project.script_graph_with_plugins_and_scan(
            self.options.mode,
            &self.options.target,
            &self.cached_plugins,
            Some(&db),
            Some(&scanned),
        )?;
        let editor = self.options.mode == unbound_compat::CompileMode::EditorPlayMode;
        let mut request = self.project.compile_request(
            &graph,
            self.options.mode,
            editor,
            self.options.code_optimization,
        );
        request.path_map = crate::view::compile_path_map(&self.project);
        let ms_graph = t0.elapsed().as_secs_f64() * 1000.0;
        let t0 = Instant::now();
        let assemblies = crate::config::assembly_configs(
            &self.project,
            &graph,
            request
                .assemblies
                .iter()
                .map(|spec| (spec.name.as_str(), None, None)),
            Some(&db),
            Some(&self.cached_plugins),
        )?;
        let execution_orders = crate::config::execution_orders(&self.project, &graph, Some(&db));
        let ms_meta = t0.elapsed().as_secs_f64() * 1000.0;
        let payload = serde_json::json!({
            "compile": request,
            "assemblies": assemblies,
            "executionOrders": execution_orders,
            "reload": reload,
            "force": force,
        });
        let t0 = Instant::now();
        let res = self.runtime.call("mcp-compile-reload", &payload);
        if profile {
            tracing::info!(
                "[PlayPerf] EditCompileAndReload total={:.1}ms refresh={:.1}ms scan={:.1}ms(pkgChg={} dllChg={}) graph={:.1}ms meta={:.1}ms managed={:.1}ms",
                t_all.elapsed().as_secs_f64() * 1000.0,
                ms_refresh,
                ms_scan,
                packages_changed,
                dll_changed,
                ms_graph,
                ms_meta,
                t0.elapsed().as_secs_f64() * 1000.0,
            );
        }
        res
    }

    /// The exit code the game asked to quit with, once it has.
    pub fn exit_code(&self) -> Option<i32> {
        self.exit_code
    }

    /// Input changes to play at the given frames (pointer moves, key and button presses and
    /// releases, wheel turns): for scripted runs.
    pub fn script_input(&mut self, script: Vec<(u64, ScriptedInput)>) {
        self.script = script;
    }

    /// Taps (a left click held for a few frames) to play at the given frames: for scripted runs.
    pub fn script_taps(&mut self, taps: Vec<(u64, f32, f32)>) {
        self.taps = taps;
    }

    /// Text to type at the given frames, a key press and release per character: for scripted
    /// runs. `\n` presses Return and `\b` Backspace.
    pub fn script_typing(&mut self, typing: Vec<(u64, String)>) {
        self.typing = typing;
    }

    /// Advances game time by exactly `1 / fps` per frame, whatever the wall clock says, so
    /// frame-scripted runs see the same game at the same frame every time.
    pub fn fix_frame_rate(&mut self, fps: f64) {
        self.fixed_delta = Some(1.0 / fps);
    }

    /// Whether this session uses a scripted fixed frame step (`--fixed-fps`) instead of wall-clock
    /// pacing.
    pub fn has_fixed_delta(&self) -> bool {
        self.fixed_delta.is_some()
    }

    pub fn shutdown(&mut self) {
        if !self.stopped {
            self.stopped = true;
            if restart_requested() {
                match self
                    .runtime
                    .call::<_, Json>("export-session-state", &serde_json::json!({}))
                {
                    Ok(response) => {
                        let snapshot = response["snapshot"]
                            .as_str()
                            .filter(|s| !s.is_empty())
                            .map(str::to_string);
                        *SESSION_STATE_SNAPSHOT.lock().unwrap() = snapshot;
                    }
                    Err(error) => {
                        tracing::error!("exporting SessionState for reload: {error:#}");
                    }
                }
            }
            unsafe { (self.shutdown)() };
            PLAY_STATE_FLAGS.store(0, Ordering::Release);
            state::save_import_cache();
            crate::clipboard::release();
        }
    }

    /// Runs frames without a window: for tests and for checking that a game boots.
    pub fn run_headless(&mut self, frames: u32, width: i32, height: i32) {
        let started = Instant::now();
        let mut last = Instant::now();
        for i in 0..frames {
            let now = Instant::now();
            let dt = if i == 0 {
                0.0
            } else {
                (now - last).as_secs_f64().max(1.0 / 60.0)
            };
            last = now;
            let input = FrameInput {
                real_delta_time: dt,
                screen_width: width,
                screen_height: height,
                mouse_x: 0.0,
                mouse_y: 0.0,
                scroll_x: 0.0,
                scroll_y: 0.0,
                mouse_buttons: 0,
                focused: 1,
                keys: self.keys.as_ptr(),
                text: std::ptr::null(),
                text_length: 0,
                quit_requested: 0,
                key_events: std::ptr::null(),
                key_event_count: 0,
                paced: 0,
                raw_motion_x: 0.0,
                raw_motion_y: 0.0,
                raw_motion: 0,
                display_version: crate::display::version(),
                ime_version: crate::ime::version(),
                pointer_known: 0,
                warp_applied: 0,
                warp_x: 0.0,
                warp_y: 0.0,
                pen_events: std::ptr::null(),
                pen_event_count: 0,
                editor_flags: 0,
                fixed_step: 0.0,
            };
            self.apply_changes();
            if restart_requested() || !self.frame(&input) {
                break;
            }
            if i == 0 && crate::stage_profile::is_enabled() {
                crate::stage_profile::emit_first_frame_present(
                    now.elapsed().as_secs_f64() * 1000.0,
                );
            } else {
                crate::stage_profile::maybe_emit_burst();
            }
            // While watching, frames keep real time (60 Hz) so edits land during the run.
            if self.watcher.is_some() {
                let spent = now.elapsed();
                let frame = std::time::Duration::from_secs_f64(1.0 / 60.0);
                if spent < frame {
                    std::thread::sleep(frame - spent);
                }
            }
        }
        tracing::info!("ran {} frames in {:.2?}", self.frames, started.elapsed());
        self.shutdown();
    }
}

impl Drop for Game {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[cfg(test)]
mod tests {
    use super::{FrameInput, PenEvent, take_inherited_session_state_from};
    #[test]
    fn frame_layout_matches_managed_cached_input_versions() {
        assert_eq!(std::mem::size_of::<FrameInput>(), 152);
        assert_eq!(std::mem::offset_of!(FrameInput, display_version), 96);
        assert_eq!(std::mem::offset_of!(FrameInput, ime_version), 104);
        assert_eq!(std::mem::offset_of!(FrameInput, fixed_step), 112);
        assert_eq!(std::mem::offset_of!(FrameInput, pointer_known), 120);
        assert_eq!(std::mem::offset_of!(FrameInput, warp_applied), 124);
        assert_eq!(std::mem::offset_of!(FrameInput, warp_x), 128);
        assert_eq!(std::mem::offset_of!(FrameInput, warp_y), 132);
        assert_eq!(std::mem::offset_of!(FrameInput, pen_events), 136);
        assert_eq!(std::mem::offset_of!(FrameInput, pen_event_count), 144);
        assert_eq!(std::mem::offset_of!(FrameInput, editor_flags), 148);
        assert_eq!(std::mem::size_of::<PenEvent>(), 44);
    }

    #[test]
    fn inherited_session_state_requires_script_reload_and_unlinks_file() {
        let dir = std::env::temp_dir();
        let path = dir.join(format!(
            "unbound-session-state-unit-{}.json",
            std::process::id()
        ));
        std::fs::write(&path, r#"{"version":1,"typed":true,"ints":{"k":1}}"#).unwrap();

        // Fresh process (UNBOUND_SCRIPT_RELOAD unset or != "1", and no startup compile relaunch)
        // ignores and preserves the file.
        assert_eq!(
            take_inherited_session_state_from(None, None, Some(path.clone())),
            None
        );
        assert_eq!(
            take_inherited_session_state_from(Some("0"), Some("0"), Some(path.clone())),
            None
        );
        assert!(path.exists());

        // Relaunched process reads the snapshot and immediately unlinks the temp file.
        let loaded = take_inherited_session_state_from(Some("1"), None, Some(path.clone()));
        assert_eq!(
            loaded.as_deref(),
            Some(r#"{"version":1,"typed":true,"ints":{"k":1}}"#)
        );
        assert!(!path.exists());

        // Startup-compile relaunch also restores and unlinks the snapshot file.
        std::fs::write(&path, r#"{"version":1,"typed":true,"ints":{"k":2}}"#).unwrap();
        let startup_loaded = take_inherited_session_state_from(None, Some("1"), Some(path.clone()));
        assert_eq!(
            startup_loaded.as_deref(),
            Some(r#"{"version":1,"typed":true,"ints":{"k":2}}"#)
        );
        assert!(!path.exists());

        // Missing file returns None without panicking.
        assert_eq!(
            take_inherited_session_state_from(Some("1"), None, Some(path)),
            None
        );
    }

    #[test]
    fn decode_frame_status_separates_quit_exit_codes_and_play_flags() {
        use super::{
            FRAME_STATUS_ENTERING_PLAY, FRAME_STATUS_PAUSED, FRAME_STATUS_PLAYING,
            decode_frame_status,
        };

        // Edit mode (not quitting)
        assert_eq!(decode_frame_status(0), (false, 0, 0));
        // Play mode
        assert_eq!(
            decode_frame_status(i32::from(FRAME_STATUS_PLAYING) << 1),
            (false, 0, FRAME_STATUS_PLAYING)
        );
        // Play + Paused
        let play_paused = FRAME_STATUS_PLAYING | FRAME_STATUS_PAUSED;
        assert_eq!(
            decode_frame_status(i32::from(play_paused) << 1),
            (false, 0, play_paused)
        );
        // Entering play
        assert_eq!(
            decode_frame_status(i32::from(FRAME_STATUS_ENTERING_PLAY) << 1),
            (false, 0, FRAME_STATUS_ENTERING_PLAY)
        );
        // Quit with exit code 0, positive, and negative
        assert_eq!(decode_frame_status(1), (true, 0, 0));
        assert_eq!(decode_frame_status(1 | (42 << 8)), (true, 42, 0));
        assert_eq!(decode_frame_status(1 | (-1 << 8)), (true, -1, 0));

        // Auxiliary GUI flags (bit 4: hierarchy changed, bit 5: custom windows open) do not
        // interfere with Play/Pause/EnteringPlay bits, and are masked off on quit.
        let combined = (i32::from(FRAME_STATUS_PLAYING) << 1)
            | super::FRAME_STATUS_HIERARCHY_CHANGED_BIT
            | super::FRAME_STATUS_HAS_CUSTOM_WINDOWS_BIT;
        assert_eq!(
            decode_frame_status(combined),
            (false, 0, FRAME_STATUS_PLAYING)
        );
        assert_eq!(super::decode_frame_gui_flags(combined), (true, true));
        assert_eq!(
            super::decode_frame_gui_flags(i32::from(FRAME_STATUS_PLAYING) << 1),
            (false, false)
        );
        assert_eq!(super::decode_frame_gui_flags(1 | combined), (false, false));
    }

    #[test]
    fn startup_compile_relaunch_limit_bounds_consecutive_restarts() {
        use super::{MAX_STARTUP_COMPILE_RELAUNCHES, can_startup_compile_restart_from};

        assert!(can_startup_compile_restart_from(None));
        assert!(can_startup_compile_restart_from(Some("0")));
        assert!(can_startup_compile_restart_from(Some("bad")));
        assert!(can_startup_compile_restart_from(Some(
            &(MAX_STARTUP_COMPILE_RELAUNCHES - 1).to_string()
        )));
        assert!(!can_startup_compile_restart_from(Some(
            &MAX_STARTUP_COMPILE_RELAUNCHES.to_string()
        )));
        assert!(!can_startup_compile_restart_from(Some("99")));
    }

    #[test]
    fn startup_compile_restart_clears_pending_flag_when_cap_is_reached() {
        use super::{
            COMPILE_REQUESTED, RESTART, STARTUP_COMPILE_RESTART, has_pending_compile_request,
            request_compilation, request_startup_compile_restart_with_limit,
        };
        use std::sync::atomic::Ordering;

        let prev_compile = COMPILE_REQUESTED.swap(false, Ordering::SeqCst);
        let prev_restart = RESTART.swap(false, Ordering::SeqCst);
        let prev_startup = STARTUP_COMPILE_RESTART.swap(false, Ordering::SeqCst);

        request_compilation();
        assert!(has_pending_compile_request());
        assert!(!request_startup_compile_restart_with_limit(None, false));
        assert!(!has_pending_compile_request());
        assert!(!RESTART.load(Ordering::SeqCst));
        assert!(!STARTUP_COMPILE_RESTART.load(Ordering::SeqCst));

        COMPILE_REQUESTED.store(prev_compile, Ordering::SeqCst);
        RESTART.store(prev_restart, Ordering::SeqCst);
        STARTUP_COMPILE_RESTART.store(prev_startup, Ordering::SeqCst);
    }
}
