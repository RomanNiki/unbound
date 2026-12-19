//! Unity-parity `--execute-method` / `-executeMethod`, `BuildPlayerWindow` custom handler
//! orchestration, and native `BuildPipeline.BuildPlayer` callback bridge.

use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::collections::BTreeMap;
use std::ffi::c_void;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Instant;
use unbound_compat::CompileMode;
use unbound_project::Project;

use crate::build_android::{AndroidBuildArgs, build_android_with_runtime};
use crate::build_desktop::{DesktopBuildArgs, DesktopTarget, build_desktop_with_runtime};
use crate::build_ios::{
    IosBuildArgs, IosXcodeFinalizePlan, finalize_ios_xcode_project, generate_ios_xcode_project,
};

/// Unity `UnityEditor.BuildTarget` numeric enum values (matching Unity 6000.0.71f1).
pub const BUILD_TARGET_STANDALONE_OSX: i32 = 2;
pub const BUILD_TARGET_STANDALONE_WINDOWS: i32 = 5;
pub const BUILD_TARGET_IOS: i32 = 9;
pub const BUILD_TARGET_ANDROID: i32 = 13;
pub const BUILD_TARGET_STANDALONE_WINDOWS64: i32 = 19;
pub const BUILD_TARGET_WEBGL: i32 = 20;
pub const BUILD_TARGET_STANDALONE_LINUX64: i32 = 24;

/// Unity `UnityEditor.BuildTargetGroup` numeric enum values (matching Unity 6000.0.71f1).
pub const BUILD_TARGET_GROUP_STANDALONE: i32 = 1;
pub const BUILD_TARGET_GROUP_IOS: i32 = 4;
pub const BUILD_TARGET_GROUP_ANDROID: i32 = 7;

/// Unity `UnityEditor.BuildOptions.Development`.
pub const BUILD_OPTION_DEVELOPMENT: i32 = 1;

/// Shared or owned CoreCLR runtime handle passed through player builders so re-entrant
/// `BuildPipeline.BuildPlayer` calls reuse the active Editor domain instead of starting a second
/// CoreCLR instance or reloading `GameDomain`.
pub(crate) enum RuntimeHandle<'a> {
    Owned(Option<unbound_host::ManagedRuntime>),
    Shared(&'a unbound_host::ManagedRuntime),
}

impl<'a> RuntimeHandle<'a> {
    pub fn get_or_init(&mut self) -> Result<&unbound_host::ManagedRuntime> {
        match self {
            Self::Shared(rt) => Ok(*rt),
            Self::Owned(slot) => {
                if slot.is_none() {
                    *slot = Some(
                        unbound_host::ManagedRuntime::start()
                            .context("starting CoreCLR managed runtime")?,
                    );
                }
                Ok(slot.as_ref().expect("managed runtime initialized"))
            }
        }
    }

    pub fn as_ref(&self) -> Option<&unbound_host::ManagedRuntime> {
        match self {
            Self::Shared(rt) => Some(*rt),
            Self::Owned(slot) => slot.as_ref(),
        }
    }
}

/// Optional CLI overrides inherited when C# code invokes `BuildPipeline.BuildPlayer`.
#[derive(Debug, Clone, Default)]
pub struct BuildContextOverrides {
    pub default_out: Option<PathBuf>,
    pub release: Option<bool>,
    pub bundle_id: Option<String>,
    pub product_name: Option<String>,
    pub min_macos_version: Option<String>,
    pub playback_engine_dir: Option<PathBuf>,
    pub skip_scripts: bool,
    pub no_build_callbacks: bool,
    pub run_build_callbacks: bool,
    // iOS-specific overrides
    pub simulator: bool,
    pub device: bool,
    pub ipa: bool,
    pub deployment_target: Option<String>,
    pub team_id: Option<String>,
    pub export_xcode: bool,
    pub no_xcodebuild: bool,
    pub pod_install: bool,
    pub no_pod_install: bool,
    // Android-specific overrides
    pub abis: Vec<String>,
    pub min_sdk: Option<u32>,
    pub target_sdk: Option<u32>,
    pub export_gradle: Option<PathBuf>,
    pub gradle: bool,
    pub aab: bool,
    pub texture_compression: Option<String>,
    pub keystore: Option<PathBuf>,
    pub keystore_pass: Option<String>,
    pub key_alias: Option<String>,
    pub key_pass: Option<String>,
}

/// Arguments for running a static C# build method via `--execute-method` / `-executeMethod`.
#[derive(Debug, Clone)]
pub struct ExecuteMethodArgs {
    pub project: PathBuf,
    pub method: String,
    /// Optional active Unity build target (`iOS`, `Android`, `StandaloneLinux64`, `StandaloneOSX`,
    /// `StandaloneWindows64`, or CLI target alias `ios`, `ios-sim`, `ios-xcode`, `android`, `linux`,
    /// `macos`, `windows`).
    pub target: Option<String>,
    /// Additional command-line arguments forwarded to `Environment.GetCommandLineArgs()`.
    pub unity_args: Vec<String>,
    pub overrides: BuildContextOverrides,
}

/// Outcome returned by [`run_execute_method`].
#[derive(Debug, Clone)]
pub struct ExecuteMethodReport {
    pub method: String,
    pub quit_requested: bool,
    pub exit_code: i32,
    pub build_invoked_count: i32,
    pub last_build_succeeded: bool,
    pub last_output_path: Option<PathBuf>,
    pub last_error_summary: Option<String>,
}

/// Outcome returned when a registered `BuildPlayerWindow` handler intercepts a build.
#[derive(Debug, Clone)]
pub struct BuildHandlerOutcome {
    pub build_invoked_count: i32,
    pub last_build_succeeded: bool,
    pub last_output_path: Option<PathBuf>,
}

/// Result of checking and optionally invoking a project's registered `BuildPlayerWindow` handler.
pub(crate) enum BuildHandlerCheck {
    /// No script mentioned a custom handler; no Editor build domain was loaded.
    NotPresent,
    /// Editor build domain was prepared, but no handler was registered at runtime; callers should
    /// reuse the already-loaded domain and callback counts instead of reloading `GameDomain`.
    DomainPreparedWithoutHandler {
        preprocess_count: usize,
        post_generate_gradle_count: usize,
        postprocess_count: usize,
        native_api: Box<unbound_runtime::native_api::NativeApi>,
    },
    /// A registered `BuildPlayerWindow` handler ran and completed the build.
    Handled(BuildHandlerOutcome),
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BuildCallbacksPrepareResponse {
    failed: i32,
    #[serde(default)]
    errors: Vec<String>,
    #[serde(default)]
    preprocess_count: usize,
    #[serde(default)]
    post_generate_gradle_count: usize,
    #[serde(default)]
    postprocess_count: usize,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ConfigureBuildSessionResponse {
    has_build_player_handler: bool,
    has_get_build_player_options_handler: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BuildPipelineExecutionResponse {
    handled: bool,
    quit_requested: bool,
    exit_code: i32,
    build_invoked_count: i32,
    last_build_succeeded: bool,
    last_output_path: Option<String>,
    last_error_summary: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NativeBuildPlayerRequest {
    #[serde(default)]
    scenes: Vec<String>,
    #[serde(default)]
    location_path_name: String,
    #[serde(default)]
    #[allow(dead_code)]
    asset_bundle_manifest_path: String,
    #[serde(default)]
    #[allow(dead_code)]
    target_group: i32,
    target: i32,
    #[serde(default)]
    #[allow(dead_code)]
    subtarget: i32,
    #[serde(default)]
    options: i32,
    #[serde(default)]
    extra_scripting_defines: Vec<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct NativeBuildPlayerResponse {
    succeeded: bool,
    cancelled: bool,
    output_path: String,
    total_size: u64,
    elapsed_ms: f64,
    total_errors: i32,
    total_warnings: i32,
    error_summary: Option<String>,
    file_role: String,
}

struct NativeBuildCallbackContext<'a> {
    project_root: PathBuf,
    runtime: &'a unbound_host::ManagedRuntime,
    overrides: BuildContextOverrides,
    deferred_ios_builds: std::cell::RefCell<Vec<IosXcodeFinalizePlan>>,
}

type SetBuildPlayerCallbackFn =
    unsafe extern "C" fn(*const c_void, *const c_void, *mut c_void) -> i32;

struct NativeBuildCallbackGuard<'a> {
    set_fn: SetBuildPlayerCallbackFn,
    _marker: std::marker::PhantomData<&'a ()>,
}

impl<'b> NativeBuildCallbackGuard<'b> {
    fn register<'a>(
        runtime: &'a unbound_host::ManagedRuntime,
        ctx: &'b mut NativeBuildCallbackContext<'a>,
    ) -> Result<Self> {
        let set_fn: SetBuildPlayerCallbackFn = unsafe {
            runtime.function(
                "Unbound.Host.BuildPipelineHost, Unbound.Host",
                "SetBuildPlayerCallback",
            )?
        };
        let invoke_ptr = native_build_player_trampoline as *const () as *const c_void;
        let free_ptr = native_build_player_free as *const () as *const c_void;
        let ctx_ptr = (ctx as *mut NativeBuildCallbackContext<'a>) as *mut c_void;
        let rc = unsafe { set_fn(invoke_ptr, free_ptr, ctx_ptr) };
        if rc != 0 {
            bail!("BuildPipelineHost.SetBuildPlayerCallback failed with code {rc}");
        }
        Ok(Self {
            set_fn,
            _marker: std::marker::PhantomData,
        })
    }
}

impl Drop for NativeBuildCallbackGuard<'_> {
    fn drop(&mut self) {
        unsafe {
            let _ = (self.set_fn)(std::ptr::null(), std::ptr::null(), std::ptr::null_mut());
        }
    }
}

unsafe extern "C" fn native_build_player_free(ptr: *mut u8) {
    if !ptr.is_null() {
        unsafe {
            libc::free(ptr as *mut c_void);
        }
    }
}

fn write_native_response(
    bytes: &[u8],
    resp_ptr: *mut *mut u8,
    resp_len: *mut i32,
) -> Result<(), ()> {
    let len = i32::try_from(bytes.len()).map_err(|_| ())?;
    let alloc_len = bytes.len().max(1);
    let buf = unsafe { libc::malloc(alloc_len) as *mut u8 };
    if buf.is_null() {
        return Err(());
    }
    if !bytes.is_empty() {
        unsafe {
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), buf, bytes.len());
        }
    }
    unsafe {
        *resp_ptr = buf;
        *resp_len = len;
    }
    Ok(())
}

unsafe extern "C" fn native_build_player_trampoline(
    context: *mut c_void,
    req_ptr: *const u8,
    req_len: i32,
    resp_ptr: *mut *mut u8,
    resp_len: *mut i32,
) -> i32 {
    if context.is_null()
        || req_ptr.is_null()
        || req_len < 0
        || resp_ptr.is_null()
        || resp_len.is_null()
    {
        return 1;
    }
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let ctx = unsafe { &*(context as *const NativeBuildCallbackContext<'_>) };
        let slice = unsafe { std::slice::from_raw_parts(req_ptr, req_len as usize) };
        handle_native_build_player_request(ctx, slice)
    }));
    match result {
        Ok(Ok(resp)) => match serde_json::to_vec(&resp) {
            Ok(bytes) => {
                if write_native_response(&bytes, resp_ptr, resp_len).is_ok() {
                    0
                } else {
                    1
                }
            }
            Err(err) => {
                let msg = format!("serializing BuildPlayer response: {err}");
                let _ = write_native_response(msg.as_bytes(), resp_ptr, resp_len);
                1
            }
        },
        Ok(Err(err)) => {
            let msg = format!("{err:#}");
            let _ = write_native_response(msg.as_bytes(), resp_ptr, resp_len);
            1
        }
        Err(_) => {
            let msg = b"panic inside native BuildPipeline.BuildPlayer callback";
            let _ = write_native_response(msg, resp_ptr, resp_len);
            1
        }
    }
}

fn handle_native_build_player_request(
    ctx: &NativeBuildCallbackContext<'_>,
    payload: &[u8],
) -> Result<NativeBuildPlayerResponse> {
    let req: NativeBuildPlayerRequest =
        serde_json::from_slice(payload).context("decoding BuildPipeline.BuildPlayer request")?;
    let started = Instant::now();

    let raw_out = req.location_path_name.trim();
    let out_path = if raw_out.is_empty() {
        ctx.overrides.default_out.clone().ok_or_else(|| {
            anyhow!("BuildPipeline.BuildPlayer requires a non-empty locationPathName")
        })?
    } else {
        let p = PathBuf::from(raw_out);
        if p.is_absolute() {
            p
        } else {
            ctx.project_root.join(p)
        }
    };

    let development = (req.options & BUILD_OPTION_DEVELOPMENT) != 0;
    let is_release = if development {
        false
    } else {
        ctx.overrides.release.unwrap_or(true)
    };
    let host_os = crate::targets::current_host_os();

    match req.target {
        BUILD_TARGET_IOS => {
            let export_xcode = ctx.overrides.export_xcode || host_os != "macos";
            let ios_args = IosBuildArgs {
                project: ctx.project_root.clone(),
                out: out_path.clone(),
                simulator: ctx.overrides.simulator,
                device: ctx.overrides.device || !ctx.overrides.simulator,
                ipa: ctx.overrides.ipa && !export_xcode,
                release: is_release,
                bundle_id: ctx.overrides.bundle_id.clone(),
                deployment_target: ctx.overrides.deployment_target.clone(),
                team_id: ctx.overrides.team_id.clone(),
                skip_scripts: ctx.overrides.skip_scripts,
                export_xcode,
                no_xcodebuild: ctx.overrides.no_xcodebuild,
                pod_install: ctx.overrides.pod_install,
                no_pod_install: ctx.overrides.no_pod_install,
                run_build_callbacks: ctx.overrides.run_build_callbacks,
                no_build_callbacks: ctx.overrides.no_build_callbacks,
                scenes: req.scenes,
                extra_scripting_defines: req.extra_scripting_defines,
                no_build_player_handler: true,
            };
            let plan =
                generate_ios_xcode_project(&ios_args, RuntimeHandle::Shared(ctx.runtime), true)?
                    .ok_or_else(|| anyhow!("iOS Xcode project generation did not return a plan"))?;
            let xcode_dir = plan.xcode_dir.clone();
            ctx.deferred_ios_builds.borrow_mut().push(plan);
            let total_size = compute_path_size(&xcode_dir);
            Ok(NativeBuildPlayerResponse {
                succeeded: true,
                cancelled: false,
                output_path: xcode_dir.to_string_lossy().into_owned(),
                total_size,
                elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
                total_errors: 0,
                total_warnings: 0,
                error_summary: None,
                file_role: "XcodeProject".into(),
            })
        }
        BUILD_TARGET_ANDROID => {
            let out_is_aab = out_path
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("aab"));
            let abis = if ctx.overrides.abis.is_empty() {
                vec!["arm64-v8a".into()]
            } else {
                ctx.overrides.abis.clone()
            };
            let android_args = AndroidBuildArgs {
                project: ctx.project_root.clone(),
                out: out_path.clone(),
                abis,
                release: is_release,
                min_sdk: ctx.overrides.min_sdk,
                target_sdk: ctx.overrides.target_sdk,
                package_name: ctx.overrides.bundle_id.clone(),
                skip_scripts: ctx.overrides.skip_scripts,
                export_gradle: ctx.overrides.export_gradle.clone(),
                gradle: ctx.overrides.gradle,
                aab: ctx.overrides.aab || out_is_aab,
                run_build_callbacks: ctx.overrides.run_build_callbacks,
                no_build_callbacks: ctx.overrides.no_build_callbacks,
                texture_compression: ctx
                    .overrides
                    .texture_compression
                    .clone()
                    .unwrap_or_else(|| "etc2".into()),
                keystore: ctx.overrides.keystore.clone(),
                keystore_pass: ctx.overrides.keystore_pass.clone(),
                key_alias: ctx.overrides.key_alias.clone(),
                key_pass: ctx.overrides.key_pass.clone(),
                scenes: req.scenes,
                extra_scripting_defines: req.extra_scripting_defines,
                no_build_player_handler: true,
            };
            build_android_with_runtime(&android_args, RuntimeHandle::Shared(ctx.runtime), true)?;
            let total_size = compute_path_size(&out_path);
            Ok(NativeBuildPlayerResponse {
                succeeded: true,
                cancelled: false,
                output_path: out_path.to_string_lossy().into_owned(),
                total_size,
                elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
                total_errors: 0,
                total_warnings: 0,
                error_summary: None,
                file_role: if android_args.aab {
                    "AndroidAppBundle".into()
                } else {
                    "AndroidApk".into()
                },
            })
        }
        BUILD_TARGET_STANDALONE_OSX
        | BUILD_TARGET_STANDALONE_LINUX64
        | BUILD_TARGET_STANDALONE_WINDOWS
        | BUILD_TARGET_STANDALONE_WINDOWS64 => {
            let desktop_target = match req.target {
                BUILD_TARGET_STANDALONE_OSX => DesktopTarget::Macos,
                BUILD_TARGET_STANDALONE_LINUX64 => DesktopTarget::Linux,
                _ => DesktopTarget::Windows,
            };
            let desktop_args = DesktopBuildArgs {
                target: desktop_target,
                project: ctx.project_root.clone(),
                out: out_path.clone(),
                release: is_release,
                development,
                bundle_id: ctx.overrides.bundle_id.clone(),
                product_name: ctx.overrides.product_name.clone(),
                min_macos_version: ctx.overrides.min_macos_version.clone(),
                playback_engine_dir: ctx.overrides.playback_engine_dir.clone(),
                scenes: req.scenes,
                skip_scripts: ctx.overrides.skip_scripts,
                extra_scripting_defines: req.extra_scripting_defines,
                no_build_player_handler: true,
                run_build_callbacks: ctx.overrides.run_build_callbacks,
                no_build_callbacks: ctx.overrides.no_build_callbacks,
            };
            let report = build_desktop_with_runtime(
                &desktop_args,
                RuntimeHandle::Shared(ctx.runtime),
                true,
            )?;
            let total_size = compute_path_size(&report.artifact_path);
            Ok(NativeBuildPlayerResponse {
                succeeded: true,
                cancelled: false,
                output_path: report.artifact_path.to_string_lossy().into_owned(),
                total_size,
                elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
                total_errors: 0,
                total_warnings: 0,
                error_summary: None,
                file_role: "StandalonePlayer".into(),
            })
        }
        other => bail!(
            "BuildPipeline.BuildPlayer target `{other}` is not supported by Unbound player builds"
        ),
    }
}

/// Parses a Unity or Unbound target string into `(graph_target_group, unity_build_target_enum)`.
pub fn parse_build_target_spec(spec: Option<&str>) -> (&'static str, i32) {
    if let Some(raw) = spec {
        let lower = raw.trim().to_ascii_lowercase();
        match lower.as_str() {
            "ios" | "ios-sim" | "ios-xcode" | "iphone" => return ("iOS", BUILD_TARGET_IOS),
            "android" => return ("Android", BUILD_TARGET_ANDROID),
            "macos" | "osx" | "osxuniversal" | "standaloneosx" => {
                return ("StandaloneOSX", BUILD_TARGET_STANDALONE_OSX);
            }
            "linux" | "linux64" | "standalonelinux64" => {
                return ("StandaloneLinux64", BUILD_TARGET_STANDALONE_LINUX64);
            }
            "windows" | "win" | "win64" | "standalonewindows64" => {
                return ("StandaloneWindows64", BUILD_TARGET_STANDALONE_WINDOWS64);
            }
            "win32" | "standalonewindows" => {
                return ("StandaloneWindows64", BUILD_TARGET_STANDALONE_WINDOWS);
            }
            "webgl" => return ("WebGL", BUILD_TARGET_WEBGL),
            _ => {}
        }
    }
    match crate::targets::current_host_os() {
        "macos" => ("StandaloneOSX", BUILD_TARGET_STANDALONE_OSX),
        "windows" => ("StandaloneWindows64", BUILD_TARGET_STANDALONE_WINDOWS64),
        _ => ("StandaloneLinux64", BUILD_TARGET_STANDALONE_LINUX64),
    }
}

/// Extracts `-buildTarget <VALUE>` from Unity-style command-line arguments if present.
pub fn extract_unity_build_target_arg(unity_args: &[String]) -> Option<String> {
    for i in 0..unity_args.len() {
        if unity_args[i].eq_ignore_ascii_case("-buildTarget")
            && let Some(val) = unity_args.get(i + 1)
        {
            return Some(val.clone());
        }
    }
    None
}

/// Builds the Unity-compatible `Environment.GetCommandLineArgs()` array exposed to Editor scripts.
pub fn build_unity_command_line(
    project: &Project,
    method: Option<&str>,
    target_hint: Option<&str>,
    extra_args: &[String],
) -> Vec<String> {
    let unity_exe = if cfg!(target_os = "macos") {
        project.install.data.join("MacOS").join("Unity")
    } else {
        project
            .install
            .data
            .parent()
            .unwrap_or(&project.install.data)
            .join("Unity")
    };
    let mut cmd = vec![unity_exe.to_string_lossy().into_owned()];

    let has_flag = |flag: &str| extra_args.iter().any(|a| a.eq_ignore_ascii_case(flag));

    if !has_flag("-batchmode") {
        cmd.push("-batchmode".into());
    }
    if !has_flag("-projectPath") {
        cmd.push("-projectPath".into());
        cmd.push(project.root.to_string_lossy().into_owned());
    }
    if let Some(m) = method
        && !has_flag("-executeMethod")
    {
        cmd.push("-executeMethod".into());
        cmd.push(m.to_string());
    }
    if let Some(t) = target_hint
        && !has_flag("-buildTarget")
    {
        let lower = t.trim().to_ascii_lowercase();
        let unity_name = match lower.as_str() {
            "ios" | "ios-sim" | "ios-xcode" | "iphone" => "iOS",
            "android" => "Android",
            "macos" | "osx" | "standaloneosx" => "OSXUniversal",
            "linux" | "linux64" | "standalonelinux64" => "Linux64",
            "windows" | "win" | "win64" | "standalonewindows64" => "Win64",
            other => other,
        };
        cmd.push("-buildTarget".into());
        cmd.push(unity_name.to_string());
    }
    cmd.extend(extra_args.iter().cloned());
    cmd
}

/// Fast source scan checking whether any project Editor script mentions
/// `RegisterBuildPlayerHandler` or `RegisterGetBuildPlayerOptionsHandler`.
pub fn graph_mentions_build_player_handler(graph: &unbound_project::assemblies::Graph) -> bool {
    for asm in &graph.assemblies {
        for src in &asm.sources {
            if let Some(content) = unbound_project::script_class::read_source_text(&src.file)
                && (content.contains("RegisterBuildPlayerHandler")
                    || content.contains("RegisterGetBuildPlayerOptionsHandler"))
            {
                return true;
            }
        }
    }
    false
}

/// Initializes CoreCLR + NativeApi + compiles & loads Editor assemblies + configures the headless
/// build session (command-line args, active build target, `[InitializeOnLoad]` / `[InitializeOnLoadMethod]`).
fn prepare_editor_build_domain(
    project: &Project,
    graph_target: &str,
    unity_build_target: i32,
    development: bool,
    location_path_name: Option<&Path>,
    command_line_args: Vec<String>,
    runtime_slot: &mut Option<unbound_host::ManagedRuntime>,
) -> Result<(
    PathBuf,
    ConfigureBuildSessionResponse,
    BuildCallbacksPrepareResponse,
    Box<unbound_runtime::native_api::NativeApi>,
)> {
    let plugins = unbound_runtime::prepare_plugins(project);
    let graph =
        project.script_graph_with_plugins(CompileMode::EditorPlayMode, graph_target, &plugins)?;
    if graph.assemblies.is_empty() {
        bail!(
            "project `{}` has no C# assemblies to load for Editor build pipeline",
            project.root.display()
        );
    }

    let mut request = project.compile_request(
        &graph,
        CompileMode::EditorPlayMode,
        true,
        unbound_project::CodeOptimization::Debug,
    );
    request.path_map = unbound_runtime::view::compile_path_map(project);
    if request.assemblies.is_empty() {
        bail!(
            "project `{}` produced no compilable Editor assemblies",
            project.root.display()
        );
    }

    if runtime_slot.is_none() {
        *runtime_slot = Some(
            unbound_host::ManagedRuntime::start().context("starting CoreCLR managed runtime")?,
        );
    }
    let runtime = runtime_slot.as_ref().expect("managed runtime initialized");

    let _runtime_state = unbound_runtime::state::initialize(project)?;
    let api = Box::new(unbound_runtime::native_api::api());
    type InitNativeFn = unsafe extern "C" fn(*const unbound_runtime::native_api::NativeApi) -> i32;
    let init_fn: InitNativeFn = unsafe {
        runtime.function(
            "Unbound.Host.BuildCallbacksHost, Unbound.Host",
            "InitializeNative",
        )?
    };
    let rc = unsafe { init_fn(&*api) };
    if rc != 0 {
        bail!("BuildCallbacksHost.InitializeNative failed with code {rc}");
    }

    let facade_dir = unbound_project::cache_root()
        .join("facades")
        .join(project.version.to_string());
    let facades: serde_json::Value = runtime.call(
        "facades",
        &json!({
            "unityManagedEngineDir": project.install.managed_engine_dir(),
            "platformModules": project.install.platform_modules(),
            "outputDir": facade_dir,
        }),
    )?;

    let mut scripts_by_asm: BTreeMap<String, Vec<serde_json::Value>> = BTreeMap::new();
    let mut assembly_meta: BTreeMap<String, serde_json::Value> = BTreeMap::new();
    for graph_asm in &graph.assemblies {
        let mut entries = Vec::new();
        let mut unity_sources = Vec::with_capacity(graph_asm.sources.len());
        for src in &graph_asm.sources {
            unity_sources.push(unbound_runtime::view::unity_path(project, &src.file));
            let Some(stem) = src.file.file_stem().and_then(|s| s.to_str()) else {
                continue;
            };
            let meta_path = PathBuf::from(format!("{}.meta", src.file.display()));
            let Some(guid) = unbound_project::assetdb::read_meta_guid(&meta_path) else {
                continue;
            };
            entries.push(json!({
                "className": stem,
                "guid": guid.to_string(),
                "namespace": "",
                "fileName": stem,
            }));
        }
        if !entries.is_empty() {
            scripts_by_asm.insert(graph_asm.name.clone(), entries);
        }
        assembly_meta.insert(
            graph_asm.name.clone(),
            json!({
                "asmdef": graph_asm.asmdef.as_ref().map(|a| unbound_runtime::view::unity_path(project, a)),
                "editor": graph_asm.editor_only,
                "sources": unity_sources,
                "defines": graph_asm.defines,
                "references": graph_asm.references,
                "rootNamespace": graph_asm.root_namespace,
                "allowUnsafe": graph_asm.allow_unsafe,
                "responseFile": graph_asm.response_file.as_ref().map(|r| unbound_runtime::view::unity_path(project, &r.path)),
                "responseFileDefines": graph_asm.response_file.as_ref().map(|r| &r.defines),
            }),
        );
    }

    let packages_json: Vec<serde_json::Value> = project
        .packages
        .iter()
        .map(|p| {
            let source = match p.source {
                unbound_project::PackageSource::Registry
                | unbound_project::PackageSource::Unbound => 1,
                unbound_project::PackageSource::BuiltIn => 2,
                unbound_project::PackageSource::Embedded => 3,
                unbound_project::PackageSource::Local => 4,
                unbound_project::PackageSource::Git => 5,
                unbound_project::PackageSource::LocalTarball => 6,
            };
            json!({
                "name": p.name,
                "version": p.version,
                "source": source,
                "resolvedPath": p.root,
            })
        })
        .collect();

    let view_dir = unbound_runtime::view::build(project).unwrap_or_else(|_| project.root.clone());
    println!(
        "Preparing Editor build domain ({graph_target}) across {} assembly(ies)...",
        request.assemblies.len()
    );

    let shim_search_dirs: Vec<PathBuf> = vec![request.cache_dir.clone()];
    let _: serde_json::Value = runtime.call(
        "install-editor-build-shims",
        &json!({
            "release": project.version.to_string(),
            "facadeDir": facades["outputDir"],
            "unityDataPath": project.install.data,
            "searchDirectories": shim_search_dirs,
        }),
    )?;

    let editor_plugin_dlls: Vec<PathBuf> = plugins
        .iter()
        .filter(|p| !p.analyzer && p.compatible_with("Editor"))
        .map(|p| p.file.clone())
        .collect();
    let prep: BuildCallbacksPrepareResponse = runtime.call(
        "prepare-build-callbacks",
        &json!({
            "compilation": request,
            "release": project.version.to_string(),
            "facadeDir": facades["outputDir"],
            "unboundDir": project.unbound_dir(),
            "workingDirectory": view_dir,
            "platform": graph_target,
            "frameworkDir": project.install.data.join("MonoBleedingEdge/lib/mono/4.5"),
            "deferInitializeOnLoad": true,
            "extraPlugins": editor_plugin_dlls,
            "scripts": scripts_by_asm,
            "assemblyMeta": assembly_meta,
            "packages": packages_json,
        }),
    )?;
    if prep.failed > 0 {
        for err in &prep.errors {
            eprintln!("  {err}");
        }
        bail!(
            "{} Editor assembly(ies) failed to compile while preparing build pipeline",
            prep.failed
        );
    }

    let settings = &project.settings;
    let product = if settings.product_name.trim().is_empty() {
        project
            .root
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("UnboundApp")
            .to_string()
    } else {
        settings.product_name.clone()
    };
    let company = if settings.company_name.trim().is_empty() {
        "DefaultCompany".to_string()
    } else {
        settings.company_name.clone()
    };
    let identifier = settings
        .identifier_for(graph_target)
        .map(String::from)
        .unwrap_or_else(|| {
            format!(
                "com.{}.{}",
                company.replace(' ', ""),
                product.replace(' ', "")
            )
        });
    let editor_scenes: Vec<serde_json::Value> = settings
        .build_scenes
        .iter()
        .map(|s| {
            json!({
                "path": s.path,
                "guid": s.guid.to_string(),
                "enabled": s.enabled,
            })
        })
        .collect();
    let config_objects: serde_json::Map<String, serde_json::Value> = settings
        .config_objects
        .iter()
        .map(|(name, (guid, file_id))| {
            (
                name.clone(),
                json!({ "guid": guid.to_string(), "fileId": file_id }),
            )
        })
        .collect();

    let builtins = builtin_resources_tables(project.profile.builtin_resources());

    let session: ConfigureBuildSessionResponse = runtime.call(
        "configure-build-session",
        &json!({
            "workingDirectory": view_dir,
            "projectPath": project.root,
            "productName": product,
            "companyName": company,
            "identifier": identifier,
            "bundleVersion": settings.bundle_version,
            "targetGroup": graph_target,
            "scriptingDefines": settings.defines_for(graph_target),
            "scriptingDefinesByGroup": settings.scripting_defines,
            "editorScenes": editor_scenes,
            "configObjects": config_objects,
            "builtins": builtins,
            "activeBuildTarget": unity_build_target,
            "development": development,
            "locationPathName": location_path_name.map(|p| p.to_string_lossy().into_owned()),
            "commandLineArgs": command_line_args,
            "runInitializeOnLoad": true,
        }),
    )?;

    Ok((view_dir, session, prep, api))
}

/// Runs a Unity-parity `--execute-method <Namespace.Type.Method>` invocation against the project,
/// wiring `BuildPipeline.BuildPlayer` directly to the native Unbound builders.
pub fn run_execute_method(args: &ExecuteMethodArgs) -> Result<ExecuteMethodReport> {
    let project_root = fs::canonicalize(&args.project)
        .with_context(|| format!("resolving project path {}", args.project.display()))?;
    let project = Project::open(&project_root)?;

    let inferred_target = args
        .target
        .clone()
        .or_else(|| extract_unity_build_target_arg(&args.unity_args));
    let (graph_target, unity_build_target) = parse_build_target_spec(inferred_target.as_deref());
    let development = !args.overrides.release.unwrap_or(true);

    let cmd_args = build_unity_command_line(
        &project,
        Some(&args.method),
        inferred_target.as_deref(),
        &args.unity_args,
    );

    let mut runtime_slot: Option<unbound_host::ManagedRuntime> = None;
    let (view_dir, _session, _prep, _native_api) = prepare_editor_build_domain(
        &project,
        graph_target,
        unity_build_target,
        development,
        args.overrides.default_out.as_deref(),
        cmd_args,
        &mut runtime_slot,
    )?;

    let runtime = runtime_slot.as_ref().expect("managed runtime initialized");
    let mut cb_ctx = NativeBuildCallbackContext {
        project_root: project.root.clone(),
        runtime,
        overrides: args.overrides.clone(),
        deferred_ios_builds: std::cell::RefCell::new(Vec::new()),
    };
    let cb_guard = NativeBuildCallbackGuard::register(runtime, &mut cb_ctx)?;

    println!("Executing C# method `{}`...", args.method);
    let exec_resp: BuildPipelineExecutionResponse = runtime.call(
        "execute-method",
        &json!({
            "methodName": args.method,
            "workingDirectory": view_dir,
        }),
    )?;
    drop(cb_guard);

    if exec_resp.quit_requested && exec_resp.exit_code != 0 {
        let extra = exec_resp
            .last_error_summary
            .as_deref()
            .filter(|s| !s.is_empty())
            .map(|s| format!(": {s}"))
            .unwrap_or_default();
        bail!(
            "--execute-method `{}` exited with non-zero code {}{}",
            args.method,
            exec_resp.exit_code,
            extra
        );
    }

    for plan in cb_ctx.deferred_ios_builds.into_inner() {
        finalize_ios_xcode_project(&plan)?;
    }

    Ok(ExecuteMethodReport {
        method: args.method.clone(),
        quit_requested: exec_resp.quit_requested,
        exit_code: exec_resp.exit_code,
        build_invoked_count: exec_resp.build_invoked_count,
        last_build_succeeded: exec_resp.last_build_succeeded,
        last_output_path: exec_resp.last_output_path.map(PathBuf::from),
        last_error_summary: exec_resp.last_error_summary,
    })
}

/// Checks if the project registers a `BuildPlayerWindow.RegisterBuildPlayerHandler` (or
/// `RegisterGetBuildPlayerOptionsHandler`) and, if so, executes it with `BuildPipeline.BuildPlayer`
/// wired to Unbound's native player builders.
///
/// Returns `Ok(Some(outcome))` when a custom handler ran, or `Ok(None)` when no handler was
/// registered (so the caller proceeds directly with the standard build).
#[allow(clippy::too_many_arguments)]
pub(crate) fn try_run_build_player_handler(
    project: &Project,
    graph_target: &str,
    unity_build_target: i32,
    unity_build_target_group: i32,
    out_path: &Path,
    scenes: &[String],
    development: bool,
    extra_scripting_defines: &[String],
    overrides: BuildContextOverrides,
    runtime_slot: &mut Option<unbound_host::ManagedRuntime>,
) -> Result<BuildHandlerCheck> {
    let plugins = unbound_runtime::prepare_plugins(project);
    let graph =
        project.script_graph_with_plugins(CompileMode::EditorPlayMode, graph_target, &plugins)?;
    if graph.assemblies.is_empty() || !graph_mentions_build_player_handler(&graph) {
        return Ok(BuildHandlerCheck::NotPresent);
    }

    let cmd_args = build_unity_command_line(project, None, Some(graph_target), &[]);
    let (view_dir, session, prep, native_api) = prepare_editor_build_domain(
        project,
        graph_target,
        unity_build_target,
        development,
        Some(out_path),
        cmd_args,
        runtime_slot,
    )?;

    if !session.has_build_player_handler && !session.has_get_build_player_options_handler {
        return Ok(BuildHandlerCheck::DomainPreparedWithoutHandler {
            preprocess_count: prep.preprocess_count,
            post_generate_gradle_count: prep.post_generate_gradle_count,
            postprocess_count: prep.postprocess_count,
            native_api,
        });
    }

    println!(
        "Invoking registered BuildPlayerWindow handler for {graph_target} (output: {})...",
        out_path.display()
    );

    let runtime = runtime_slot.as_ref().expect("managed runtime initialized");
    let mut cb_ctx = NativeBuildCallbackContext {
        project_root: project.root.clone(),
        runtime,
        overrides,
        deferred_ios_builds: std::cell::RefCell::new(Vec::new()),
    };
    let cb_guard = NativeBuildCallbackGuard::register(runtime, &mut cb_ctx)?;

    let options_bits = if development {
        BUILD_OPTION_DEVELOPMENT
    } else {
        0
    };
    let resp: BuildPipelineExecutionResponse = runtime.call(
        "run-build-player-handler",
        &json!({
            "target": unity_build_target,
            "targetGroup": unity_build_target_group,
            "subtarget": 0,
            "locationPathName": out_path.to_string_lossy(),
            "assetBundleManifestPath": "",
            "scenes": scenes,
            "options": options_bits,
            "extraScriptingDefines": extra_scripting_defines,
            "workingDirectory": view_dir,
        }),
    )?;
    drop(cb_guard);

    if !resp.handled {
        return Ok(BuildHandlerCheck::DomainPreparedWithoutHandler {
            preprocess_count: prep.preprocess_count,
            post_generate_gradle_count: prep.post_generate_gradle_count,
            postprocess_count: prep.postprocess_count,
            native_api,
        });
    }
    if resp.quit_requested && resp.exit_code != 0 {
        bail!(
            "BuildPlayerWindow handler exited with non-zero code {}",
            resp.exit_code
        );
    }
    if resp.build_invoked_count > 0 && !resp.last_build_succeeded {
        let extra = resp
            .last_error_summary
            .as_deref()
            .filter(|s| !s.is_empty())
            .map(|s| format!(": {s}"))
            .unwrap_or_default();
        bail!("BuildPipeline.BuildPlayer failed inside BuildPlayerWindow handler{extra}");
    }
    if resp.build_invoked_count == 0 && !out_path.exists() {
        bail!(
            "BuildPlayerWindow handler completed without invoking BuildPipeline.BuildPlayer and produced no output at {}",
            out_path.display()
        );
    }

    for plan in cb_ctx.deferred_ios_builds.into_inner() {
        finalize_ios_xcode_project(&plan)?;
    }

    Ok(BuildHandlerCheck::Handled(BuildHandlerOutcome {
        build_invoked_count: resp.build_invoked_count,
        last_build_succeeded: resp.last_build_succeeded,
        last_output_path: resp.last_output_path.map(PathBuf::from),
    }))
}

fn compute_path_size(path: &Path) -> u64 {
    if let Ok(meta) = fs::metadata(path) {
        if meta.is_file() {
            return meta.len();
        }
        if meta.is_dir() {
            let mut total = 0u64;
            for entry in walkdir::WalkDir::new(path)
                .into_iter()
                .filter_map(|e| e.ok())
            {
                if entry.file_type().is_file()
                    && let Ok(m) = entry.metadata()
                {
                    total = total.saturating_add(m.len());
                }
            }
            return total;
        }
    }
    0
}

fn builtin_resources_tables(raw_json: &str) -> serde_json::Value {
    let mut table: serde_json::Value =
        serde_json::from_str(raw_json).unwrap_or(serde_json::Value::Null);
    if let Some(map) = table.as_object_mut() {
        map.remove("source");
        map.remove("removed");
    }
    table
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_build_target_spec_maps_unity_and_cli_names() {
        assert_eq!(
            parse_build_target_spec(Some("ios")),
            ("iOS", BUILD_TARGET_IOS)
        );
        assert_eq!(
            parse_build_target_spec(Some("ios-xcode")),
            ("iOS", BUILD_TARGET_IOS)
        );
        assert_eq!(
            parse_build_target_spec(Some("iOS")),
            ("iOS", BUILD_TARGET_IOS)
        );
        assert_eq!(
            parse_build_target_spec(Some("Android")),
            ("Android", BUILD_TARGET_ANDROID)
        );
        assert_eq!(
            parse_build_target_spec(Some("StandaloneOSX")),
            ("StandaloneOSX", BUILD_TARGET_STANDALONE_OSX)
        );
        assert_eq!(
            parse_build_target_spec(Some("StandaloneLinux64")),
            ("StandaloneLinux64", BUILD_TARGET_STANDALONE_LINUX64)
        );
        assert_eq!(
            parse_build_target_spec(Some("StandaloneWindows64")),
            ("StandaloneWindows64", BUILD_TARGET_STANDALONE_WINDOWS64)
        );
    }

    #[test]
    fn extract_unity_build_target_arg_finds_flag_case_insensitively() {
        let args = vec![
            "-batchmode".to_string(),
            "-buildtarget".to_string(),
            "iOS".to_string(),
            "-customFlag".to_string(),
            "hello".to_string(),
        ];
        assert_eq!(
            extract_unity_build_target_arg(&args),
            Some("iOS".to_string())
        );
        assert_eq!(extract_unity_build_target_arg(&["-quit".into()]), None);
    }

    #[test]
    fn builtin_resources_tables_strips_metadata_keys_and_keeps_extra_and_default() {
        let profile = unbound_compat::Profile::for_version(
            "6000.0.71f1".parse().expect("valid Unity version"),
        )
        .expect("profile for 6000.0.71f1");
        let tables = builtin_resources_tables(profile.builtin_resources());
        let obj = tables.as_object().expect("builtin tables object");
        assert!(!obj.contains_key("source"));
        assert!(!obj.contains_key("removed"));
        let extra = obj["extra"].as_object().expect("extra table");
        assert_eq!(extra["10752"]["class"].as_i64(), Some(48));
        assert_eq!(extra["10753"]["class"].as_i64(), Some(48));
        assert!(obj["default"].is_object());
    }
}
