//! `unbound`: run a Unity project from its sources.
mod commands;
mod doctor;
mod edit_session;
mod editor_launch;

use clap::{Parser, Subcommand};
use std::path::PathBuf;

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
    /// Where Unbound keeps what it makes for the project (caches, the project view the game
    /// runs in, logs, test results) instead of `<project>/Library/Unbound`: relative to the
    /// project's folder, or absolute, which may be outside the project. Not in the project's
    /// `Assets/`, `Packages/`, `ProjectSettings/` or Unity's `Library/` (other than
    /// `Library/Unbound`). Same as `UNBOUND_PROJECT_DATA`.
    #[arg(long = "project-data", global = true, value_name = "DIR")]
    project_data: Option<PathBuf>,
}

#[derive(clap::Args, Clone)]
pub struct ProjectArgs {
    /// The Unity project directory.
    #[arg(long, short, default_value = ".")]
    pub project: PathBuf,
    /// Active build target group: Standalone, Android, iOS, WebGL.
    #[arg(long, default_value = "Standalone")]
    pub target: String,
    /// Compile as a Player (no UNITY_EDITOR) instead of as the Editor's Play mode.
    #[arg(long)]
    pub player: bool,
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
        /// Write a PNG screenshot of the composed Editor window after `--frames` and exit.
        #[arg(long, value_name = "FILE")]
        screenshot: Option<PathBuf>,
        /// Run this many Editor frames, then exit (used with `--screenshot`).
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
        /// Active build target group: Standalone, Android, iOS, WebGL.
        #[arg(long, default_value = "Standalone")]
        target: String,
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
    /// Build a standalone player package (`android`, `ios`).
    Build {
        #[command(subcommand)]
        target: BuildCommand,
    },
}

#[derive(Subcommand)]
enum BuildCommand {
    /// Build a standalone Android `.apk` (or export a Gradle project for `.aab`) directly from the
    /// Unity project.
    Android {
        /// The Unity project directory.
        #[arg(long, short, default_value = ".")]
        project: PathBuf,
        /// Output `.apk` (or `.aab`) path.
        #[arg(long, short)]
        out: PathBuf,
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
    },
    /// Build a standalone iOS Xcode project, `.app` bundle, and optional `.ipa` directly from the
    /// Unity project.
    Ios {
        /// The Unity project directory.
        #[arg(long, short, default_value = ".")]
        project: PathBuf,
        /// Output directory (or `.ipa` path when packaging an archive).
        #[arg(long, short)]
        out: PathBuf,
        /// Target Apple Silicon iOS Simulator (`iphonesimulator`, `aarch64-apple-ios-sim`).
        #[arg(long, conflicts_with = "device")]
        simulator: bool,
        /// Target physical iOS arm64 devices (`iphoneos`, `aarch64-apple-ios`).
        #[arg(long)]
        device: bool,
        /// Package the built `.app` into a `Payload/<App>.app` `.ipa` archive.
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
        /// Generate the Xcode project and Podfile without invoking `xcodebuild`.
        #[arg(long)]
        no_xcodebuild: bool,
        /// Run `pod install` when a `Podfile` is present (also auto-detected when `pod` is installed).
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
    },
}

/// Ends the process after a game ran, without the C library's exit handlers: NVIDIA's driver
/// crashes in its own (status 139) while its threads still hold the device the renderer
/// leaves to the operating system. Output is flushed first.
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

fn main() -> anyhow::Result<()> {
    commands::remember_start_directory();
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_env("UNBOUND_LOG")
                .unwrap_or_else(|_| "info".into()),
        )
        .with_writer(std::io::stderr)
        .init();
    let cli = Cli::parse();
    // Before any thread starts: the project is opened again in-process (by the runtime), and
    // reads these.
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
        } => commands::prewarm(commands::PrewarmArgs {
            project: project_pos
                .or(project)
                .unwrap_or_else(|| PathBuf::from(".")),
            target,
            no_prewarm,
            no_atlases,
            jobs,
            json,
        }),
        Command::Facades { project } => commands::facades(&project),
        Command::GenStubs { project } => commands::gen_stubs(&project),
        Command::ApiCheck { project, json } => commands::api_check(&project, json),
        Command::ApiDefaults { project } => commands::api_defaults(&project),
        Command::Doctor { project, all, json } => doctor::doctor(&project, all, json),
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
        Command::Build { target } => match target {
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
            } => unbound_build::build_android::build_android(
                &unbound_build::build_android::AndroidBuildArgs {
                    project,
                    out,
                    abis,
                    release: if debug { false } else { release || !debug },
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
                },
            ),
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
                no_xcodebuild,
                pod_install,
                no_pod_install,
                run_build_callbacks,
                no_build_callbacks,
            } => unbound_build::build_ios::build_ios(&unbound_build::build_ios::IosBuildArgs {
                project,
                out,
                simulator,
                device,
                ipa,
                release: if debug { false } else { release || !debug },
                bundle_id,
                deployment_target,
                team_id,
                skip_scripts,
                no_xcodebuild,
                pod_install,
                no_pod_install,
                run_build_callbacks,
                no_build_callbacks,
            }),
        },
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
            }) if target == "Android"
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
}
