//! `unbound`: run a Unity project from its sources.
mod commands;
mod doctor;
mod edit_session;
mod editor_launch;

use clap::{Parser, Subcommand};
use std::path::{Path, PathBuf};

/// jemalloc instead of glibc's malloc: with the engine's many threads (worker pools, the
/// renderer, .NET) glibc's per-thread arenas kept ~300 MB of freed memory in real projects.
#[cfg(all(unix, not(target_os = "macos")))]
#[global_allocator]
static ALLOCATOR: tikv_jemallocator::Jemalloc = tikv_jemallocator::Jemalloc;

#[derive(Parser)]
#[command(
    name = "unbound",
    version,
    about = "Run Unity projects without the Unity Editor"
)]
struct Cli {
    #[command(subcommand)]
    command: Option<Command>,
    /// A Unity installation (or its `Editor/Data`) to take the release's files from instead of
    /// the Hub's installation or the downloaded Editor archive. Same as `UNBOUND_UNITY`.
    #[arg(long, global = true, value_name = "DIR")]
    unity: Option<PathBuf>,
    /// A directory of packages (`<name>` or `<name>@<version>` folders) searched before the
    /// project's package cache and the release's built-in packages; repeatable. Same as
    /// `UNBOUND_PACKAGES` (`:`-separated).
    #[arg(long = "packages", global = true, value_name = "DIR")]
    packages: Vec<PathBuf>,
    /// Package provider for non-module `com.unity.*` dependencies: `unity` (default), `hybrid`,
    /// or `unbound` (strict). Same as `UNBOUND_PACKAGE_PROVIDER`.
    #[arg(long = "package-provider", global = true, value_name = "PROVIDER")]
    package_provider: Option<String>,
    /// Override the package provider for one `com.unity.*` package (`<PKG>=<unity|hybrid|unbound>`);
    /// repeatable. Same as `UNBOUND_PACKAGE_OVERRIDES` (comma-separated).
    #[arg(long = "package-override", global = true, value_name = "PKG=PROVIDER")]
    package_overrides: Vec<String>,
    /// A directory containing clean-room `com.unbound.*` replacement packages; repeatable.
    /// Same as `UNBOUND_UNBOUND_PACKAGES` (`:`-separated on Unix, `;`-separated on Windows).
    #[arg(long = "unbound-packages", global = true, value_name = "DIR")]
    unbound_packages: Vec<PathBuf>,
    /// Where Unbound keeps what it makes for the project (caches, the project view the game
    /// runs in, logs, test results) instead of `<project>/Library/Unbound`: relative to the
    /// project's folder, or absolute, which may be outside the project. Not in the project's
    /// `Assets/`, `Packages/`, `ProjectSettings/` or Unity's `Library/` (other than
    /// `Library/Unbound`). Same as `UNBOUND_PROJECT_DATA`.
    #[arg(long = "project-data", global = true, value_name = "DIR")]
    project_data: Option<PathBuf>,
    /// Emit opt-in per-stage load-time and runtime profiler telemetry (`[UNBOUND_STAGE]`).
    /// Same as `UNBOUND_STAGE_PROFILE=1`.
    #[arg(long = "unbound-stage-profile", global = true)]
    stage_profile: bool,
}

#[derive(clap::Args, Clone)]
pub struct ProjectArgs {
    /// The Unity project directory.
    #[arg(long, short, default_value = ".")]
    pub project: PathBuf,
    /// Active build target group: Standalone, Android, iOS, WebGL (defaults to the project's
    /// saved `Library/EditorUserBuildSettings.asset` active build target when present, else
    /// `Standalone`).
    #[arg(long)]
    pub target: Option<String>,
    /// Compile as a Player (no UNITY_EDITOR) instead of as the Editor's Play mode.
    #[arg(long)]
    pub player: bool,
}

impl ProjectArgs {
    /// Resolves `--target` if given, otherwise reads `Library/EditorUserBuildSettings.asset`
    /// (matching Unity Editor's active build target), falling back to `"Standalone"`.
    pub fn resolved_target(&self) -> String {
        resolve_project_target(&self.project, self.target.as_deref())
    }
}

/// Maps a Unity `BuildTarget` enum integer to Unbound's build target group name.
fn build_target_to_group(active_build_target: i64) -> Option<&'static str> {
    match active_build_target {
        13 => Some("Android"),
        9 => Some("iOS"),
        20 => Some("WebGL"),
        2 | 5 | 19 | 24 => Some("Standalone"),
        _ => None,
    }
}

/// Maps a Unity `BuildTargetGroup` enum integer to Unbound's build target group name.
fn build_target_group_id_to_name(group: i64) -> Option<&'static str> {
    match group {
        7 => Some("Android"),
        4 => Some("iOS"),
        13 => Some("WebGL"),
        1 => Some("Standalone"),
        _ => None,
    }
}

/// Extracts the active build target group from an `EditorUserBuildSettings` object value.
fn target_group_from_user_build_settings(value: &unbound_yaml::Value) -> Option<&'static str> {
    let settings = value.get("EditorUserBuildSettings").unwrap_or(value);
    if let Some(active) = settings
        .get("m_ActiveBuildTarget")
        .and_then(unbound_yaml::Value::as_i64)
        && active > 0
    {
        return build_target_to_group(active);
    }
    settings
        .get("m_SelectedBuildTargetGroup")
        .and_then(unbound_yaml::Value::as_i64)
        .and_then(build_target_group_id_to_name)
}

/// Reads the saved active build target group from `<project_root>/Library/EditorUserBuildSettings.asset`
/// (supporting both binary Unity serialized files with type trees and YAML text assets).
pub(crate) fn saved_active_build_target(project_root: &Path) -> Option<&'static str> {
    let path = project_root
        .join("Library")
        .join("EditorUserBuildSettings.asset");
    let bytes = std::fs::read(path).ok()?;
    let yaml_bytes = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
    if yaml_bytes.starts_with(b"%YAML") {
        let text = std::str::from_utf8(yaml_bytes).ok()?;
        if let Ok(docs) = unbound_yaml::parse_documents(text) {
            for doc in &docs {
                if let Some(group) = target_group_from_user_build_settings(&doc.body) {
                    return Some(group);
                }
            }
        }
        let value = unbound_yaml::parse_value(text).ok()?;
        return target_group_from_user_build_settings(&value);
    }
    let file = unbound_assets::serialized::SerializedFile::parse(&bytes).ok()?;
    for object in &file.objects {
        if let Ok(value) = file.read(object.path_id)
            && let Some(group) = target_group_from_user_build_settings(&value)
        {
            return Some(group);
        }
    }
    None
}

/// Resolves the active build target group for `project_root`: explicit CLI `--target` wins,
/// otherwise the project's saved `Library/EditorUserBuildSettings.asset` active target is used,
/// falling back to `"Standalone"`.
pub(crate) fn resolve_project_target(project_root: &Path, explicit: Option<&str>) -> String {
    if let Some(target) = explicit.map(str::trim).filter(|s| !s.is_empty()) {
        return target.to_string();
    }
    if let Some(saved) = saved_active_build_target(project_root) {
        return saved.to_string();
    }
    "Standalone".to_string()
}

// Parsed once: the `run` variant's size does not matter.
#[allow(clippy::large_enum_variant)]
#[derive(Subcommand)]
enum Command {
    /// Validate and transcode a complete Crunch archive into ordinary GPU blocks.
    CrunchBlocks { input: PathBuf, output: PathBuf },
    /// Show the project: release, profile, packages, assets.
    Info {
        #[command(flatten)]
        project: ProjectArgs,
    },
    /// Print the script assembly graph.
    Graph {
        #[command(flatten)]
        project: ProjectArgs,
        /// Print every assembly's sources, defines and references as JSON.
        #[arg(long)]
        json: bool,
        /// Compare with the Editor's record, `Library/Bee/*-inputdata.json`.
        #[arg(long)]
        compare_bee: Option<PathBuf>,
    },
    /// Play the project: compile, load the first scene and run frames.
    Run {
        #[command(flatten)]
        project: ProjectArgs,
        /// The scene to start with (`Assets/...`); the first build scene by default.
        #[arg(long)]
        scene: Option<String>,
        /// Run without a window for this many frames.
        #[arg(long)]
        headless: Option<u32>,
        /// Window (or headless screen) size, `WIDTHxHEIGHT`; by default the target's screen in the
        /// project's orientation (phones 540x960 or 960x540, standalone and web their default
        /// resolution).
        #[arg(long)]
        size: Option<String>,
        /// Turn the left mouse button into a touch.
        #[arg(long)]
        simulate_touch: bool,
        /// Keep PlayerPrefs in this file (Unity's Linux XML format) instead of the Editor's own
        /// (`~/.config/unity3d/<company>/<product>/prefs`), so a run does not share a game's state
        /// with an Editor playing the same project.
        #[arg(long, value_name = "FILE")]
        player_prefs: Option<PathBuf>,
        /// Application.persistentDataPath (saves, caches, the default PlayerPrefs file) in this
        /// directory instead of the Editor's.
        #[arg(long, value_name = "DIR")]
        persistent_data_path: Option<PathBuf>,
        /// Write the window's image after the last frame to this PNG file, then exit.
        #[arg(long)]
        screenshot: Option<PathBuf>,
        /// Run this many frames in the window, then exit (5 with --screenshot by default).
        #[arg(long)]
        frames: Option<u32>,
        /// Write the window's image after a frame to a PNG file and keep running:
        /// `FRAME:PATH` (repeatable).
        #[arg(long = "snapshot", value_name = "FRAME:PATH")]
        snapshots: Vec<String>,
        /// Advance game time by exactly 1/FPS per frame, whatever the wall clock says, so frame-
        /// scripted runs (`--tap`, `--type`, `--snapshot`) repeat.
        #[arg(long, value_name = "FPS")]
        fixed_fps: Option<f64>,
        /// Watch the project and hot-reload edits (the default in a window; off when headless).
        #[arg(long, overrides_with = "no_watch")]
        watch: bool,
        /// Do not watch the project for edits.
        #[arg(long)]
        no_watch: bool,
        /// Tap at a frame: `FRAME:X,Y`, in window pixels from the top left (repeatable).
        #[arg(long = "tap", value_name = "FRAME:X,Y")]
        taps: Vec<String>,
        /// Type text at a frame: `FRAME:TEXT`, where `\n` presses Return and `\b` Backspace
        /// (repeatable).
        #[arg(long = "type", value_name = "FRAME:TEXT")]
        typing: Vec<String>,
        /// Move the pointer at a frame: `FRAME:X,Y`, in window pixels from the top left; it stays
        /// there (repeatable).
        #[arg(long = "move", value_name = "FRAME:X,Y")]
        moves: Vec<String>,
        /// Press a key or mouse button at a frame and hold it: `FRAME:KEY`, a Unity KeyCode name
        /// (`W`, `Space`, `LeftArrow`, `Return`, `Mouse0` for the left button; repeatable).
        #[arg(long = "press", value_name = "FRAME:KEY")]
        presses: Vec<String>,
        /// Release a key or mouse button at a frame: `FRAME:KEY` (repeatable).
        #[arg(long = "release", value_name = "FRAME:KEY")]
        releases: Vec<String>,
        /// Press (`+KEY`) and release (`-KEY`) keys and mouse buttons in this order within a
        /// frame: `FRAME:+KEY,-KEY,...`, as when they all happen between two frames (repeatable).
        #[arg(long = "keys", value_name = "FRAME:+KEY,-KEY")]
        keys: Vec<String>,
        /// Turn the mouse wheel at a frame: `FRAME:DY` or `FRAME:DX,DY`, in notches (positive:
        /// up, right; repeatable).
        #[arg(long = "scroll", value_name = "FRAME:DY")]
        scrolls: Vec<String>,
        /// Move the pointer by an offset at a frame: `FRAME:DX,DY`, in window pixels (right,
        /// down; repeatable), as a relative mouse motion would.
        #[arg(long = "motion", value_name = "FRAME:DX,DY")]
        motions: Vec<String>,
        /// The window gains or loses the focus between frames: `FRAME:on` or `FRAME:off`, before
        /// frame FRAME (repeatable). Once given, the script decides the focus for the whole run.
        #[arg(long = "focus", value_name = "FRAME:on|off")]
        focus: Vec<String>,
        /// Play the game from a browser too: serve its picture, sound and input at this address
        /// (`ADDRESS:PORT`; `0.0.0.0:8790` by default, the local network). The page's address is
        /// printed. Needs an NVIDIA GPU (NVENC); sound needs libopus.
        #[arg(long, value_name = "ADDRESS:PORT", num_args = 0..=1, default_missing_value = "0.0.0.0:8790")]
        remote: Option<String>,
        /// How the remote page gets the media: `webrtc` (works on a plain-HTTP LAN address) or
        /// `websocket` (one TCP port; the page needs localhost or HTTPS).
        #[arg(long, value_name = "TRANSPORT", default_value = "webrtc")]
        remote_transport: String,
        /// Run on the Vulkan graphics device, as the Editor's `-force-vulkan` does. By default
        /// the device is chosen as the Editor of this OS chooses it (the project's graphics API
        /// list, else the platform's default: OpenGL Core on Linux).
        #[arg(long, conflicts_with = "force_glcore")]
        force_vulkan: bool,
        /// Run on the OpenGL Core graphics device, as the Editor's `-force-glcore` does.
        #[arg(long)]
        force_glcore: bool,
        /// Run with multithreaded rendering, as the Editor's `-force-gfx-mt` does: measured on
        /// Linux for Unity 6000.0 (OpenGL Core keeps its direct device, Vulkan renders on a render
        /// thread); refused where it is not measured.
        #[arg(long)]
        force_gfx_mt: bool,
        /// Activate a Multiplayer Play Mode virtual player at startup (stands for clicking its
        /// Activate toggle in the Multiplayer Play Mode window): a 1-based player index (`2`..`4`)
        /// or player name (`Player 2`), repeatable. Calls the package's own `UnityPlayer.Activate`
        /// path; fails loudly if the package is missing or its version is unsupported.
        #[arg(long = "virtual-player", value_name = "PLAYER")]
        virtual_players: Vec<String>,
        /// The Editor's command line as editor code reads it (`Environment.GetCommandLineArgs`),
        /// after the Editor's executable: how a Multiplayer Play Mode virtual player that Unbound
        /// starts gets its arguments (after `--`).
        #[arg(last = true)]
        editor_args: Vec<String>,
    },
    /// Open the project in Interactive Edit Mode with an optional Rust-hosted MCP server.
    Edit {
        #[command(flatten)]
        project: ProjectArgs,
        /// The scene to open at startup (`Assets/...`); the first build scene by default.
        #[arg(long)]
        scene: Option<String>,
        /// Window (or headless viewport) size, `WIDTHxHEIGHT`.
        #[arg(long)]
        size: Option<String>,
        /// Run without a window while keeping full offscreen GPU rendering and screenshots.
        #[arg(long)]
        headless: bool,
        /// Serve MCP JSON-RPC 2.0 over stdin/stdout (newline-delimited; all logs go to stderr).
        #[arg(long)]
        mcp_stdio: bool,
        /// Serve Streamable HTTP MCP JSON-RPC at `ADDRESS:PORT` (e.g. `127.0.0.1:7842` or `127.0.0.1:0`).
        #[arg(long, value_name = "ADDRESS:PORT", num_args = 0..=1, default_missing_value = "127.0.0.1:7842")]
        mcp_http: Option<String>,
        /// Bearer authentication token required by `--mcp-http` (prefer `UNBOUND_MCP_AUTH_TOKEN` or the `0600` session file over CLI args to avoid process-list exposure; random per-session token generated by default).
        #[arg(long, alias = "auth-token", value_name = "TOKEN")]
        mcp_auth_token: Option<String>,
        /// MCP `tools/list` exposure mode (`compact` default: ~17 eager core + discovery tools; `full`: all tools eagerly). Same as `UNBOUND_MCP_TOOLS`.
        #[arg(long, value_name = "compact|full")]
        mcp_tools: Option<String>,
        /// Watch project files and auto-recompile scripts / refresh assets on edits (default: on).
        #[arg(long, overrides_with = "no_watch")]
        watch: bool,
        /// Disable automatic file watching for edits.
        #[arg(long)]
        no_watch: bool,
        /// Advance game time by exactly 1/FPS per frame for deterministic Play-mode stepping.
        #[arg(long, value_name = "FPS")]
        fixed_fps: Option<f64>,
        /// Keep PlayerPrefs in this file instead of the Editor's own.
        #[arg(long, value_name = "FILE")]
        player_prefs: Option<PathBuf>,
        /// Application.persistentDataPath in this directory instead of the Editor's.
        #[arg(long, value_name = "DIR")]
        persistent_data_path: Option<PathBuf>,
        /// Run on the Vulkan graphics device.
        #[arg(long, conflicts_with = "force_glcore")]
        force_vulkan: bool,
        /// Run on the OpenGL Core graphics device.
        #[arg(long)]
        force_glcore: bool,
        /// Run with multithreaded rendering.
        #[arg(long)]
        force_gfx_mt: bool,
        /// Open Unbound Hub project launcher mode directly.
        #[arg(long)]
        hub: bool,
        /// Initial editor theme (`noir`, `slate`, `classic`, `light`).
        #[arg(long, value_name = "THEME")]
        theme: Option<String>,
        /// Write a PNG screenshot of the Editor window (or headless offscreen frame) after `--frames` (default 5) and exit.
        #[arg(long, value_name = "FILE")]
        screenshot: Option<PathBuf>,
        /// Run this many Editor frames, then exit (5 with `--screenshot` by default).
        #[arg(long, value_name = "N")]
        frames: Option<u32>,
        /// Retain decoded scene documents in RAM across Edit/Play transitions for faster Play Mode
        /// entry and exit (OFF by default to avoid extra RAM usage). Same as `UNBOUND_PLAY_MODE_RAM_CACHE=1`.
        #[arg(long)]
        play_mode_ram_cache: bool,
        /// Skip upfront project cache pre-warming before entering Edit Mode.
        /// Same as `UNBOUND_NO_PREWARM=1`.
        #[arg(long)]
        no_prewarm: bool,
    },
    /// Pre-warm the project's import and YAML document caches in parallel before interactive editing.
    Prewarm {
        /// The Unity project directory (positional; defaults to `--project` or `.`).
        #[arg(value_name = "PROJECT")]
        project_pos: Option<PathBuf>,
        /// The Unity project directory (alternative to positional `<PROJECT>`).
        #[arg(long, short = 'p', value_name = "DIR")]
        project: Option<PathBuf>,
        /// Active build target group: Standalone, Android, iOS, WebGL (defaults to the project's
        /// saved `Library/EditorUserBuildSettings.asset` active build target when present, else
        /// `Standalone`).
        #[arg(long)]
        target: Option<String>,
        /// Skip pre-warming and exit immediately (parity with `unbound edit --no-prewarm`).
        #[arg(long)]
        no_prewarm: bool,
        /// Skip Sprite Atlas packing during pre-warm.
        #[arg(long)]
        no_atlases: bool,
        /// Maximum worker threads for parallel pre-warming.
        #[arg(long, value_name = "N")]
        jobs: Option<usize>,
        /// Print a machine-readable JSON summary to stdout when finished.
        #[arg(long)]
        json: bool,
    },
    /// Compile the project's script assemblies.
    Compile {
        #[command(flatten)]
        project: ProjectArgs,
        /// Also compile Editor-only assemblies.
        #[arg(long)]
        editor_assemblies: bool,
        /// Compile this many times in one process (measures warm recompiles).
        #[arg(long, default_value_t = 1)]
        repeat: u32,
    },
    /// Generate (or reuse) the runtime facades of the project's Unity release: one assembly per
    /// Unity module, forwarding its types to Unbound's UnityEngine.CoreModule.
    Facades {
        #[command(flatten)]
        project: ProjectArgs,
    },
    /// Generate the compatibility stubs of the project's Unity release into
    /// target/managed-build/generated-stubs/<family>/: every type and member Unity has that the
    /// hand-written implementation lacks. Unity's declarations come from the release's Linux
    /// Editor with the android and ios modules (downloaded once on other machines), so the output
    /// is the same everywhere. Normal builds also generate and cache these stubs automatically.
    GenStubs {
        #[command(flatten)]
        project: ProjectArgs,
    },
    /// Check the hand-written engine API against the project's Unity release: members named
    /// like Unity's with other signatures, misplaced types, enum values, accessibility, struct
    /// layouts. Reads the same Unity declarations as gen-stubs. Exits non-zero when there are
    /// errors.
    ApiCheck {
        /// Emit the complete declaration report, including exact exceptions.
        #[arg(long)]
        json: bool,
        #[command(flatten)]
        project: ProjectArgs,
    },
    /// Inventory implemented API types and compare simple constructor stores for default-state probes.
    ApiDefaults {
        #[command(flatten)]
        project: ProjectArgs,
    },
    /// Check the project's shaders: whether each pass compiles (or why not).
    Shaders {
        #[command(flatten)]
        project: ProjectArgs,
        /// Check Unity's built-in shaders too.
        #[arg(long)]
        builtin: bool,
    },
    /// Run the project's tests with the Unity Test Framework (com.unity.test-framework), as the
    /// Editor's `-runTests` does: Edit Mode tests in Edit mode, Play Mode tests in Play mode,
    /// results written as NUnit XML. Exits with the framework's code (0 passed, 2 failures, 3 run
    /// error).
    Test {
        #[command(flatten)]
        project: ProjectArgs,
        /// `EditMode` or `PlayMode`.
        #[arg(long, default_value = "EditMode")]
        platform: String,
        /// The NUnit XML results file (Library/Unbound/TestResults/<platform>.xml by default).
        #[arg(long)]
        results: Option<PathBuf>,
        /// Run only tests whose full names match (semicolon-separated names or regexes).
        #[arg(long)]
        filter: Option<String>,
        /// Run only tests in these categories (semicolon-separated).
        #[arg(long)]
        category: Option<String>,
        /// Run only tests in these assemblies (semicolon-separated).
        #[arg(long)]
        assembly_names: Option<String>,
        /// Run the session with a graphics device, in a window, as the Editor's batch mode has
        /// one unless `-nographics` is given. Without it the session draws nothing, and what
        /// needs a device says so (reading pixels back, a bake's material images).
        #[arg(long)]
        graphics: bool,
        /// Further Editor command-line options for the framework (after `--`).
        #[arg(last = true)]
        unity_args: Vec<String>,
    },
    /// List what in the project Unbound does not support: the Unity classes of objects in its
    /// scenes, prefabs and assets that the engine does not read, with the files holding them.
    Doctor {
        #[command(flatten)]
        project: ProjectArgs,
        /// Also list every concrete runtime class of the release without a reader.
        #[arg(long)]
        all: bool,
        /// Print the report as JSON.
        #[arg(long)]
        json: bool,
        /// Audit every non-module `com.unity.*` package for `com.unbound.*` replacement readiness
        /// (split by runtime vs editor-only).
        #[arg(long)]
        check_unbound_ready: bool,
    },
    /// Print the objects of a binary serialized file the Editor wrote with its type trees (a
    /// bake's LightingData.asset, a NavMesh.asset) as JSON: per object its class ID, file ID,
    /// class name and fields, references with the GUIDs of the files they name.
    Dump {
        /// The file.
        file: std::path::PathBuf,
    },
    /// List the Unity API the project's runtime assemblies use that Unbound does not implement.
    ApiGaps {
        #[command(flatten)]
        project: ProjectArgs,
        /// How many missing types and members to print.
        #[arg(long, default_value_t = 40)]
        top: usize,
        /// Print the whole report as JSON.
        #[arg(long)]
        json: bool,
    },
    /// Build a standalone player package (`macos`, `linux`, `windows`, `ios`, `ios-sim`, `ios-xcode`, `android`).
    Build {
        #[command(subcommand)]
        subcommand: Option<BuildCommand>,
        /// Build target when not using a target subcommand (`macos`, `linux`, `windows`, `ios`, `ios-sim`, `ios-xcode`, `android`).
        #[arg(long, value_name = "TARGET")]
        target: Option<String>,
        /// List all build targets with host availability and missing prerequisites, then exit.
        #[arg(long)]
        list_targets: bool,
        /// Print `--list-targets` output as JSON.
        #[arg(long)]
        json: bool,
        /// The Unity project directory (used with `--target`).
        #[arg(long, short, default_value = ".")]
        project: PathBuf,
        /// Output directory or package path (`.app`, `.apk`, `.aab`, `.ipa`, or directory; used with `--target`).
        #[arg(long, short)]
        out: Option<PathBuf>,
        /// Size-optimized release build (default when `--development`/`--debug` is not given).
        #[arg(long, conflicts_with_all = ["debug", "development"])]
        release: bool,
        /// Unstripped development/debug build (defines `DEVELOPMENT_BUILD` and `DEBUG`).
        #[arg(long, visible_alias = "dev")]
        development: bool,
        /// Alias for `--development`.
        #[arg(long)]
        debug: bool,
        /// Override bundle / application identifier (`CFBundleIdentifier` / Android `applicationId`).
        #[arg(long)]
        bundle_id: Option<String>,
        /// Override product / bundle display name.
        #[arg(long)]
        product_name: Option<String>,
        /// Override minimum macOS deployment version (`LSMinimumSystemVersion`, default `13.0`).
        #[arg(long)]
        min_macos_version: Option<String>,
        /// Explicit PlaybackEngine template directory for cross-OS desktop builds (`<dir>` or `<dir>/<platform>`).
        #[arg(long = "playback-engine", value_name = "PATH")]
        playback_engine: Option<PathBuf>,
        /// Override build scenes (`Assets/.../*.unity`, repeatable; defaults to enabled `EditorBuildSettings.scenes`).
        #[arg(long = "scene", value_name = "PATH")]
        scenes: Vec<String>,
        /// Skip managed C# script compilation.
        #[arg(long)]
        skip_scripts: bool,
        /// Export a portable iOS Xcode project without invoking `xcodebuild` (valid with `--target ios`/`ios-sim`/`ios-xcode` on any host OS).
        #[arg(long, visible_aliases = ["xcode-only", "project-only"])]
        export_xcode: bool,
        /// Execute a static C# Editor method (`Namespace.Type.Method`) with `BuildPipeline.BuildPlayer` wired to Unbound's builders (Unity `-executeMethod` parity).
        #[arg(
            long = "execute-method",
            visible_alias = "executeMethod",
            value_name = "CLASS.METHOD"
        )]
        execute_method: Option<String>,
        /// Skip invoking registered `BuildPlayerWindow.RegisterBuildPlayerHandler` custom build pipelines.
        #[arg(long)]
        no_build_player_handler: bool,
        /// Additional Unity-style arguments forwarded verbatim to `Environment.GetCommandLineArgs()` (after `--`).
        #[arg(last = true)]
        unity_args: Vec<String>,
    },
}

#[derive(clap::Args, Clone)]
struct DesktopBuildCliArgs {
    /// The Unity project directory.
    #[arg(long, short, default_value = ".")]
    project: PathBuf,
    /// Output directory (or `.app` path for `macos`). Required unless `--execute-method` is given.
    #[arg(long, short)]
    out: Option<PathBuf>,
    /// Size-optimized release build (default when `--development`/`--debug` is not given).
    #[arg(long, conflicts_with_all = ["debug", "development"])]
    release: bool,
    /// Unstripped development/debug build (defines `DEVELOPMENT_BUILD` and `DEBUG`).
    #[arg(long, visible_alias = "dev")]
    development: bool,
    /// Alias for `--development`.
    #[arg(long)]
    debug: bool,
    /// Override bundle identifier (`CFBundleIdentifier`).
    #[arg(long)]
    bundle_id: Option<String>,
    /// Override product / bundle display name.
    #[arg(long)]
    product_name: Option<String>,
    /// Override minimum macOS deployment version (`LSMinimumSystemVersion`, default `13.0`).
    #[arg(long)]
    min_macos_version: Option<String>,
    /// Explicit PlaybackEngine template directory for cross-OS desktop builds (`<dir>` or `<dir>/<platform>`).
    #[arg(long = "playback-engine", value_name = "PATH")]
    playback_engine: Option<PathBuf>,
    /// Override build scenes (`Assets/.../*.unity`, repeatable; defaults to enabled `EditorBuildSettings.scenes`).
    #[arg(long = "scene", value_name = "PATH")]
    scenes: Vec<String>,
    /// Skip managed C# script compilation.
    #[arg(long)]
    skip_scripts: bool,
    /// Execute a static C# Editor method (`Namespace.Type.Method`) with `BuildPipeline.BuildPlayer` wired to Unbound's builders.
    #[arg(
        long = "execute-method",
        visible_alias = "executeMethod",
        value_name = "CLASS.METHOD"
    )]
    execute_method: Option<String>,
    /// Skip invoking registered `BuildPlayerWindow` custom build handlers.
    #[arg(long)]
    no_build_player_handler: bool,
    /// Discover and run Editor build callbacks (`BuildPlayerProcessor`, `IPreprocessBuildWithReport`, `IPostprocessBuildWithReport`, `[PostProcessBuild]`). Auto-enabled when Editor scripts/plugins implement them.
    #[arg(long, conflicts_with = "no_build_callbacks")]
    run_build_callbacks: bool,
    /// Disable Editor build callbacks even if Editor scripts/plugins implement them.
    #[arg(long)]
    no_build_callbacks: bool,
    /// Additional Unity-style arguments forwarded verbatim to `Environment.GetCommandLineArgs()` (after `--`).
    #[arg(last = true)]
    unity_args: Vec<String>,
}

#[derive(Subcommand)]
enum BuildCommand {
    /// Build a standalone macOS `.app` player bundle (native or cross-OS via PlaybackEngine).
    Macos(DesktopBuildCliArgs),
    /// Build a standalone Linux player directory bundle (native or cross-OS via PlaybackEngine).
    Linux(DesktopBuildCliArgs),
    /// Build a standalone Windows player directory bundle (native or cross-OS via PlaybackEngine).
    Windows(DesktopBuildCliArgs),
    /// Build a standalone Android `.apk` (or export a Gradle project for `.aab`) directly from the
    /// Unity project.
    Android {
        /// The Unity project directory.
        #[arg(long, short, default_value = ".")]
        project: PathBuf,
        /// Output `.apk` (or `.aab`) path. Required unless `--execute-method` is given.
        #[arg(long, short)]
        out: Option<PathBuf>,
        /// Target Android ABI(s), repeatable (`arm64-v8a`, `x86_64`, `armeabi-v7a`).
        #[arg(long = "abi", default_value = "arm64-v8a")]
        abis: Vec<String>,
        /// Size-optimized release build (default when `--debug` is not given).
        #[arg(long, conflicts_with = "debug")]
        release: bool,
        /// Unstripped debug build.
        #[arg(long)]
        debug: bool,
        /// Override Android minSdkVersion (default: PlayerSettings or 24).
        #[arg(long)]
        min_sdk: Option<u32>,
        /// Override Android targetSdkVersion (default: PlayerSettings or highest installed).
        #[arg(long)]
        target_sdk: Option<u32>,
        /// Override Android package name (`applicationId`).
        #[arg(long)]
        package_name: Option<String>,
        /// Skip managed C# script compilation (packs scenes, assets, and plugins only).
        #[arg(long)]
        skip_scripts: bool,
        /// Also export a standard Android Gradle project into this directory.
        #[arg(long)]
        export_gradle: Option<PathBuf>,
        /// Force Gradle build mode (also auto-enabled for .aar, .androidlib, EDM4U, google-services.json, or Gradle templates).
        #[arg(long)]
        gradle: bool,
        /// Build a signed Android App Bundle (.aab) via Gradle (also auto-detected from `--out *.aab`).
        #[arg(long)]
        aab: bool,
        /// Discover and run Editor build callbacks (`IPreprocessBuildWithReport`, `IPostGenerateGradleAndroidProject`, `IPostprocessBuildWithReport`). Auto-enabled when Editor scripts implement them.
        #[arg(long, conflicts_with = "no_build_callbacks")]
        run_build_callbacks: bool,
        /// Disable Editor build callbacks even if Editor scripts implement them.
        #[arg(long)]
        no_build_callbacks: bool,
        /// GPU texture compression format for packed Android textures (`etc2`, `astc`, or `none`).
        #[arg(long, default_value = "etc2")]
        texture_compression: String,
        /// Keystore file for signing (auto-generates a debug keystore if omitted).
        #[arg(long)]
        keystore: Option<PathBuf>,
        /// Keystore password.
        #[arg(long)]
        keystore_pass: Option<String>,
        /// Key alias inside the keystore.
        #[arg(long)]
        key_alias: Option<String>,
        /// Key password.
        #[arg(long)]
        key_pass: Option<String>,
        /// Execute a static C# Editor method (`Namespace.Type.Method`) with `BuildPipeline.BuildPlayer` wired to Unbound's builders.
        #[arg(
            long = "execute-method",
            visible_alias = "executeMethod",
            value_name = "CLASS.METHOD"
        )]
        execute_method: Option<String>,
        /// Skip invoking registered `BuildPlayerWindow` custom build handlers.
        #[arg(long)]
        no_build_player_handler: bool,
        /// Additional Unity-style arguments forwarded verbatim to `Environment.GetCommandLineArgs()` (after `--`).
        #[arg(last = true)]
        unity_args: Vec<String>,
    },
    /// Build a standalone iOS Xcode project, `.app` bundle, and optional `.ipa` directly from the
    /// Unity project (or export a portable Xcode project on Linux/Windows/macOS with `--export-xcode`).
    Ios {
        /// The Unity project directory.
        #[arg(long, short, default_value = ".")]
        project: PathBuf,
        /// Output directory (or `.ipa` path when packaging an archive on macOS).
        #[arg(long, short)]
        out: Option<PathBuf>,
        /// Target Apple Silicon iOS Simulator (`iphonesimulator`, `aarch64-apple-ios-sim`).
        #[arg(long, conflicts_with = "device")]
        simulator: bool,
        /// Target physical iOS arm64 devices (`iphoneos`, `aarch64-apple-ios`).
        #[arg(long)]
        device: bool,
        /// Package the built `.app` into a `Payload/<App>.app` `.ipa` archive (macOS only).
        #[arg(long)]
        ipa: bool,
        /// Size-optimized release build (default when `--debug` is not given).
        #[arg(long, conflicts_with = "debug")]
        release: bool,
        /// Unstripped debug build.
        #[arg(long)]
        debug: bool,
        /// Override iOS bundle identifier (`CFBundleIdentifier`).
        #[arg(long)]
        bundle_id: Option<String>,
        /// Override minimum iOS deployment target (default: PlayerSettings or 15.0).
        #[arg(long)]
        deployment_target: Option<String>,
        /// Apple Developer Team ID for code signing (`DEVELOPMENT_TEAM`).
        #[arg(long)]
        team_id: Option<String>,
        /// Skip managed C# script compilation (packs scenes, assets, and plugins only).
        #[arg(long)]
        skip_scripts: bool,
        /// Export a portable, ready-to-build Xcode project on any host OS (Linux, Windows, or macOS) without requiring Xcode locally.
        #[arg(long, visible_aliases = ["xcode-only", "project-only"])]
        export_xcode: bool,
        /// Materialize native iOS static libraries inside an exported Xcode project directory on macOS.
        #[arg(long, value_name = "XCODE_DIR", conflicts_with = "export_xcode")]
        build_exported_libs: Option<PathBuf>,
        /// Generate the Xcode project and Podfile without invoking `xcodebuild`.
        #[arg(long)]
        no_xcodebuild: bool,
        /// Run `pod install` when a `Podfile` is present (also auto-detected on macOS when `pod` is installed).
        #[arg(long, conflicts_with = "no_pod_install")]
        pod_install: bool,
        /// Skip running `pod install` even when a `Podfile` and `pod` CLI are present.
        #[arg(long, conflicts_with = "pod_install")]
        no_pod_install: bool,
        /// Discover and run Editor iOS build callbacks (`IPreprocessBuildWithReport`, `IPostprocessBuildWithReport`, `[PostProcessBuild]`).
        #[arg(long, conflicts_with = "no_build_callbacks")]
        run_build_callbacks: bool,
        /// Disable Editor iOS build callbacks even if Editor scripts implement them.
        #[arg(long)]
        no_build_callbacks: bool,
        /// Execute a static C# Editor method (`Namespace.Type.Method`) with `BuildPipeline.BuildPlayer` wired to Unbound's builders.
        #[arg(
            long = "execute-method",
            visible_alias = "executeMethod",
            value_name = "CLASS.METHOD"
        )]
        execute_method: Option<String>,
        /// Skip invoking registered `BuildPlayerWindow` custom build handlers.
        #[arg(long)]
        no_build_player_handler: bool,
        /// Additional Unity-style arguments forwarded verbatim to `Environment.GetCommandLineArgs()` (after `--`).
        #[arg(last = true)]
        unity_args: Vec<String>,
    },
}

fn validate_run_flags(
    headless: Option<u32>,
    screenshot: Option<&std::path::Path>,
    snapshots: &[String],
) -> anyhow::Result<()> {
    if headless.is_some() {
        if screenshot.is_some() {
            anyhow::bail!(
                "--screenshot needs a window; it cannot be used with --headless (use --frames N --screenshot PATH instead)"
            );
        }
        if !snapshots.is_empty() {
            anyhow::bail!("--snapshot needs a window; it cannot be used with --headless");
        }
    }
    Ok(())
}

/// Ends the process after a game ran, without the C library's exit handlers: NVIDIA's driver
/// crashes in its own (status 139) while its threads still hold the device the renderer
/// leaves to the operating system. Output is flushed first.
fn exit_after(result: anyhow::Result<()>) -> anyhow::Result<()> {
    use std::io::Write;
    let code = match &result {
        Ok(()) => 0,
        Err(e) => {
            eprintln!("Error: {e:?}");
            1
        }
    };
    let _ = std::io::stdout().flush();
    let _ = std::io::stderr().flush();
    #[cfg(unix)]
    unsafe {
        libc::_exit(code)
    }
    // The error is reported above; returning it would print it a second time.
    #[cfg(not(unix))]
    {
        drop(result);
        std::process::exit(code)
    }
}

/// Normalizes Unity batchmode single-dash flags (`-executeMethod`, `-projectPath`, `-buildTarget`,
/// `-batchmode`, `-quit`, `-nographics`) before clap parses arguments, preserving any trailing
/// custom flags after `--` (or in top-level Unity batchmode form) for
/// `Environment.GetCommandLineArgs()`.
fn normalize_cli_args<I, S>(args: I) -> Vec<std::ffi::OsString>
where
    I: IntoIterator<Item = S>,
    S: Into<std::ffi::OsString>,
{
    let raw: Vec<std::ffi::OsString> = args.into_iter().map(Into::into).collect();
    if raw.len() <= 1 {
        return raw;
    }

    const SUBCOMMANDS: &[&str] = &[
        "crunch-blocks",
        "info",
        "graph",
        "run",
        "edit",
        "compile",
        "shaders",
        "test",
        "doctor",
        "dump",
        "api-gaps",
        "api-check",
        "api-defaults",
        "gen-stubs",
        "build",
        "help",
    ];

    // Scan past program name & global options to see whether a known subcommand is present.
    let mut i = 1;
    let mut global_args: Vec<std::ffi::OsString> = Vec::new();
    let mut subcommand_idx: Option<usize> = None;
    while i < raw.len() {
        let s = raw[i].to_string_lossy();
        if s == "--" {
            break;
        }
        if matches!(
            s.as_ref(),
            "--unity"
                | "--packages"
                | "--project-data"
                | "--package-provider"
                | "--package-override"
                | "--unbound-packages"
        ) {
            global_args.push(raw[i].clone());
            if let Some(val) = raw.get(i + 1) {
                global_args.push(val.clone());
                i += 2;
                continue;
            }
            i += 1;
            continue;
        }
        if s.starts_with("--unity=")
            || s.starts_with("--packages=")
            || s.starts_with("--project-data=")
            || s.starts_with("--package-provider=")
            || s.starts_with("--package-override=")
            || s.starts_with("--unbound-packages=")
        {
            global_args.push(raw[i].clone());
            i += 1;
            continue;
        }
        if SUBCOMMANDS.contains(&s.as_ref()) {
            subcommand_idx = Some(i);
            break;
        }
        break;
    }

    // Case 1: Top-level Unity batchmode syntax (`unbound -batchmode -projectPath ... -executeMethod ...`).
    if subcommand_idx.is_none() {
        let rest = &raw[i..];
        let has_execute_method = rest.iter().any(|a| {
            let s = a.to_string_lossy();
            s.eq_ignore_ascii_case("-executeMethod")
                || s == "--execute-method"
                || s == "--executeMethod"
        });
        if has_execute_method {
            let mut out = vec![raw[0].clone()];
            out.extend(global_args);
            out.push("build".into());
            let mut forwarded: Vec<std::ffi::OsString> = Vec::new();
            let mut j = 0;
            while j < rest.len() {
                let s = rest[j].to_string_lossy();
                if s == "--" {
                    forwarded.extend(rest[j + 1..].iter().cloned());
                    break;
                }
                if s.eq_ignore_ascii_case("-executeMethod")
                    || s == "--execute-method"
                    || s == "--executeMethod"
                {
                    out.push("--execute-method".into());
                    forwarded.push("-executeMethod".into());
                    if let Some(v) = rest.get(j + 1) {
                        out.push(v.clone());
                        forwarded.push(v.clone());
                        j += 2;
                        continue;
                    }
                } else if s.eq_ignore_ascii_case("-projectPath") || s == "--project" || s == "-p" {
                    out.push("--project".into());
                    forwarded.push("-projectPath".into());
                    if let Some(v) = rest.get(j + 1) {
                        out.push(v.clone());
                        forwarded.push(v.clone());
                        j += 2;
                        continue;
                    }
                } else if s.eq_ignore_ascii_case("-buildTarget") || s == "--target" {
                    out.push("--target".into());
                    forwarded.push("-buildTarget".into());
                    if let Some(v) = rest.get(j + 1) {
                        out.push(v.clone());
                        forwarded.push(v.clone());
                        j += 2;
                        continue;
                    }
                } else if s == "--export-xcode" || s == "--xcode-only" || s == "--project-only" {
                    out.push(rest[j].clone());
                } else if s == "--out" || s == "-o" {
                    out.push("--out".into());
                    if let Some(v) = rest.get(j + 1) {
                        out.push(v.clone());
                        j += 2;
                        continue;
                    }
                } else {
                    forwarded.push(rest[j].clone());
                }
                j += 1;
            }
            if !forwarded.is_empty() {
                out.push("--".into());
                out.extend(forwarded);
            }
            return out;
        }
        return raw;
    }

    // Case 2: Inside `unbound build ...`, rewrite Unity single-dash aliases before `--`.
    let sub_idx = subcommand_idx.unwrap();
    if raw[sub_idx].to_string_lossy() != "build" {
        return raw;
    }

    let mut out = raw[..=sub_idx].to_vec();
    let mut extra_unity: Vec<std::ffi::OsString> = Vec::new();
    let mut explicit_tail: Vec<std::ffi::OsString> = Vec::new();
    let mut saw_double_dash = false;
    let mut j = sub_idx + 1;
    while j < raw.len() {
        let s = raw[j].to_string_lossy();
        if s == "--" {
            saw_double_dash = true;
            explicit_tail.extend(raw[j + 1..].iter().cloned());
            break;
        }
        if s.eq_ignore_ascii_case("-executeMethod") {
            out.push("--execute-method".into());
        } else if s.eq_ignore_ascii_case("-projectPath") {
            out.push("--project".into());
        } else if s.eq_ignore_ascii_case("-buildTarget") {
            out.push("--target".into());
        } else if s.eq_ignore_ascii_case("-batchmode")
            || s.eq_ignore_ascii_case("-quit")
            || s.eq_ignore_ascii_case("-nographics")
        {
            extra_unity.push(raw[j].clone());
        } else {
            out.push(raw[j].clone());
        }
        j += 1;
    }
    if saw_double_dash || !extra_unity.is_empty() {
        out.push("--".into());
        out.extend(extra_unity);
        out.extend(explicit_tail);
    }
    out
}

fn main() -> anyhow::Result<()> {
    commands::remember_start_directory();
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_env("UNBOUND_LOG")
                .unwrap_or_else(|_| "info".into()),
        )
        .with_writer(std::io::stderr)
        .init();
    let cli = Cli::parse_from(normalize_cli_args(std::env::args_os()));
    // Before any thread starts: the project is opened again in-process (by the runtime), and
    // reads these.
    unbound_runtime::stage_profile::set_log_sink(|line| tracing::info!("{line}"));
    if unbound_runtime::stage_profile::enable_from_host(cli.stage_profile) {
        if cli.stage_profile {
            unsafe { std::env::set_var(unbound_runtime::stage_profile::ENV_VAR, "1") };
        }
        unbound_runtime::stage_profile::emit_process_entry();
    }
    if let Some(unity) = &cli.unity {
        unsafe { std::env::set_var("UNBOUND_UNITY", unity) };
    }
    if let Some(data) = &cli.project_data {
        unsafe { std::env::set_var(unbound_project::PROJECT_DATA_VARIABLE, data) };
    }
    if !cli.packages.is_empty() {
        let mut dirs: Vec<PathBuf> = cli.packages.clone();
        if let Some(existing) = std::env::var_os("UNBOUND_PACKAGES") {
            dirs.extend(std::env::split_paths(&existing));
        }
        let joined = std::env::join_paths(dirs)?;
        unsafe { std::env::set_var("UNBOUND_PACKAGES", joined) };
    }
    if let Some(provider_raw) = &cli.package_provider {
        let parsed = unbound_project::PackageProvider::parse(provider_raw)?;
        unsafe {
            std::env::set_var(
                unbound_project::packages::ENV_PACKAGE_PROVIDER,
                parsed.as_str(),
            )
        };
    }
    if !cli.package_overrides.is_empty() {
        let mut merged = match std::env::var(unbound_project::packages::ENV_PACKAGE_OVERRIDES) {
            Ok(existing) if !existing.trim().is_empty() => {
                unbound_project::PackagePolicy::parse_overrides_list(&existing)?
            }
            _ => std::collections::BTreeMap::new(),
        };
        for spec in &cli.package_overrides {
            let (pkg, prov) = unbound_project::PackagePolicy::parse_override(spec)?;
            merged.insert(pkg, prov);
        }
        unsafe {
            std::env::set_var(
                unbound_project::packages::ENV_PACKAGE_OVERRIDES,
                unbound_project::PackagePolicy::format_overrides_list(&merged),
            )
        };
    }
    if !cli.unbound_packages.is_empty() {
        let mut dirs: Vec<PathBuf> = cli.unbound_packages.clone();
        if let Some(existing) = std::env::var_os(unbound_project::packages::ENV_UNBOUND_PACKAGES) {
            dirs.extend(std::env::split_paths(&existing));
        }
        let joined = std::env::join_paths(dirs)?;
        unsafe { std::env::set_var(unbound_project::packages::ENV_UNBOUND_PACKAGES, joined) };
    }
    // A virtual player this process's launch guard started: its output into its own project data.
    if let Some(Command::Run { project, .. }) = &cli.command {
        editor_launch::player_output(&project.project);
    }
    let Some(command) = cli.command else {
        return commands::launch_hub(None, None, None);
    };
    match command {
        Command::CrunchBlocks { input, output } => {
            let image = unbound_assets::texture::crunch::transcode(&std::fs::read(input)?)?;
            let data: Vec<u8> = image.blocks.mips.iter().flatten().copied().collect();
            std::fs::write(output, data)?;
            println!(
                "{}",
                serde_json::json!({"format": image.format.unity_format(), "width":image.width,
                "height":image.height,"mips":image.blocks.mips.len()})
            );
            Ok(())
        }
        Command::Info { project } => commands::info(&project),
        Command::Shaders { project, builtin } => commands::shaders(&project, builtin),
        Command::Graph {
            project,
            json,
            compare_bee,
        } => commands::graph(&project, json, compare_bee.as_deref()),
        Command::Compile {
            project,
            editor_assemblies,
            repeat,
        } => commands::compile(&project, editor_assemblies, repeat),
        Command::Run {
            project,
            scene,
            headless,
            size,
            simulate_touch,
            player_prefs,
            persistent_data_path,
            screenshot,
            frames,
            snapshots,
            fixed_fps,
            watch,
            no_watch,
            taps,
            typing,
            moves,
            presses,
            releases,
            keys,
            scrolls,
            motions,
            focus,
            remote,
            remote_transport,
            force_vulkan,
            force_glcore,
            force_gfx_mt,
            virtual_players,
            editor_args,
        } => {
            validate_run_flags(headless, screenshot.as_deref(), &snapshots)?;
            exit_after(commands::run(
                &project,
                commands::RunArgs {
                    scene,
                    headless,
                    size,
                    simulate_touch,
                    player_prefs,
                    persistent_data_path,
                    screenshot,
                    frames,
                    snapshots,
                    fixed_fps,
                    watch: if no_watch {
                        false
                    } else {
                        watch || headless.is_none()
                    },
                    taps,
                    typing,
                    moves,
                    presses,
                    releases,
                    keys,
                    scrolls,
                    motions,
                    focus,
                    remote,
                    remote_transport,
                    forced_device: if force_vulkan {
                        Some(unbound_compat::GraphicsDevice::Vulkan)
                    } else if force_glcore {
                        Some(unbound_compat::GraphicsDevice::OpenGLCore)
                    } else {
                        None
                    },
                    force_gfx_mt,
                    virtual_players,
                    editor_args,
                },
            ))
        }
        Command::Edit {
            project,
            scene,
            size,
            headless,
            mcp_stdio,
            mcp_http,
            mcp_auth_token,
            mcp_tools,
            watch: _,
            no_watch,
            fixed_fps,
            player_prefs,
            persistent_data_path,
            force_vulkan,
            force_glcore,
            force_gfx_mt,
            hub,
            theme,
            screenshot,
            frames,
            play_mode_ram_cache,
            no_prewarm,
        } => exit_after(commands::edit(
            &project,
            commands::EditArgs {
                scene,
                size,
                headless,
                mcp_stdio,
                mcp_http,
                mcp_auth_token,
                mcp_tools,
                watch: !no_watch,
                fixed_fps,
                player_prefs,
                persistent_data_path,
                forced_device: if force_vulkan {
                    Some(unbound_compat::GraphicsDevice::Vulkan)
                } else if force_glcore {
                    Some(unbound_compat::GraphicsDevice::OpenGLCore)
                } else {
                    None
                },
                force_gfx_mt,
                hub,
                theme,
                screenshot,
                frames,
                play_mode_ram_cache,
                no_prewarm,
            },
        )),
        Command::Prewarm {
            project_pos,
            project,
            target,
            no_prewarm,
            no_atlases,
            jobs,
            json,
        } => {
            let project_dir = project_pos
                .or(project)
                .unwrap_or_else(|| PathBuf::from("."));
            let resolved_target = resolve_project_target(&project_dir, target.as_deref());
            commands::prewarm(commands::PrewarmArgs {
                project: project_dir,
                target: resolved_target,
                no_prewarm,
                no_atlases,
                jobs,
                json,
            })
        }
        Command::Facades { project } => commands::facades(&project),
        Command::GenStubs { project } => commands::gen_stubs(&project),
        Command::ApiCheck { project, json } => commands::api_check(&project, json),
        Command::ApiDefaults { project } => commands::api_defaults(&project),
        Command::Doctor {
            project,
            all,
            json,
            check_unbound_ready,
        } => doctor::doctor(&project, all, json, check_unbound_ready),
        Command::ApiGaps { project, top, json } => commands::api_gaps(&project, top, json),
        Command::Dump { file } => commands::dump(&file),
        Command::Test {
            project,
            platform,
            results,
            filter,
            category,
            assembly_names,
            graphics,
            unity_args,
        } => commands::test(
            &project,
            commands::TestArgs {
                platform,
                results,
                filter,
                category,
                assembly_names,
                graphics,
                unity_args,
            },
        ),
        Command::Build {
            subcommand,
            target,
            list_targets,
            json,
            project,
            out,
            release,
            development,
            debug,
            bundle_id,
            product_name,
            min_macos_version,
            playback_engine,
            scenes,
            skip_scripts,
            export_xcode,
            execute_method,
            no_build_player_handler,
            unity_args,
        } => {
            if list_targets {
                let host_os = unbound_build::targets::current_host_os();
                let targets = unbound_build::targets::list_available_build_targets(host_os);
                if json {
                    println!(
                        "{}",
                        serde_json::to_string_pretty(&serde_json::json!({
                            "hostOs": host_os,
                            "targets": targets,
                        }))?
                    );
                } else {
                    println!("Host OS: {host_os}");
                    for t in &targets {
                        let status = if t.available {
                            "available"
                        } else {
                            "unavailable"
                        };
                        match &t.unavailable_reason {
                            Some(reason) => println!(
                                "  {:9} [{:7}] {:9} ({status}: {reason})",
                                t.target, t.kind, t.artifact_kind
                            ),
                            None => println!(
                                "  {:9} [{:7}] {:9} ({status})",
                                t.target, t.kind, t.artifact_kind
                            ),
                        }
                    }
                }
                return Ok(());
            }

            if let Some(sub) = subcommand {
                if let Some(ref flag_target) = target {
                    anyhow::bail!(
                        "cannot combine build target subcommand with `--target {flag_target}`; use either `unbound build <target> ...` or `unbound build --target <target> ...`"
                    );
                }
                match sub {
                    BuildCommand::Macos(a) => {
                        let dev = a.development || a.debug;
                        let is_release = if dev { false } else { a.release || !dev };
                        if let Some(method) = a.execute_method {
                            let report = unbound_build::execute_method::run_execute_method(
                                &unbound_build::execute_method::ExecuteMethodArgs {
                                    project: a.project,
                                    method,
                                    target: Some("macos".into()),
                                    unity_args: a.unity_args,
                                    overrides:
                                        unbound_build::execute_method::BuildContextOverrides {
                                            default_out: a.out,
                                            release: Some(is_release),
                                            bundle_id: a.bundle_id,
                                            product_name: a.product_name,
                                            min_macos_version: a.min_macos_version,
                                            playback_engine_dir: a.playback_engine,
                                            skip_scripts: a.skip_scripts,
                                            run_build_callbacks: a.run_build_callbacks,
                                            no_build_callbacks: a.no_build_callbacks,
                                            ..Default::default()
                                        },
                                },
                            )?;
                            if report.last_build_succeeded
                                && let Some(path) = report.last_output_path
                            {
                                let resolved = std::fs::canonicalize(&path).unwrap_or(path);
                                println!("Artifact: {}", resolved.display());
                            }
                            return Ok(());
                        }
                        let out = a.out.ok_or_else(|| {
                            anyhow::anyhow!(
                                "missing required output path `--out <PATH>` for `unbound build macos`"
                            )
                        })?;
                        let _ = unbound_build::build_desktop::build_desktop(
                            &unbound_build::build_desktop::DesktopBuildArgs {
                                target: unbound_build::build_desktop::DesktopTarget::Macos,
                                project: a.project,
                                out,
                                release: is_release,
                                development: dev,
                                bundle_id: a.bundle_id,
                                product_name: a.product_name,
                                min_macos_version: a.min_macos_version,
                                playback_engine_dir: a.playback_engine,
                                scenes: a.scenes,
                                skip_scripts: a.skip_scripts,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler: a.no_build_player_handler,
                                run_build_callbacks: a.run_build_callbacks,
                                no_build_callbacks: a.no_build_callbacks,
                            },
                        )?;
                        Ok(())
                    }
                    BuildCommand::Linux(a) => {
                        let dev = a.development || a.debug;
                        let is_release = if dev { false } else { a.release || !dev };
                        if let Some(method) = a.execute_method {
                            let report = unbound_build::execute_method::run_execute_method(
                                &unbound_build::execute_method::ExecuteMethodArgs {
                                    project: a.project,
                                    method,
                                    target: Some("linux".into()),
                                    unity_args: a.unity_args,
                                    overrides:
                                        unbound_build::execute_method::BuildContextOverrides {
                                            default_out: a.out,
                                            release: Some(is_release),
                                            bundle_id: a.bundle_id,
                                            product_name: a.product_name,
                                            min_macos_version: a.min_macos_version,
                                            playback_engine_dir: a.playback_engine,
                                            skip_scripts: a.skip_scripts,
                                            run_build_callbacks: a.run_build_callbacks,
                                            no_build_callbacks: a.no_build_callbacks,
                                            ..Default::default()
                                        },
                                },
                            )?;
                            if report.last_build_succeeded
                                && let Some(path) = report.last_output_path
                            {
                                let resolved = std::fs::canonicalize(&path).unwrap_or(path);
                                println!("Artifact: {}", resolved.display());
                            }
                            return Ok(());
                        }
                        let out = a.out.ok_or_else(|| {
                            anyhow::anyhow!(
                                "missing required output path `--out <PATH>` for `unbound build linux`"
                            )
                        })?;
                        let _ = unbound_build::build_desktop::build_desktop(
                            &unbound_build::build_desktop::DesktopBuildArgs {
                                target: unbound_build::build_desktop::DesktopTarget::Linux,
                                project: a.project,
                                out,
                                release: is_release,
                                development: dev,
                                bundle_id: a.bundle_id,
                                product_name: a.product_name,
                                min_macos_version: a.min_macos_version,
                                playback_engine_dir: a.playback_engine,
                                scenes: a.scenes,
                                skip_scripts: a.skip_scripts,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler: a.no_build_player_handler,
                                run_build_callbacks: a.run_build_callbacks,
                                no_build_callbacks: a.no_build_callbacks,
                            },
                        )?;
                        Ok(())
                    }
                    BuildCommand::Windows(a) => {
                        let dev = a.development || a.debug;
                        let is_release = if dev { false } else { a.release || !dev };
                        if let Some(method) = a.execute_method {
                            let report = unbound_build::execute_method::run_execute_method(
                                &unbound_build::execute_method::ExecuteMethodArgs {
                                    project: a.project,
                                    method,
                                    target: Some("windows".into()),
                                    unity_args: a.unity_args,
                                    overrides:
                                        unbound_build::execute_method::BuildContextOverrides {
                                            default_out: a.out,
                                            release: Some(is_release),
                                            bundle_id: a.bundle_id,
                                            product_name: a.product_name,
                                            min_macos_version: a.min_macos_version,
                                            playback_engine_dir: a.playback_engine,
                                            skip_scripts: a.skip_scripts,
                                            run_build_callbacks: a.run_build_callbacks,
                                            no_build_callbacks: a.no_build_callbacks,
                                            ..Default::default()
                                        },
                                },
                            )?;
                            if report.last_build_succeeded
                                && let Some(path) = report.last_output_path
                            {
                                let resolved = std::fs::canonicalize(&path).unwrap_or(path);
                                println!("Artifact: {}", resolved.display());
                            }
                            return Ok(());
                        }
                        let out = a.out.ok_or_else(|| {
                            anyhow::anyhow!(
                                "missing required output path `--out <PATH>` for `unbound build windows`"
                            )
                        })?;
                        let _ = unbound_build::build_desktop::build_desktop(
                            &unbound_build::build_desktop::DesktopBuildArgs {
                                target: unbound_build::build_desktop::DesktopTarget::Windows,
                                project: a.project,
                                out,
                                release: is_release,
                                development: dev,
                                bundle_id: a.bundle_id,
                                product_name: a.product_name,
                                min_macos_version: a.min_macos_version,
                                playback_engine_dir: a.playback_engine,
                                scenes: a.scenes,
                                skip_scripts: a.skip_scripts,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler: a.no_build_player_handler,
                                run_build_callbacks: a.run_build_callbacks,
                                no_build_callbacks: a.no_build_callbacks,
                            },
                        )?;
                        Ok(())
                    }
                    BuildCommand::Android {
                        project,
                        out,
                        abis,
                        release,
                        debug,
                        min_sdk,
                        target_sdk,
                        package_name,
                        skip_scripts,
                        export_gradle,
                        gradle,
                        aab,
                        run_build_callbacks,
                        no_build_callbacks,
                        texture_compression,
                        keystore,
                        keystore_pass,
                        key_alias,
                        key_pass,
                        execute_method,
                        no_build_player_handler,
                        unity_args,
                    } => {
                        let is_release = if debug { false } else { release || !debug };
                        if let Some(method) = execute_method {
                            let report = unbound_build::execute_method::run_execute_method(
                                &unbound_build::execute_method::ExecuteMethodArgs {
                                    project,
                                    method,
                                    target: Some("android".into()),
                                    unity_args,
                                    overrides:
                                        unbound_build::execute_method::BuildContextOverrides {
                                            default_out: out,
                                            release: Some(is_release),
                                            bundle_id: package_name,
                                            skip_scripts,
                                            no_build_callbacks,
                                            run_build_callbacks,
                                            abis,
                                            min_sdk,
                                            target_sdk,
                                            export_gradle,
                                            gradle,
                                            aab,
                                            texture_compression: Some(texture_compression),
                                            keystore,
                                            keystore_pass,
                                            key_alias,
                                            key_pass,
                                            ..Default::default()
                                        },
                                },
                            )?;
                            if report.last_build_succeeded
                                && let Some(path) = report.last_output_path
                            {
                                let resolved = std::fs::canonicalize(&path).unwrap_or(path);
                                println!("Artifact: {}", resolved.display());
                            }
                            return Ok(());
                        }
                        let out = out.ok_or_else(|| {
                            anyhow::anyhow!(
                                "missing required output path `--out <PATH>` for `unbound build android`"
                            )
                        })?;
                        let artifact = out.clone();
                        unbound_build::build_android::build_android(
                            &unbound_build::build_android::AndroidBuildArgs {
                                project,
                                out,
                                abis,
                                release: is_release,
                                min_sdk,
                                target_sdk,
                                package_name,
                                skip_scripts,
                                export_gradle,
                                gradle,
                                aab,
                                run_build_callbacks,
                                no_build_callbacks,
                                texture_compression,
                                keystore,
                                keystore_pass,
                                key_alias,
                                key_pass,
                                scenes: Vec::new(),
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                            },
                        )?;
                        let resolved = std::fs::canonicalize(&artifact).unwrap_or(artifact);
                        println!("Artifact: {}", resolved.display());
                        Ok(())
                    }
                    BuildCommand::Ios {
                        project,
                        out,
                        simulator,
                        device,
                        ipa,
                        release,
                        debug,
                        bundle_id,
                        deployment_target,
                        team_id,
                        skip_scripts,
                        export_xcode,
                        build_exported_libs,
                        no_xcodebuild,
                        pod_install,
                        no_pod_install,
                        run_build_callbacks,
                        no_build_callbacks,
                        execute_method,
                        no_build_player_handler,
                        unity_args,
                    } => {
                        if let Some(xcode_dir) = build_exported_libs {
                            unbound_build::build_ios::build_exported_ios_libs(
                                &unbound_build::build_ios::IosExportedLibsArgs {
                                    xcode_dir,
                                    simulator,
                                    device,
                                    release: if debug {
                                        Some(false)
                                    } else if release {
                                        Some(true)
                                    } else {
                                        None
                                    },
                                },
                            )?;
                            return Ok(());
                        }
                        let is_release = if debug { false } else { release || !debug };
                        if let Some(method) = execute_method {
                            let report = unbound_build::execute_method::run_execute_method(
                                &unbound_build::execute_method::ExecuteMethodArgs {
                                    project,
                                    method,
                                    target: Some(
                                        if export_xcode {
                                            "ios-xcode"
                                        } else if simulator {
                                            "ios-sim"
                                        } else {
                                            "ios"
                                        }
                                        .into(),
                                    ),
                                    unity_args,
                                    overrides:
                                        unbound_build::execute_method::BuildContextOverrides {
                                            default_out: out,
                                            release: Some(is_release),
                                            bundle_id,
                                            skip_scripts,
                                            no_build_callbacks,
                                            run_build_callbacks,
                                            simulator,
                                            device,
                                            ipa,
                                            deployment_target,
                                            team_id,
                                            export_xcode,
                                            no_xcodebuild,
                                            pod_install,
                                            no_pod_install,
                                            ..Default::default()
                                        },
                                },
                            )?;
                            if report.last_build_succeeded
                                && let Some(path) = report.last_output_path
                            {
                                let resolved = std::fs::canonicalize(&path).unwrap_or(path);
                                println!("Artifact: {}", resolved.display());
                            }
                            return Ok(());
                        }
                        let out = out.ok_or_else(|| {
                            anyhow::anyhow!(
                                "missing required output path `--out <PATH>` for `unbound build ios`"
                            )
                        })?;
                        let artifact = out.clone();
                        unbound_build::build_ios::build_ios(
                            &unbound_build::build_ios::IosBuildArgs {
                                project,
                                out,
                                simulator,
                                device,
                                ipa,
                                release: is_release,
                                bundle_id,
                                deployment_target,
                                team_id,
                                skip_scripts,
                                export_xcode,
                                no_xcodebuild,
                                pod_install,
                                no_pod_install,
                                run_build_callbacks,
                                no_build_callbacks,
                                scenes: Vec::new(),
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                            },
                        )?;
                        let resolved = std::fs::canonicalize(&artifact).unwrap_or(artifact);
                        println!("Artifact: {}", resolved.display());
                        Ok(())
                    }
                }
            } else if let Some(method) = execute_method {
                let dev = development || debug;
                let is_release = if dev { false } else { release || !dev };
                let is_ios_sim = target
                    .as_deref()
                    .is_some_and(|t| t.eq_ignore_ascii_case("ios-sim"));
                let is_ios_export = export_xcode
                    || target
                        .as_deref()
                        .is_some_and(|t| t.eq_ignore_ascii_case("ios-xcode"));
                let report = unbound_build::execute_method::run_execute_method(
                    &unbound_build::execute_method::ExecuteMethodArgs {
                        project,
                        method,
                        target,
                        unity_args,
                        overrides: unbound_build::execute_method::BuildContextOverrides {
                            default_out: out,
                            release: Some(is_release),
                            bundle_id,
                            product_name,
                            min_macos_version,
                            playback_engine_dir: playback_engine,
                            skip_scripts,
                            simulator: is_ios_sim,
                            device: !is_ios_sim,
                            export_xcode: is_ios_export,
                            ..Default::default()
                        },
                    },
                )?;
                if report.last_build_succeeded
                    && let Some(path) = report.last_output_path
                {
                    let resolved = std::fs::canonicalize(&path).unwrap_or(path);
                    println!("Artifact: {}", resolved.display());
                }
                Ok(())
            } else if let Some(target_raw) = target {
                let target_id = unbound_build::targets::BuildTargetId::parse(&target_raw)?;
                let out = out.ok_or_else(|| {
                    anyhow::anyhow!(
                        "missing required output path `--out <PATH>` for `unbound build --target {}`",
                        target_id.as_str()
                    )
                })?;
                let dev = development || debug;
                let is_release = if dev { false } else { release || !dev };
                if export_xcode
                    && !matches!(
                        target_id,
                        unbound_build::targets::BuildTargetId::Ios
                            | unbound_build::targets::BuildTargetId::IosSim
                            | unbound_build::targets::BuildTargetId::IosXcode
                    )
                {
                    anyhow::bail!(
                        "`--export-xcode` is only valid for iOS targets (`ios`, `ios-sim`, `ios-xcode`), not `{}`",
                        target_id.as_str()
                    );
                }
                match target_id {
                    unbound_build::targets::BuildTargetId::Macos => {
                        let _ = unbound_build::build_desktop::build_desktop(
                            &unbound_build::build_desktop::DesktopBuildArgs {
                                target: unbound_build::build_desktop::DesktopTarget::Macos,
                                project,
                                out,
                                release: is_release,
                                development: dev,
                                bundle_id,
                                product_name,
                                min_macos_version,
                                playback_engine_dir: playback_engine,
                                scenes,
                                skip_scripts,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                                run_build_callbacks: false,
                                no_build_callbacks: false,
                            },
                        )?;
                        Ok(())
                    }
                    unbound_build::targets::BuildTargetId::Linux => {
                        let _ = unbound_build::build_desktop::build_desktop(
                            &unbound_build::build_desktop::DesktopBuildArgs {
                                target: unbound_build::build_desktop::DesktopTarget::Linux,
                                project,
                                out,
                                release: is_release,
                                development: dev,
                                bundle_id,
                                product_name,
                                min_macos_version,
                                playback_engine_dir: playback_engine,
                                scenes,
                                skip_scripts,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                                run_build_callbacks: false,
                                no_build_callbacks: false,
                            },
                        )?;
                        Ok(())
                    }
                    unbound_build::targets::BuildTargetId::Windows => {
                        let _ = unbound_build::build_desktop::build_desktop(
                            &unbound_build::build_desktop::DesktopBuildArgs {
                                target: unbound_build::build_desktop::DesktopTarget::Windows,
                                project,
                                out,
                                release: is_release,
                                development: dev,
                                bundle_id,
                                product_name,
                                min_macos_version,
                                playback_engine_dir: playback_engine,
                                scenes,
                                skip_scripts,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                                run_build_callbacks: false,
                                no_build_callbacks: false,
                            },
                        )?;
                        Ok(())
                    }
                    unbound_build::targets::BuildTargetId::Android => {
                        let artifact = out.clone();
                        unbound_build::build_android::build_android(
                            &unbound_build::build_android::AndroidBuildArgs {
                                project,
                                out,
                                abis: vec!["arm64-v8a".into()],
                                release: is_release,
                                min_sdk: None,
                                target_sdk: None,
                                package_name: bundle_id,
                                skip_scripts,
                                export_gradle: None,
                                gradle: false,
                                aab: false,
                                run_build_callbacks: false,
                                no_build_callbacks: false,
                                texture_compression: "etc2".into(),
                                keystore: None,
                                keystore_pass: None,
                                key_alias: None,
                                key_pass: None,
                                scenes,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                            },
                        )?;
                        let resolved = std::fs::canonicalize(&artifact).unwrap_or(artifact);
                        println!("Artifact: {}", resolved.display());
                        Ok(())
                    }
                    unbound_build::targets::BuildTargetId::Ios
                    | unbound_build::targets::BuildTargetId::IosSim
                    | unbound_build::targets::BuildTargetId::IosXcode => {
                        let is_sim = target_id == unbound_build::targets::BuildTargetId::IosSim;
                        let is_export = export_xcode
                            || target_id == unbound_build::targets::BuildTargetId::IosXcode;
                        let artifact = out.clone();
                        unbound_build::build_ios::build_ios(
                            &unbound_build::build_ios::IosBuildArgs {
                                project,
                                out,
                                simulator: is_sim,
                                device: !is_sim,
                                ipa: !is_sim && !is_export,
                                release: is_release,
                                bundle_id,
                                deployment_target: None,
                                team_id: None,
                                skip_scripts,
                                export_xcode: is_export,
                                no_xcodebuild: false,
                                pod_install: false,
                                no_pod_install: false,
                                run_build_callbacks: false,
                                no_build_callbacks: false,
                                scenes,
                                extra_scripting_defines: Vec::new(),
                                no_build_player_handler,
                            },
                        )?;
                        let resolved = std::fs::canonicalize(&artifact).unwrap_or(artifact);
                        println!("Artifact: {}", resolved.display());
                        Ok(())
                    }
                }
            } else {
                anyhow::bail!(
                    "specify a build target subcommand (`macos`, `linux`, `windows`, `ios`, `android`), `--target <TARGET>`, `--execute-method <CLASS.METHOD>`, or `--list-targets` (see `unbound build --help`)"
                );
            }
        }
    }
}

#[cfg(test)]
mod cli_tests {
    use super::*;
    use clap::Parser;

    #[test]
    fn bare_unbound_parses_to_default_hub_mode() {
        let cli = Cli::try_parse_from(["unbound"]).unwrap();
        assert!(cli.command.is_none());
    }

    #[test]
    fn edit_subcommand_parses_hub_and_headless_flags() {
        let cli = Cli::try_parse_from(["unbound", "edit", "--hub", "--theme", "classic"]).unwrap();
        assert!(matches!(
            cli.command,
            Some(Command::Edit {
                hub: true,
                theme: Some(_),
                ..
            })
        ));

        let headless = Cli::try_parse_from([
            "unbound",
            "edit",
            "-p",
            "/tmp/sample",
            "--headless",
            "--mcp-stdio",
        ])
        .unwrap();
        assert!(matches!(
            headless.command,
            Some(Command::Edit {
                headless: true,
                mcp_stdio: true,
                play_mode_ram_cache: false,
                ..
            })
        ));

        let with_ram_cache = Cli::try_parse_from([
            "unbound",
            "edit",
            "-p",
            "/tmp/sample",
            "--headless",
            "--play-mode-ram-cache",
        ])
        .unwrap();
        assert!(matches!(
            with_ram_cache.command,
            Some(Command::Edit {
                headless: true,
                play_mode_ram_cache: true,
                no_prewarm: false,
                ..
            })
        ));

        let with_no_prewarm = Cli::try_parse_from([
            "unbound",
            "edit",
            "-p",
            "/tmp/sample",
            "--headless",
            "--no-prewarm",
        ])
        .unwrap();
        assert!(matches!(
            with_no_prewarm.command,
            Some(Command::Edit {
                headless: true,
                no_prewarm: true,
                ..
            })
        ));

        let with_headless_screenshot = Cli::try_parse_from([
            "unbound",
            "edit",
            "-p",
            "/tmp/sample",
            "--headless",
            "--frames",
            "20",
            "--screenshot",
            "out.png",
        ])
        .unwrap();
        assert!(matches!(
            with_headless_screenshot.command,
            Some(Command::Edit {
                headless: true,
                frames: Some(20),
                screenshot: Some(ref path),
                ..
            }) if path == std::path::Path::new("out.png")
        ));
    }

    #[test]
    fn prewarm_subcommand_parses_positional_and_flag_forms() {
        let positional = Cli::try_parse_from([
            "unbound",
            "prewarm",
            "/tmp/sample",
            "--target",
            "Android",
            "--no-prewarm",
        ])
        .unwrap();
        assert!(matches!(
            positional.command,
            Some(Command::Prewarm {
                project_pos: Some(_),
                project: None,
                ref target,
                no_prewarm: true,
                ..
            }) if target.as_deref() == Some("Android")
        ));

        let flagged = Cli::try_parse_from([
            "unbound",
            "--project-data",
            "/tmp/cache",
            "prewarm",
            "-p",
            "/tmp/sample",
            "--jobs",
            "4",
            "--json",
        ])
        .unwrap();
        assert_eq!(flagged.project_data, Some(PathBuf::from("/tmp/cache")));
        assert!(matches!(
            flagged.command,
            Some(Command::Prewarm {
                project_pos: None,
                project: Some(_),
                jobs: Some(4),
                json: true,
                no_prewarm: false,
                ..
            })
        ));
    }

    #[test]
    fn build_subcommands_and_target_flag_parse_cleanly() {
        let mac_sub = Cli::try_parse_from([
            "unbound",
            "build",
            "macos",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/out",
            "--development",
            "--scene",
            "Assets/Main.unity",
        ])
        .unwrap();
        assert!(matches!(
            mac_sub.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Macos(ref a)),
                ..
            }) if a.development && a.scenes == vec!["Assets/Main.unity".to_string()]
        ));

        let by_flag = Cli::try_parse_from([
            "unbound",
            "build",
            "--target",
            "macos",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/out",
            "--release",
        ])
        .unwrap();
        assert!(matches!(
            by_flag.command,
            Some(Command::Build {
                subcommand: None,
                target: Some(ref t),
                release: true,
                out: Some(_),
                ..
            }) if t == "macos"
        ));

        let list = Cli::try_parse_from(["unbound", "build", "--list-targets", "--json"]).unwrap();
        assert!(matches!(
            list.command,
            Some(Command::Build {
                list_targets: true,
                json: true,
                ..
            })
        ));

        let linux_sub = Cli::try_parse_from([
            "unbound",
            "build",
            "linux",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/out",
        ])
        .unwrap();
        assert!(matches!(
            linux_sub.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Linux(_)),
                ..
            })
        ));

        let win_sub = Cli::try_parse_from([
            "unbound",
            "build",
            "windows",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/out",
        ])
        .unwrap();
        assert!(matches!(
            win_sub.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Windows(_)),
                ..
            })
        ));

        let ios_export = Cli::try_parse_from([
            "unbound",
            "build",
            "ios",
            "--export-xcode",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/xcode",
        ])
        .unwrap();
        assert!(matches!(
            ios_export.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Ios {
                    export_xcode: true,
                    build_exported_libs: None,
                    ..
                }),
                ..
            })
        ));

        let ios_alias = Cli::try_parse_from([
            "unbound",
            "build",
            "ios",
            "--xcode-only",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/xcode",
        ])
        .unwrap();
        assert!(matches!(
            ios_alias.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Ios {
                    export_xcode: true,
                    ..
                }),
                ..
            })
        ));

        let ios_libs = Cli::try_parse_from([
            "unbound",
            "build",
            "ios",
            "--build-exported-libs",
            "/tmp/xcode",
            "--device",
            "--release",
        ])
        .unwrap();
        assert!(matches!(
            ios_libs.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Ios {
                    build_exported_libs: Some(_),
                    device: true,
                    release: true,
                    out: None,
                    ..
                }),
                ..
            })
        ));

        let target_xcode = Cli::try_parse_from([
            "unbound",
            "build",
            "--target",
            "ios-xcode",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/xcode",
        ])
        .unwrap();
        assert!(matches!(
            target_xcode.command,
            Some(Command::Build {
                subcommand: None,
                target: Some(ref t),
                ..
            }) if t == "ios-xcode"
        ));

        let target_ios_flag = Cli::try_parse_from([
            "unbound",
            "build",
            "--target",
            "ios",
            "--export-xcode",
            "-p",
            "/tmp/demo",
            "-o",
            "/tmp/xcode",
        ])
        .unwrap();
        assert!(matches!(
            target_ios_flag.command,
            Some(Command::Build {
                subcommand: None,
                target: Some(ref t),
                export_xcode: true,
                ..
            }) if t == "ios"
        ));
    }

    #[test]
    fn run_headless_with_screenshot_or_snapshot_returns_explicit_error() {
        let cli = Cli::try_parse_from([
            "unbound",
            "run",
            "-p",
            "/tmp/sample",
            "--headless",
            "4",
            "--screenshot",
            "foo.png",
        ])
        .unwrap();
        let Some(Command::Run {
            headless,
            screenshot,
            snapshots,
            ..
        }) = cli.command
        else {
            panic!("expected Run command");
        };
        let err = validate_run_flags(headless, screenshot.as_deref(), &snapshots).unwrap_err();
        let msg = err.to_string();
        assert!(msg.contains("--screenshot"), "unexpected error: {msg}");
        assert!(msg.contains("--headless"), "unexpected error: {msg}");

        let snapshot_err = validate_run_flags(Some(4), None, &["2:shot.png".to_string()])
            .unwrap_err()
            .to_string();
        assert!(
            snapshot_err.contains("--snapshot") && snapshot_err.contains("--headless"),
            "unexpected error: {snapshot_err}"
        );

        // Controls: windowed --screenshot and plain --headless both validate cleanly.
        assert!(validate_run_flags(None, Some(std::path::Path::new("foo.png")), &[]).is_ok());
        assert!(validate_run_flags(Some(4), None, &[]).is_ok());
    }

    #[test]
    fn build_execute_method_and_unity_batchmode_cli_parsing() {
        let exec_build = Cli::try_parse_from(normalize_cli_args([
            "unbound",
            "build",
            "--project",
            "/tmp/demo",
            "--target",
            "ios-xcode",
            "--execute-method",
            "MyGame.Editor.BuildTools.BuildIOS",
            "--",
            "-customFlag",
            "value1",
        ]))
        .unwrap();
        assert!(matches!(
            exec_build.command,
            Some(Command::Build {
                subcommand: None,
                target: Some(ref t),
                execute_method: Some(ref m),
                ref unity_args,
                ..
            }) if t == "ios-xcode"
                && m == "MyGame.Editor.BuildTools.BuildIOS"
                && unity_args == &vec!["-customFlag".to_string(), "value1".to_string()]
        ));

        // Single-dash Unity flags inside `unbound build`.
        let single_dash = Cli::try_parse_from(normalize_cli_args([
            "unbound",
            "build",
            "-batchmode",
            "-projectPath",
            "/tmp/demo",
            "-buildTarget",
            "iOS",
            "-executeMethod",
            "MyGame.Builder.Build",
            "--",
            "-outputPath",
            "/tmp/out",
        ]))
        .unwrap();
        assert!(matches!(
            single_dash.command,
            Some(Command::Build {
                subcommand: None,
                target: Some(ref t),
                execute_method: Some(ref m),
                ref unity_args,
                ..
            }) if t == "iOS"
                && m == "MyGame.Builder.Build"
                && unity_args.contains(&"-batchmode".to_string())
                && unity_args.contains(&"-outputPath".to_string())
        ));

        // Top-level Unity batchmode CLI syntax (`unbound -batchmode -projectPath ... -executeMethod ...`).
        let unity_top = Cli::try_parse_from(normalize_cli_args([
            "unbound",
            "-batchmode",
            "-quit",
            "-projectPath",
            "/tmp/demo",
            "-buildTarget",
            "iOS",
            "-executeMethod",
            "MyGame.Builder.Build",
            "-customArg",
            "42",
        ]))
        .unwrap();
        assert!(matches!(
            unity_top.command,
            Some(Command::Build {
                subcommand: None,
                ref project,
                target: Some(ref t),
                execute_method: Some(ref m),
                ref unity_args,
                ..
            }) if project == std::path::Path::new("/tmp/demo")
                && t == "iOS"
                && m == "MyGame.Builder.Build"
                && unity_args.contains(&"-customArg".to_string())
                && unity_args.contains(&"42".to_string())
        ));

        // Target subcommand with --execute-method and --no-build-player-handler.
        let ios_exec = Cli::try_parse_from(normalize_cli_args([
            "unbound",
            "build",
            "ios",
            "--export-xcode",
            "-p",
            "/tmp/demo",
            "--execute-method",
            "MyGame.Builder.BuildIOS",
            "--no-build-player-handler",
        ]))
        .unwrap();
        assert!(matches!(
            ios_exec.command,
            Some(Command::Build {
                subcommand: Some(BuildCommand::Ios {
                    export_xcode: true,
                    out: None,
                    execute_method: Some(ref m),
                    no_build_player_handler: true,
                    ..
                }),
                ..
            }) if m == "MyGame.Builder.BuildIOS"
        ));
    }

    #[test]
    fn resolve_project_target_reads_saved_editor_user_build_settings_and_honors_explicit_override()
    {
        let dir = std::env::temp_dir().join(format!(
            "unbound-target-resolve-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let library = dir.join("Library");
        std::fs::create_dir_all(&library).unwrap();

        // Missing EditorUserBuildSettings.asset falls back to Standalone.
        assert_eq!(resolve_project_target(&dir, None), "Standalone");

        // YAML EditorUserBuildSettings.asset with Android (13) selects Android when --target omitted.
        let settings_path = library.join("EditorUserBuildSettings.asset");
        std::fs::write(
            &settings_path,
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!159 &1\nEditorUserBuildSettings:\n  m_ActiveBuildTarget: 13\n  m_SelectedBuildTargetGroup: 7\n",
        )
        .unwrap();
        assert_eq!(resolve_project_target(&dir, None), "Android");
        // Control: explicit --target overrides the saved active build target.
        assert_eq!(resolve_project_target(&dir, Some("iOS")), "iOS");

        // iOS (9) and WebGL (20) map cleanly too.
        std::fs::write(
            &settings_path,
            "%YAML 1.1\n--- !u!159 &1\nEditorUserBuildSettings:\n  m_ActiveBuildTarget: 9\n",
        )
        .unwrap();
        assert_eq!(resolve_project_target(&dir, None), "iOS");
        std::fs::write(
            &settings_path,
            "%YAML 1.1\n--- !u!159 &1\nEditorUserBuildSettings:\n  m_ActiveBuildTarget: 20\n",
        )
        .unwrap();
        assert_eq!(resolve_project_target(&dir, None), "WebGL");

        // Binary Unity SerializedFile with type tree containing m_ActiveBuildTarget = 13 (Android).
        let strings = b"EditorUserBuildSettings\0Base\0int\0m_ActiveBuildTarget\0".to_vec();
        let raw_type = unbound_assets::serialized_writer::RawType {
            class_id: 159,
            stripped: 0,
            script_index: -1,
            script_hash: None,
            hash: [0u8; 16],
            nodes: vec![
                unbound_assets::serialized_writer::RawNode {
                    version: 1,
                    level: 0,
                    type_flags: 0,
                    type_offset: 0,
                    name_offset: 24,
                    byte_size: -1,
                    index: 0,
                    meta_flag: 0,
                    ref_hash: 0,
                },
                unbound_assets::serialized_writer::RawNode {
                    version: 1,
                    level: 1,
                    type_flags: 0,
                    type_offset: 29,
                    name_offset: 33,
                    byte_size: 4,
                    index: 1,
                    meta_flag: 0,
                    ref_hash: 0,
                },
            ],
            strings,
            dependencies: Vec::new(),
        };
        let bin_file = unbound_assets::serialized_writer::File {
            unity_version: "6000.0.71f1".into(),
            platform: 24,
            types: vec![raw_type],
            objects: vec![unbound_assets::serialized_writer::FileObject {
                path_id: 1,
                type_index: 0,
                data: 13i32.to_le_bytes().to_vec(),
            }],
            data_order: vec![0],
            externals: Vec::new(),
        };
        std::fs::write(
            &settings_path,
            unbound_assets::serialized_writer::write(&bin_file),
        )
        .unwrap();
        assert_eq!(resolve_project_target(&dir, None), "Android");

        // Control: m_SelectedBuildTargetGroup (the selected UI tab) must not override a valid
        // mapped or unmapped m_ActiveBuildTarget (e.g. StandaloneLinux64 = 24 or tvOS = 37).
        std::fs::write(
            &settings_path,
            "%YAML 1.1\n--- !u!159 &1\nEditorUserBuildSettings:\n  m_ActiveBuildTarget: 24\n  m_SelectedBuildTargetGroup: 7\n",
        )
        .unwrap();
        assert_eq!(resolve_project_target(&dir, None), "Standalone");
        std::fs::write(
            &settings_path,
            "%YAML 1.1\n--- !u!159 &1\nEditorUserBuildSettings:\n  m_ActiveBuildTarget: 37\n  m_SelectedBuildTargetGroup: 7\n",
        )
        .unwrap();
        assert_eq!(resolve_project_target(&dir, None), "Standalone");

        // Control: corrupt/truncated EditorUserBuildSettings.asset falls back safely to Standalone.
        std::fs::write(&settings_path, b"not-a-valid-unity-asset").unwrap();
        assert_eq!(resolve_project_target(&dir, None), "Standalone");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn cli_parses_package_provider_flags_alongside_packages_and_doctor() {
        let parsed = Cli::try_parse_from(normalize_cli_args([
            "unbound",
            "--packages",
            "/cache/unity-pkgs",
            "--package-provider",
            "hybrid",
            "--package-override",
            "com.unity.mathematics=unbound",
            "--package-override",
            "com.unity.ugui=unity",
            "--unbound-packages",
            "/opt/unbound-pkgs",
            "doctor",
            "--check-unbound-ready",
            "-p",
            "/tmp/proj",
        ]))
        .unwrap();

        assert_eq!(parsed.packages, vec![PathBuf::from("/cache/unity-pkgs")]);
        assert_eq!(parsed.package_provider.as_deref(), Some("hybrid"));
        assert_eq!(
            parsed.package_overrides,
            vec![
                "com.unity.mathematics=unbound".to_string(),
                "com.unity.ugui=unity".to_string()
            ]
        );
        assert_eq!(
            parsed.unbound_packages,
            vec![PathBuf::from("/opt/unbound-pkgs")]
        );
        match parsed.command {
            Some(Command::Doctor {
                check_unbound_ready,
                ..
            }) => assert!(check_unbound_ready),
            _ => panic!("expected Doctor command"),
        }

        // Global flags before `build` work with `normalize_cli_args` and `=` syntax.
        let build_cli = Cli::try_parse_from(normalize_cli_args([
            "unbound",
            "--package-provider=unbound",
            "--unbound-packages=/opt/unbound-pkgs",
            "build",
            "--list-targets",
        ]))
        .unwrap();
        assert_eq!(build_cli.package_provider.as_deref(), Some("unbound"));
        assert!(matches!(
            build_cli.command,
            Some(Command::Build {
                list_targets: true,
                ..
            })
        ));

        // `--playback-engine` parses on desktop subcommands and `--target` form.
        let win_cli = Cli::try_parse_from([
            "unbound",
            "build",
            "windows",
            "-p",
            "/proj",
            "-o",
            "/out",
            "--playback-engine",
            "/opt/playback",
        ])
        .unwrap();
        match win_cli.command {
            Some(Command::Build {
                subcommand: Some(BuildCommand::Windows(a)),
                ..
            }) => assert_eq!(a.playback_engine, Some(PathBuf::from("/opt/playback"))),
            _ => panic!("expected BuildCommand::Windows"),
        }

        let target_cli = Cli::try_parse_from([
            "unbound",
            "build",
            "--target",
            "macos",
            "-p",
            "/proj",
            "-o",
            "/out",
            "--playback-engine",
            "/opt/playback-mac",
        ])
        .unwrap();
        match target_cli.command {
            Some(Command::Build {
                target: Some(t),
                playback_engine,
                ..
            }) => {
                assert_eq!(t, "macos");
                assert_eq!(playback_engine, Some(PathBuf::from("/opt/playback-mac")));
            }
            _ => panic!("expected Command::Build with --target macos"),
        }
    }
}
