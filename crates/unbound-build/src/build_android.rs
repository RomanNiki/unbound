//! `unbound build android`: standalone Android `.apk` / `.aab` build pipeline.
//!
//! Discovers Android SDK/NDK/JDK (environment variables, default SDK path, or Unity Hub's
//! `PlaybackEngines/AndroidPlayer/`), compiles the project's Android player scripts, packs
//! reachable scenes and assets (skipping `.meta` and `Editor/` files), merges
//! `Assets/Plugins/Android/` (`.so`, `.jar`, `.aar`, `.java`, `AndroidManifest.xml`, Gradle
//! templates), cross-compiles `crates/unbound-android` into `lib/<abi>/libunbound.so`, compiles
//! the `com.unity3d.player.{UnityPlayer,UnityPlayerActivity}` compatibility shim into
//! `classes.dex`, and packages, aligns, signs, and verifies the resulting `.apk`.
use crate::build_android_gradle::{
    self, AndroidDisplayManifestConfig, GradleProjectConfig, GradleSigningConfig,
    ManifestMergeOptions,
};
use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Instant;
use unbound_compat::CompileMode;
use unbound_project::Project;
use unbound_yaml::{Guid, Value};
use walkdir::WalkDir;
use zip::write::SimpleFileOptions;
use zip::{CompressionMethod, ZipArchive, ZipWriter};

/// Arguments for `unbound build android`.
#[derive(Debug, Clone)]
pub struct AndroidBuildArgs {
    pub project: PathBuf,
    pub out: PathBuf,
    pub abis: Vec<String>,
    pub release: bool,
    pub min_sdk: Option<u32>,
    pub target_sdk: Option<u32>,
    pub package_name: Option<String>,
    pub skip_scripts: bool,
    pub export_gradle: Option<PathBuf>,
    pub gradle: bool,
    pub aab: bool,
    pub run_build_callbacks: bool,
    pub no_build_callbacks: bool,
    pub texture_compression: String,
    pub keystore: Option<PathBuf>,
    pub keystore_pass: Option<String>,
    pub key_alias: Option<String>,
    pub key_pass: Option<String>,
    /// Optional explicit build scene paths (`Assets/.../*.unity`; defaults to enabled
    /// `EditorBuildSettings.scenes`).
    pub scenes: Vec<String>,
    /// Extra C# preprocessor defines forwarded from `BuildPlayerOptions.extraScriptingDefines`.
    pub extra_scripting_defines: Vec<String>,
    /// Skip invoking registered `BuildPlayerWindow` handlers (set automatically during re-entrant
    /// `BuildPipeline.BuildPlayer` execution).
    pub no_build_player_handler: bool,
}

/// Supported Android ABIs and their corresponding Rust target triples and NDK Clang prefixes.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum AndroidAbi {
    Arm64V8a,
    X86_64,
    ArmeabiV7a,
}

impl AndroidAbi {
    pub fn parse(s: &str) -> Result<Self> {
        match s.trim() {
            "arm64-v8a" | "arm64" | "aarch64" => Ok(Self::Arm64V8a),
            "x86_64" | "x64" => Ok(Self::X86_64),
            "armeabi-v7a" | "armv7" | "arm" => Ok(Self::ArmeabiV7a),
            other => bail!(
                "unsupported Android ABI '{other}' (expected arm64-v8a, x86_64, or armeabi-v7a)"
            ),
        }
    }

    pub fn android_name(self) -> &'static str {
        match self {
            Self::Arm64V8a => "arm64-v8a",
            Self::X86_64 => "x86_64",
            Self::ArmeabiV7a => "armeabi-v7a",
        }
    }

    pub fn rust_triple(self) -> &'static str {
        match self {
            Self::Arm64V8a => "aarch64-linux-android",
            Self::X86_64 => "x86_64-linux-android",
            Self::ArmeabiV7a => "armv7-linux-androideabi",
        }
    }

    pub fn cargo_env_triple(self) -> &'static str {
        match self {
            Self::Arm64V8a => "AARCH64_LINUX_ANDROID",
            Self::X86_64 => "X86_64_LINUX_ANDROID",
            Self::ArmeabiV7a => "ARMV7_LINUX_ANDROIDEABI",
        }
    }

    pub fn cc_env_triple(self) -> &'static str {
        match self {
            Self::Arm64V8a => "aarch64_linux_android",
            Self::X86_64 => "x86_64_linux_android",
            Self::ArmeabiV7a => "armv7_linux_androideabi",
        }
    }

    pub fn clang_prefix(self) -> &'static str {
        match self {
            Self::Arm64V8a => "aarch64-linux-android",
            Self::X86_64 => "x86_64-linux-android",
            Self::ArmeabiV7a => "armv7a-linux-androideabi",
        }
    }

    pub fn dotnet_rid(self) -> &'static str {
        match self {
            Self::Arm64V8a => "android-arm64",
            Self::X86_64 => "android-x64",
            Self::ArmeabiV7a => "linux-bionic-arm",
        }
    }

    /// Whether this ABI uses .NET 10 CoreCLR (`android-arm64` / `android-x64`, RyuJIT + Tiered
    /// PGO + Crossgen2 ReadyToRun) instead of 32-bit MonoVM (`linux-bionic-arm`).
    pub fn uses_coreclr(self) -> bool {
        matches!(self, Self::Arm64V8a | Self::X86_64)
    }

    pub fn openssl_target(self) -> &'static str {
        match self {
            Self::Arm64V8a => "android-arm64",
            Self::X86_64 => "android-x86_64",
            Self::ArmeabiV7a => "android-arm",
        }
    }

    pub fn ndk_sysroot_triple(self) -> &'static str {
        match self {
            Self::Arm64V8a => "aarch64-linux-android",
            Self::X86_64 => "x86_64-linux-android",
            Self::ArmeabiV7a => "arm-linux-androideabi",
        }
    }
}

/// Discovered Android SDK, NDK, Build-Tools, Platform, and JDK paths.
#[derive(Debug, Clone)]
pub struct AndroidToolchain {
    pub sdk_root: PathBuf,
    pub ndk_root: PathBuf,
    pub ndk_llvm_bin: PathBuf,
    pub build_tools: PathBuf,
    pub aapt2: PathBuf,
    pub d8: PathBuf,
    pub zipalign: PathBuf,
    pub apksigner: PathBuf,
    pub android_jar: PathBuf,
    pub target_sdk: u32,
    pub javac: PathBuf,
    #[allow(dead_code)]
    pub java: PathBuf,
    pub keytool: PathBuf,
    pub java_home: Option<PathBuf>,
    #[allow(dead_code)]
    pub bundletool_jar: Option<PathBuf>,
    #[allow(dead_code)]
    pub gradle: Option<PathBuf>,
}

impl AndroidToolchain {
    pub fn discover(requested_target_sdk: Option<u32>, min_sdk: u32) -> Result<Self> {
        let sdk_root = find_android_sdk().ok_or_else(|| {
            anyhow!(
                "Android SDK not found. Set ANDROID_HOME or install Android SDK in \
                 ~/Library/Android/sdk (macOS), ~/Android/Sdk (Linux), or Unity Hub Android Build Support."
            )
        })?;
        let ndk_root = find_android_ndk(&sdk_root).ok_or_else(|| {
            anyhow!(
                "Android NDK not found. Set ANDROID_NDK_HOME or install NDK under {}/ndk or Unity Hub Android Build Support.",
                sdk_root.display()
            )
        })?;
        let ndk_llvm_bin = find_ndk_llvm_bin(&ndk_root).ok_or_else(|| {
            anyhow!(
                "Android NDK LLVM prebuilt toolchain not found under {}",
                ndk_root.display()
            )
        })?;
        let build_tools = find_latest_build_tools(&sdk_root).ok_or_else(|| {
            anyhow!(
                "Android SDK build-tools (aapt2/d8/zipalign/apksigner) not found under {}/build-tools",
                sdk_root.display()
            )
        })?;
        let (target_sdk, android_jar) =
            find_android_platform(&sdk_root, requested_target_sdk, min_sdk)?;
        let (java_home, java, javac, keytool) = find_jdk()?;
        let bundletool_jar = find_bundletool();
        let gradle = find_gradle();

        Ok(Self {
            aapt2: build_tools.join(exe("aapt2")),
            d8: build_tools.join(bat_or_plain("d8")),
            zipalign: build_tools.join(exe("zipalign")),
            apksigner: build_tools.join(bat_or_plain("apksigner")),
            sdk_root,
            ndk_root,
            ndk_llvm_bin,
            build_tools,
            android_jar,
            target_sdk,
            javac,
            java,
            keytool,
            java_home,
            bundletool_jar,
            gradle,
        })
    }

    pub fn clang_for(&self, abi: AndroidAbi, min_sdk: u32) -> Result<PathBuf> {
        // NDK r27+/r28+ ships API wrappers from 21..35; pick requested min_sdk or nearest higher.
        for api in min_sdk..=36 {
            let candidate = self
                .ndk_llvm_bin
                .join(format!("{}{}-clang", abi.clang_prefix(), api));
            if candidate.is_file() {
                return Ok(candidate);
            }
        }
        bail!(
            "NDK clang for {} (API >= {}) not found in {}",
            abi.android_name(),
            min_sdk,
            self.ndk_llvm_bin.display()
        )
    }

    pub fn clangxx_for(&self, abi: AndroidAbi, min_sdk: u32) -> Result<PathBuf> {
        let clang = self.clang_for(abi, min_sdk)?;
        Ok(PathBuf::from(format!("{}++", clang.display())))
    }

    pub fn ar(&self) -> PathBuf {
        self.ndk_llvm_bin.join(exe("llvm-ar"))
    }
}

fn exe(name: &str) -> String {
    if cfg!(windows) {
        format!("{name}.exe")
    } else {
        name.to_string()
    }
}

fn bat_or_plain(name: &str) -> String {
    if cfg!(windows) {
        format!("{name}.bat")
    } else {
        name.to_string()
    }
}

pub(crate) fn unity_android_player_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    let hub_dirs: Vec<PathBuf> = if cfg!(target_os = "macos") {
        vec![PathBuf::from("/Applications/Unity/Hub/Editor")]
    } else if let Some(home) = home_dir() {
        vec![home.join("Unity/Hub/Editor")]
    } else {
        Vec::new()
    };
    for hub in hub_dirs {
        let Ok(entries) = fs::read_dir(&hub) else {
            continue;
        };
        let mut versions: Vec<PathBuf> = entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.is_dir())
            .collect();
        versions.sort();
        versions.reverse();
        for ver in versions {
            for rel in [
                "Editor/Data/PlaybackEngines/AndroidPlayer",
                "PlaybackEngines/AndroidPlayer",
            ] {
                let player = ver.join(rel);
                if player.is_dir() {
                    roots.push(player);
                }
            }
        }
    }
    roots
}

fn home_dir() -> Option<PathBuf> {
    std::env::var_os("HOME")
        .or_else(|| std::env::var_os("USERPROFILE"))
        .map(PathBuf::from)
}

fn find_android_sdk() -> Option<PathBuf> {
    let mut candidates = Vec::new();
    for var in ["ANDROID_HOME", "ANDROID_SDK_ROOT"] {
        if let Some(p) = std::env::var_os(var) {
            candidates.push(PathBuf::from(p));
        }
    }
    if let Some(home) = home_dir() {
        candidates.push(home.join("Library/Android/sdk"));
        candidates.push(home.join("Android/Sdk"));
    }
    for player in unity_android_player_roots() {
        candidates.push(player.join("SDK"));
    }
    candidates
        .into_iter()
        .find(|p| p.join("platforms").is_dir() && p.join("build-tools").is_dir())
}

fn find_android_ndk(sdk_root: &Path) -> Option<PathBuf> {
    for var in ["ANDROID_NDK_HOME", "ANDROID_NDK_ROOT", "NDK_HOME"] {
        if let Some(p) = std::env::var_os(var) {
            let path = PathBuf::from(p);
            if path.join("toolchains/llvm/prebuilt").is_dir() {
                return Some(path);
            }
        }
    }
    // Check `<sdk>/ndk/<highest>`
    let ndk_dir = sdk_root.join("ndk");
    if let Ok(entries) = fs::read_dir(&ndk_dir) {
        let mut versions: Vec<PathBuf> = entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.join("toolchains/llvm/prebuilt").is_dir())
            .collect();
        versions.sort_by(|a, b| compare_version_dir_names(a, b));
        if let Some(latest) = versions.pop() {
            return Some(latest);
        }
    }
    for player in unity_android_player_roots() {
        let ndk = player.join("NDK");
        if ndk.join("toolchains/llvm/prebuilt").is_dir() {
            return Some(ndk);
        }
    }
    None
}

fn find_ndk_llvm_bin(ndk_root: &Path) -> Option<PathBuf> {
    let prebuilt = ndk_root.join("toolchains/llvm/prebuilt");
    let preferred: &[&str] = if cfg!(target_os = "macos") {
        &["darwin-arm64", "darwin-x86_64"]
    } else if cfg!(target_os = "linux") {
        &["linux-x86_64", "linux-aarch64"]
    } else {
        &["windows-x86_64"]
    };
    for host in preferred {
        let bin = prebuilt.join(host).join("bin");
        if bin.is_dir() {
            return Some(bin);
        }
    }
    fs::read_dir(&prebuilt).ok()?.find_map(|entry| {
        let bin = entry.ok()?.path().join("bin");
        bin.is_dir().then_some(bin)
    })
}

fn find_latest_build_tools(sdk_root: &Path) -> Option<PathBuf> {
    let dir = sdk_root.join("build-tools");
    let mut versions: Vec<PathBuf> = fs::read_dir(&dir)
        .ok()?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter(|p| {
            p.join(exe("aapt2")).is_file()
                && p.join(bat_or_plain("d8")).is_file()
                && p.join(exe("zipalign")).is_file()
                && p.join(bat_or_plain("apksigner")).is_file()
        })
        .collect();
    versions.sort_by(|a, b| compare_version_dir_names(a, b));
    versions.pop()
}

fn find_android_platform(
    sdk_root: &Path,
    requested: Option<u32>,
    min_sdk: u32,
) -> Result<(u32, PathBuf)> {
    let dir = sdk_root.join("platforms");
    let mut installed: Vec<(u32, PathBuf)> = fs::read_dir(&dir)
        .with_context(|| format!("reading {}", dir.display()))?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter_map(|p| {
            let name = p.file_name()?.to_str()?;
            let api: u32 = name.strip_prefix("android-")?.parse().ok()?;
            let jar = p.join("android.jar");
            jar.is_file().then_some((api, jar))
        })
        .collect();
    installed.sort_by_key(|(api, _)| *api);
    if let Some(req) = requested {
        if let Some(found) = installed.iter().find(|(api, _)| *api == req) {
            return Ok(found.clone());
        }
        bail!(
            "requested Android platform android-{req} not installed in {}",
            dir.display()
        );
    }
    installed
        .into_iter()
        .rev()
        .find(|(api, _)| *api >= min_sdk)
        .ok_or_else(|| {
            anyhow!(
                "no Android SDK platform >= API {min_sdk} found in {}",
                dir.display()
            )
        })
}

fn find_jdk() -> Result<(Option<PathBuf>, PathBuf, PathBuf, PathBuf)> {
    let mut homes = Vec::new();
    if let Some(h) = std::env::var_os("JAVA_HOME") {
        homes.push(PathBuf::from(h));
    }
    for player in unity_android_player_roots() {
        homes.push(player.join("OpenJDK"));
    }
    for home in homes {
        let java = home.join("bin").join(exe("java"));
        let javac = home.join("bin").join(exe("javac"));
        let keytool = home.join("bin").join(exe("keytool"));
        if java.is_file() && javac.is_file() && keytool.is_file() {
            return Ok((Some(home), java, javac, keytool));
        }
    }
    let java = which_in_path(&exe("java"))
        .ok_or_else(|| anyhow!("JDK not found (set JAVA_HOME or install OpenJDK 17+)"))?;
    let javac = which_in_path(&exe("javac"))
        .ok_or_else(|| anyhow!("javac not found (install a full JDK, not only a JRE)"))?;
    let keytool = which_in_path(&exe("keytool"))
        .ok_or_else(|| anyhow!("keytool not found (install a full JDK)"))?;
    Ok((None, java, javac, keytool))
}

fn find_bundletool() -> Option<PathBuf> {
    for player in unity_android_player_roots() {
        let tools = player.join("Tools");
        if let Ok(entries) = fs::read_dir(&tools) {
            for entry in entries.flatten() {
                let p = entry.path();
                if p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.starts_with("bundletool-all") && n.ends_with(".jar"))
                {
                    return Some(p);
                }
            }
        }
    }
    None
}

fn find_gradle() -> Option<PathBuf> {
    build_android_gradle::find_gradle_executable()
}

fn which_in_path(name: &str) -> Option<PathBuf> {
    let path = std::env::var_os("PATH")?;
    std::env::split_paths(&path)
        .map(|dir| dir.join(name))
        .find(|p| p.is_file())
}

fn compare_version_dir_names(a: &Path, b: &Path) -> std::cmp::Ordering {
    let parse = |p: &Path| -> Vec<u64> {
        p.file_name()
            .and_then(|n| n.to_str())
            .unwrap_or_default()
            .split(|c: char| !c.is_ascii_digit())
            .filter_map(|s| s.parse::<u64>().ok())
            .collect()
    };
    parse(a).cmp(&parse(b))
}

/// Manifest serialized to `assets/unbound/manifest.json` (matches `unbound-android`).
#[derive(Debug, Serialize)]
struct PackManifest {
    format_version: u32,
    build_id: String,
    product_name: String,
    company_name: String,
    package_name: String,
    version_name: String,
    version_code: i32,
    unity_version: String,
    graphics_apis: Vec<String>,
    clear_color: [f32; 4],
    scenes: Vec<PackedScene>,
    managed_assemblies: Vec<String>,
    managed_facades: Vec<String>,
    game_assemblies: Vec<PackedAssembly>,
    native_plugins: Vec<String>,
    preloaded_plugins: Vec<String>,
    assets: Vec<String>,
    asset_index: Vec<PackedAssetEntry>,
    preloaded_assets: Vec<PackedPreloadedAsset>,
    tags: Vec<String>,
    layers: Vec<String>,
    sorting_layers: Vec<PackedSortingLayer>,
    fixed_delta_time: f32,
    maximum_delta_time: f32,
    time_scale: f32,
    color_space: i32,
    transparency_sort_mode: i32,
    transparency_sort_axis: [f32; 3],
    tier_use_hdr: [bool; 3],
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    shader_defines: Vec<String>,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    shader_headers: BTreeMap<String, String>,
    /// True when `runtime_initializers` was pre-baked at build time from ECMA-335 metadata so
    /// Android can skip full-domain reflection scanning on cold boot.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    has_runtime_initializer_manifest: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    runtime_initializers: Vec<PackedRuntimeInitializer>,
}

#[derive(Debug, Serialize)]
struct PackedRuntimeInitializer {
    assembly_name: String,
    type_full_name: String,
    method_name: String,
}

#[derive(Debug, Serialize)]
struct PackedPluginScript {
    file_id: i64,
    type_full_name: String,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    is_script_class: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    is_plugin_asset: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    is_nested: bool,
}

#[derive(Debug, Serialize)]
struct PackedSortingLayer {
    name: String,
    id: i32,
    locked: bool,
}

#[derive(Debug, Serialize)]
struct PackedPreloadedAsset {
    guid: String,
    file_id: i64,
}

fn is_zero_i64(v: &i64) -> bool {
    *v == 0
}

#[derive(Debug, Serialize)]
struct PackedAssetEntry {
    guid: String,
    unity_path: String,
    pack_path: String,
    kind: String,
    #[serde(skip_serializing_if = "is_zero_i64")]
    main_file_id: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    main_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    shader_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    texture: Option<PackedTextureMeta>,
}

#[derive(Debug, Clone, Serialize)]
struct PackedTextureMeta {
    srgb: bool,
    filter_mode: i32,
    wrap_u: i32,
    wrap_v: i32,
    wrap_w: i32,
    aniso_level: i32,
    readable: bool,
    alpha_is_transparency: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    is_cubemap: bool,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    usage_mode: i32,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    ignore_mipmap_limit: bool,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    sprites: Vec<PackedSpriteMeta>,
}

#[derive(Debug, Clone, Serialize)]
struct PackedSpriteMeta {
    file_id: i64,
    name: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    sprite_id: String,
    rect: [f32; 4],
    pivot: [f32; 2],
    border: [f32; 4],
    pixels_per_unit: f32,
    mesh_type: i32,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    polygon: bool,
}

#[derive(Debug, Serialize)]
struct PackedScene {
    build_index: usize,
    unity_path: String,
    pack_path: String,
}

#[derive(Debug, Serialize)]
struct PackedAssembly {
    name: String,
    pack_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    plugin_guid: Option<String>,
    scripts: Vec<PackedScript>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    identity_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    identity_version: Option<String>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    is_reference_assembly: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    has_prebaked_plugin_scripts: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    plugin_scripts: Vec<PackedPluginScript>,
}

fn is_zero_i32(v: &i32) -> bool {
    *v == 0
}

#[derive(Debug, Serialize)]
struct PackedScript {
    file_name: String,
    class_name: Option<String>,
    guid: String,
    namespace: Option<String>,
    #[serde(skip_serializing_if = "is_zero_i32")]
    execution_order: i32,
}

/// Entry point for `unbound build android`.
pub fn build_android(args: &AndroidBuildArgs) -> Result<()> {
    build_android_with_runtime(
        args,
        crate::execute_method::RuntimeHandle::Owned(None),
        false,
    )
}

pub(crate) fn build_android_with_runtime(
    args: &AndroidBuildArgs,
    mut managed_runtime: crate::execute_method::RuntimeHandle<'_>,
    from_build_pipeline: bool,
) -> Result<()> {
    let started = Instant::now();
    let abis: Vec<AndroidAbi> = {
        let mut set = BTreeSet::new();
        for a in &args.abis {
            set.insert(AndroidAbi::parse(a)?);
        }
        if set.is_empty() {
            set.insert(AndroidAbi::Arm64V8a);
        }
        set.into_iter().collect()
    };

    let is_aab = args.aab
        || args
            .out
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("aab"));

    let project = Project::open_with_options(
        &args.project,
        &unbound_project::OpenOptions {
            allow_unreplaced_unity: true,
            ..Default::default()
        },
    )
    .with_context(|| format!("opening Unity project at {}", args.project.display()))?;
    crate::package_gate::enforce_strict_package_gate(&project)?;

    let mut _callback_native_api: Option<Box<unbound_runtime::native_api::NativeApi>> = None;
    let mut preloaded_callbacks: Option<crate::build_callbacks::PreparedBuildCallbacks> = None;

    // Check for registered BuildPlayerWindow handlers before running the standard build.
    if !from_build_pipeline
        && !args.no_build_player_handler
        && !args.no_build_callbacks
        && !(args.skip_scripts && !args.run_build_callbacks)
        && let crate::execute_method::RuntimeHandle::Owned(ref mut owned_slot) = managed_runtime
    {
        let overrides = crate::execute_method::BuildContextOverrides {
            default_out: Some(args.out.clone()),
            release: Some(args.release),
            bundle_id: args.package_name.clone(),
            skip_scripts: args.skip_scripts,
            no_build_callbacks: args.no_build_callbacks,
            run_build_callbacks: args.run_build_callbacks,
            abis: args.abis.clone(),
            min_sdk: args.min_sdk,
            target_sdk: args.target_sdk,
            export_gradle: args.export_gradle.clone(),
            gradle: args.gradle,
            aab: args.aab,
            texture_compression: Some(args.texture_compression.clone()),
            keystore: args.keystore.clone(),
            keystore_pass: args.keystore_pass.clone(),
            key_alias: args.key_alias.clone(),
            key_pass: args.key_pass.clone(),
            ..Default::default()
        };
        match crate::execute_method::try_run_build_player_handler(
            &project,
            "Android",
            crate::execute_method::BUILD_TARGET_ANDROID,
            crate::execute_method::BUILD_TARGET_GROUP_ANDROID,
            &args.out,
            &args.scenes,
            !args.release,
            &args.extra_scripting_defines,
            overrides,
            owned_slot,
        )? {
            crate::execute_method::BuildHandlerCheck::Handled(_) => return Ok(()),
            crate::execute_method::BuildHandlerCheck::DomainPreparedWithoutHandler {
                preprocess_count,
                post_generate_gradle_count,
                postprocess_count,
                native_api,
            } => {
                _callback_native_api = Some(native_api);
                preloaded_callbacks = Some(crate::build_callbacks::PreparedBuildCallbacks {
                    preprocess_count,
                    post_generate_gradle_count,
                    postprocess_count,
                    excluded_plugins: Vec::new(),
                });
            }
            crate::execute_method::BuildHandlerCheck::NotPresent => {}
        }
    }

    let settings = &project.settings;
    let product_name = if settings.product_name.trim().is_empty() {
        project
            .root
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("UnboundPlayer")
            .to_string()
    } else {
        settings.product_name.trim().to_string()
    };
    let company_name = if settings.company_name.trim().is_empty() {
        "DefaultCompany".to_string()
    } else {
        settings.company_name.trim().to_string()
    };
    let package_name = resolve_package_name(
        args.package_name.as_deref(),
        settings
            .application_identifiers
            .get("Android")
            .map(String::as_str),
        &company_name,
        &product_name,
    );
    let version_name = if settings.bundle_version.trim().is_empty() {
        "1.0".to_string()
    } else {
        settings.bundle_version.trim().to_string()
    };
    let version_code = settings.android_bundle_version_code.max(1);
    let min_sdk = args
        .min_sdk
        .unwrap_or_else(|| (settings.android_min_sdk_version.max(24)) as u32)
        .max(24);
    let requested_target = args.target_sdk.or_else(|| {
        (settings.android_target_sdk_version > 0)
            .then_some(settings.android_target_sdk_version as u32)
    });

    let toolchain = AndroidToolchain::discover(requested_target, min_sdk)?;
    println!(
        "Android toolchain:\n  SDK:         {}\n  NDK:         {}\n  Build-Tools: {}\n  Platform:    android-{}\n  JDK:         {}\n  Gradle:      {}",
        toolchain.sdk_root.display(),
        toolchain.ndk_root.display(),
        toolchain.build_tools.display(),
        toolchain.target_sdk,
        toolchain.javac.display(),
        toolchain
            .gradle
            .as_ref()
            .map(|p| p.display().to_string())
            .unwrap_or_else(|| "not found".to_string()),
    );

    // Shared CoreCLR host (started lazily at most once per process for callbacks + script compile).
    let callbacks_state = if let Some(preloaded) = preloaded_callbacks {
        preloaded
    } else {
        prepare_editor_build_callbacks(&project, args, &mut managed_runtime)?
    };
    let mut additional_streaming_assets = Vec::new();
    if callbacks_state.has_preprocess() {
        let rt = managed_runtime.get_or_init()?;
        let pre = crate::build_callbacks::invoke_build_callbacks_detailed(
            rt,
            "preprocess",
            "Android",
            None,
            &args.out,
            None,
            args.release,
            is_aab,
            0,
            started.elapsed().as_secs_f64() * 1000.0,
            true,
        )?;
        if !pre.invoked.is_empty() {
            println!("Preprocess build callbacks: {}", pre.invoked.join(", "));
        }
        additional_streaming_assets = pre.additional_streaming_assets;
    }

    // Stage all build intermediates under Library/Unbound/android-build/ (never touching Assets/).
    let stage = project.unbound_dir().join("android-build");
    if stage.exists() {
        fs::remove_dir_all(&stage)?;
    }
    fs::create_dir_all(&stage)?;
    let assets_stage = stage.join("assets");
    let unbound_assets = assets_stage.join("unbound");
    let lib_stage = stage.join("lib");
    fs::create_dir_all(&unbound_assets)?;
    fs::create_dir_all(&lib_stage)?;

    // 1. Cross-compile libunbound.so and publish .NET 10 Android runtime for each ABI.
    let enable_r2r = validate_android_abi_combination(&abis)?;
    let workspace_root = find_workspace_root()?;
    let mut native_sizes: BTreeMap<String, u64> = BTreeMap::new();
    let mut managed_runtime_dlls: Vec<String> = Vec::new();
    let mut runtime_jars: Vec<PathBuf> = Vec::new();
    let runtime_jars_dir = stage.join("runtime-jars");
    for (idx, &abi) in abis.iter().enumerate() {
        let so_path =
            build_unbound_android_so(&workspace_root, &toolchain, abi, min_sdk, args.release)?;
        let abi_dir = lib_stage.join(abi.android_name());
        fs::create_dir_all(&abi_dir)?;
        let dest = abi_dir.join("libunbound.so");
        fs::copy(&so_path, &dest)
            .with_context(|| format!("copying {} -> {}", so_path.display(), dest.display()))?;
        let raw_bytes = fs::metadata(&dest)?.len();
        native_sizes.insert(abi.android_name().to_string(), raw_bytes);

        let (dlls, jars) = publish_android_managed_runtime(
            &workspace_root,
            abi,
            &abi_dir,
            &unbound_assets.join("managed"),
            &runtime_jars_dir,
            idx == 0,
            enable_r2r,
        )?;
        if idx == 0 {
            managed_runtime_dlls = dlls;
            runtime_jars = jars;
        }
        if !abi.uses_coreclr() {
            stage_android_openssl(&toolchain, abi, min_sdk, &abi_dir)?;
        }
        stage_android_physx(&workspace_root, &toolchain, abi, min_sdk, &abi_dir)?;
    }

    // 2. Compile managed game scripts for Android (Player mode, UNITY_ANDROID, !UNITY_EDITOR)
    //    and pack UnityEngine module facades.
    let (game_assemblies, managed_facades, has_runtime_initializer_manifest, runtime_initializers) =
        if args.skip_scripts {
            (Vec::new(), Vec::new(), true, Vec::new())
        } else {
            let (mut assemblies, facades, facade_cache_dir, plugin_dll_names) =
                compile_android_scripts_and_facades(
                    &project,
                    args.release,
                    &args.extra_scripting_defines,
                    &unbound_assets.join("game"),
                    &unbound_assets.join("facades"),
                    &mut managed_runtime,
                )?;
            let mut has_boot_meta = false;
            let mut packed_runtime_inits = Vec::new();
            if let Ok(rt) = managed_runtime.get_or_init() {
                let mut search_dirs = vec![
                    unbound_assets.join("facades"),
                    unbound_assets.join("managed"),
                ];
                if let Some(ref fdir) = facade_cache_dir {
                    search_dirs.push(fdir.clone());
                }
                let report = crate::il_passes::rewrite_mobile_assemblies(
                    rt,
                    "Android",
                    &unbound_assets.join("game"),
                    facade_cache_dir.as_deref(),
                    &project.version.to_string(),
                    &search_dirs,
                    &plugin_dll_names,
                )?;
                if let Some(engine_math_file) = report.engine_math_dll {
                    let name = engine_math_file.trim_end_matches(".dll").to_string();
                    if !assemblies.iter().any(|a| a.name == name) {
                        assemblies.push(PackedAssembly {
                            name,
                            pack_path: format!("game/{engine_math_file}"),
                            plugin_guid: None,
                            scripts: Vec::new(),
                            identity_name: None,
                            identity_version: None,
                            is_reference_assembly: false,
                            has_prebaked_plugin_scripts: false,
                            plugin_scripts: Vec::new(),
                        });
                    }
                }
                if report.has_boot_metadata {
                    has_boot_meta = true;
                    let mut meta_by_lower: std::collections::HashMap<
                        String,
                        &crate::il_passes::MobileAssemblyBootMetadata,
                    > = std::collections::HashMap::with_capacity(report.assembly_metadata.len());
                    for (fname, meta) in &report.assembly_metadata {
                        meta_by_lower.insert(fname.to_ascii_lowercase(), meta);
                    }
                    for asm in &mut assemblies {
                        let fname = Path::new(&asm.pack_path)
                            .file_name()
                            .and_then(|n| n.to_str())
                            .unwrap_or("");
                        if let Some(meta) = meta_by_lower.get(&fname.to_ascii_lowercase()) {
                            if !meta.identity_name.is_empty() {
                                asm.identity_name = Some(meta.identity_name.clone());
                            }
                            if !meta.identity_version.is_empty() {
                                asm.identity_version = Some(meta.identity_version.clone());
                            }
                            asm.is_reference_assembly = meta.is_reference_assembly;
                            if asm.plugin_guid.is_some() {
                                asm.has_prebaked_plugin_scripts = true;
                                asm.plugin_scripts = meta
                                    .plugin_scripts
                                    .iter()
                                    .map(|ps| PackedPluginScript {
                                        file_id: ps.file_id,
                                        type_full_name: ps.type_full_name.clone(),
                                        is_script_class: ps.is_script_class,
                                        is_plugin_asset: ps.is_plugin_asset,
                                        is_nested: ps.is_nested,
                                    })
                                    .collect();
                            }
                        }
                    }
                    for init in &report.runtime_init_methods {
                        let asm_name = meta_by_lower
                            .get(&init.assembly_file_name.to_ascii_lowercase())
                            .filter(|m| !m.identity_name.is_empty())
                            .map(|m| m.identity_name.clone())
                            .unwrap_or_else(|| {
                                init.assembly_file_name.trim_end_matches(".dll").to_string()
                            });
                        packed_runtime_inits.push(PackedRuntimeInitializer {
                            assembly_name: asm_name,
                            type_full_name: init.type_full_name.clone(),
                            method_name: init.method_name.clone(),
                        });
                    }
                }
            }
            if abis.iter().any(|a| a.uses_coreclr()) {
                let single_abi_machine = match abis.as_slice() {
                    [AndroidAbi::Arm64V8a] => Some(0xAA64),
                    [AndroidAbi::X86_64] => Some(0x8664),
                    _ => None,
                };
                let normalized_dlls =
                    normalize_staged_game_dlls(&unbound_assets.join("game"), single_abi_machine)?;
                if normalized_dlls > 0 {
                    eprintln!(
                        "unbound build android: normalized PE headers on {normalized_dlls} IL-only game/plugin assembly(ies) for 64-bit CoreCLR"
                    );
                }
            }
            (assemblies, facades, has_boot_meta, packed_runtime_inits)
        };

    // 3. Collect Android SDK plugins (.so, .jar, .aar, .androidlib, .java, .kt, manifests,
    //    EDM4U *Dependencies.xml, google-services.json, Gradle templates).
    let aar_extract_root = stage.join("aar-extracted");
    let mut plugins =
        build_android_gradle::collect_android_sdk_plugins(&project, &abis, &aar_extract_root)?;
    {
        let mut sdk_sources: Vec<PathBuf> = Vec::new();
        for libs in plugins.native_libs.values() {
            sdk_sources.extend(libs.iter().cloned());
        }
        for libs in plugins.direct_native_libs.values() {
            sdk_sources.extend(libs.iter().cloned());
        }
        sdk_sources.extend(plugins.jars.iter().cloned());
        sdk_sources.extend(plugins.direct_jars.iter().cloned());
        sdk_sources.extend(plugins.aars.iter().cloned());
        sdk_sources.extend(plugins.java_sources.iter().cloned());
        sdk_sources.extend(plugins.direct_java_sources.iter().cloned());
        sdk_sources.extend(plugins.kotlin_sources.iter().cloned());
        sdk_sources.extend(plugins.res_dirs.iter().cloned());
        sdk_sources.extend(plugins.asset_dirs.iter().cloned());
        crate::package_gate::verify_player_outputs(&project, &sdk_sources)?;
    }
    for jar in &runtime_jars {
        plugins.jars.push(jar.clone());
        plugins.direct_jars.push(jar.clone());
    }

    // Stage direct `.so` libraries into `lib_stage` (Gradle merges `.aar`/`.androidlib` `.so`s itself).
    let mut plugin_so_names = BTreeSet::new();
    for libs in plugins.native_libs.values() {
        for lib in libs {
            if let Some(fname) = lib.file_name() {
                plugin_so_names.insert(fname.to_string_lossy().into_owned());
            }
        }
    }
    for (abi_name, libs) in &plugins.direct_native_libs {
        let abi_dir = lib_stage.join(abi_name);
        fs::create_dir_all(&abi_dir)?;
        for lib in libs {
            if let Some(fname) = lib.file_name() {
                fs::copy(lib, abi_dir.join(fname))?;
            }
        }
    }
    stage_ndk_cpp_shared_if_needed(&toolchain, &abis, &lib_stage, &plugins)?;

    // 4. Pack reachable build scenes + assets (never copying .meta or Editor/).
    let asset_db = project.asset_db();
    let (mut packed_scenes, mut packed_assets, mut asset_index, clear_color, mut shader_headers) =
        pack_reachable_scenes_and_assets(&project, &asset_db, &unbound_assets, &args.scenes)?;

    // 4a. Bake ScriptedImporter assets (e.g. custom ScriptableObjects generated by Editor
    //     ScriptedImporters) into standard Unity YAML documents so the Android player loads them
    //     with their exact class and fileID without needing Editor assemblies on device.
    if let Some(rt) = managed_runtime.as_ref() {
        bake_scripted_importer_assets(rt, &project.root, &unbound_assets, &mut asset_index)?;
    }

    // 4a2. Import reachable `.fbx`/`.obj`/`.dae` models on host into compact `.umesh` blobs
    //      (binary-encoded Unity documents + LZ4-compressed mesh geometry) so the Android player
    //      renders 3D/skinned model meshes and loads embedded clips/avatars without shipping ufbx.
    bake_android_models(
        &project,
        &asset_db,
        &unbound_assets,
        &mut packed_assets,
        &mut asset_index,
    )?;

    // 4a2b. Pre-flatten & binary-encode reachable YAML scenes, prefabs, materials, and `.asset`
    //       files on the host into `UYB2` `.udoc` blobs so the Android device skips on-device
    //       YAML parsing and recursive PrefabInstance flattening during cold launch.
    bake_android_yaml_documents(
        &project,
        &asset_db,
        &unbound_assets,
        &mut packed_scenes,
        &mut packed_assets,
        &mut asset_index,
    )?;

    // 4a3. Compress eligible packed textures on host into GPU-ready `.utex` (ETC2 / ASTC 4×4)
    //      blocks so the Android GPU uploads compressed textures directly (4×–8× smaller VRAM).
    let tex_mode = AndroidTextureCompression::parse(&args.texture_compression)?;
    compress_android_textures(
        &project,
        &unbound_assets,
        &mut packed_assets,
        &mut asset_index,
        tex_mode,
    )?;

    // 4a4. Append `unbound-compat.json` GUID alias rows AFTER all host baking and texture
    //      compression passes so each physical asset is baked once and alias rows mirror the
    //      final baked `pack_path`, `kind`, and metadata.
    append_compat_asset_index_aliases(&asset_db, &mut asset_index);

    // 4b. Stage Addressables & BuildPlayerProcessor additional StreamingAssets into
    //     `assets/unbound/assets/Assets/StreamingAssets/...` (extracted to
    //     `Application.streamingAssetsPath` at runtime without duplicating into APK `assets/aa/`).
    let mut addressables_count = stage_additional_android_streaming_assets(
        &additional_streaming_assets,
        &unbound_assets,
        &mut packed_assets,
    )?;
    if !unbound_assets
        .join("assets/Assets/StreamingAssets/aa/settings.json")
        .is_file()
    {
        addressables_count += stage_addressables(
            &project.root,
            &project.unbound_dir(),
            &unbound_assets,
            &mut packed_assets,
        )?;
    }
    if addressables_count > 0 {
        println!(
            "Staged {addressables_count} Addressables/StreamingAssets file(s) into StreamingAssets/"
        );
    }

    // 4c. Stage essential `ProjectSettings/*.asset` YAML files (TagManager, Physics2DSettings,
    //     DynamicsManager, AudioManager, TimeManager, GraphicsSettings, QualitySettings,
    //     InputManager, ProjectSettings) so Android extracts them into `<DataDir>/ProjectSettings/`
    //     and loads sorting layers, layer collision matrices, tags, time, and audio settings.
    let project_runtime_settings =
        stage_project_settings(&project.root, &unbound_assets, &mut packed_assets)?;

    let shader_bundle_path = unbound_assets.join("shaders.ushader");
    let shader_summary = crate::shader_precompile::precompile_project_shaders(
        &project,
        &crate::shader_precompile::PrecompileTarget {
            target_name: "Android",
            device: unbound_graphics::GraphicsDevice::Vulkan,
            extra_shader_files: Vec::new(),
        },
        &shader_bundle_path,
    )?;
    println!(
        "Precompiled Android shaders: shaders={}, variants={}, size={:.1} KiB{}",
        shader_summary.shader_count,
        shader_summary.variant_count,
        shader_summary.bundle_bytes as f64 / 1024.0,
        if shader_summary.from_cache {
            " (cached)"
        } else {
            ""
        }
    );
    merge_precompiled_shader_headers(&shader_bundle_path, &mut shader_headers)?;

    let graphics_apis = resolve_android_graphics_apis(settings);
    let build_id = format!(
        "{}",
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_millis())
            .unwrap_or(0)
    );
    let manifest = PackManifest {
        format_version: 3,
        build_id,
        product_name: product_name.clone(),
        company_name: company_name.clone(),
        package_name: package_name.clone(),
        version_name: version_name.clone(),
        version_code,
        unity_version: project.version.to_string(),
        graphics_apis,
        clear_color,
        scenes: packed_scenes,
        managed_assemblies: managed_runtime_dlls,
        managed_facades,
        game_assemblies,
        native_plugins: plugin_so_names.into_iter().collect(),
        preloaded_plugins: plugins.preloaded_native_libs.iter().cloned().collect(),
        assets: packed_assets,
        asset_index,
        preloaded_assets: settings
            .preloaded_assets
            .iter()
            .map(|(guid, file_id)| PackedPreloadedAsset {
                guid: guid.to_string(),
                file_id: *file_id,
            })
            .collect(),
        tags: settings.tags.clone(),
        layers: settings.layers.clone(),
        sorting_layers: project_runtime_settings.sorting_layers,
        fixed_delta_time: project_runtime_settings.fixed_delta_time,
        maximum_delta_time: project_runtime_settings.maximum_delta_time,
        time_scale: project_runtime_settings.time_scale,
        color_space: project_runtime_settings.color_space,
        transparency_sort_mode: project_runtime_settings.transparency_sort_mode,
        transparency_sort_axis: project_runtime_settings.transparency_sort_axis,
        tier_use_hdr: [
            settings
                .tier_settings(
                    i64::from(crate::execute_method::BUILD_TARGET_GROUP_ANDROID),
                    0,
                )
                .hdr,
            settings
                .tier_settings(
                    i64::from(crate::execute_method::BUILD_TARGET_GROUP_ANDROID),
                    1,
                )
                .hdr,
            settings
                .tier_settings(
                    i64::from(crate::execute_method::BUILD_TARGET_GROUP_ANDROID),
                    2,
                )
                .hdr,
        ],
        shader_defines: settings
            .shader_defines("Android", unbound_compat::GraphicsDevice::Vulkan)
            .into_iter()
            .map(String::from)
            .collect(),
        shader_headers,
        has_runtime_initializer_manifest,
        runtime_initializers,
    };
    fs::write(
        unbound_assets.join("manifest.json"),
        serde_json::to_vec(&manifest)?,
    )?;

    // 5. Stage base resources (`strings.xml`) and Java compatibility layer (`com.unity3d.player.*`
    //    + `com.unbound.android.UnboundProxyHandler` + project `.java` sources).
    let screen_orientation =
        android_screen_orientation(settings.default_orientation, settings.autorotate);
    let res_stage = stage.join("res");
    fs::create_dir_all(res_stage.join("values"))?;
    fs::write(
        res_stage.join("values/strings.xml"),
        format!(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<resources>\n    <string name=\"app_name\">{}</string>\n</resources>\n",
            xml_escape(&product_name)
        ),
    )?;
    let has_app_icon = match build_android_gradle::stage_android_app_icons(&project, &res_stage) {
        Ok(staged) => {
            if staged {
                println!("Packaged Android app icons (mipmap-mdpi..mipmap-xxxhdpi)");
            }
            staged
        }
        Err(err) => {
            tracing::warn!("Skipping Android app icon packaging: {err:#}");
            false
        }
    };

    let java_stage = stage.join("java");
    build_android_gradle::write_full_java_compat_layer(&java_stage)?;
    for src in &plugins.direct_java_sources {
        build_android_gradle::copy_jvm_source_with_package_layout(src, &java_stage)?;
    }

    let (keystore, ks_pass, key_alias, key_pass) = resolve_signing_config(&toolchain, args)?;

    let display_manifest = AndroidDisplayManifestConfig::from_settings(settings);

    // Optional Gradle project export (`--export-gradle`).
    let mut post_generate_gradle_ran_on: Option<PathBuf> = None;
    if let Some(gradle_out) = &args.export_gradle {
        build_android_gradle::generate_gradle_project(&GradleProjectConfig {
            out_dir: gradle_out,
            package_name: &package_name,
            product_name: &product_name,
            version_name: &version_name,
            version_code,
            unity_version: &manifest.unity_version,
            min_sdk,
            target_sdk: toolchain.target_sdk,
            screen_orientation,
            is_game: settings.android_is_game,
            display: display_manifest,
            has_app_icon,
            abis: &abis,
            toolchain: &toolchain,
            res_stage: &res_stage,
            java_stage: &java_stage,
            lib_stage: &lib_stage,
            assets_stage: &assets_stage,
            plugins: &plugins,
            signing: Some(GradleSigningConfig {
                keystore: &keystore,
                keystore_pass: &ks_pass,
                key_alias: &key_alias,
                key_pass: &key_pass,
            }),
        })?;
        if callbacks_state.has_post_generate_gradle() {
            let rt = managed_runtime.get_or_init()?;
            let module_dir = gradle_out.join("app");
            let invoked = invoke_build_callbacks(
                rt,
                "post_generate_gradle",
                &args.out,
                Some(&module_dir),
                args.release,
                is_aab,
                0,
                started.elapsed().as_secs_f64() * 1000.0,
                true,
            )?;
            if !invoked.is_empty() {
                println!(
                    "Post-generate Gradle callbacks ({}): {}",
                    module_dir.display(),
                    invoked.join(", ")
                );
            }
            post_generate_gradle_ran_on = Some(gradle_out.clone());
        }
        println!("Exported Gradle project to {}", gradle_out.display());
    }

    // Decide between Gradle mode (auto-enabled for SDK projects, AAB, or IPostGenerateGradleAndroidProject)
    // and direct aapt2/d8 mode.
    let use_gradle = args.gradle
        || is_aab
        || plugins.requires_gradle_mode()
        || callbacks_state.has_post_generate_gradle();
    if use_gradle {
        if toolchain.gradle.is_none() {
            if args.gradle
                || is_aab
                || !plugins.edm.packages.is_empty()
                || plugins.has_kotlin()
                || plugins.has_any_gradle_template()
                || callbacks_state.has_post_generate_gradle()
            {
                bail!(
                    "Gradle build mode is required for this project (aab={is_aab}, edm_packages={}, kotlin={}, templates={}, post_generate_gradle_callbacks={}) \
                     but no Gradle executable was found. Install Gradle or set GRADLE_HOME/UNBOUND_GRADLE.",
                    plugins.edm.packages.len(),
                    plugins.has_kotlin(),
                    plugins.has_any_gradle_template(),
                    callbacks_state.post_generate_gradle_count,
                );
            }
            println!(
                "Note: Android SDK plugins detected (.aar/.androidlib/google-services.json) but Gradle was not found; falling back to direct aapt2/d8 build."
            );
        } else {
            println!(
                "Using Gradle Android build mode (aars={}, androidlibs={}, edm_packages={}, google_services={}, aab={}, gradle_callbacks={})",
                plugins.aars.len(),
                plugins.androidlibs.len(),
                plugins.edm.packages.len(),
                plugins.google_services_json.is_some(),
                is_aab,
                callbacks_state.post_generate_gradle_count,
            );
            let gradle_work_dir = args
                .export_gradle
                .clone()
                .unwrap_or_else(|| stage.join("gradle-project"));
            if args.export_gradle.is_none() {
                build_android_gradle::generate_gradle_project(&GradleProjectConfig {
                    out_dir: &gradle_work_dir,
                    package_name: &package_name,
                    product_name: &product_name,
                    version_name: &version_name,
                    version_code,
                    unity_version: &manifest.unity_version,
                    min_sdk,
                    target_sdk: toolchain.target_sdk,
                    screen_orientation,
                    is_game: settings.android_is_game,
                    display: display_manifest,
                    has_app_icon,
                    abis: &abis,
                    toolchain: &toolchain,
                    res_stage: &res_stage,
                    java_stage: &java_stage,
                    lib_stage: &lib_stage,
                    assets_stage: &assets_stage,
                    plugins: &plugins,
                    signing: Some(GradleSigningConfig {
                        keystore: &keystore,
                        keystore_pass: &ks_pass,
                        key_alias: &key_alias,
                        key_pass: &key_pass,
                    }),
                })?;
            }
            if callbacks_state.has_post_generate_gradle()
                && post_generate_gradle_ran_on.as_deref() != Some(gradle_work_dir.as_path())
            {
                let rt = managed_runtime.get_or_init()?;
                let module_dir = gradle_work_dir.join("app");
                let invoked = invoke_build_callbacks(
                    rt,
                    "post_generate_gradle",
                    &args.out,
                    Some(&module_dir),
                    args.release,
                    is_aab,
                    0,
                    started.elapsed().as_secs_f64() * 1000.0,
                    true,
                )?;
                if !invoked.is_empty() {
                    println!(
                        "Post-generate Gradle callbacks ({}): {}",
                        module_dir.display(),
                        invoked.join(", ")
                    );
                }
            }
            build_android_gradle::invoke_gradle_build(
                &gradle_work_dir,
                &toolchain,
                args.release,
                is_aab,
                &args.out,
            )?;
            if callbacks_state.has_postprocess() {
                let rt = managed_runtime.get_or_init()?;
                let out_size = fs::metadata(&args.out).map(|m| m.len()).unwrap_or(0);
                let invoked = invoke_build_callbacks(
                    rt,
                    "postprocess",
                    &args.out,
                    None,
                    args.release,
                    is_aab,
                    out_size,
                    started.elapsed().as_secs_f64() * 1000.0,
                    true,
                )?;
                if !invoked.is_empty() {
                    println!("Postprocess build callbacks: {}", invoked.join(", "));
                }
            }
            print_size_report(&args.out, &native_sizes, started.elapsed(), is_aab)?;
            return Ok(());
        }
    }

    // 6. Direct offline APK pipeline (aapt2 + javac + d8 + zipalign + apksigner).
    for (abi_name, libs) in &plugins.native_libs {
        let abi_dir = lib_stage.join(abi_name);
        fs::create_dir_all(&abi_dir)?;
        for lib in libs {
            if let Some(fname) = lib.file_name() {
                let dest = abi_dir.join(fname);
                if !dest.exists() {
                    fs::copy(lib, dest)?;
                }
            }
        }
    }
    for asset_dir in &plugins.asset_dirs {
        copy_dir_recursive(asset_dir, &assets_stage)?;
    }
    if let Some(gs_json) = &plugins.google_services_json {
        let gs_xml = build_android_gradle::generate_google_services_xml(gs_json, &package_name)?;
        fs::write(res_stage.join("values/googleservices.xml"), gs_xml)?;
    }
    if let Some(styles_xml) =
        build_android_gradle::generate_missing_unity_android_styles_xml(&plugins.res_dirs)
    {
        fs::write(
            res_stage.join("values/unbound_unity_styles.xml"),
            styles_xml,
        )?;
    }
    for src in &plugins.java_sources {
        build_android_gradle::copy_jvm_source_with_package_layout(src, &java_stage)?;
    }

    let merged_manifest =
        build_android_gradle::generate_merged_manifest_xml(&ManifestMergeOptions {
            package_name: &package_name,
            version_name: &version_name,
            version_code,
            min_sdk,
            target_sdk: toolchain.target_sdk,
            screen_orientation,
            is_game: settings.android_is_game,
            display: display_manifest,
            has_app_icon,
            for_gradle_agp8: false,
            plugin_manifests: &plugins.manifests,
        })?;
    let manifest_path = stage.join("AndroidManifest.xml");
    fs::write(&manifest_path, &merged_manifest)?;

    let dex_dir = stage.join("dex");
    compile_java_and_dex(&toolchain, &java_stage, &plugins.jars, min_sdk, &dex_dir)?;

    let base_apk = stage.join("base.apk");
    compile_and_link_resources(
        &toolchain,
        &manifest_path,
        &res_stage,
        &plugins.res_dirs,
        &stage.join("compiled-res"),
        &base_apk,
    )?;

    let unaligned_apk = stage.join("unaligned.apk");
    package_apk(
        &base_apk,
        &dex_dir,
        &lib_stage,
        &assets_stage,
        &unaligned_apk,
    )?;

    let aligned_apk = stage.join("aligned.apk");
    run_checked(
        Command::new(&toolchain.zipalign).args([
            "-f",
            "-p",
            "4",
            &unaligned_apk.to_string_lossy(),
            &aligned_apk.to_string_lossy(),
        ]),
        "zipalign",
    )?;

    if let Some(parent) = args.out.parent()
        && !parent.as_os_str().is_empty()
    {
        fs::create_dir_all(parent)?;
    }
    sign_and_verify_apk(
        &toolchain,
        &aligned_apk,
        &args.out,
        &keystore,
        &ks_pass,
        &key_alias,
        &key_pass,
    )?;

    if callbacks_state.has_postprocess() {
        let rt = managed_runtime.get_or_init()?;
        let out_size = fs::metadata(&args.out).map(|m| m.len()).unwrap_or(0);
        let invoked = invoke_build_callbacks(
            rt,
            "postprocess",
            &args.out,
            None,
            args.release,
            false,
            out_size,
            started.elapsed().as_secs_f64() * 1000.0,
            true,
        )?;
        if !invoked.is_empty() {
            println!("Postprocess build callbacks: {}", invoked.join(", "));
        }
    }

    print_size_report(&args.out, &native_sizes, started.elapsed(), false)?;
    Ok(())
}

fn find_workspace_root() -> Result<PathBuf> {
    if let Ok(explicit) = std::env::var("UNBOUND_WORKSPACE_ROOT") {
        let p = PathBuf::from(explicit);
        if p.join("crates/unbound-android/Cargo.toml").is_file() {
            return Ok(p);
        }
    }
    let manifest_dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    if let Some(root) = manifest_dir.parent().and_then(Path::parent)
        && root.join("crates/unbound-android/Cargo.toml").is_file()
    {
        return Ok(root.to_path_buf());
    }
    if let Ok(exe) = std::env::current_exe() {
        for ancestor in exe.ancestors() {
            if ancestor.join("crates/unbound-android/Cargo.toml").is_file() {
                return Ok(ancestor.to_path_buf());
            }
        }
    }
    bail!(
        "could not locate Unbound workspace containing crates/unbound-android; set UNBOUND_WORKSPACE_ROOT"
    )
}

fn default_android_target_dir(workspace_root: &Path, cache_base: Option<&Path>) -> PathBuf {
    let canonical =
        fs::canonicalize(workspace_root).unwrap_or_else(|_| workspace_root.to_path_buf());
    let ws_hash = blake3::hash(canonical.to_string_lossy().as_bytes()).to_hex();
    let short_hash = &ws_hash.as_str()[..16];
    cache_base
        .map(|cache| {
            cache
                .join("unbound/builds/android-targets")
                .join(short_hash)
        })
        .unwrap_or_else(|| workspace_root.join("target"))
}

fn build_unbound_android_so(
    workspace_root: &Path,
    toolchain: &AndroidToolchain,
    abi: AndroidAbi,
    min_sdk: u32,
    release: bool,
) -> Result<PathBuf> {
    let clang = toolchain.clang_for(abi, min_sdk)?;
    let clangxx = toolchain.clangxx_for(abi, min_sdk)?;
    let ar = toolchain.ar();
    let profile = if release { "android-release" } else { "dev" };
    let profile_dir = if release { "android-release" } else { "debug" };

    let target_dir = std::env::var_os("CARGO_TARGET_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            let cache = std::env::var_os("XDG_CACHE_HOME")
                .map(PathBuf::from)
                .or_else(|| home_dir().map(|h| h.join(".cache")));
            default_android_target_dir(workspace_root, cache.as_deref())
        });

    println!(
        "Building libunbound.so ({}, profile={})...",
        abi.android_name(),
        profile
    );
    let mut cmd = Command::new("cargo");
    cmd.current_dir(workspace_root)
        .args([
            "build",
            "-p",
            "unbound-android",
            "--target",
            abi.rust_triple(),
            "--profile",
            profile,
        ])
        .env("CARGO_TARGET_DIR", &target_dir)
        .env(
            format!("CARGO_TARGET_{}_LINKER", abi.cargo_env_triple()),
            &clang,
        )
        .env(format!("CC_{}", abi.cc_env_triple()), &clang)
        .env(format!("CXX_{}", abi.cc_env_triple()), &clangxx)
        .env(format!("AR_{}", abi.cc_env_triple()), &ar);

    // Ensure ~/.cargo/bin is on PATH if invoked from a minimal shell.
    if let Some(home) = home_dir() {
        let cargo_bin = home.join(".cargo/bin");
        let existing = std::env::var_os("PATH").unwrap_or_default();
        let mut paths = vec![cargo_bin];
        paths.extend(std::env::split_paths(&existing));
        if let Ok(joined) = std::env::join_paths(paths) {
            cmd.env("PATH", joined);
        }
    }

    run_checked(&mut cmd, "cargo build unbound-android")?;
    let so = target_dir
        .join(abi.rust_triple())
        .join(profile_dir)
        .join("libunbound.so");
    if !so.is_file() {
        bail!("expected built library at {}", so.display());
    }
    Ok(so)
}

fn prepare_editor_build_callbacks(
    project: &Project,
    args: &AndroidBuildArgs,
    runtime_slot: &mut crate::execute_method::RuntimeHandle<'_>,
) -> Result<crate::build_callbacks::PreparedBuildCallbacks> {
    if args.no_build_callbacks || (args.skip_scripts && !args.run_build_callbacks) {
        return Ok(crate::build_callbacks::PreparedBuildCallbacks::default());
    }
    match runtime_slot {
        crate::execute_method::RuntimeHandle::Shared(_) => {
            Ok(crate::build_callbacks::PreparedBuildCallbacks {
                preprocess_count: 1,
                post_generate_gradle_count: 1,
                postprocess_count: 1,
                excluded_plugins: Vec::new(),
            })
        }
        crate::execute_method::RuntimeHandle::Owned(owned_slot) => {
            crate::build_callbacks::prepare_editor_build_callbacks(
                project,
                "Android",
                None,
                &[
                    "IPostGenerateGradleAndroidProject",
                    "AndroidProjectFilesModifier",
                ],
                args.run_build_callbacks,
                args.no_build_callbacks,
                args.skip_scripts,
                owned_slot,
            )
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn invoke_build_callbacks(
    runtime: &unbound_host::ManagedRuntime,
    phase: &str,
    output_path: &Path,
    gradle_path: Option<&Path>,
    release: bool,
    aab: bool,
    total_size: u64,
    elapsed_ms: f64,
    succeeded: bool,
) -> Result<Vec<String>> {
    crate::build_callbacks::invoke_build_callbacks(
        runtime,
        phase,
        "Android",
        None,
        output_path,
        gradle_path,
        release,
        aab,
        total_size,
        elapsed_ms,
        succeeded,
    )
}

/// Copies NDK's `libc++_shared.so` into `lib_stage/<abi>/` when any native plugin `.so` for that
/// ABI dynamically depends on `libc++_shared.so` and the project did not already supply it.
fn stage_ndk_cpp_shared_if_needed(
    toolchain: &AndroidToolchain,
    abis: &[AndroidAbi],
    lib_stage: &Path,
    plugins: &build_android_gradle::AndroidSdkPlugins,
) -> Result<()> {
    let Some(prebuilt_dir) = toolchain.ndk_llvm_bin.parent() else {
        return Ok(());
    };
    let sysroot_lib = prebuilt_dir.join("sysroot/usr/lib");
    for &abi in abis {
        let abi_name = abi.android_name();
        let abi_dir = lib_stage.join(abi_name);
        if abi_dir.join("libc++_shared.so").is_file() {
            continue;
        }
        let Some(libs) = plugins.native_libs.get(abi_name) else {
            continue;
        };
        let needs_cpp_shared = libs.iter().any(|p| {
            fs::read(p)
                .map(|bytes| {
                    bytes
                        .windows(b"libc++_shared.so\0".len())
                        .any(|w| w == b"libc++_shared.so\0")
                })
                .unwrap_or(false)
        });
        if !needs_cpp_shared {
            continue;
        }
        let candidate = sysroot_lib
            .join(abi.ndk_sysroot_triple())
            .join("libc++_shared.so");
        if candidate.is_file() {
            fs::create_dir_all(&abi_dir)?;
            fs::copy(&candidate, abi_dir.join("libc++_shared.so"))?;
        }
    }
    Ok(())
}

/// Native libraries from the .NET 10 Android runtime pack that are NOT needed when
/// `libunbound.so` hosts `libcoreclr.so` directly via `coreclr_initialize` (omitting apphost and
/// debugger-only libraries saves ~5 MB raw in every APK).
const SKIPPED_DOTNET_NATIVE_LIBS: &[&str] = &[
    "libhostfxr.so",
    "libhostpolicy.so",
    "libmscordaccore.so",
    "libmscordbi.so",
];

/// Validates that the requested Android ABI set can share one `assets/unbound/managed/` payload
/// and returns whether Crossgen2 ReadyToRun should be enabled.
///
/// 64-bit ABIs (`arm64-v8a`, `x86_64`) run CoreCLR while 32-bit `armeabi-v7a` runs MonoVM.
/// `.NET 10` CoreCLR Android runtime packs ship architecture-specific pre-compiled ReadyToRun
/// BCL assemblies (including `System.Private.CoreLib.dll`), so any 64-bit CoreCLR ABI cannot
/// share `assets/unbound/managed/` with another ABI in a single package.
fn validate_android_abi_combination(abis: &[AndroidAbi]) -> Result<bool> {
    let any_coreclr = abis.iter().any(|a| a.uses_coreclr());
    let any_mono = abis.iter().any(|a| !a.uses_coreclr());
    if any_coreclr && any_mono {
        bail!(
            "cannot combine 64-bit CoreCLR ABIs (arm64-v8a/x86_64) with 32-bit MonoVM (armeabi-v7a) \
             in a single Android package because they require different System.Private.CoreLib.dll \
             runtimes; build separate APKs per ABI"
        );
    }
    if any_coreclr && abis.len() > 1 {
        bail!(
            "cannot combine multiple 64-bit CoreCLR ABIs (arm64-v8a + x86_64) in a single Android \
             package because .NET 10 Android CoreCLR runtime packs ship architecture-specific \
             pre-compiled ReadyToRun BCL assemblies (System.Private.CoreLib.dll) that cannot be \
             shared in one assets/unbound/managed/ directory; build separate APKs per ABI"
        );
    }
    Ok(abis.len() == 1 && any_coreclr)
}

/// Publishes `managed/Unbound.AndroidHost` for `abi`'s .NET Android RID (CoreCLR on
/// `arm64-v8a` / `x86_64`, with ReadyToRun on single-ABI builds; MonoVM on 32-bit `armeabi-v7a`),
/// copies the native runtime `.so`s into `abi_lib_dir`, copies any companion Java helper `.jar`s
/// (e.g. `libSystem.Security.Cryptography.Native.Android.jar`) into `runtime_jars_dir`, and (when
/// `copy_managed_dlls` is true) copies the BCL + `UnityEngine.CoreModule.dll` +
/// `Unbound.AndroidHost.dll` into `managed_out_dir`.
fn publish_android_managed_runtime(
    workspace_root: &Path,
    abi: AndroidAbi,
    abi_lib_dir: &Path,
    managed_out_dir: &Path,
    runtime_jars_dir: &Path,
    copy_managed_dlls: bool,
    enable_r2r: bool,
) -> Result<(Vec<String>, Vec<PathBuf>)> {
    let csproj = workspace_root.join("managed/Unbound.AndroidHost/Unbound.AndroidHost.csproj");
    if !csproj.is_file() {
        bail!(
            "Unbound.AndroidHost project not found at {}",
            csproj.display()
        );
    }

    let rid = abi.dotnet_rid();
    let cache_root = std::env::var_os("XDG_CACHE_HOME")
        .map(PathBuf::from)
        .or_else(|| home_dir().map(|h| h.join(".cache")))
        .unwrap_or_else(|| workspace_root.join("target"));
    let publish_dir = cache_root.join("unbound/android-runtime").join(rid);
    if publish_dir.exists() {
        fs::remove_dir_all(&publish_dir)?;
    }
    fs::create_dir_all(&publish_dir)?;

    let dotnet = unbound_host::dotnet_sdk_root()
        .map(|root| root.join(exe("dotnet")))
        .unwrap_or_else(|_| PathBuf::from(exe("dotnet")));

    let runtime_kind = if abi.uses_coreclr() {
        if enable_r2r {
            "CoreCLR + ReadyToRun"
        } else {
            "CoreCLR (IL-only, multi-ABI)"
        }
    } else {
        "MonoVM"
    };
    println!("Publishing .NET 10 Android runtime ({rid}, {runtime_kind})...");
    let mut cmd = Command::new(&dotnet);
    cmd.current_dir(workspace_root)
        .env("DOTNET_HOST_PATH", &dotnet)
        .args([
            "publish",
            &csproj.to_string_lossy(),
            "-c",
            "Release",
            "-r",
            rid,
            "--self-contained",
            "true",
            "-o",
            &publish_dir.to_string_lossy(),
            "--nologo",
            "-v",
            "minimal",
        ]);
    if abi.uses_coreclr() {
        cmd.arg("-p:UseMonoRuntime=false");
        cmd.arg(if enable_r2r {
            "-p:PublishReadyToRun=true"
        } else {
            "-p:PublishReadyToRun=false"
        });
    }
    run_checked(&mut cmd, "dotnet publish Unbound.AndroidHost")?;

    let mut packed_dlls = Vec::new();
    let mut runtime_jars = Vec::new();
    if copy_managed_dlls {
        fs::create_dir_all(managed_out_dir)?;
    }

    for entry in fs::read_dir(&publish_dir)? {
        let entry = entry?;
        let path = entry.path();
        if !path.is_file() {
            continue;
        }
        let Some(name) = path.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        if name.ends_with(".so") {
            if SKIPPED_DOTNET_NATIVE_LIBS.contains(&name) {
                continue;
            }
            fs::copy(&path, abi_lib_dir.join(name))?;
        } else if copy_managed_dlls && name.ends_with(".dll") {
            fs::copy(&path, managed_out_dir.join(name))?;
            packed_dlls.push(format!("managed/{name}"));
        } else if copy_managed_dlls && name.ends_with(".jar") {
            fs::create_dir_all(runtime_jars_dir)?;
            let dest = runtime_jars_dir.join(name);
            fs::copy(&path, &dest)?;
            runtime_jars.push(dest);
        }
    }

    if !abi_lib_dir.join("libcoreclr.so").is_file() {
        bail!(
            "dotnet publish for {rid} did not produce libcoreclr.so in {}",
            publish_dir.display()
        );
    }

    packed_dlls.sort();
    runtime_jars.sort();
    Ok((packed_dlls, runtime_jars))
}

const ANDROID_OPENSSL_VERSION: &str = "3.4.1";
const ANDROID_OPENSSL_URL: &str =
    "https://github.com/openssl/openssl/releases/download/openssl-3.4.1/openssl-3.4.1.tar.gz";

/// Ensures OpenSSL 3 (`libcrypto.so` + `libssl.so` with unversioned Android `SONAME`s and
/// `-Wl,-Bsymbolic`) is built/cached for `abi` and copies both libraries into `abi_lib_dir` so
/// `.NET 10`'s `libSystem.Security.Cryptography.Native.OpenSsl.so` resolves OpenSSL cleanly in the
/// app linker namespace without colliding with Android's system BoringSSL.
fn stage_android_openssl(
    toolchain: &AndroidToolchain,
    abi: AndroidAbi,
    min_sdk: u32,
    abi_lib_dir: &Path,
) -> Result<()> {
    // Allow explicit override for air-gapped CI or custom prebuilts.
    if let Some(override_dir) = std::env::var_os("UNBOUND_ANDROID_OPENSSL_DIR") {
        let base = PathBuf::from(override_dir);
        let dir = if base.join(abi.android_name()).is_dir() {
            base.join(abi.android_name())
        } else {
            base
        };
        let crypto = dir.join("libcrypto.so");
        let ssl = dir.join("libssl.so");
        if crypto.is_file() && ssl.is_file() {
            fs::copy(&crypto, abi_lib_dir.join("libcrypto.so"))?;
            fs::copy(&ssl, abi_lib_dir.join("libssl.so"))?;
            return Ok(());
        }
        bail!(
            "UNBOUND_ANDROID_OPENSSL_DIR={} does not contain libcrypto.so and libssl.so for {}",
            dir.display(),
            abi.android_name()
        );
    }

    let cache_root = std::env::var_os("XDG_CACHE_HOME")
        .map(PathBuf::from)
        .or_else(|| home_dir().map(|h| h.join(".cache")))
        .unwrap_or_else(|| PathBuf::from("/tmp"));
    let openssl_root = cache_root.join("unbound/android-openssl");
    let abi_cache = openssl_root
        .join(ANDROID_OPENSSL_VERSION)
        .join(abi.android_name());
    let cached_crypto = abi_cache.join("libcrypto.so");
    let cached_ssl = abi_cache.join("libssl.so");

    if !cached_crypto.is_file() || !cached_ssl.is_file() {
        let src_dir = openssl_root.join("src");
        fs::create_dir_all(&src_dir)?;
        let tarball = src_dir.join(format!("openssl-{ANDROID_OPENSSL_VERSION}.tar.gz"));
        if !tarball.is_file() {
            if std::env::var_os("UNBOUND_OFFLINE").is_some() {
                bail!(
                    "OpenSSL {ANDROID_OPENSSL_VERSION} for Android ({}) is not cached at {} and UNBOUND_OFFLINE is set",
                    abi.android_name(),
                    abi_cache.display()
                );
            }
            println!(
                "Downloading OpenSSL {ANDROID_OPENSSL_VERSION} source for Android TLS/crypto..."
            );
            let mut dl = Command::new("curl");
            dl.args(["-fsSL", ANDROID_OPENSSL_URL, "-o"]).arg(&tarball);
            run_checked(&mut dl, "curl openssl source tarball")?;
        }

        let work = openssl_root.join(format!("build-{}", abi.android_name()));
        if work.exists() {
            fs::remove_dir_all(&work)?;
        }
        fs::create_dir_all(&work)?;
        let mut tar = Command::new("tar");
        tar.args(["-xzf"])
            .arg(&tarball)
            .arg("-C")
            .arg(&work)
            .arg("--strip-components=1");
        run_checked(&mut tar, "extract openssl tarball")?;

        println!(
            "Cross-compiling OpenSSL {ANDROID_OPENSSL_VERSION} for {} (cached once)...",
            abi.android_name()
        );
        let old_path = std::env::var_os("PATH").unwrap_or_default();
        let mut paths = vec![toolchain.ndk_llvm_bin.clone()];
        paths.extend(std::env::split_paths(&old_path));
        let joined_path = std::env::join_paths(paths)?;

        let api_flag = format!("-D__ANDROID_API__={}", min_sdk.max(24));
        let mut cfg = Command::new("perl");
        cfg.current_dir(&work)
            .env("ANDROID_NDK_ROOT", &toolchain.ndk_root)
            .env("PATH", &joined_path)
            .args([
                "Configure",
                abi.openssl_target(),
                &api_flag,
                "shared",
                "no-tests",
                "no-apps",
                "no-docs",
                "no-legacy",
                "no-engine",
                "no-comp",
                "no-srp",
                "no-psk",
                "no-gost",
                "no-camellia",
                "no-idea",
                "no-seed",
                "no-md2",
                "no-md4",
                "no-mdc2",
                "no-rc2",
                "no-rc4",
                "no-rc5",
                "no-bf",
                "no-cast",
                "no-aria",
                "no-sm2",
                "no-sm3",
                "no-sm4",
                "no-whirlpool",
                "no-rmd160",
                "no-ct",
                "no-ts",
                "no-cms",
                "no-srtp",
                "no-quic",
                "-Os",
                "-Wl,-Bsymbolic",
            ]);
        run_checked(&mut cfg, "openssl Configure for Android")?;

        // Patch Makefile for unversioned Android SONAME (`libcrypto.so` / `libssl.so`).
        let makefile = work.join("Makefile");
        let mf_text = fs::read_to_string(&makefile)?;
        let mut patched = String::with_capacity(mf_text.len());
        for line in mf_text.lines() {
            let l = if line.starts_with("SHLIB_EXT=.so.") {
                "SHLIB_EXT=.so".to_string()
            } else {
                line.replace("libcrypto.so.3", "libcrypto.so")
                    .replace("libssl.so.3", "libssl.so")
            };
            patched.push_str(&l);
            patched.push('\n');
        }
        fs::write(&makefile, patched)?;

        let jobs = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(4);
        let mut make = Command::new("make");
        make.current_dir(&work)
            .env("ANDROID_NDK_ROOT", &toolchain.ndk_root)
            .env("PATH", &joined_path)
            .args([format!("-j{jobs}"), "build_libs".to_string()]);
        run_checked(&mut make, "make build_libs (OpenSSL for Android)")?;

        let built_crypto = work.join("libcrypto.so");
        let built_ssl = work.join("libssl.so");
        let strip = toolchain.ndk_llvm_bin.join(exe("llvm-strip"));
        if strip.is_file() {
            let _ = Command::new(&strip)
                .args(["--strip-unneeded"])
                .arg(&built_crypto)
                .arg(&built_ssl)
                .status();
        }
        fs::create_dir_all(&abi_cache)?;
        fs::copy(&built_crypto, &cached_crypto)?;
        fs::copy(&built_ssl, &cached_ssl)?;
        let _ = fs::remove_dir_all(&work);
    }

    fs::copy(&cached_crypto, abi_lib_dir.join("libcrypto.so"))?;
    fs::copy(&cached_ssl, abi_lib_dir.join("libssl.so"))?;
    Ok(())
}

const ANDROID_PHYSX_CACHE_VERSION: u32 = 2;

fn collect_dirs_recursive(dir: &Path, into: &mut Vec<PathBuf>) -> Result<()> {
    into.push(dir.to_path_buf());
    let mut entries: Vec<PathBuf> = fs::read_dir(dir)
        .with_context(|| format!("reading {}", dir.display()))?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter(|p| p.is_dir())
        .collect();
    entries.sort();
    for entry in entries {
        collect_dirs_recursive(&entry, into)?;
    }
    Ok(())
}

fn collect_ext_recursive(dir: &Path, ext: &str, into: &mut Vec<PathBuf>) -> Result<()> {
    let mut entries: Vec<PathBuf> = fs::read_dir(dir)
        .with_context(|| format!("reading {}", dir.display()))?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .collect();
    entries.sort();
    for entry in entries {
        if entry.is_dir() {
            collect_ext_recursive(&entry, ext, into)?;
        } else if entry.extension().is_some_and(|e| e == ext) {
            into.push(entry);
        }
    }
    Ok(())
}

fn prepare_mbedtls_source(native: &Path) -> Result<PathBuf> {
    let script = native.join("mbedtls/source.py");
    let py = std::env::var_os("PYTHON")
        .unwrap_or_else(|| if cfg!(windows) { "python" } else { "python3" }.into());
    let out = Command::new(&py)
        .arg(&script)
        .output()
        .with_context(|| format!("running {}", script.display()))?;
    if !out.status.success() {
        bail!(
            "preparing Mbed TLS sources failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        );
    }
    Ok(PathBuf::from(String::from_utf8_lossy(&out.stdout).trim()))
}

struct AndroidPhysxSources {
    physx_includes: Vec<PathBuf>,
    physx_sources: Vec<PathBuf>,
    nvcloth_includes: Vec<PathBuf>,
    nvcloth_sources: Vec<PathBuf>,
    mbedtls_root: PathBuf,
    mbedtls_includes: Vec<PathBuf>,
    mbedtls_sources: Vec<PathBuf>,
    tess_includes: Vec<PathBuf>,
    tess_sources: Vec<PathBuf>,
    headers: Vec<PathBuf>,
    physx_shim: PathBuf,
    cloth_shim: PathBuf,
    tls_shim: PathBuf,
}

fn gather_android_physx_sources(workspace_root: &Path) -> Result<AndroidPhysxSources> {
    let native = workspace_root.join("native");
    let physx = native.join("physx");
    let nvcloth = native.join("nvcloth");
    let tess = native.join("libtess2");
    let mbedtls = prepare_mbedtls_source(&native)?;

    let mut physx_includes = Vec::new();
    collect_dirs_recursive(&physx.join("source"), &mut physx_includes)?;
    physx_includes.push(physx.join("include"));
    physx_includes.push(physx.join("pxshared/include"));

    let mut physx_sources = Vec::new();
    collect_ext_recursive(&physx.join("source"), "cpp", &mut physx_sources)?;
    physx_sources.retain(|path| {
        let rel = path.strip_prefix(&physx).unwrap_or(path);
        !rel.components().any(|c| c.as_os_str() == "windows")
    });

    let nvcloth_includes = vec![
        nvcloth.join("include"),
        nvcloth.join("extensions/include"),
        nvcloth.join("src"),
        nvcloth.join("extensions/src"),
        physx.join("pxshared/include"),
    ];
    let mut nvcloth_sources = Vec::new();
    for dir in ["src", "extensions/src"] {
        for entry in fs::read_dir(nvcloth.join(dir))
            .with_context(|| format!("reading {}", nvcloth.join(dir).display()))?
        {
            let path = entry?.path();
            if path.extension().is_some_and(|e| e == "cpp") {
                nvcloth_sources.push(path);
            }
        }
    }
    nvcloth_sources.push(nvcloth.join("include/NvCloth/ps/PsAllocator.cpp"));
    nvcloth_sources.push(nvcloth.join("src/ps/unix/PsUnixAtomic.cpp"));
    nvcloth_sources.sort();

    let mbedtls_includes = vec![mbedtls.join("include"), mbedtls.join("library")];
    let mut mbedtls_sources = Vec::new();
    collect_ext_recursive(&mbedtls.join("library"), "c", &mut mbedtls_sources)?;

    let tess_includes = vec![tess.join("Include"), tess.join("Source")];
    let mut tess_sources = Vec::new();
    collect_ext_recursive(&tess.join("Source"), "c", &mut tess_sources)?;
    tess_sources.sort();
    tess_sources.push(native.join("unbound_tess.c"));

    let mut headers = Vec::new();
    for dir in ["source", "include", "pxshared"] {
        collect_ext_recursive(&physx.join(dir), "h", &mut headers)?;
        collect_ext_recursive(&physx.join(dir), "inl", &mut headers)?;
    }
    collect_ext_recursive(&nvcloth, "h", &mut headers)?;
    collect_ext_recursive(&nvcloth, "inl", &mut headers)?;
    collect_ext_recursive(&mbedtls.join("include"), "h", &mut headers)?;
    collect_ext_recursive(&mbedtls.join("library"), "h", &mut headers)?;
    collect_ext_recursive(&tess.join("Include"), "h", &mut headers)?;
    collect_ext_recursive(&tess.join("Source"), "h", &mut headers)?;
    headers.sort();

    Ok(AndroidPhysxSources {
        physx_includes,
        physx_sources,
        nvcloth_includes,
        nvcloth_sources,
        mbedtls_root: mbedtls,
        mbedtls_includes,
        mbedtls_sources,
        tess_includes,
        tess_sources,
        headers,
        physx_shim: native.join("unbound_physx.cpp"),
        cloth_shim: native.join("unbound_cloth.cpp"),
        tls_shim: native.join("unbound_tls.c"),
    })
}

fn compute_android_physx_fingerprint(
    workspace_root: &Path,
    sources: &AndroidPhysxSources,
    abi: AndroidAbi,
    min_sdk: u32,
    clang_id: &str,
) -> Result<String> {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-android-physx-v");
    hasher.update(&ANDROID_PHYSX_CACHE_VERSION.to_le_bytes());
    hasher.update(abi.rust_triple().as_bytes());
    hasher.update(&min_sdk.to_le_bytes());
    hasher.update(clang_id.as_bytes());

    let mut entries: Vec<(String, &PathBuf)> = sources
        .physx_sources
        .iter()
        .chain(sources.nvcloth_sources.iter())
        .chain(sources.mbedtls_sources.iter())
        .chain(sources.tess_sources.iter())
        .chain(sources.headers.iter())
        .chain([&sources.physx_shim, &sources.cloth_shim, &sources.tls_shim])
        .map(|path| {
            let rel = crate::asset_discovery::relative_source_hash_key(
                workspace_root,
                &sources.mbedtls_root,
                path,
            );
            (rel, path)
        })
        .collect();
    // Sort by normalized relative key so checkouts whose absolute paths fall on opposite sides of
    // mbedtls_root lexicographically still hash headers in the exact same order.
    entries.sort_by(|a, b| a.0.cmp(&b.0));
    for (rel, path) in entries {
        let bytes = fs::read(path).with_context(|| format!("reading {}", path.display()))?;
        hasher.update(&(rel.len() as u64).to_le_bytes());
        hasher.update(rel.as_bytes());
        hasher.update(&(bytes.len() as u64).to_le_bytes());
        hasher.update(&bytes);
    }
    Ok(hasher.finalize().to_hex().to_string())
}

/// Cross-compiles PhysX 4.1, NvCloth 1.1, Mbed TLS 3.6, libtess2, and Unbound's native shims into
/// `libunbound_physx.so` for Android (cached by content hash under `~/.cache/unbound/android-physx/`)
/// and copies it into `abi_lib_dir` so 3D Physics (`Rigidbody`, `Collider`, `CharacterController`,
/// `Physics.Raycast`), Cloth, UI Toolkit fills, and Unity TLS run natively on device.
fn stage_android_physx(
    workspace_root: &Path,
    toolchain: &AndroidToolchain,
    abi: AndroidAbi,
    min_sdk: u32,
    abi_lib_dir: &Path,
) -> Result<()> {
    use rayon::prelude::*;

    if let Some(override_dir) = std::env::var_os("UNBOUND_ANDROID_PHYSX_DIR") {
        let base = PathBuf::from(override_dir);
        let dir = if base.join(abi.android_name()).is_dir() {
            base.join(abi.android_name())
        } else {
            base
        };
        let so = dir.join("libunbound_physx.so");
        if so.is_file() {
            fs::copy(&so, abi_lib_dir.join("libunbound_physx.so"))?;
            return Ok(());
        }
        bail!(
            "UNBOUND_ANDROID_PHYSX_DIR={} does not contain libunbound_physx.so for {}",
            dir.display(),
            abi.android_name()
        );
    }

    let api_level = min_sdk.max(24);
    let clang = toolchain.clang_for(abi, api_level)?;
    let clangxx = toolchain.clangxx_for(abi, api_level)?;
    let ar = toolchain.ar();

    let clang_ver = Command::new(&clangxx)
        .arg("--version")
        .output()
        .map(|o| String::from_utf8_lossy(&o.stdout).into_owned())
        .unwrap_or_else(|_| clangxx.to_string_lossy().into_owned());

    let sources = gather_android_physx_sources(workspace_root)?;
    let fingerprint =
        compute_android_physx_fingerprint(workspace_root, &sources, abi, api_level, &clang_ver)?;

    let cache_root = std::env::var_os("XDG_CACHE_HOME")
        .map(PathBuf::from)
        .or_else(|| home_dir().map(|h| h.join(".cache")))
        .unwrap_or_else(|| PathBuf::from("/tmp"));
    let cache_dir = cache_root
        .join("unbound/android-physx")
        .join(abi.android_name())
        .join(&fingerprint);
    let cached_so = cache_dir.join("libunbound_physx.so");

    if !cached_so.is_file() {
        let started = Instant::now();
        println!(
            "Cross-compiling libunbound_physx.so ({}, PhysX 4.1 + NvCloth + Mbed TLS + libtess2, cached once)...",
            abi.android_name()
        );
        let work = cache_root.join("unbound/android-physx").join(format!(
            "build-{}-{}",
            abi.android_name(),
            std::process::id()
        ));
        if work.exists() {
            let _ = fs::remove_dir_all(&work);
        }
        fs::create_dir_all(&work)?;

        let build_result: Result<()> = (|| {
            let physx_flags: Vec<String> = {
                let mut f = vec![
                    "-O2".into(),
                    "-fPIC".into(),
                    "-std=c++14".into(),
                    "-fno-rtti".into(),
                    "-fno-exceptions".into(),
                    "-fno-strict-aliasing".into(),
                    "-ffp-contract=off".into(),
                    "-fvisibility=hidden".into(),
                    "-w".into(),
                    "-DANDROID".into(),
                    "-DNDEBUG".into(),
                    "-DPX_SUPPORT_PVD=0".into(),
                    "-DPX_PHYSX_STATIC_LIB".into(),
                    "-DDISABLE_CUDA_PHYSX".into(),
                    "-DPX_NVTX=0".into(),
                    "-DPX_COOKING".into(),
                ];
                for inc in &sources.physx_includes {
                    f.push("-I".into());
                    f.push(inc.to_string_lossy().into_owned());
                }
                f
            };

            let nvcloth_flags: Vec<String> = {
                let mut f = vec![
                    "-O2".into(),
                    "-fPIC".into(),
                    "-std=c++14".into(),
                    "-fno-rtti".into(),
                    "-fno-exceptions".into(),
                    "-fno-strict-aliasing".into(),
                    "-ffp-contract=off".into(),
                    "-fvisibility=hidden".into(),
                    "-w".into(),
                    "-DANDROID".into(),
                    "-DNDEBUG".into(),
                    "-DNV_CLOTH_ENABLE_CUDA=0".into(),
                    "-DNV_CLOTH_ENABLE_DX11=0".into(),
                ];
                if matches!(abi, AndroidAbi::Arm64V8a | AndroidAbi::ArmeabiV7a) {
                    f.push("-U__ARM_NEON".into());
                    f.push("-U__ARM_NEON__".into());
                }
                for inc in &sources.nvcloth_includes {
                    f.push("-I".into());
                    f.push(inc.to_string_lossy().into_owned());
                }
                f
            };

            let mbedtls_flags: Vec<String> = {
                let mut f = vec![
                    "-O2".into(),
                    "-fPIC".into(),
                    "-std=c99".into(),
                    "-fno-strict-aliasing".into(),
                    "-fvisibility=hidden".into(),
                    "-w".into(),
                ];
                for inc in &sources.mbedtls_includes {
                    f.push("-I".into());
                    f.push(inc.to_string_lossy().into_owned());
                }
                f
            };

            let tess_flags: Vec<String> = {
                let mut f = vec![
                    "-O2".into(),
                    "-fPIC".into(),
                    "-ffp-contract=off".into(),
                    "-fvisibility=hidden".into(),
                    "-w".into(),
                    "-DNDEBUG".into(),
                ];
                for inc in &sources.tess_includes {
                    f.push("-I".into());
                    f.push(inc.to_string_lossy().into_owned());
                }
                f
            };

            let compile_group = |tag: &str,
                                 compiler: &Path,
                                 flags: &[String],
                                 files: &[PathBuf]|
             -> Result<Vec<PathBuf>> {
                let obj_dir = work.join(tag);
                fs::create_dir_all(&obj_dir)?;
                let objs: Vec<Result<PathBuf>> = files
                    .par_iter()
                    .enumerate()
                    .map(|(i, src)| {
                        let stem = src.file_stem().and_then(|s| s.to_str()).unwrap_or("obj");
                        let obj = obj_dir.join(format!("{i:04}_{stem}.o"));
                        let out = Command::new(compiler)
                            .args(flags)
                            .arg("-c")
                            .arg(src)
                            .arg("-o")
                            .arg(&obj)
                            .output()
                            .with_context(|| format!("compiling {}", src.display()))?;
                        if !out.status.success() {
                            bail!(
                                "compiling {} failed:\n{}",
                                src.display(),
                                String::from_utf8_lossy(&out.stderr)
                            );
                        }
                        Ok(obj)
                    })
                    .collect();
                objs.into_iter().collect()
            };

            let archive_objs = |name: &str, objs: &[PathBuf]| -> Result<PathBuf> {
                let archive_path = work.join(format!("lib{name}.a"));
                let mut cmd = Command::new(&ar);
                cmd.arg("rcs").arg(&archive_path).args(objs);
                run_checked(&mut cmd, &format!("llvm-ar lib{name}.a"))?;
                Ok(archive_path)
            };

            let physx_objs =
                compile_group("physx", &clangxx, &physx_flags, &sources.physx_sources)?;
            let physx_a = archive_objs("unbound_physx_sdk", &physx_objs)?;

            let nvcloth_objs = compile_group(
                "nvcloth",
                &clangxx,
                &nvcloth_flags,
                &sources.nvcloth_sources,
            )?;
            let nvcloth_a = archive_objs("unbound_nvcloth_sdk", &nvcloth_objs)?;

            let mbedtls_objs =
                compile_group("mbedtls", &clang, &mbedtls_flags, &sources.mbedtls_sources)?;
            let mbedtls_a = archive_objs("unbound_mbedtls_sdk", &mbedtls_objs)?;

            let tess_objs = compile_group("tess", &clang, &tess_flags, &sources.tess_sources)?;
            let physx_shim_objs = compile_group(
                "shim_physx",
                &clangxx,
                &physx_flags,
                std::slice::from_ref(&sources.physx_shim),
            )?;
            let cloth_shim_objs = compile_group(
                "shim_cloth",
                &clangxx,
                &nvcloth_flags,
                std::slice::from_ref(&sources.cloth_shim),
            )?;
            let tls_shim_objs = compile_group(
                "shim_tls",
                &clang,
                &mbedtls_flags,
                std::slice::from_ref(&sources.tls_shim),
            )?;

            let built_so = work.join("libunbound_physx.so");
            let mut link = Command::new(&clangxx);
            link.args([
                "-shared",
                "-static-libstdc++",
                "-Wl,--exclude-libs,ALL",
                "-Wl,-soname,libunbound_physx.so",
                "-Wl,--gc-sections",
                "-o",
            ])
            .arg(&built_so)
            .args(&physx_shim_objs)
            .args(&cloth_shim_objs)
            .args(&tls_shim_objs)
            .args(&tess_objs)
            .arg(&physx_a)
            .arg(&nvcloth_a)
            .arg(&mbedtls_a)
            .args(["-llog", "-lm", "-ldl"]);
            run_checked(&mut link, "link libunbound_physx.so for Android")?;

            let strip = toolchain.ndk_llvm_bin.join(exe("llvm-strip"));
            if strip.is_file() {
                let _ = Command::new(&strip)
                    .args(["--strip-unneeded"])
                    .arg(&built_so)
                    .status();
            }

            fs::create_dir_all(&cache_dir)?;
            let tmp_cache = cache_dir.join(format!("libunbound_physx.{}.tmp", std::process::id()));
            fs::copy(&built_so, &tmp_cache)?;
            fs::rename(&tmp_cache, &cached_so)?;
            println!(
                "Built libunbound_physx.so ({}, {:.2} MB) in {:.1}s",
                abi.android_name(),
                fs::metadata(&cached_so).map(|m| m.len()).unwrap_or(0) as f64 / (1024.0 * 1024.0),
                started.elapsed().as_secs_f64()
            );
            Ok(())
        })();

        let _ = fs::remove_dir_all(&work);
        build_result?;
    }

    fs::copy(&cached_so, abi_lib_dir.join("libunbound_physx.so"))?;
    Ok(())
}

fn compile_android_scripts_and_facades(
    project: &Project,
    is_release: bool,
    extra_scripting_defines: &[String],
    game_out_dir: &Path,
    facades_out_dir: &Path,
    runtime_slot: &mut crate::execute_method::RuntimeHandle<'_>,
) -> Result<(
    Vec<PackedAssembly>,
    Vec<String>,
    Option<PathBuf>,
    Vec<String>,
)> {
    let plugins = unbound_runtime::prepare_plugins(project);
    let graph = project.script_graph_with_plugins(CompileMode::Player, "Android", &plugins)?;
    let mut graph_sources = crate::package_gate::collect_graph_source_paths(&graph);
    graph_sources.extend(
        plugins
            .iter()
            .filter(|p| p.compatible_with("Android"))
            .map(|p| p.file.clone()),
    );
    crate::package_gate::verify_player_outputs(project, &graph_sources)?;
    let runtime = runtime_slot.get_or_init()?;

    // Ensure UnityEngine module facades exist and pack all non-Editor UnityEngine*.dll facades.
    let mut packed_facades = Vec::new();
    let mut facade_cache_dir = None;
    if let Ok(facades) = unbound_runtime::config::ensure_facades(project, runtime) {
        facade_cache_dir = Some(facades.output_dir.clone());
        fs::create_dir_all(facades_out_dir)?;
        for entry in fs::read_dir(&facades.output_dir)?.flatten() {
            let p = entry.path();
            if !p.is_file() {
                continue;
            }
            let Some(name) = p.file_name().and_then(|n| n.to_str()) else {
                continue;
            };
            if name.ends_with(".dll")
                && (name.starts_with("UnityEngine") || name == "netstandard.dll")
                && name != "UnityEngine.CoreModule.dll"
            {
                fs::copy(&p, facades_out_dir.join(name))?;
                packed_facades.push(format!("facades/{name}"));
            }
        }
        packed_facades.sort();
    }

    let mut packed_assemblies = Vec::new();
    if !graph.assemblies.is_empty() {
        let mut request = project.compile_request(
            &graph,
            CompileMode::Player,
            !is_release,
            if is_release {
                unbound_project::CodeOptimization::Release
            } else {
                unbound_project::CodeOptimization::Debug
            },
        );
        for asm in &mut request.assemblies {
            if is_release {
                // Unity Release Android builds do not define `DEVELOPMENT_BUILD` or `DEBUG`.
                asm.defines
                    .retain(|d| d != "DEVELOPMENT_BUILD" && d != "DEBUG");
            }
            // Player compiles reference the Editor's `UnityEngine.CoreModule.dll` (and run on
            // Unbound's `UnityEngine.CoreModule.dll`), both of which define
            // `ENABLE_UNITY_COLLECTIONS_CHECKS` (`NativeArray<T>.ReadOnly(..., ref AtomicSafetyHandle)`).
            if !asm
                .defines
                .iter()
                .any(|d| d == "ENABLE_UNITY_COLLECTIONS_CHECKS")
            {
                asm.defines.push("ENABLE_UNITY_COLLECTIONS_CHECKS".into());
            }
            for define in extra_scripting_defines {
                let trimmed = define.trim();
                if !trimmed.is_empty() && !asm.defines.iter().any(|d| d == trimmed) {
                    asm.defines.push(trimmed.to_string());
                }
            }
        }
        if !request.assemblies.is_empty() {
            println!(
                "Compiling {} managed script assemblies for Android...",
                request.assemblies.len()
            );
            let response: unbound_project::compile::CompileResponse =
                runtime.call("compile", &request)?;
            if response.failed > 0 {
                for asm in &response.assemblies {
                    if asm.status == "failed" {
                        for err in &asm.errors {
                            eprintln!("  [{}] {err}", asm.name);
                        }
                    }
                }
                bail!(
                    "{} Android script assembly(s) failed to compile",
                    response.failed
                );
            }

            fs::create_dir_all(game_out_dir)?;
            let editor_only_assemblies: BTreeSet<String> = graph
                .assemblies
                .iter()
                .filter(|a| a.editor_only)
                .map(|a| a.name.to_ascii_lowercase())
                .collect();
            let file_aliases = project.compat_guid_aliases_by_file();
            for asm in &response.assemblies {
                let simple = asm.name.trim_end_matches(".dll");
                if is_excluded_player_assembly(simple)
                    || editor_only_assemblies.contains(&simple.to_ascii_lowercase())
                {
                    continue;
                }
                if let Some(dll) = &asm.dll
                    && dll.is_file()
                {
                    let file_name = if asm.name.ends_with(".dll") {
                        asm.name.clone()
                    } else {
                        format!("{}.dll", asm.name)
                    };
                    fs::copy(dll, game_out_dir.join(&file_name))?;
                    let mut scripts = Vec::new();
                    if let Some(graph_asm) = graph.assemblies.iter().find(|a| a.name == asm.name) {
                        for src in &graph_asm.sources {
                            let Some(stem) = src.file.file_stem().and_then(|s| s.to_str()) else {
                                continue;
                            };
                            let meta_path = PathBuf::from(format!("{}.meta", src.file.display()));
                            let meta_text = fs::read_to_string(&meta_path).ok();
                            let Some(guid) = meta_text.as_deref().and_then(parse_meta_guid) else {
                                continue;
                            };
                            let execution_order = meta_text
                                .as_deref()
                                .and_then(|t| unbound_yaml::parse_meta_value(t).ok())
                                .and_then(|v| {
                                    v.get("MonoImporter")
                                        .and_then(|m| m.get("executionOrder"))
                                        .and_then(|x| x.as_i64())
                                        .map(|n| n as i32)
                                })
                                .unwrap_or(0);
                            let class = unbound_project::script_class::read_source_text(&src.file)
                                .and_then(|text| {
                                    unbound_project::script_class::script_class(&text, stem)
                                });
                            let (namespace, class_name) = match class {
                                Some((ns, name)) => (Some(ns), name),
                                None => (None, stem.to_string()),
                            };
                            let primary_guid = guid.to_string();
                            if let Some(aliases) = file_aliases
                                .get(&src.file)
                                .or_else(|| file_aliases.get(&unbound_project::landing(&src.file)))
                            {
                                for alias in aliases {
                                    if alias != &primary_guid {
                                        scripts.push(PackedScript {
                                            file_name: stem.to_string(),
                                            class_name: Some(class_name.clone()),
                                            guid: alias.clone(),
                                            namespace: namespace.clone(),
                                            execution_order,
                                        });
                                    }
                                }
                            }
                            scripts.push(PackedScript {
                                file_name: stem.to_string(),
                                class_name: Some(class_name),
                                guid: primary_guid,
                                namespace,
                                execution_order,
                            });
                        }
                    }
                    packed_assemblies.push(PackedAssembly {
                        name: asm.name.clone(),
                        pack_path: format!("game/{file_name}"),
                        plugin_guid: None,
                        scripts,
                        identity_name: None,
                        identity_version: None,
                        is_reference_assembly: false,
                        has_prebaked_plugin_scripts: false,
                        plugin_scripts: Vec::new(),
                    });
                }
            }
        }
    }

    // Also copy Android-compatible precompiled managed plugin DLLs (skipping analyzers and
    // Editor/test DLLs), deduplicated with the same version + release-profile GUID rules as script
    // compilation so the APK ships the exact copy compiled against.
    let eligible_plugins: Vec<&unbound_project::plugins::Plugin> = plugins
        .iter()
        .filter(|plugin| {
            if plugin.analyzer
                || !plugin.compatible_with("Android")
                || is_editor_path(&plugin.file)
                || !plugin.file.is_file()
                || !plugin
                    .file
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| e.eq_ignore_ascii_case("dll"))
            {
                return false;
            }
            let file_name = plugin.file_name();
            let asm_stem = file_name.trim_end_matches(".dll");
            !file_name.is_empty() && !is_excluded_player_assembly(asm_stem)
        })
        .collect();
    let selected_plugins = unbound_project::assemblies::select_staged_plugins(
        eligible_plugins,
        &graph,
        &project.profile,
    );
    let mut plugin_dll_names = Vec::new();
    for plugin in selected_plugins {
        let name_str = plugin.file_name().to_string();
        let asm_name = name_str.trim_end_matches(".dll").to_string();
        fs::create_dir_all(game_out_dir)?;
        fs::copy(&plugin.file, game_out_dir.join(&name_str))?;
        plugin_dll_names.push(name_str.clone());
        let plugin_meta = PathBuf::from(format!("{}.meta", plugin.file.display()));
        let plugin_guid = fs::read_to_string(&plugin_meta)
            .ok()
            .and_then(|t| parse_meta_guid(&t))
            .map(|g| g.to_string());
        if !packed_assemblies.iter().any(|a| a.name == asm_name) {
            packed_assemblies.push(PackedAssembly {
                name: asm_name,
                pack_path: format!("game/{name_str}"),
                plugin_guid,
                scripts: Vec::new(),
                identity_name: None,
                identity_version: None,
                is_reference_assembly: false,
                has_prebaked_plugin_scripts: false,
                plugin_scripts: Vec::new(),
            });
        }
    }

    Ok((
        packed_assemblies,
        packed_facades,
        facade_cache_dir,
        plugin_dll_names,
    ))
}

/// Normalize IL-only managed PE images in `game_dir` so 64-bit CoreCLR can load them directly
/// from disk without rejecting 32-bit-flagged or other-architecture IL-only plugin DLLs.
pub(crate) fn normalize_staged_game_dlls(
    game_dir: &Path,
    target_machine: Option<u16>,
) -> Result<usize> {
    if !game_dir.is_dir() {
        return Ok(0);
    }
    let mut normalized = 0usize;
    for entry in fs::read_dir(game_dir)?.flatten() {
        let path = entry.path();
        if !path.is_file()
            || !path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("dll"))
        {
            continue;
        }
        let mut bytes = fs::read(&path)?;
        if normalize_il_only_pe_bytes(&mut bytes, target_machine) {
            fs::write(&path, &bytes)?;
            normalized += 1;
        }
    }
    Ok(normalized)
}

/// Clear 32-bit CLR flags (and optionally rewrite non-R2R PE32+ machine) on an IL-only PE image.
/// Returns `true` if `image` was modified.
fn normalize_il_only_pe_bytes(image: &mut [u8], target_machine: Option<u16>) -> bool {
    const MACHINE_AMD64: u16 = 0x8664;
    const MACHINE_ARM64: u16 = 0xAA64;
    const COMIMAGE_FLAGS_ILONLY: u32 = 0x1;
    const COMIMAGE_FLAGS_32BITREQUIRED: u32 = 0x2;
    const COMIMAGE_FLAGS_32BITPREFERRED: u32 = 0x20000;

    let read_u16 = |buf: &[u8], off: usize| -> Option<u16> {
        let end = off.checked_add(2)?;
        Some(u16::from_le_bytes(buf.get(off..end)?.try_into().ok()?))
    };
    let read_u32 = |buf: &[u8], off: usize| -> Option<u32> {
        let end = off.checked_add(4)?;
        Some(u32::from_le_bytes(buf.get(off..end)?.try_into().ok()?))
    };

    if image.get(0..2) != Some(b"MZ") {
        return false;
    }
    let Some(pe) = read_u32(image, 0x3c).map(|v| v as usize) else {
        return false;
    };
    if pe.checked_add(4).and_then(|end| image.get(pe..end)) != Some(b"PE\0\0") {
        return false;
    }
    let Some(optional) = pe.checked_add(24) else {
        return false;
    };
    let Some(sections) = read_u16(image, pe + 6).map(|v| v as usize) else {
        return false;
    };
    let Some(optional_size) = read_u16(image, pe + 20).map(|v| v as usize) else {
        return false;
    };
    let Some(magic) = read_u16(image, optional) else {
        return false;
    };
    let data_dirs_rel = match magic {
        0x10b => 96usize,
        0x20b => 112usize,
        _ => return false,
    };
    // CLI header is data directory index 14 (requires at least 15 entries inside the optional header).
    if optional_size < data_dirs_rel + 15 * 8 {
        return false;
    }
    let Some(data_dirs) = optional.checked_add(data_dirs_rel) else {
        return false;
    };
    let Some(num_rva_and_sizes) = read_u32(image, data_dirs - 4) else {
        return false;
    };
    if num_rva_and_sizes <= 14 {
        return false;
    }
    let Some(cli_rva) = read_u32(image, data_dirs + 14 * 8) else {
        return false;
    };
    if cli_rva == 0 {
        return false;
    }
    let Some(table) = optional.checked_add(optional_size) else {
        return false;
    };
    let mut cli_offset = None;
    for i in 0..sections {
        let Some(s) = i.checked_mul(40).and_then(|off| table.checked_add(off)) else {
            return false;
        };
        let (Some(virt_size), Some(virt_addr), Some(raw_size), Some(raw_ptr)) = (
            read_u32(image, s + 8),
            read_u32(image, s + 12),
            read_u32(image, s + 16),
            read_u32(image, s + 20),
        ) else {
            return false;
        };
        let span = virt_size.max(raw_size);
        if cli_rva >= virt_addr && cli_rva.saturating_sub(virt_addr) < span {
            cli_offset = Some((cli_rva - virt_addr).saturating_add(raw_ptr) as usize);
            break;
        }
    }
    let Some(cli_off) = cli_offset else {
        return false;
    };
    // IMAGE_COR20_HEADER is 72 bytes (cb..ManagedNativeHeader).
    if cli_off.checked_add(72).is_none_or(|end| end > image.len()) {
        return false;
    }
    let Some(flags) = read_u32(image, cli_off + 16) else {
        return false;
    };
    if (flags & COMIMAGE_FLAGS_ILONLY) == 0 {
        return false;
    }
    let cleared = flags & !(COMIMAGE_FLAGS_32BITREQUIRED | COMIMAGE_FLAGS_32BITPREFERRED);
    let Some(machine) = read_u16(image, pe + 4) else {
        return false;
    };
    let Some(r2r_rva) = read_u32(image, cli_off + 64) else {
        return false;
    };
    let ready_to_run = r2r_rva != 0;
    let wanted_machine =
        if magic == 0x20b && !ready_to_run && matches!(machine, MACHINE_AMD64 | MACHINE_ARM64) {
            target_machine.unwrap_or(machine)
        } else {
            machine
        };
    if cleared == flags && wanted_machine == machine {
        return false;
    }
    image[cli_off + 16..cli_off + 20].copy_from_slice(&cleared.to_le_bytes());
    image[pe + 4..pe + 6].copy_from_slice(&wanted_machine.to_le_bytes());
    true
}

fn pack_reachable_scenes_and_assets(
    project: &Project,
    asset_db: &unbound_project::AssetDb,
    unbound_assets: &Path,
    override_scenes: &[String],
) -> Result<(
    Vec<PackedScene>,
    Vec<String>,
    Vec<PackedAssetEntry>,
    [f32; 4],
    BTreeMap<String, String>,
)> {
    let resolved_override_scenes =
        crate::asset_discovery::resolve_override_scenes(project, override_scenes);
    let discovered = crate::asset_discovery::discover_mobile_assets_with_scenes(
        project,
        asset_db,
        crate::asset_discovery::AssetDiscoveryOptions {
            exclude_builtin_packages: false,
            exclude_samples: true,
            seed_shaders: true,
            seed_streaming_assets: true,
            seed_project_settings: true,
        },
        (!resolved_override_scenes.is_empty()).then_some(resolved_override_scenes.as_slice()),
    );
    let discovered_sources = crate::package_gate::collect_discovered_asset_paths(&discovered);
    crate::package_gate::verify_player_outputs(project, &discovered_sources)?;

    let scenes_dir = unbound_assets.join("scenes");
    fs::create_dir_all(&scenes_dir)?;

    let mut packed_scenes = Vec::new();
    let mut clear_color = [0.19215687f32, 0.3019608, 0.4745098, 1.0];
    let mut found_camera_color = false;
    let scene_file_set: BTreeSet<PathBuf> =
        discovered.scenes.iter().map(|(_, p)| p.clone()).collect();

    for (idx, (unity_path, src)) in discovered.scenes.iter().enumerate() {
        if !src.is_file() {
            continue;
        }
        let text =
            fs::read_to_string(src).with_context(|| format!("reading scene {}", src.display()))?;
        if !found_camera_color && let Some(color) = extract_camera_clear_color(&text) {
            clear_color = color;
            found_camera_color = true;
        }
        let pack_rel = format!("scenes/{idx}.unity");
        fs::write(unbound_assets.join(&pack_rel), text.as_bytes())?;
        packed_scenes.push(PackedScene {
            build_index: idx,
            unity_path: unity_path.clone(),
            pack_path: pack_rel,
        });
    }

    let mut packed_assets = Vec::new();
    let mut asset_index = Vec::new();
    let mut shader_headers: BTreeMap<String, String> = BTreeMap::new();

    let android_lighting = project.settings.lighting_encodings("Android");
    for asset_path in &discovered.all_reachable_files {
        if scene_file_set.contains(asset_path) || !asset_path.is_file() {
            continue;
        }
        if crate::asset_discovery::is_excluded_runtime_asset(asset_path) {
            continue;
        }
        let unity_path = if let Some(u) = discovered.path_to_unity.get(asset_path) {
            u.clone()
        } else if let Ok(rel) = asset_path.strip_prefix(&project.root) {
            rel.to_string_lossy().replace('\\', "/")
        } else {
            continue;
        };
        if crate::asset_discovery::has_native_bundle_segment(&unity_path) {
            continue;
        }
        let pack_rel = format!("assets/{unity_path}");
        let dest = unbound_assets.join(&pack_rel);
        if let Some(parent) = dest.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::copy(asset_path, &dest)?;
        if let Some(guid) = discovered.path_to_guid.get(asset_path) {
            let mut kind = packed_asset_kind(asset_path);
            if kind == "unknown" && is_scripted_importer_meta(asset_path) {
                kind = "text";
            }
            let texture = if kind == "texture" {
                parse_packed_texture_meta(asset_path, android_lighting)
            } else {
                None
            };
            let main_file_id = if kind == "yaml" {
                read_yaml_first_file_id(asset_path)
            } else {
                0
            };
            let shader_name = if kind == "shader" {
                extract_packed_shader_metadata(asset_path, &mut shader_headers)
            } else {
                None
            };
            asset_index.push(PackedAssetEntry {
                guid: guid.to_string(),
                unity_path,
                pack_path: pack_rel.clone(),
                kind: kind.to_string(),
                main_file_id,
                main_name: None,
                shader_name,
                texture,
            });
        }
        packed_assets.push(pack_rel);
    }

    packed_assets.sort();
    asset_index.sort_by(|a, b| a.unity_path.cmp(&b.unity_path));
    Ok((
        packed_scenes,
        packed_assets,
        asset_index,
        clear_color,
        shader_headers,
    ))
}

/// Reads the first `--- !u!<class> &<fileID>` header from a Unity YAML file (scanning only the
/// leading 8 KiB) so Android does not need to open or parse every packed YAML file at startup.
pub(crate) fn read_yaml_first_file_id(path: &Path) -> i64 {
    use std::io::Read;
    let Ok(mut file) = fs::File::open(path) else {
        return 0;
    };
    let mut buf = [0u8; 8192];
    let n = file.read(&mut buf).unwrap_or(0);
    let text = String::from_utf8_lossy(&buf[..n]);
    for line in text.lines() {
        if let Some(idx) = line.find('&')
            && line.starts_with("--- !u!")
        {
            let rest = &line[idx + 1..];
            let end = rest
                .find(|c: char| !c.is_ascii_digit() && c != '-')
                .unwrap_or(rest.len());
            if let Ok(id) = rest[..end].parse::<i64>() {
                return id;
            }
        }
    }
    0
}

/// Extracts the declared shader name and compact ShaderLab header from a `.shader` or
/// `.shadergraph` source file, storing the header in `shader_headers`.
pub(crate) fn extract_packed_shader_metadata(
    asset_path: &Path,
    shader_headers: &mut BTreeMap<String, String>,
) -> Option<String> {
    let ext = asset_path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    if ext == "shadergraph" {
        let stem = asset_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("Graph");
        let text = fs::read_to_string(asset_path).ok();
        let name = crate::shader_precompile::declared_shadergraph_name_from_text(
            asset_path,
            text.as_deref(),
        )
        .unwrap_or_else(|| format!("Shader Graphs/{stem}"));
        if let Some(text) = text {
            shader_headers.entry(name.clone()).or_insert_with(|| {
                crate::build_ios_assets::synthesize_shadergraph_header(&name, &text)
            });
        }
        return Some(name);
    }
    if ext != "shader" {
        return None;
    }
    let text = fs::read_to_string(asset_path).ok()?;
    let name = unbound_shaders::shader_tags::declared_shader_name(&text)?
        .trim()
        .to_string();
    if name.is_empty() {
        return None;
    }
    shader_headers
        .entry(name.clone())
        .or_insert_with(|| crate::build_ios_assets::compact_shaderlab_header(&text));
    Some(name)
}

/// Populates compact ShaderLab headers (Properties, Tags, Pass render state, Fallback) for
/// precompiled built-in and package shaders stored in `shaders.ushader` so Android's managed
/// `Shader` objects expose their declared properties (e.g. `_SrcBlend`/`_DstBlend` on deferred
/// shaders) without shipping full shader source trees.
pub(crate) fn merge_precompiled_shader_headers(
    shader_bundle_path: &Path,
    shader_headers: &mut BTreeMap<String, String>,
) -> Result<()> {
    let bytes = fs::read(shader_bundle_path)
        .with_context(|| format!("reading {}", shader_bundle_path.display()))?;
    let bundle = unbound_shaders::bundle::PrecompiledShaderBundle::decode(&bytes)
        .with_context(|| format!("decoding {}", shader_bundle_path.display()))?;
    for entry in &bundle.shaders {
        if entry.name.is_empty() || shader_headers.contains_key(&entry.name) {
            continue;
        }
        let header = crate::build_ios_assets::compact_shaderlab_header(&entry.stripped_shaderlab);
        if !header.is_empty() {
            shader_headers.insert(entry.name.clone(), header);
        }
    }
    Ok(())
}

/// Excludes Editor-only and test-framework assemblies from Android player builds so runtime
/// reflection does not trip on missing `nunit.framework` or `UnityEditor` dependencies.
pub(crate) fn is_excluded_player_assembly(name: &str) -> bool {
    let lower = name.trim_end_matches(".dll").to_ascii_lowercase();
    lower == "nunit.framework"
        || lower == "unityengine.testrunner"
        || lower == "unityeditor.testrunner"
        || lower == "unity.performancetesting"
        || lower.ends_with(".editor")
        || lower.ends_with(".tests")
        || lower.ends_with(".test")
        || lower.ends_with(".testframework")
        || lower.starts_with("unityeditor")
}

/// Imports reachable `.fbx`/`.obj`/`.dae` models on the host into compact `.umesh` binary blobs
/// (binary-encoded Unity documents + LZ4-compressed mesh JSON) cached by content hash under
/// `Library/Unbound/android-model-cache/`. Replaces the raw model files in `unbound_assets` so
/// the Android runtime loads models cleanly without shipping `ufbx`.
fn bake_android_models(
    project: &Project,
    db: &unbound_project::AssetDb,
    unbound_assets: &Path,
    packed_assets: &mut Vec<String>,
    asset_index: &mut [PackedAssetEntry],
) -> Result<()> {
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use unbound_assets::Importer as _;

    const ANDROID_UMESH_CACHE_VERSION: u32 = 3;

    struct ModelJob {
        index: usize,
        guid: Guid,
        unity_path: String,
        old_pack_path: String,
        source_path: PathBuf,
    }

    let mut jobs = Vec::new();
    for (idx, entry) in asset_index.iter().enumerate() {
        if entry.kind != "model" || entry.unity_path.starts_with("Assets/StreamingAssets/") {
            continue;
        }
        let ext = Path::new(&entry.unity_path)
            .extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
            .unwrap_or_default();
        if !matches!(ext.as_str(), "fbx" | "obj" | "dae") {
            continue;
        }
        let Some(guid) = Guid::parse(&entry.guid) else {
            continue;
        };
        let source_path = resolve_unity_source_path(project, &entry.unity_path);
        if !source_path.is_file() {
            continue;
        }
        jobs.push(ModelJob {
            index: idx,
            guid,
            unity_path: entry.unity_path.clone(),
            old_pack_path: entry.pack_path.clone(),
            source_path,
        });
    }
    if jobs.is_empty() {
        return Ok(());
    }

    let cache_dir = project.unbound_dir().join("android-model-cache");
    fs::create_dir_all(&cache_dir)?;
    let project_version = project.version.to_string();
    let db_fingerprint = {
        let mut entries: Vec<(&str, String)> = db
            .iter()
            .filter(|a| !a.is_folder)
            .map(|a| (a.path.as_str(), a.guid.to_string()))
            .collect();
        entries.sort_unstable_by(|a, b| a.0.cmp(b.0).then_with(|| a.1.cmp(&b.1)));
        let mut h = blake3::Hasher::new();
        for (p, g) in entries {
            h.update(p.as_bytes());
            h.update(b"\0");
            h.update(g.as_bytes());
            h.update(b"\0");
        }
        *h.finalize().as_bytes()
    };
    let importer = unbound_assets::ModelImporter::for_release(&project.version);
    let cached_hits = AtomicUsize::new(0);

    let results: Vec<Result<(usize, String, String, Vec<u8>)>> = jobs
        .into_par_iter()
        .map(|job| {
            let source_bytes = fs::read(&job.source_path)
                .with_context(|| format!("reading model {}", job.source_path.display()))?;
            let meta_path = PathBuf::from(format!("{}.meta", job.source_path.display()));
            let meta_bytes = fs::read(&meta_path).unwrap_or_default();

            let mut hasher = blake3::Hasher::new();
            hasher.update(&ANDROID_UMESH_CACHE_VERSION.to_le_bytes());
            hasher.update(&unbound_assets::ModelImporter::VERSION.to_le_bytes());
            hasher.update(&unbound_bundle::umesh::UMESH_FORMAT_VERSION.to_le_bytes());
            hasher.update(&unbound_scene::BINARY_FORMAT_VERSION.to_le_bytes());
            hasher.update(project_version.as_bytes());
            hasher.update(&db_fingerprint);
            hasher.update(job.unity_path.as_bytes());
            hasher.update(job.guid.to_string().as_bytes());
            hasher.update(&source_bytes);
            hasher.update(&meta_bytes);
            let cache_file = cache_dir.join(format!("{}.umesh", hasher.finalize().to_hex()));

            let umesh_bytes = if let Ok(hit) = fs::read(&cache_file)
                && unbound_bundle::umesh::read_docs_blob(&hit).is_ok()
            {
                cached_hits.fetch_add(1, Ordering::Relaxed);
                hit
            } else {
                let meta_val = std::str::from_utf8(&meta_bytes)
                    .ok()
                    .and_then(|s| unbound_yaml::parse_meta_value(s).ok())
                    .unwrap_or(unbound_yaml::Value::Null);
                let imported = importer
                    .import(&job.source_path, &source_bytes, &meta_val)
                    .with_context(|| format!("importing model {}", job.unity_path))?;
                let docs =
                    unbound_runtime::models::documents(job.guid, &job.unity_path, &imported, &db);
                let main_file_id = docs
                    .iter()
                    .find(|d| d.class_id == 1)
                    .or_else(|| docs.first())
                    .map(|d| d.file_id)
                    .unwrap_or(919132149155446097);
                let docs_blob = unbound_scene::encode_documents(&docs);
                let mut mesh_payloads = Vec::with_capacity(imported.meshes.len());
                for mesh in &imported.meshes {
                    let meta_json = serde_json::to_vec(&unbound_runtime::models::mesh_meta_json(
                        mesh,
                        imported.settings.is_readable,
                    ))?;
                    let payload = unbound_bundle::umesh::encode_binary_mesh(
                        &unbound_bundle::umesh::BinaryMeshInput {
                            positions: &mesh.positions,
                            normals: &mesh.normals,
                            tangents: &mesh.tangents,
                            colors: &mesh.colors,
                            uvs: &mesh.uvs,
                            submeshes: &mesh.submeshes,
                            meta_json: &meta_json,
                        },
                    )?;
                    mesh_payloads.push(payload);
                }
                let encoded =
                    unbound_bundle::umesh::encode(main_file_id, &docs_blob, &mesh_payloads)?;
                let tmp = PathBuf::from(format!(
                    "{}.{}.{}.tmp",
                    cache_file.display(),
                    std::process::id(),
                    job.index
                ));
                if fs::write(&tmp, &encoded).is_ok() {
                    let _ = fs::rename(&tmp, &cache_file);
                }
                encoded
            };
            let new_pack_path = format!("{}.umesh", job.old_pack_path);
            Ok((job.index, job.old_pack_path, new_pack_path, umesh_bytes))
        })
        .collect();

    let mut replaced: BTreeMap<String, String> = BTreeMap::new();
    let mut baked = 0usize;
    for res in results {
        match res {
            Ok((idx, old_pack, new_pack, bytes)) => {
                let old_file = unbound_assets.join(&old_pack);
                let new_file = unbound_assets.join(&new_pack);
                if let Some(parent) = new_file.parent() {
                    fs::create_dir_all(parent)?;
                }
                fs::write(&new_file, &bytes)?;
                let _ = fs::remove_file(&old_file);
                asset_index[idx].pack_path = new_pack.clone();
                if let Ok(fid) = unbound_bundle::umesh::read_main_file_id(&bytes) {
                    asset_index[idx].main_file_id = fid;
                }
                replaced.insert(old_pack, new_pack);
                baked += 1;
            }
            Err(err) => {
                tracing::warn!("Android model bake skipped: {err:#}");
            }
        }
    }
    if !replaced.is_empty() {
        for p in packed_assets.iter_mut() {
            if let Some(new_p) = replaced.get(p) {
                *p = new_p.clone();
            }
        }
        packed_assets.sort();
        packed_assets.dedup();
    }
    if baked > 0 {
        println!(
            "Baked {baked} model(s) into Android .umesh blobs ({} cached)",
            cached_hits.load(Ordering::Relaxed)
        );
    }
    Ok(())
}

/// Pre-flattens and encodes packed Unity YAML scenes (`.unity`), prefabs (`.prefab`), and YAML
/// assets (`.mat`, `.asset`, `.anim`, `.controller`, etc.) into binary `UYB2` `.udoc` files on the
/// host, eliminating on-device YAML parsing and `PrefabInstance` flattening during cold launch.
///
/// Assets that may also be parsed as raw YAML on device (`LightingDataAsset`, `LightProbes`) or
/// that live under `StreamingAssets/` are left as raw YAML.
fn append_compat_asset_index_aliases(
    asset_db: &unbound_project::AssetDb,
    asset_index: &mut Vec<PackedAssetEntry>,
) {
    let by_primary_guid: std::collections::HashMap<String, usize> = asset_index
        .iter()
        .enumerate()
        .map(|(idx, entry)| (entry.guid.to_ascii_lowercase(), idx))
        .collect();
    let mut existing_guids: BTreeSet<String> = by_primary_guid.keys().cloned().collect();
    let mut additions: Vec<PackedAssetEntry> = Vec::new();
    for (alias_guid, target_asset) in asset_db.guid_aliases() {
        let alias_key = alias_guid.to_string().to_ascii_lowercase();
        let primary_key = target_asset.guid.to_string().to_ascii_lowercase();
        if existing_guids.contains(&alias_key) {
            continue;
        }
        if let Some(&idx) = by_primary_guid.get(&primary_key) {
            let src = &asset_index[idx];
            additions.push(PackedAssetEntry {
                guid: alias_key.clone(),
                unity_path: src.unity_path.clone(),
                pack_path: src.pack_path.clone(),
                kind: src.kind.clone(),
                main_file_id: src.main_file_id,
                main_name: src.main_name.clone(),
                shader_name: src.shader_name.clone(),
                texture: src.texture.clone(),
            });
            existing_guids.insert(alias_key);
        }
    }
    additions.sort_by(|a, b| a.unity_path.cmp(&b.unity_path).then(a.guid.cmp(&b.guid)));
    asset_index.extend(additions);
}

fn bake_android_yaml_documents(
    _project: &Project,
    asset_db: &unbound_project::AssetDb,
    unbound_assets: &Path,
    packed_scenes: &mut [PackedScene],
    packed_assets: &mut Vec<String>,
    asset_index: &mut [PackedAssetEntry],
) -> Result<()> {
    use rayon::prelude::*;
    use std::collections::HashMap;
    use std::sync::Arc;

    let mut by_guid: HashMap<Guid, PathBuf> = HashMap::with_capacity(asset_index.len());
    for entry in asset_index.iter() {
        if let Some(guid) = Guid::parse(&entry.guid) {
            by_guid.insert(guid, unbound_assets.join(&entry.pack_path));
        }
    }
    // Seed `unbound-compat.json` alias GUIDs into `by_guid` so PrefabInstance flattening resolves
    // references to replaced packages via original Unity GUIDs without duplicating `asset_index`.
    for (alias_guid, target_asset) in asset_db.guid_aliases() {
        if let Some(path) = by_guid.get(&target_asset.guid).cloned() {
            by_guid.entry(alias_guid).or_insert(path);
        }
    }
    let by_guid = Arc::new(by_guid);
    let loader = {
        let map = by_guid.clone();
        unbound_scene::DocumentLoader::new(move |g: Guid| map.get(&g).cloned()).with_synthesizer(
            Box::new(|_g: Guid, file: &Path| {
                if !file
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| e.eq_ignore_ascii_case("umesh"))
                {
                    return None;
                }
                Some(
                    unbound_bundle::umesh::read_docs_blob_from_file(file)
                        .and_then(|blob| unbound_scene::decode_documents(&blob)),
                )
            }),
        )
    };

    // 1. Pre-flatten & encode scenes first (while all `.prefab` YAML sources are still on disk
    //    for `DocumentLoader` to resolve `PrefabInstance` references).
    let scene_results: Vec<Option<(usize, String, String, Vec<u8>)>> = packed_scenes
        .par_iter()
        .enumerate()
        .map(|(idx, scene)| {
            let src = unbound_assets.join(&scene.pack_path);
            let docs = loader
                .load(&src)
                .ok()
                .filter(|d| !d.is_empty())
                .or_else(|| unbound_scene::read_documents(&src).ok())?;
            if docs.is_empty() {
                return None;
            }
            let encoded =
                unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs)).ok()?;
            let new_pack = format!("{}.udoc", scene.pack_path);
            Some((idx, scene.pack_path.clone(), new_pack, encoded))
        })
        .collect();

    // 2. Pre-flatten & encode YAML assets and prefabs in parallel while all sources remain intact.
    let asset_jobs: Vec<(usize, String, String, String, PathBuf)> = asset_index
        .iter()
        .enumerate()
        .filter_map(|(idx, entry)| {
            if !matches!(entry.kind.as_str(), "yaml" | "prefab") {
                return None;
            }
            if entry.unity_path.starts_with("Assets/StreamingAssets/")
                || entry.pack_path.ends_with(".udoc")
                || entry.pack_path.ends_with(".umesh")
            {
                return None;
            }
            let src = unbound_assets.join(&entry.pack_path);
            if !src.is_file() {
                return None;
            }
            Some((
                idx,
                entry.kind.clone(),
                entry.unity_path.clone(),
                entry.pack_path.clone(),
                src,
            ))
        })
        .collect();

    struct BakedAssetResult {
        idx: usize,
        old_pack: String,
        new_pack: String,
        bytes: Vec<u8>,
        prefab_root_id: i64,
        prefab_root_name: Option<String>,
    }

    let asset_results: Vec<Option<BakedAssetResult>> = asset_jobs
        .into_par_iter()
        .map(|(idx, kind, unity_path, old_pack, src)| {
            let docs = loader
                .load(&src)
                .ok()
                .filter(|d| !d.is_empty())
                .or_else(|| unbound_scene::read_documents(&src).ok())?;
            if docs.is_empty() {
                return None;
            }
            // Keep LightingDataAsset (1120) and LightProbes (258) as raw YAML so the
            // `lighting-data` native RPC can read them with the shared YAML/binary parser.
            if docs.iter().any(|d| {
                d.class_id == unbound_bundle::lighting::LIGHTING_DATA_ASSET_CLASS_ID
                    || d.class_id == unbound_bundle::lighting::LIGHT_PROBES_CLASS_ID
            }) {
                return None;
            }
            let (prefab_root_id, prefab_root_name) = if kind == "prefab" {
                if let Some((fid, root_name)) = unbound_scene::prefab_root_game_object(&docs) {
                    let stem = Path::new(&unity_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or("");
                    let custom_name =
                        (!root_name.is_empty() && root_name != stem).then(|| root_name.to_string());
                    (fid, custom_name)
                } else {
                    (0, None)
                }
            } else {
                (0, None)
            };
            let encoded =
                unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs)).ok()?;
            let new_pack = format!("{old_pack}.udoc");
            Some(BakedAssetResult {
                idx,
                old_pack,
                new_pack,
                bytes: encoded,
                prefab_root_id,
                prefab_root_name,
            })
        })
        .collect();

    let mut baked_scenes = 0usize;
    for item in scene_results.into_iter().flatten() {
        let (idx, old_pack, new_pack, bytes) = item;
        let old_file = unbound_assets.join(&old_pack);
        let new_file = unbound_assets.join(&new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &bytes)?;
        let _ = fs::remove_file(&old_file);
        packed_scenes[idx].pack_path = new_pack;
        baked_scenes += 1;
    }

    let mut replaced: BTreeMap<String, String> = BTreeMap::new();
    let mut baked_assets = 0usize;
    for item in asset_results.into_iter().flatten() {
        let old_file = unbound_assets.join(&item.old_pack);
        let new_file = unbound_assets.join(&item.new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &item.bytes)?;
        let _ = fs::remove_file(&old_file);
        asset_index[item.idx].pack_path = item.new_pack.clone();
        if item.prefab_root_id != 0 {
            asset_index[item.idx].main_file_id = item.prefab_root_id;
            asset_index[item.idx].main_name = item.prefab_root_name;
        }
        replaced.insert(item.old_pack, item.new_pack);
        baked_assets += 1;
    }
    if !replaced.is_empty() {
        for p in packed_assets.iter_mut() {
            if let Some(new_p) = replaced.get(p) {
                *p = new_p.clone();
            }
        }
        packed_assets.sort();
        packed_assets.dedup();
    }
    if baked_scenes > 0 || baked_assets > 0 {
        println!(
            "Baked {baked_scenes} scene(s) and {baked_assets} YAML asset(s) into Android .udoc binaries"
        );
    }
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AndroidTextureCompression {
    Etc2,
    Astc4x4,
    None,
}

impl AndroidTextureCompression {
    fn parse(s: &str) -> Result<Self> {
        match s.trim().to_ascii_lowercase().as_str() {
            "etc2" | "etc" => Ok(Self::Etc2),
            "astc" | "astc4x4" | "astc_4x4" => Ok(Self::Astc4x4),
            "none" | "off" | "rgba" => Ok(Self::None),
            other => bail!(
                "unsupported Android texture compression '{other}' (expected etc2, astc, or none)"
            ),
        }
    }

    fn cache_tag(self) -> &'static str {
        match self {
            Self::Etc2 => "etc2",
            Self::Astc4x4 => "astc4x4",
            Self::None => "none",
        }
    }
}

/// Reads `(uncompressed, dilate_alpha, non_sprite_max_size)` from `<asset>.meta` using the shared
/// `TextureImporter` `.meta` parser in `unbound_assets::texture::TextureSettings`.
fn texture_meta_compression_flags(source_path: &Path) -> (bool, bool, Option<u32>) {
    let meta_path = PathBuf::from(format!("{}.meta", source_path.display()));
    let Ok(text) = fs::read_to_string(&meta_path) else {
        return (false, false, None);
    };
    let Ok(val) = unbound_yaml::parse_meta_value(&text) else {
        return (false, false, None);
    };
    let settings = unbound_assets::texture::TextureSettings::read(&val, "Android");
    let dilate = settings.alpha_is_transparency && settings.format_alpha != Some(false);
    // Apply Android `maxTextureSize` downscaling for non-sprite textures (normalized UVs);
    // sprite textures keep original dimensions to match baked pixel rects in `PackedSpriteMeta`.
    let max_size = (settings.texture_type != unbound_assets::texture::TextureType::Sprite
        && settings.max_size >= 16)
        .then_some(settings.max_size);
    (settings.uncompressed, dilate, max_size)
}

/// Host-compresses eligible packed Android textures (4×4-aligned, >= 16×16, non-StreamingAssets,
/// not marked uncompressed in `.meta`) into `.utex` ETC2 or ASTC 4×4 containers cached by content
/// hash under `Library/Unbound/android-tex-cache/`. Formats that `unbound-android` does not decode
/// at runtime (`.psd`, `.exr`, `.hdr`) are always host-decoded into `.utex` (block-compressed when
/// eligible, otherwise `UtexFormat::Rgba8`).
fn compress_android_textures(
    project: &Project,
    unbound_assets: &Path,
    packed_assets: &mut Vec<String>,
    asset_index: &mut [PackedAssetEntry],
    mode: AndroidTextureCompression,
) -> Result<()> {
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use unbound_bundle::utex::{UTEX_FORMAT_VERSION, UtexDimension, UtexFormat};

    const ANDROID_UTEX_CACHE_VERSION: u32 = 14;
    let lighting = project.settings.lighting_encodings("Android");
    let hdr_encoding_tag = |enc: unbound_compat::HdrEncoding| -> u8 {
        match enc {
            unbound_compat::HdrEncoding::Native => 0,
            unbound_compat::HdrEncoding::DoubleLdr => 1,
            unbound_compat::HdrEncoding::Rgbm => 2,
        }
    };

    fn has_psd_magic(path: &Path) -> bool {
        let Ok(mut f) = fs::File::open(path) else {
            return false;
        };
        let mut magic = [0u8; 4];
        std::io::Read::read_exact(&mut f, &mut magic).is_ok() && &magic == b"8BPS"
    }

    fn meta_requires_host_import(source_path: &Path) -> bool {
        let meta_path = PathBuf::from(format!("{}.meta", source_path.display()));
        let Ok(text) = fs::read_to_string(&meta_path) else {
            return false;
        };
        let Ok(val) = unbound_yaml::parse_meta_value(&text) else {
            return false;
        };
        let Some(imp) = val.get("TextureImporter") else {
            return false;
        };
        let shape = imp
            .get("textureShape")
            .and_then(|v| v.as_i64())
            .unwrap_or(1);
        let tex_type = imp.get("textureType").and_then(|v| v.as_i64()).unwrap_or(0);
        // 2 = Cube, 4 = Texture2DArray, 8 = Texture3D; textureType 6 = Lightmap (requires host
        // radiance encoding into DoubleLDR / RGBM / Rgba16F matching the build target's shaders).
        matches!(shape, 2 | 4 | 8) || tex_type == 6
    }

    fn read_meta_sampler(meta_bytes: &[u8]) -> (u32, u32, u32, u32) {
        if meta_bytes.is_empty() {
            return (0, 0, 0, 1);
        }
        let Ok(text) = std::str::from_utf8(meta_bytes) else {
            return (0, 0, 0, 1);
        };
        let Ok(val) = unbound_yaml::parse_meta_value(text) else {
            return (0, 0, 0, 1);
        };
        let settings = unbound_assets::texture::TextureSettings::read(&val, "Android");
        (
            settings.wrap_u as u32,
            settings.wrap_v as u32,
            settings.wrap_w as u32,
            settings.filter as u32,
        )
    }

    struct TexJob {
        index: usize,
        old_pack_path: String,
        source_path: PathBuf,
        srgb: bool,
        dilate: bool,
        max_size: Option<u32>,
        uncompressed: bool,
        requires_host_decode: bool,
    }

    let mut jobs = Vec::new();
    for (idx, entry) in asset_index.iter().enumerate() {
        if entry.kind != "texture" || entry.unity_path.starts_with("Assets/StreamingAssets/") {
            continue;
        }
        let ext = Path::new(&entry.unity_path)
            .extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
            .unwrap_or_default();
        let requires_host_decode = matches!(ext.as_str(), "psd" | "exr" | "hdr");
        if !requires_host_decode
            && !matches!(
                ext.as_str(),
                "png" | "jpg" | "jpeg" | "tga" | "bmp" | "gif" | "tif" | "tiff"
            )
        {
            continue;
        }
        let source_path = resolve_unity_source_path(project, &entry.unity_path);
        if !source_path.is_file() {
            continue;
        }
        let (uncompressed, dilate, max_size) = texture_meta_compression_flags(&source_path);
        let is_layered_or_lightmap = entry.texture.as_ref().is_some_and(|t| t.is_cubemap)
            || meta_requires_host_import(&source_path);
        let requires_host_decode =
            requires_host_decode || is_layered_or_lightmap || has_psd_magic(&source_path);
        if !requires_host_decode && (mode == AndroidTextureCompression::None || uncompressed) {
            continue;
        }
        let srgb = entry.texture.as_ref().map(|t| t.srgb).unwrap_or(true);
        jobs.push(TexJob {
            index: idx,
            old_pack_path: entry.pack_path.clone(),
            source_path,
            srgb,
            dilate,
            max_size,
            uncompressed,
            requires_host_decode,
        });
    }
    if jobs.is_empty() {
        return Ok(());
    }

    let cache_dir = project.unbound_dir().join("android-tex-cache");
    fs::create_dir_all(&cache_dir)?;
    let cached_hits = AtomicUsize::new(0);
    let total_rgba_bytes = AtomicUsize::new(0);
    let total_compressed_bytes = AtomicUsize::new(0);

    let results: Vec<Option<(usize, String, String, Vec<u8>)>> = jobs
        .into_par_iter()
        .map(|job| {
            let source_bytes = fs::read(&job.source_path).ok()?;
            let is_psd_magic = source_bytes.starts_with(b"8BPS");
            let use_importer = job.requires_host_decode || is_psd_magic;
            let meta_bytes = fs::read(PathBuf::from(format!("{}.meta", job.source_path.display())))
                .unwrap_or_default();
            let mut hasher = blake3::Hasher::new();
            hasher.update(&ANDROID_UTEX_CACHE_VERSION.to_le_bytes());
            hasher.update(&UTEX_FORMAT_VERSION.to_le_bytes());
            hasher.update(mode.cache_tag().as_bytes());
            hasher.update(&[
                u8::from(job.srgb),
                u8::from(job.dilate),
                u8::from(job.uncompressed),
                u8::from(use_importer),
                hdr_encoding_tag(lighting.lightmap),
                hdr_encoding_tag(lighting.cubemap),
            ]);
            hasher.update(&job.max_size.unwrap_or(0).to_le_bytes());
            hasher.update(&source_bytes);
            if !meta_bytes.is_empty() {
                hasher.update(b"\0meta\0");
                hasher.update(&meta_bytes);
            }
            let cache_file = cache_dir.join(format!("{}.utex", hasher.finalize().to_hex()));

            let utex_bytes = if let Ok(hit) = fs::read(&cache_file)
                && unbound_bundle::utex::is_utex(&hit)
                && let Ok(parsed) = unbound_bundle::utex::decode(&hit)
            {
                cached_hits.fetch_add(1, Ordering::Relaxed);
                total_rgba_bytes.fetch_add(
                    (parsed.width as usize) * (parsed.height as usize) * 4,
                    Ordering::Relaxed,
                );
                total_compressed_bytes.fetch_add(parsed.blocks().len(), Ordering::Relaxed);
                hit
            } else {
                let encoded = if use_importer {
                    let meta_val = std::str::from_utf8(&meta_bytes)
                        .ok()
                        .and_then(|t| unbound_yaml::parse_meta_value(t).ok())
                        .unwrap_or(unbound_yaml::Value::Null);
                    let mut settings =
                        unbound_assets::texture::TextureSettings::read(&meta_val, "Android");
                    settings.uncompressed = true;
                    let is_layered_shape =
                        settings.shape != unbound_assets::texture::TextureShape::Texture2D;
                    if !is_layered_shape {
                        settings.mipmaps = false;
                    }
                    settings.normal_maps_xyz = true;
                    settings.hdr_encoding = settings.resolve_hdr_encoding(lighting);
                    if settings.texture_type == unbound_assets::texture::TextureType::Sprite {
                        settings.max_size = 16384;
                        settings.npot_scale = unbound_assets::texture::NpotScale::None;
                    }
                    let mut imported = match unbound_assets::texture::import_texture(
                        &job.source_path,
                        &source_bytes,
                        &meta_val,
                        settings,
                    ) {
                        Ok(img) => img,
                        Err(err) => {
                            tracing::warn!(
                                "Android .utex import failed for {}: {err:#}",
                                job.source_path.display()
                            );
                            return None;
                        }
                    };
                    unbound_assets::texture::encode_lighting(&mut imported);
                    let top = imported.mips.first()?;
                    let tw = top.width.max(1);
                    let th = top.height.max(1);
                    let (dim, layer_count, mip_count, flat_subs) =
                        match crate::build_ios_assets::flatten_imported_subresources(&imported) {
                            Ok(v) => v,
                            Err(err) => {
                                tracing::warn!(
                                    "Android .utex subresource layout failed for {}: {err:#}",
                                    job.source_path.display()
                                );
                                return None;
                            }
                        };
                    let wrap_u = imported.wrap_u as u32;
                    let wrap_v = imported.wrap_v as u32;
                    let wrap_w = imported.wrap_w as u32;
                    let filter_mode = imported.filter as u32;

                    if imported.format == unbound_assets::texture::TextureFormat::Rgba32F {
                        // Preserve unclamped HDR radiance (> 1.0) in compact RGBA16F (.utex v3).
                        let mut subs = Vec::with_capacity(flat_subs.len());
                        let mut total_bytes = 0usize;
                        for &(mw, mh, _level_idx, slice_data) in &flat_subs {
                            let half = unbound_bundle::utex::rgba32f_to_rgba16f(slice_data);
                            total_bytes += half.len();
                            subs.push((mw, mh, half));
                        }
                        total_rgba_bytes.fetch_add(
                            (tw as usize) * (th as usize) * 8 * (layer_count as usize),
                            Ordering::Relaxed,
                        );
                        total_compressed_bytes.fetch_add(total_bytes, Ordering::Relaxed);
                        match unbound_bundle::utex::encode_layered(
                            UtexFormat::Rgba16F,
                            false,
                            dim,
                            tw,
                            th,
                            layer_count,
                            mip_count,
                            wrap_u,
                            wrap_v,
                            wrap_w,
                            filter_mode,
                            &subs,
                        ) {
                            Ok(b) => b,
                            Err(err) => {
                                tracing::warn!(
                                    "Android HDR .utex encode failed for {}: {err:#}",
                                    job.source_path.display()
                                );
                                return None;
                            }
                        }
                    } else {
                        let opaque = flat_subs
                            .iter()
                            .all(|&(_, _, _, d)| d.chunks_exact(4).all(|p| p[3] == 255));
                        let can_block_compress = dim != UtexDimension::Tex3D
                            && mode != AndroidTextureCompression::None
                            && !job.uncompressed
                            && !imported.is_readable
                            && tw >= 16
                            && th >= 16
                            && tw % 4 == 0
                            && th % 4 == 0;
                        let (fmt, subs): (UtexFormat, Vec<(u32, u32, Vec<u8>)>) =
                            if can_block_compress {
                                let target_fmt = match mode {
                                    AndroidTextureCompression::Etc2 => {
                                        if opaque {
                                            UtexFormat::Etc2Rgb8
                                        } else {
                                            UtexFormat::Etc2Rgba8
                                        }
                                    }
                                    AndroidTextureCompression::Astc4x4 => UtexFormat::Astc4x4,
                                    AndroidTextureCompression::None => UtexFormat::Rgba8,
                                };
                                let mut out_subs = Vec::with_capacity(flat_subs.len());
                                for &(mw, mh, _level_idx, slice_data) in &flat_subs {
                                    let data = match target_fmt {
                                        UtexFormat::Etc2Rgb8 => {
                                            unbound_assets::texture::compress_etc2_rgb8(
                                                slice_data, mw, mh,
                                            )
                                        }
                                        UtexFormat::Etc2Rgba8 => {
                                            unbound_assets::texture::compress_etc2_rgba8(
                                                slice_data, mw, mh,
                                            )
                                        }
                                        UtexFormat::Astc4x4 => {
                                            unbound_assets::texture::compress_astc_4x4(
                                                slice_data, mw, mh,
                                            )
                                        }
                                        _ => slice_data.to_vec(),
                                    };
                                    out_subs.push((mw, mh, data));
                                }
                                (target_fmt, out_subs)
                            } else {
                                let out_subs = flat_subs
                                    .iter()
                                    .map(|&(mw, mh, _, d)| (mw, mh, d.to_vec()))
                                    .collect();
                                (UtexFormat::Rgba8, out_subs)
                            };
                        let packed_len: usize = subs.iter().map(|s| s.2.len()).sum();
                        total_rgba_bytes.fetch_add(
                            (tw as usize) * (th as usize) * 4 * (layer_count as usize),
                            Ordering::Relaxed,
                        );
                        total_compressed_bytes.fetch_add(packed_len, Ordering::Relaxed);
                        match unbound_bundle::utex::encode_layered(
                            fmt,
                            imported.srgb,
                            dim,
                            tw,
                            th,
                            layer_count,
                            mip_count,
                            wrap_u,
                            wrap_v,
                            wrap_w,
                            filter_mode,
                            &subs,
                        ) {
                            Ok(b) => b,
                            Err(err) => {
                                tracing::warn!(
                                    "Android layered .utex encode failed for {}: {err:#}",
                                    job.source_path.display()
                                );
                                return None;
                            }
                        }
                    }
                } else {
                    let mut decoded =
                        unbound_assets::image_io::decode_for_path(&job.source_path, &source_bytes)
                            .ok()?;
                    let (mut w, mut h) = (decoded.width, decoded.height);
                    let resize_target = if let Some(max_size) = job.max_size
                        && w.max(h) > max_size
                    {
                        let (rw, rh) = unbound_assets::texture::fit_max_size(w, h, max_size);
                        (rw >= 16 && rh >= 16 && rw % 4 == 0 && rh % 4 == 0).then_some((rw, rh))
                    } else {
                        None
                    };
                    let (final_w, final_h) = resize_target.unwrap_or((w, h));
                    // wgpu block-compressed textures require dimensions to be multiples of 4×4 blocks;
                    // skip tiny or non-4×4-aligned textures so UV coordinates stay pixel-exact.
                    if final_w < 16 || final_h < 16 || final_w % 4 != 0 || final_h % 4 != 0 {
                        return None;
                    }
                    let opaque = decoded.jpeg || decoded.rgba.chunks_exact(4).all(|p| p[3] == 255);
                    if !opaque && job.dilate {
                        // Dilate transparent texel RGB into alpha == 0 pixels before downscaling and
                        // block compression (matching Unity's alphaIsTransparency importer order) so
                        // resampling, bilinear filtering, and 4×4 ETC2/ASTC blocks do not bleed dark
                        // halos around transparent edges.
                        unbound_assets::texture::dilate_rgba8(
                            &mut decoded.rgba,
                            w as usize,
                            h as usize,
                            false,
                        );
                    }
                    if let Some((rw, rh)) = resize_target {
                        decoded.rgba =
                            unbound_assets::texture::resize_pixels(w, h, &decoded.rgba, rw, rh);
                        w = rw;
                        h = rh;
                    }
                    let opaque = opaque || decoded.rgba.chunks_exact(4).all(|p| p[3] == 255);
                    let rgba = decoded.rgba;
                    let can_block_compress = mode != AndroidTextureCompression::None
                        && !job.uncompressed
                        && w >= 16
                        && h >= 16
                        && w % 4 == 0
                        && h % 4 == 0;
                    let (fmt, blocks) = if can_block_compress {
                        match mode {
                            AndroidTextureCompression::Etc2 => {
                                if opaque {
                                    (
                                        UtexFormat::Etc2Rgb8,
                                        unbound_assets::texture::compress_etc2_rgb8(&rgba, w, h),
                                    )
                                } else {
                                    (
                                        UtexFormat::Etc2Rgba8,
                                        unbound_assets::texture::compress_etc2_rgba8(&rgba, w, h),
                                    )
                                }
                            }
                            AndroidTextureCompression::Astc4x4 => (
                                UtexFormat::Astc4x4,
                                unbound_assets::texture::compress_astc_4x4(&rgba, w, h),
                            ),
                            AndroidTextureCompression::None => (UtexFormat::Rgba8, rgba),
                        }
                    } else {
                        return None;
                    };
                    let (wrap_u, wrap_v, wrap_w, filter_mode) = read_meta_sampler(&meta_bytes);
                    total_rgba_bytes.fetch_add((w as usize) * (h as usize) * 4, Ordering::Relaxed);
                    total_compressed_bytes.fetch_add(blocks.len(), Ordering::Relaxed);
                    match unbound_bundle::utex::encode_layered(
                        fmt,
                        job.srgb,
                        UtexDimension::Tex2D,
                        w,
                        h,
                        1,
                        1,
                        wrap_u,
                        wrap_v,
                        wrap_w,
                        filter_mode,
                        &[(w, h, blocks)],
                    ) {
                        Ok(b) => b,
                        Err(err) => {
                            tracing::warn!(
                                "Android 2D .utex encode failed for {}: {err:#}",
                                job.source_path.display()
                            );
                            return None;
                        }
                    }
                };
                let tmp = PathBuf::from(format!(
                    "{}.{}.{}.tmp",
                    cache_file.display(),
                    std::process::id(),
                    job.index
                ));
                if fs::write(&tmp, &encoded).is_ok() {
                    let _ = fs::rename(&tmp, &cache_file);
                }
                encoded
            };
            let new_pack_path = format!("{}.utex", job.old_pack_path);
            Some((job.index, job.old_pack_path, new_pack_path, utex_bytes))
        })
        .collect();

    let mut replaced: BTreeMap<String, String> = BTreeMap::new();
    let mut compressed_count = 0usize;
    for res in results.into_iter().flatten() {
        let (idx, old_pack, new_pack, bytes) = res;
        let old_file = unbound_assets.join(&old_pack);
        let new_file = unbound_assets.join(&new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &bytes)?;
        let _ = fs::remove_file(&old_file);
        asset_index[idx].pack_path = new_pack.clone();
        replaced.insert(old_pack, new_pack);
        compressed_count += 1;
    }
    if !replaced.is_empty() {
        for p in packed_assets.iter_mut() {
            if let Some(new_p) = replaced.get(p) {
                *p = new_p.clone();
            }
        }
        packed_assets.sort();
        packed_assets.dedup();
    }
    if compressed_count > 0 {
        let rgba_mb = total_rgba_bytes.load(Ordering::Relaxed) as f64 / (1024.0 * 1024.0);
        let gpu_mb = total_compressed_bytes.load(Ordering::Relaxed) as f64 / (1024.0 * 1024.0);
        println!(
            "Compressed {compressed_count} Android texture(s) to {} ({:.1} MB GPU vs {:.1} MB RGBA8, {} cached)",
            mode.cache_tag(),
            gpu_mb,
            rgba_mb,
            cached_hits.load(Ordering::Relaxed),
        );
    }
    Ok(())
}

/// Resolves a Unity asset path (`Assets/...` or `Packages/<name>/...`) to its source file on disk.
pub(crate) fn resolve_unity_source_path(project: &Project, unity_path: &str) -> PathBuf {
    if let Some(rest) = unity_path.strip_prefix("Packages/")
        && let Some((pkg_name, rel)) = rest.split_once('/')
        && let Some(pkg) = project.packages.iter().find(|p| {
            p.name == pkg_name
                || (p.virtual_path_alias() && p.replaces.as_deref() == Some(pkg_name))
        })
    {
        return pkg.root.join(rel);
    }
    project.root.join(unity_path)
}

fn stage_additional_android_streaming_assets(
    entries: &[crate::build_callbacks::AdditionalStreamingAsset],
    unbound_assets: &Path,
    packed_assets: &mut Vec<String>,
) -> Result<usize> {
    if entries.is_empty() {
        return Ok(0);
    }
    let streaming_root = unbound_assets.join("assets/Assets/StreamingAssets");
    let copied =
        crate::build_callbacks::stage_additional_streaming_assets(entries, &streaming_root)?;
    if copied > 0 {
        let mut existing: BTreeSet<String> = packed_assets.iter().cloned().collect();
        for entry in WalkDir::new(&streaming_root)
            .into_iter()
            .filter_map(|e| e.ok())
        {
            if !entry.file_type().is_file() {
                continue;
            }
            if let Ok(rel) = entry.path().strip_prefix(unbound_assets) {
                let rel_str = rel.to_string_lossy().replace('\\', "/");
                if existing.insert(rel_str.clone()) {
                    packed_assets.push(rel_str);
                }
            }
        }
        packed_assets.sort();
    }
    Ok(copied)
}

/// Stages prebuilt Addressables data (`Library/Unbound/Library/com.unity.addressables/aa/Android`,
/// `Library/com.unity.addressables/aa/Android`, `Library/com.unity.addressables/aa`, or
/// `Assets/StreamingAssets/aa`) into `assets/unbound/assets/Assets/StreamingAssets/aa/`
/// (extracted to `Application.streamingAssetsPath` at runtime without duplicating into top-level
/// APK `assets/aa/`).
fn stage_addressables(
    project_root: &Path,
    unbound_dir: &Path,
    unbound_assets: &Path,
    packed_assets: &mut Vec<String>,
) -> Result<usize> {
    let unbound_android_aa = unbound_dir.join("Library/com.unity.addressables/aa/Android");
    let android_aa = project_root.join("Library/com.unity.addressables/aa/Android");
    let lib_aa = project_root.join("Library/com.unity.addressables/aa");
    let streaming_aa = project_root.join("Assets/StreamingAssets/aa");
    let src_root = if unbound_android_aa.join("settings.json").is_file() {
        unbound_android_aa
    } else if android_aa.join("settings.json").is_file() {
        android_aa
    } else if lib_aa.is_dir() {
        lib_aa
    } else if streaming_aa.is_dir() {
        streaming_aa
    } else {
        return Ok(0);
    };
    let streaming_aa_root = unbound_assets.join("assets/Assets/StreamingAssets/aa");
    let mut existing: BTreeSet<String> = packed_assets.iter().cloned().collect();
    let mut copied = 0usize;
    for entry in WalkDir::new(&src_root).into_iter().filter_map(|e| e.ok()) {
        if !entry.file_type().is_file() {
            continue;
        }
        let p = entry.path();
        if p.file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.ends_with(".meta"))
        {
            continue;
        }
        let Ok(rel) = p.strip_prefix(&src_root) else {
            continue;
        };
        let rel_str = rel.to_string_lossy().replace('\\', "/");
        if rel_str.starts_with("AddressablesLink/") {
            continue;
        }
        let dst_stream = streaming_aa_root.join(rel);
        if let Some(parent) = dst_stream.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::copy(p, &dst_stream)?;
        let pack_rel = format!("assets/Assets/StreamingAssets/aa/{rel_str}");
        if existing.insert(pack_rel.clone()) {
            packed_assets.push(pack_rel);
        }
        copied += 1;
    }
    if copied > 0 {
        packed_assets.sort();
    }
    Ok(copied)
}

/// Returns true when `<asset>.meta` declares a `ScriptedImporter` (commonly used for custom
/// text/certificate/config extensions that emit a `TextAsset` or `ScriptableObject` in Unity builds).
pub(crate) fn is_scripted_importer_meta(asset_path: &Path) -> bool {
    let meta_path = PathBuf::from(format!("{}.meta", asset_path.display()));
    fs::read_to_string(&meta_path)
        .ok()
        .is_some_and(|t| t.contains("\nScriptedImporter:") || t.starts_with("ScriptedImporter:"))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BakeScriptedAssetsResponse {
    #[serde(default)]
    baked_guids: Vec<String>,
}

/// Runs Editor `ScriptedImporter`s for packed scripted assets and overwrites their staged payload
/// with Unity YAML documents (`kind = "yaml"`) so the Android player deserializes the exact
/// `ScriptableObject` types and `fileID`s at runtime.
fn bake_scripted_importer_assets(
    runtime: &unbound_host::ManagedRuntime,
    project_root: &Path,
    unbound_assets: &Path,
    asset_index: &mut [PackedAssetEntry],
) -> Result<()> {
    let mut items = Vec::new();
    let mut shadergraph_guids: BTreeSet<String> = BTreeSet::new();
    for entry in asset_index.iter() {
        let is_shadergraph = entry
            .unity_path
            .to_ascii_lowercase()
            .ends_with(".shadergraph")
            || entry
                .unity_path
                .to_ascii_lowercase()
                .ends_with(".shadersubgraph");
        if !is_shadergraph && entry.kind != "text" && entry.kind != "unknown" {
            continue;
        }
        let src_path = project_root.join(&entry.unity_path);
        // Also check LocalPackages / PackageCache via the staged asset's meta if not under project_root.
        let is_scripted = is_shadergraph
            || is_scripted_importer_meta(&src_path)
            || (!src_path.is_file()
                && entry.unity_path.starts_with("Packages/")
                && !matches!(
                    Path::new(&entry.unity_path)
                        .extension()
                        .and_then(|e| e.to_str())
                        .map(|s| s.to_ascii_lowercase())
                        .as_deref(),
                    Some("txt" | "json" | "xml" | "bytes" | "yaml" | "yml" | "csv" | "md")
                ));
        if is_scripted {
            if is_shadergraph {
                shadergraph_guids.insert(entry.guid.to_ascii_lowercase());
            }
            items.push(json!({
                "guid": entry.guid,
                "outputPath": unbound_assets.join(&entry.pack_path).to_string_lossy(),
            }));
        }
    }
    if items.is_empty() {
        return Ok(());
    }
    let resp: BakeScriptedAssetsResponse = runtime
        .call("bake-scripted-assets", &json!({ "assets": items }))
        .unwrap_or(BakeScriptedAssetsResponse {
            baked_guids: Vec::new(),
        });
    if resp.baked_guids.is_empty() {
        return Ok(());
    }
    let baked: BTreeSet<String> = resp
        .baked_guids
        .into_iter()
        .map(|g| g.to_ascii_lowercase())
        .collect();
    for entry in asset_index.iter_mut() {
        let lower = entry.guid.to_ascii_lowercase();
        if baked.contains(&lower) && !shadergraph_guids.contains(&lower) {
            entry.kind = "yaml".to_string();
            entry.main_file_id = read_yaml_first_file_id(&unbound_assets.join(&entry.pack_path));
        }
    }
    println!(
        "Baked {} ScriptedImporter asset(s) into Android YAML payloads",
        baked.len()
    );
    Ok(())
}

/// Reads compact `TextureImporter` settings and sprite slices from `<asset>.meta` so Android can
/// import textures and sprites without unpacking `.meta` files on device.
fn parse_packed_texture_meta(
    asset_path: &Path,
    lighting: unbound_compat::LightingEncodings,
) -> Option<PackedTextureMeta> {
    let meta_path = PathBuf::from(format!("{}.meta", asset_path.display()));
    let meta_text = fs::read_to_string(&meta_path).ok()?;
    let meta = unbound_yaml::parse_meta_value(&meta_text).ok()?;
    let settings = unbound_assets::texture::TextureSettings::read(&meta, "Android");
    let mut sprites = Vec::new();
    if let Some(imp) = meta.get("TextureImporter") {
        let is_sprite = settings.texture_type == unbound_assets::texture::TextureType::Sprite;
        if is_sprite {
            let dims = fs::read(asset_path)
                .ok()
                .and_then(|bytes| unbound_assets::texture::guid_only_image_size(asset_path, &bytes))
                .unwrap_or((1, 1));
            let tex_name = asset_path
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("");
            let defs =
                unbound_assets::sprite::read_sprites(imp, &settings.sprite, tex_name, dims, dims);
            let is_polygon = settings.sprite.mode == unbound_assets::sprite::SpriteMode::Polygon;
            sprites.reserve(defs.len());
            for d in defs {
                sprites.push(PackedSpriteMeta {
                    file_id: d.file_id,
                    name: d.name,
                    sprite_id: d.sprite_id,
                    rect: [d.rect.x, d.rect.y, d.rect.width, d.rect.height],
                    pivot: d.pivot,
                    border: d.border,
                    pixels_per_unit: d.pixels_per_unit,
                    mesh_type: d.mesh_type as i32,
                    polygon: is_polygon,
                });
            }
        }
    }
    let is_cubemap = settings.shape == unbound_assets::texture::TextureShape::Cube;
    let hdr_encoding = settings.resolve_hdr_encoding(lighting);
    let is_hdr_source = asset_path
        .extension()
        .and_then(|e| e.to_str())
        .is_some_and(|e| e.eq_ignore_ascii_case("exr") || e.eq_ignore_ascii_case("hdr"));
    let usage_mode = match settings.texture_type {
        unbound_assets::texture::TextureType::NormalMap => {
            unbound_assets::texture::usage_mode::NORMALMAP_PLAIN
        }
        unbound_assets::texture::TextureType::Lightmap => match hdr_encoding {
            unbound_compat::HdrEncoding::DoubleLdr => {
                unbound_assets::texture::usage_mode::LIGHTMAP_DOUBLE_LDR
            }
            unbound_compat::HdrEncoding::Rgbm => unbound_assets::texture::usage_mode::LIGHTMAP_RGBM,
            unbound_compat::HdrEncoding::Native => 0,
        },
        _ if is_cubemap && is_hdr_source => match hdr_encoding {
            unbound_compat::HdrEncoding::DoubleLdr => {
                unbound_assets::texture::usage_mode::DOUBLE_LDR
            }
            unbound_compat::HdrEncoding::Rgbm => unbound_assets::texture::usage_mode::RGBM,
            unbound_compat::HdrEncoding::Native => 0,
        },
        _ => 0,
    };
    Some(PackedTextureMeta {
        srgb: settings.srgb,
        filter_mode: settings.filter as i32,
        wrap_u: settings.wrap_u as i32,
        wrap_v: settings.wrap_v as i32,
        wrap_w: settings.wrap_w as i32,
        aniso_level: settings.aniso,
        readable: settings.is_readable,
        alpha_is_transparency: settings.alpha_is_transparency
            && settings.format_alpha != Some(false),
        is_cubemap,
        usage_mode,
        ignore_mipmap_limit: settings.ignore_mipmap_limit,
        sprites,
    })
}

struct ProjectRuntimeSettings {
    sorting_layers: Vec<PackedSortingLayer>,
    fixed_delta_time: f32,
    maximum_delta_time: f32,
    time_scale: f32,
    color_space: i32,
    transparency_sort_mode: i32,
    transparency_sort_axis: [f32; 3],
}

/// Copies essential `ProjectSettings/*.asset` YAML files into `unbound_assets/ProjectSettings/`
/// (so Android extracts them to `<DataDir>/ProjectSettings/`) and parses sorting layers, time,
/// color space, and transparency sort settings for `manifest.json`.
fn stage_project_settings(
    project_root: &Path,
    unbound_assets: &Path,
    packed_assets: &mut Vec<String>,
) -> Result<ProjectRuntimeSettings> {
    const FILES: &[&str] = &[
        "TagManager.asset",
        "Physics2DSettings.asset",
        "DynamicsManager.asset",
        "AudioManager.asset",
        "TimeManager.asset",
        "GraphicsSettings.asset",
        "QualitySettings.asset",
        "InputManager.asset",
        "ProjectSettings.asset",
    ];
    let src_dir = project_root.join("ProjectSettings");
    let dst_dir = unbound_assets.join("ProjectSettings");
    if src_dir.is_dir() {
        fs::create_dir_all(&dst_dir)?;
        for name in FILES {
            let src = src_dir.join(name);
            if src.is_file() {
                fs::copy(&src, dst_dir.join(name))?;
                let rel = format!("ProjectSettings/{name}");
                if !packed_assets.contains(&rel) {
                    packed_assets.push(rel);
                }
            }
        }
    }

    let mut out = ProjectRuntimeSettings {
        sorting_layers: Vec::new(),
        fixed_delta_time: 0.02,
        maximum_delta_time: 0.33333334,
        time_scale: 1.0,
        color_space: 0,
        transparency_sort_mode: 0,
        transparency_sort_axis: [0.0, 0.0, 1.0],
    };

    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("TagManager.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
        && let Some(seq) = body.get("m_SortingLayers").and_then(Value::as_seq)
    {
        for entry in seq {
            let name = entry
                .get("name")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            let id = entry
                .get("uniqueID")
                .and_then(Value::as_i64)
                .map(|v| v as u32 as i32)
                .unwrap_or(0);
            let locked = entry.get("locked").and_then(Value::as_i64).unwrap_or(0) != 0;
            out.sorting_layers
                .push(PackedSortingLayer { name, id, locked });
        }
    }

    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("TimeManager.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
    {
        if let Some(v) = body.get("Fixed Timestep").and_then(Value::as_f64)
            && v > 0.0
        {
            out.fixed_delta_time = v as f32;
        }
        if let Some(v) = body.get("Maximum Allowed Timestep").and_then(Value::as_f64)
            && v > 0.0
        {
            out.maximum_delta_time = v as f32;
        }
        if let Some(v) = body.get("m_TimeScale").and_then(Value::as_f64)
            && v >= 0.0
        {
            out.time_scale = v as f32;
        }
    }

    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("ProjectSettings.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
        && let Some(v) = body.get("m_ActiveColorSpace").and_then(Value::as_i64)
    {
        out.color_space = v as i32;
    }

    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("GraphicsSettings.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
    {
        if let Some(v) = body.get("m_TransparencySortMode").and_then(Value::as_i64) {
            out.transparency_sort_mode = v as i32;
        }
        if let Some(axis) = body.get("m_TransparencySortAxis") {
            let x = axis.get("x").and_then(Value::as_f64).unwrap_or(0.0) as f32;
            let y = axis.get("y").and_then(Value::as_f64).unwrap_or(0.0) as f32;
            let z = axis.get("z").and_then(Value::as_f64).unwrap_or(1.0) as f32;
            out.transparency_sort_axis = [x, y, z];
        }
    }

    Ok(out)
}

pub(crate) fn packed_asset_kind(path: &Path) -> &'static str {
    match path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .as_deref()
    {
        Some("prefab") => "prefab",
        Some("unity") => "scene",
        Some(
            "mat" | "asset" | "controller" | "anim" | "overridecontroller" | "physicmaterial"
            | "physicsmaterial" | "physicsmaterial2d" | "mixer" | "spriteatlas" | "spriteatlasv2"
            | "lighting" | "rendertexture" | "flare" | "guiskin" | "fontsettings" | "terrainlayer"
            | "playable" | "signal" | "mask" | "brush" | "cubemap" | "shadervariants" | "giparams",
        ) => "yaml",
        Some(
            "png" | "jpg" | "jpeg" | "tga" | "bmp" | "gif" | "psd" | "tif" | "tiff" | "exr" | "hdr"
            | "webp" | "iff" | "pict" | "dds" | "ktx" | "astc",
        ) => "texture",
        Some(
            "txt" | "json" | "xml" | "bytes" | "yaml" | "yml" | "csv" | "html" | "htm" | "fnt"
            | "md",
        ) => "text",
        Some("shader" | "cginc" | "hlsl" | "shadergraph") => "shader",
        Some("compute") => "compute",
        Some("vfx" | "vfxoperator" | "vfxblock") => "vfx",
        Some("raytrace") => "raytrace",
        Some("uxml") => "uxml",
        Some("uss") => "uss",
        Some("tss") => "tss",
        Some("wav" | "ogg" | "mp3" | "aiff" | "aif" | "flac" | "mod" | "it" | "s3m" | "xm") => {
            "audio"
        }
        Some("mp4" | "webm" | "mov" | "m4v") => "video",
        Some("ttf" | "otf" | "ttc" | "dfont") => "font",
        Some("fbx" | "obj" | "dae" | "3ds" | "blend" | "glb" | "gltf") => "model",
        Some("cs") => "script",
        _ => "unknown",
    }
}

pub(crate) fn is_editor_path(path: &Path) -> bool {
    path.components().any(|c| {
        c.as_os_str()
            .to_str()
            .is_some_and(|s| s.eq_ignore_ascii_case("Editor"))
    })
}

pub(crate) fn parse_meta_guid(meta_text: &str) -> Option<Guid> {
    for line in meta_text.lines() {
        if let Some(rest) = line.trim().strip_prefix("guid:") {
            return Guid::parse(rest.trim());
        }
    }
    None
}

fn extract_camera_clear_color(scene_yaml: &str) -> Option<[f32; 4]> {
    let docs = unbound_yaml::parse_documents(scene_yaml).ok()?;
    for doc in docs {
        // ClassID 20 = Unity Camera.
        if doc.class_id == 20
            && let Some(bg) = doc.body.get("m_BackGroundColor").and_then(Value::as_map)
        {
            let r = bg.get("r").and_then(Value::as_f64).unwrap_or(0.192) as f32;
            let g = bg.get("g").and_then(Value::as_f64).unwrap_or(0.302) as f32;
            let b = bg.get("b").and_then(Value::as_f64).unwrap_or(0.475) as f32;
            let a = bg.get("a").and_then(Value::as_f64).unwrap_or(1.0) as f32;
            return Some([r, g, b, a]);
        }
    }
    None
}

fn resolve_android_graphics_apis(settings: &unbound_project::Settings) -> Vec<String> {
    if let Some(apis) = settings.graphics_apis.get("AndroidPlayer") {
        let mapped: Vec<String> = apis
            .iter()
            .filter_map(|&id| match id {
                21 => Some("Vulkan".to_string()),
                11 => Some("OpenGLES3".to_string()),
                _ => None,
            })
            .collect();
        if !mapped.is_empty() {
            return mapped;
        }
    }
    vec!["Vulkan".to_string(), "OpenGLES3".to_string()]
}

fn resolve_package_name(
    cli: Option<&str>,
    settings_id: Option<&str>,
    company: &str,
    product: &str,
) -> String {
    if let Some(id) = cli.filter(|s| !s.trim().is_empty()) {
        return sanitize_package_name(id);
    }
    if let Some(id) = settings_id.filter(|s| !s.trim().is_empty()) {
        return sanitize_package_name(id);
    }
    sanitize_package_name(&format!("com.{company}.{product}"))
}

fn sanitize_package_name(raw: &str) -> String {
    let mut segments: Vec<String> = raw
        .split('.')
        .map(|seg| {
            let clean: String = seg
                .chars()
                .filter(|c| c.is_ascii_alphanumeric() || *c == '_')
                .map(|c| c.to_ascii_lowercase())
                .collect();
            if clean.is_empty() {
                "app".to_string()
            } else if clean.as_bytes()[0].is_ascii_digit() {
                format!("p{clean}")
            } else {
                clean
            }
        })
        .collect();
    if segments.len() < 2 {
        segments.insert(0, "com".to_string());
    }
    segments.join(".")
}

fn android_screen_orientation(default_orientation: i64, autorotate: [bool; 4]) -> &'static str {
    match default_orientation {
        0 => "portrait",
        1 => "reversePortrait",
        2 => "reverseLandscape",
        3 => "landscape",
        _ => {
            let [portrait, upside_down, landscape_right, landscape_left] = autorotate;
            let any_portrait = portrait || upside_down;
            let any_landscape = landscape_right || landscape_left;
            match (any_portrait, any_landscape) {
                (false, true) => {
                    if landscape_left && landscape_right {
                        "sensorLandscape"
                    } else if landscape_right {
                        "reverseLandscape"
                    } else {
                        "landscape"
                    }
                }
                (true, false) => {
                    if portrait && upside_down {
                        "sensorPortrait"
                    } else if upside_down {
                        "reversePortrait"
                    } else {
                        "portrait"
                    }
                }
                _ => "fullSensor",
            }
        }
    }
}

fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

fn compile_java_and_dex(
    toolchain: &AndroidToolchain,
    java_root: &Path,
    plugin_jars: &[PathBuf],
    min_sdk: u32,
    dex_out: &Path,
) -> Result<()> {
    let classes_dir = dex_out.with_file_name("classes");
    fs::create_dir_all(&classes_dir)?;
    fs::create_dir_all(dex_out)?;

    let mut java_files = Vec::new();
    for entry in WalkDir::new(java_root).into_iter().filter_map(|e| e.ok()) {
        if entry.file_type().is_file()
            && entry.path().extension().and_then(|e| e.to_str()) == Some("java")
        {
            java_files.push(entry.path().to_path_buf());
        }
    }

    let mut classpath = vec![toolchain.android_jar.clone()];
    classpath.extend(plugin_jars.iter().cloned());
    let cp = std::env::join_paths(&classpath)?;

    let mut javac = Command::new(&toolchain.javac);
    javac
        .args(["--release", "8", "-d"])
        .arg(&classes_dir)
        .arg("-classpath")
        .arg(&cp)
        .args(&java_files);
    apply_java_home(&mut javac, toolchain);
    run_checked(&mut javac, "javac")?;

    let mut class_files = Vec::new();
    for entry in WalkDir::new(&classes_dir)
        .into_iter()
        .filter_map(|e| e.ok())
    {
        if entry.file_type().is_file()
            && entry.path().extension().and_then(|e| e.to_str()) == Some("class")
        {
            class_files.push(entry.path().to_path_buf());
        }
    }

    let mut d8 = Command::new(&toolchain.d8);
    d8.arg("--min-api")
        .arg(min_sdk.to_string())
        .arg("--lib")
        .arg(&toolchain.android_jar)
        .arg("--output")
        .arg(dex_out)
        .args(&class_files)
        .args(plugin_jars);
    apply_java_home(&mut d8, toolchain);
    run_checked(&mut d8, "d8")?;
    Ok(())
}

fn compile_and_link_resources(
    toolchain: &AndroidToolchain,
    manifest_path: &Path,
    res_dir: &Path,
    extra_res_dirs: &[PathBuf],
    compiled_dir: &Path,
    base_apk: &Path,
) -> Result<()> {
    fs::create_dir_all(compiled_dir)?;
    let mut flat_zips = Vec::new();

    for (idx, dir) in std::iter::once(res_dir)
        .chain(extra_res_dirs.iter().map(PathBuf::as_path))
        .enumerate()
    {
        if !dir.is_dir() {
            continue;
        }
        let zip_out = compiled_dir.join(format!("res_{idx}.zip"));
        run_checked(
            Command::new(&toolchain.aapt2)
                .args(["compile", "--dir"])
                .arg(dir)
                .arg("-o")
                .arg(&zip_out),
            "aapt2 compile",
        )?;
        flat_zips.push(zip_out);
    }

    let mut link = Command::new(&toolchain.aapt2);
    link.arg("link")
        .arg("-I")
        .arg(&toolchain.android_jar)
        .arg("--manifest")
        .arg(manifest_path)
        .arg("--auto-add-overlay")
        .arg("-o")
        .arg(base_apk);
    for flat in &flat_zips {
        link.arg(flat);
    }
    run_checked(&mut link, "aapt2 link")?;
    Ok(())
}

fn package_apk(
    base_apk: &Path,
    dex_dir: &Path,
    lib_stage: &Path,
    assets_stage: &Path,
    out_apk: &Path,
) -> Result<()> {
    let base_file = File::open(base_apk)?;
    let mut base_zip = ZipArchive::new(base_file)?;
    let out_file = File::create(out_apk)?;
    let mut writer = ZipWriter::new(out_file);

    // Copy compiled resources.arsc and binary AndroidManifest.xml from aapt2 link output.
    for i in 0..base_zip.len() {
        let mut entry = base_zip.by_index(i)?;
        let name = entry.name()?.into_owned();
        let method = if name == "resources.arsc" {
            CompressionMethod::Stored
        } else {
            entry.compression()
        };
        let options = SimpleFileOptions::default().compression_method(method);
        writer.start_file(&name, options)?;
        let mut buf = Vec::new();
        entry.read_to_end(&mut buf)?;
        writer.write_all(&buf)?;
    }

    let deflated = SimpleFileOptions::default().compression_method(CompressionMethod::Deflated);

    // Add classes*.dex
    let mut dex_files: Vec<PathBuf> = fs::read_dir(dex_dir)?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter(|p| p.extension().and_then(|e| e.to_str()) == Some("dex"))
        .collect();
    dex_files.sort();
    for dex in dex_files {
        let name = dex.file_name().unwrap().to_string_lossy().into_owned();
        write_zip_file(&mut writer, &name, &dex, deflated)?;
    }

    // Add lib/<abi>/*.so
    for entry in WalkDir::new(lib_stage).into_iter().filter_map(|e| e.ok()) {
        if entry.file_type().is_file() {
            let rel = entry.path().strip_prefix(lib_stage)?;
            let zip_path = format!("lib/{}", rel.to_string_lossy().replace('\\', "/"));
            write_zip_file(&mut writer, &zip_path, entry.path(), deflated)?;
        }
    }

    // Add assets/** (store already-LZ4-compressed `.ushader` uncompressed so Android
    // AAssetManager can mmap it directly without redundant zlib inflation on every launch).
    let stored = SimpleFileOptions::default().compression_method(CompressionMethod::Stored);
    for entry in WalkDir::new(assets_stage)
        .into_iter()
        .filter_map(|e| e.ok())
    {
        if entry.file_type().is_file() {
            let rel = entry.path().strip_prefix(assets_stage)?;
            let zip_path = format!("assets/{}", rel.to_string_lossy().replace('\\', "/"));
            let opts = if zip_path.ends_with(".ushader") {
                stored
            } else {
                deflated
            };
            write_zip_file(&mut writer, &zip_path, entry.path(), opts)?;
        }
    }

    writer.finish()?;
    Ok(())
}

fn write_zip_file(
    writer: &mut ZipWriter<File>,
    zip_path: &str,
    src: &Path,
    options: SimpleFileOptions,
) -> Result<()> {
    writer.start_file(zip_path, options)?;
    let bytes = fs::read(src)?;
    writer.write_all(&bytes)?;
    Ok(())
}

fn resolve_signing_config(
    toolchain: &AndroidToolchain,
    args: &AndroidBuildArgs,
) -> Result<(PathBuf, String, String, String)> {
    if let Some(ks) = &args.keystore {
        return Ok((
            ks.clone(),
            args.keystore_pass
                .clone()
                .unwrap_or_else(|| "android".to_string()),
            args.key_alias
                .clone()
                .unwrap_or_else(|| "androiddebugkey".to_string()),
            args.key_pass
                .clone()
                .unwrap_or_else(|| "android".to_string()),
        ));
    }

    let cache_dir = std::env::var_os("XDG_CACHE_HOME")
        .map(PathBuf::from)
        .or_else(|| home_dir().map(|h| h.join(".cache")))
        .unwrap_or_else(|| PathBuf::from("/tmp"))
        .join("unbound/android");
    fs::create_dir_all(&cache_dir)?;
    let ks = cache_dir.join("debug.keystore");
    if !ks.is_file() {
        let mut kt = Command::new(&toolchain.keytool);
        kt.args([
            "-genkeypair",
            "-v",
            "-keystore",
            &ks.to_string_lossy(),
            "-storepass",
            "android",
            "-alias",
            "androiddebugkey",
            "-keypass",
            "android",
            "-keyalg",
            "RSA",
            "-keysize",
            "2048",
            "-validity",
            "10000",
            "-dname",
            "CN=Android Debug,O=Android,C=US",
        ]);
        apply_java_home(&mut kt, toolchain);
        run_checked(&mut kt, "keytool -genkeypair")?;
    }
    Ok((
        ks,
        "android".to_string(),
        "androiddebugkey".to_string(),
        "android".to_string(),
    ))
}

fn sign_and_verify_apk(
    toolchain: &AndroidToolchain,
    aligned_apk: &Path,
    out_apk: &Path,
    keystore: &Path,
    ks_pass: &str,
    key_alias: &str,
    key_pass: &str,
) -> Result<()> {
    let mut sign = Command::new(&toolchain.apksigner);
    sign.args(["sign", "--ks"])
        .arg(keystore)
        .args([
            "--ks-pass",
            &format!("pass:{ks_pass}"),
            "--ks-key-alias",
            key_alias,
            "--key-pass",
            &format!("pass:{key_pass}"),
            "--out",
        ])
        .arg(out_apk)
        .arg(aligned_apk);
    apply_java_home(&mut sign, toolchain);
    run_checked(&mut sign, "apksigner sign")?;

    let mut verify = Command::new(&toolchain.apksigner);
    verify.arg("verify").arg(out_apk);
    apply_java_home(&mut verify, toolchain);
    run_checked(&mut verify, "apksigner verify")?;
    Ok(())
}

fn copy_dir_recursive(src: &Path, dst: &Path) -> Result<()> {
    if !src.is_dir() {
        return Ok(());
    }
    for entry in WalkDir::new(src).into_iter().filter_map(|e| e.ok()) {
        let rel = entry.path().strip_prefix(src)?;
        let target = dst.join(rel);
        if entry.file_type().is_dir() {
            fs::create_dir_all(&target)?;
        } else {
            if let Some(parent) = target.parent() {
                fs::create_dir_all(parent)?;
            }
            fs::copy(entry.path(), &target)?;
        }
    }
    Ok(())
}

fn apply_java_home(cmd: &mut Command, toolchain: &AndroidToolchain) {
    if let Some(home) = &toolchain.java_home {
        cmd.env("JAVA_HOME", home);
    }
}

fn run_checked(cmd: &mut Command, label: &str) -> Result<()> {
    let output = cmd
        .output()
        .with_context(|| format!("failed to invoke {label}"))?;
    if !output.status.success() {
        let stdout = String::from_utf8_lossy(&output.stdout);
        let stderr = String::from_utf8_lossy(&output.stderr);
        bail!(
            "{label} failed (exit {:?}):\n{stdout}{stderr}",
            output.status.code()
        );
    }
    Ok(())
}

fn print_size_report(
    artifact_path: &Path,
    native_raw_sizes: &BTreeMap<String, u64>,
    elapsed: std::time::Duration,
    is_aab: bool,
) -> Result<()> {
    let kind = if is_aab { "AAB" } else { "APK" };
    let total_bytes = fs::metadata(artifact_path)?.len();
    let file = File::open(artifact_path)?;
    let mut zip = ZipArchive::new(file)?;
    let mut dex_compressed = 0u64;
    let mut dex_raw = 0u64;
    let mut unbound_so_compressed = 0u64;
    let mut coreclr_so_compressed = 0u64;
    let mut coreclr_so_raw = 0u64;
    let mut plugin_so_compressed = 0u64;
    let mut plugin_so_raw = 0u64;
    let mut bcl_compressed = 0u64;
    let mut bcl_raw = 0u64;
    let mut ue_compressed = 0u64;
    let mut ue_raw = 0u64;
    let mut facades_compressed = 0u64;
    let mut facades_raw = 0u64;
    let mut game_compressed = 0u64;
    let mut game_raw = 0u64;
    let mut assets_compressed = 0u64;
    let mut assets_raw = 0u64;

    for i in 0..zip.len() {
        let entry = zip.by_index(i)?;
        let name = entry.name()?;
        let norm = name.strip_prefix("base/").unwrap_or(&name);
        if norm.ends_with(".dex") {
            dex_compressed += entry.compressed_size();
            dex_raw += entry.size();
        } else if norm.starts_with("lib/") {
            let fname = Path::new(norm)
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("");
            if fname == "libunbound.so" {
                unbound_so_compressed += entry.compressed_size();
            } else if fname == "libcoreclr.so"
                || fname == "libclrjit.so"
                || fname.starts_with("libSystem.")
            {
                coreclr_so_compressed += entry.compressed_size();
                coreclr_so_raw += entry.size();
            } else {
                plugin_so_compressed += entry.compressed_size();
                plugin_so_raw += entry.size();
            }
        } else if norm.starts_with("assets/unbound/managed/") {
            let fname = Path::new(norm)
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("");
            if fname == "UnityEngine.CoreModule.dll" || fname == "Unbound.AndroidHost.dll" {
                ue_compressed += entry.compressed_size();
                ue_raw += entry.size();
            } else {
                bcl_compressed += entry.compressed_size();
                bcl_raw += entry.size();
            }
        } else if norm.starts_with("assets/unbound/facades/") {
            facades_compressed += entry.compressed_size();
            facades_raw += entry.size();
        } else if norm.starts_with("assets/unbound/game/") {
            game_compressed += entry.compressed_size();
            game_raw += entry.size();
        } else if norm.starts_with("assets/") {
            assets_compressed += entry.compressed_size();
            assets_raw += entry.size();
        }
    }

    println!(
        "\nBuilt Android {kind} in {:.2?}: {}",
        elapsed,
        artifact_path.display()
    );
    println!(
        "  Total {kind} size:         {:>10} bytes ({:.2} MB)",
        total_bytes,
        total_bytes as f64 / 1_048_576.0
    );
    for (abi, raw) in native_raw_sizes {
        println!(
            "  lib/{abi}/libunbound.so:   {:>10} bytes compressed ({:.2} MB raw)",
            unbound_so_compressed,
            *raw as f64 / 1_048_576.0
        );
    }
    println!(
        "  CoreCLR runtime .so:       {:>10} bytes compressed ({:.2} MB raw)",
        coreclr_so_compressed,
        coreclr_so_raw as f64 / 1_048_576.0
    );
    if plugin_so_raw > 0 {
        println!(
            "  Native plugin .so:         {:>10} bytes compressed ({} bytes raw)",
            plugin_so_compressed, plugin_so_raw
        );
    }
    println!(
        "  Trimmed .NET 10 BCL:       {:>10} bytes compressed ({:.2} MB raw)",
        bcl_compressed,
        bcl_raw as f64 / 1_048_576.0
    );
    println!(
        "  UnityEngine + AndroidHost: {:>10} bytes compressed ({:.2} MB raw)",
        ue_compressed,
        ue_raw as f64 / 1_048_576.0
    );
    println!(
        "  UnityEngine facades:       {:>10} bytes compressed ({} bytes raw)",
        facades_compressed, facades_raw
    );
    println!(
        "  Game assemblies:           {:>10} bytes compressed ({} bytes raw)",
        game_compressed, game_raw
    );
    println!(
        "  Packed scenes & assets:    {:>10} bytes compressed ({} bytes raw)",
        assets_compressed, assets_raw
    );
    println!(
        "  classes.dex:               {:>10} bytes compressed ({} bytes raw)",
        dex_compressed, dex_raw
    );
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn package_name_sanitizes_invalid_segments() {
        assert_eq!(
            resolve_package_name(None, None, "My Company!", "123 Game"),
            "com.mycompany.p123game"
        );
        assert_eq!(
            resolve_package_name(Some("com.Studio.App"), None, "X", "Y"),
            "com.studio.app"
        );
    }

    #[test]
    fn abi_parsing_maps_expected_triples() {
        let arm64 = AndroidAbi::parse("arm64-v8a").unwrap();
        assert_eq!(arm64.rust_triple(), "aarch64-linux-android");
        assert_eq!(arm64.clang_prefix(), "aarch64-linux-android");
        let x64 = AndroidAbi::parse("x86_64").unwrap();
        assert_eq!(x64.rust_triple(), "x86_64-linux-android");
    }

    #[test]
    fn camera_clear_color_extracted_from_scene_yaml() {
        let yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!20 &10\nCamera:\n  m_BackGroundColor: {r: 0.25, g: 0.5, b: 0.75, a: 1}\n";
        let color = extract_camera_clear_color(yaml).unwrap();
        assert_eq!(color, [0.25, 0.5, 0.75, 1.0]);
    }

    #[test]
    fn packed_asset_kind_classifies_prefabs_textures_and_unknown_assets() {
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Resources/Panel.prefab")),
            "prefab"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Scenes/Main.unity")),
            "scene"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Art/Icon.png")),
            "texture"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Data/Config.asset")),
            "yaml"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Data/Notes.txt")),
            "text"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Shaders/UI.shader")),
            "shader"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Certs/ca.crt")),
            "unknown"
        );
    }

    #[test]
    fn excluded_player_assemblies_filter_editor_and_test_runner() {
        assert!(is_excluded_player_assembly("nunit.framework.dll"));
        assert!(is_excluded_player_assembly("UnityEngine.TestRunner"));
        assert!(is_excluded_player_assembly("UnityEditor.TestRunner.dll"));
        assert!(is_excluded_player_assembly("MyPlugin.Editor.dll"));
        assert!(!is_excluded_player_assembly("Assembly-CSharp"));
        assert!(!is_excluded_player_assembly("Unity.TextMeshPro.dll"));
    }

    #[test]
    fn stage_addressables_copies_bundles_skipping_meta() {
        let dir =
            std::env::temp_dir().join(format!("unbound_android_aa_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let aa_android = dir.join("Library/com.unity.addressables/aa/Android");
        fs::create_dir_all(&aa_android).unwrap();
        fs::write(aa_android.join("group_all.bundle"), b"bundle-bytes").unwrap();
        fs::write(aa_android.join("group_all.bundle.meta"), b"meta").unwrap();
        fs::write(
            dir.join("Library/com.unity.addressables/aa/settings.json"),
            b"{}",
        )
        .unwrap();

        let assets_stage = dir.join("stage/assets");
        let unbound_assets = dir.join("stage/assets/unbound");
        let mut packed_assets = Vec::new();
        let count = stage_addressables(
            &dir,
            &dir.join("Library/Unbound"),
            &unbound_assets,
            &mut packed_assets,
        )
        .unwrap();
        assert_eq!(count, 2);
        assert!(!assets_stage.join("aa").exists());
        assert!(
            unbound_assets
                .join("assets/Assets/StreamingAssets/aa/Android/group_all.bundle")
                .is_file()
        );
        assert!(
            !unbound_assets
                .join("assets/Assets/StreamingAssets/aa/Android/group_all.bundle.meta")
                .exists()
        );
        assert!(
            unbound_assets
                .join("assets/Assets/StreamingAssets/aa/settings.json")
                .is_file()
        );
        assert!(packed_assets.contains(&"assets/Assets/StreamingAssets/aa/settings.json".into()));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn stage_additional_android_streaming_assets_writes_only_under_streaming_assets() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_android_extra_sa_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let src = dir.join("aa_src");
        fs::create_dir_all(&src).unwrap();
        fs::write(src.join("catalog.json"), b"{}").unwrap();
        fs::write(src.join("bundle.bundle"), b"bundle-bytes").unwrap();

        let assets_stage = dir.join("stage/assets");
        let unbound_assets = assets_stage.join("unbound");
        let mut packed_assets = Vec::new();
        let entries = vec![crate::build_callbacks::AdditionalStreamingAsset {
            source_path: src,
            target_relative_path: "aa".into(),
        }];
        let count = stage_additional_android_streaming_assets(
            &entries,
            &unbound_assets,
            &mut packed_assets,
        )
        .unwrap();
        assert_eq!(count, 2);
        assert!(!assets_stage.join("aa").exists());
        assert!(
            unbound_assets
                .join("assets/Assets/StreamingAssets/aa/catalog.json")
                .is_file()
        );
        assert!(
            unbound_assets
                .join("assets/Assets/StreamingAssets/aa/bundle.bundle")
                .is_file()
        );
        assert!(packed_assets.contains(&"assets/Assets/StreamingAssets/aa/catalog.json".into()));
        assert!(packed_assets.contains(&"assets/Assets/StreamingAssets/aa/bundle.bundle".into()));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn texture_meta_uncompressed_reads_real_unity_platform_settings() {
        let dir =
            std::env::temp_dir().join(format!("unbound_android_tex_meta_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let p_default_uncompressed = dir.join("a.png");
        fs::write(
            format!("{}.meta", p_default_uncompressed.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000001\nTextureImporter:\n  serializedVersion: 12\n  platformSettings:\n  - serializedVersion: 3\n    buildTarget: DefaultTexturePlatform\n    textureCompression: 0\n",
        )
        .unwrap();
        assert!(texture_meta_compression_flags(&p_default_uncompressed).0);

        let p_android_rgba32 = dir.join("b.png");
        fs::write(
            format!("{}.meta", p_android_rgba32.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000002\nTextureImporter:\n  serializedVersion: 12\n  platformSettings:\n  - serializedVersion: 3\n    buildTarget: DefaultTexturePlatform\n    textureCompression: 1\n  - serializedVersion: 3\n    buildTarget: Android\n    overridden: 1\n    textureFormat: 4\n    textureCompression: 1\n",
        )
        .unwrap();
        assert!(texture_meta_compression_flags(&p_android_rgba32).0);

        let p_android_compressed = dir.join("c.png");
        fs::write(
            format!("{}.meta", p_android_compressed.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000003\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n  platformSettings:\n  - serializedVersion: 3\n    buildTarget: DefaultTexturePlatform\n    maxTextureSize: 2048\n    textureCompression: 1\n  - serializedVersion: 3\n    buildTarget: Android\n    overridden: 1\n    maxTextureSize: 512\n    textureFormat: 47\n    textureCompression: 1\n",
        )
        .unwrap();
        let (uncompressed, _dilate, max_size) =
            texture_meta_compression_flags(&p_android_compressed);
        assert!(!uncompressed);
        assert_eq!(max_size, Some(512));

        // Sprite textures keep original dimensions (max_size = None) so baked sprite pixel rects
        // remain valid.
        let p_android_sprite = dir.join("sprite.png");
        fs::write(
            format!("{}.meta", p_android_sprite.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000004\nTextureImporter:\n  serializedVersion: 12\n  textureType: 8\n  alphaIsTransparency: 1\n  platformSettings:\n  - serializedVersion: 3\n    buildTarget: Android\n    overridden: 1\n    maxTextureSize: 512\n    textureCompression: 1\n",
        )
        .unwrap();
        let (sprite_uncompressed, sprite_dilate, sprite_max_size) =
            texture_meta_compression_flags(&p_android_sprite);
        assert!(!sprite_uncompressed);
        assert!(sprite_dilate);
        assert_eq!(sprite_max_size, None);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn compress_android_textures_handles_headerless_tga_and_downscales_non_sprite() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_android_tga_compress_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let settings = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&packages).unwrap();
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();

        // Build an uncompressed 64x64 32-bit BGRA TGA (headerless, no magic bytes) with a
        // solid bright-red left half and transparent-black right half.
        let (w, h) = (64u16, 64u16);
        let mut tga = vec![0u8; 18 + (w as usize) * (h as usize) * 4];
        tga[2] = 2; // uncompressed true-color
        tga[12..14].copy_from_slice(&w.to_le_bytes());
        tga[14..16].copy_from_slice(&h.to_le_bytes());
        tga[16] = 32; // 32 bpp BGRA
        tga[17] = 0x28; // top-left origin, 8 alpha bits
        for y in 0..h as usize {
            for x in 0..w as usize {
                let off = 18 + (y * w as usize + x) * 4;
                if x < 32 {
                    tga[off] = 0; // B
                    tga[off + 1] = 0; // G
                    tga[off + 2] = 255; // R
                    tga[off + 3] = 255; // A
                }
            }
        }
        let tga_path = assets.join("Hero.tga");
        fs::write(&tga_path, &tga).unwrap();
        fs::write(
            format!("{}.meta", tga_path.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000009\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n  alphaIsTransparency: 1\n  platformSettings:\n  - serializedVersion: 3\n    buildTarget: Android\n    overridden: 1\n    maxTextureSize: 32\n    textureCompression: 1\n",
        )
        .unwrap();

        let project = Project::open(&dir).unwrap();
        let unbound_assets = dir.join("stage/assets/unbound");
        let staged_tga = unbound_assets.join("assets/Assets/Hero.tga");
        fs::create_dir_all(staged_tga.parent().unwrap()).unwrap();
        fs::copy(&tga_path, &staged_tga).unwrap();

        let mut packed_assets = vec!["assets/Assets/Hero.tga".to_string()];
        let mut asset_index = vec![PackedAssetEntry {
            guid: "00000000000000000000000000000009".to_string(),
            unity_path: "Assets/Hero.tga".to_string(),
            pack_path: "assets/Assets/Hero.tga".to_string(),
            kind: "texture".to_string(),
            main_file_id: 0,
            main_name: None,
            shader_name: None,
            texture: None,
        }];

        compress_android_textures(
            &project,
            &unbound_assets,
            &mut packed_assets,
            &mut asset_index,
            AndroidTextureCompression::Astc4x4,
        )
        .unwrap();

        assert_eq!(asset_index[0].pack_path, "assets/Assets/Hero.tga.utex");
        assert_eq!(packed_assets, vec!["assets/Assets/Hero.tga.utex"]);
        let utex_bytes = fs::read(unbound_assets.join("assets/Assets/Hero.tga.utex")).unwrap();
        let parsed = unbound_bundle::utex::decode(&utex_bytes).unwrap();
        assert_eq!((parsed.width, parsed.height), (32, 32));
        assert_eq!(parsed.format, unbound_bundle::utex::UtexFormat::Astc4x4);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn compress_android_textures_decodes_psd_and_exr_including_small_and_uncompressed() {
        fn build_rgba_psd(w: u32, h: u32, rgba_top_down: &[u8]) -> Vec<u8> {
            let mut psd = Vec::new();
            psd.extend_from_slice(b"8BPS");
            psd.extend_from_slice(&1u16.to_be_bytes()); // version 1
            psd.extend_from_slice(&[0u8; 6]); // reserved
            psd.extend_from_slice(&4u16.to_be_bytes()); // 4 channels (RGBA)
            psd.extend_from_slice(&h.to_be_bytes());
            psd.extend_from_slice(&w.to_be_bytes());
            psd.extend_from_slice(&8u16.to_be_bytes()); // 8-bit depth
            psd.extend_from_slice(&3u16.to_be_bytes()); // RGB mode
            psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data len
            psd.extend_from_slice(&0u32.to_be_bytes()); // image resources len
            psd.extend_from_slice(&0u32.to_be_bytes()); // layer/mask info len
            psd.extend_from_slice(&0u16.to_be_bytes()); // raw (uncompressed) image data
            for ch in 0..4 {
                for px in rgba_top_down.chunks_exact(4) {
                    psd.push(px[ch]);
                }
            }
            psd
        }

        let dir = std::env::temp_dir().join(format!(
            "unbound_android_psd_exr_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let settings = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&packages).unwrap();
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();

        // 1) 32x32 RGBA PSD (eligible for ETC2 block compression).
        let mut big_pixels = vec![0u8; 32 * 32 * 4];
        for px in big_pixels.chunks_exact_mut(4) {
            px.copy_from_slice(&[30, 144, 255, 180]);
        }
        let big_psd = assets.join("Gradient.psd");
        fs::write(&big_psd, build_rgba_psd(32, 32, &big_pixels)).unwrap();
        fs::write(
            format!("{}.meta", big_psd.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000011\nTextureImporter:\n  serializedVersion: 12\n  textureType: 8\n  alphaIsTransparency: 1\n",
        )
        .unwrap();

        // 2) 16x4 ramp PSD (height < 16 -> must still be decoded to UtexFormat::Rgba8).
        let mut ramp_pixels = vec![0u8; 16 * 4 * 4];
        for px in ramp_pixels.chunks_exact_mut(4) {
            px.copy_from_slice(&[200, 100, 50, 255]);
        }
        let ramp_psd = assets.join("Ramp.psd");
        fs::write(&ramp_psd, build_rgba_psd(16, 4, &ramp_pixels)).unwrap();
        fs::write(
            format!("{}.meta", ramp_psd.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000012\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n",
        )
        .unwrap();

        // 3) 16x16 opaque HDR EXR (must preserve HDR radiance > 1.0 as UtexFormat::Rgba16F).
        let exr_pixels: Vec<f32> = [3.5f32, 0.25, 2.25, 1.0].repeat(16 * 16);
        let exr_bytes =
            unbound_assets::image_io::encode_rgba_f32(16, 16, &exr_pixels, false).unwrap();
        let exr_path = assets.join("Probe.exr");
        fs::write(&exr_path, &exr_bytes).unwrap();
        fs::write(
            format!("{}.meta", exr_path.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000013\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n",
        )
        .unwrap();

        let project = Project::open(&dir).unwrap();
        let unbound_assets = dir.join("stage/assets/unbound");
        for name in ["Gradient.psd", "Ramp.psd", "Probe.exr"] {
            let dst = unbound_assets.join("assets/Assets").join(name);
            fs::create_dir_all(dst.parent().unwrap()).unwrap();
            fs::copy(assets.join(name), &dst).unwrap();
        }

        let mut packed_assets = vec![
            "assets/Assets/Gradient.psd".to_string(),
            "assets/Assets/Ramp.psd".to_string(),
            "assets/Assets/Probe.exr".to_string(),
        ];
        let mut asset_index = vec![
            PackedAssetEntry {
                guid: "00000000000000000000000000000011".to_string(),
                unity_path: "Assets/Gradient.psd".to_string(),
                pack_path: "assets/Assets/Gradient.psd".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: None,
            },
            PackedAssetEntry {
                guid: "00000000000000000000000000000012".to_string(),
                unity_path: "Assets/Ramp.psd".to_string(),
                pack_path: "assets/Assets/Ramp.psd".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: None,
            },
            PackedAssetEntry {
                guid: "00000000000000000000000000000013".to_string(),
                unity_path: "Assets/Probe.exr".to_string(),
                pack_path: "assets/Assets/Probe.exr".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: None,
            },
        ];

        compress_android_textures(
            &project,
            &unbound_assets,
            &mut packed_assets,
            &mut asset_index,
            AndroidTextureCompression::Etc2,
        )
        .unwrap();

        assert_eq!(asset_index[0].pack_path, "assets/Assets/Gradient.psd.utex");
        assert_eq!(asset_index[1].pack_path, "assets/Assets/Ramp.psd.utex");
        assert_eq!(asset_index[2].pack_path, "assets/Assets/Probe.exr.utex");

        let g = unbound_bundle::utex::decode(
            &fs::read(unbound_assets.join("assets/Assets/Gradient.psd.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!((g.width, g.height), (32, 32));
        assert_eq!(g.format, unbound_bundle::utex::UtexFormat::Etc2Rgba8);

        let r = unbound_bundle::utex::decode(
            &fs::read(unbound_assets.join("assets/Assets/Ramp.psd.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!((r.width, r.height), (16, 4));
        assert_eq!(r.format, unbound_bundle::utex::UtexFormat::Rgba8);
        assert_eq!(&r.blocks()[0..4], &[200, 100, 50, 255]);

        let e = unbound_bundle::utex::decode(
            &fs::read(unbound_assets.join("assets/Assets/Probe.exr.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!((e.width, e.height), (16, 16));
        assert_eq!(e.format, unbound_bundle::utex::UtexFormat::Rgba16F);
        assert!(!e.srgb);
        let e_hdr =
            unbound_bundle::utex::decode_to_rgba32f(e.format, e.width, e.height, e.blocks())
                .unwrap();
        let er = f32::from_le_bytes(e_hdr[0..4].try_into().unwrap());
        let eb = f32::from_le_bytes(e_hdr[8..12].try_into().unwrap());
        assert!((er - 3.5).abs() < 1e-2, "EXR HDR red={er} should stay ~3.5");
        assert!(
            (eb - 2.25).abs() < 1e-2,
            "EXR HDR blue={eb} should stay ~2.25"
        );

        // Control: AndroidTextureCompression::None still host-decodes PSD (including misnamed
        // .png with 8BPS magic) and EXR (preserving unclamped HDR Rgba16F).
        let misnamed_psd = assets.join("Misnamed.png");
        fs::write(&misnamed_psd, build_rgba_psd(16, 4, &ramp_pixels)).unwrap();
        let exr_alpha_pixels: Vec<f32> = [2.5f32, 0.25, 4.75, 0.5].repeat(8 * 8);
        let exr_alpha_bytes =
            unbound_assets::image_io::encode_rgba_f32(8, 8, &exr_alpha_pixels, false).unwrap();
        let exr_srgb = assets.join("ProbeSrgb.exr");
        let exr_linear = assets.join("ProbeLinear.exr");
        fs::write(&exr_srgb, &exr_alpha_bytes).unwrap();
        fs::write(&exr_linear, &exr_alpha_bytes).unwrap();

        let stage_none = dir.join("stage-none/assets/unbound");
        for (src, name) in [
            (&big_psd, "Gradient.psd"),
            (&misnamed_psd, "Misnamed.png"),
            (&exr_srgb, "ProbeSrgb.exr"),
            (&exr_linear, "ProbeLinear.exr"),
        ] {
            let dst = stage_none.join("assets/Assets").join(name);
            fs::create_dir_all(dst.parent().unwrap()).unwrap();
            fs::copy(src, &dst).unwrap();
        }
        let mut packed_none = vec![
            "assets/Assets/Gradient.psd".to_string(),
            "assets/Assets/Misnamed.png".to_string(),
            "assets/Assets/ProbeSrgb.exr".to_string(),
            "assets/Assets/ProbeLinear.exr".to_string(),
        ];
        let mut index_none = vec![
            PackedAssetEntry {
                guid: "00000000000000000000000000000011".to_string(),
                unity_path: "Assets/Gradient.psd".to_string(),
                pack_path: "assets/Assets/Gradient.psd".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: None,
            },
            PackedAssetEntry {
                guid: "00000000000000000000000000000014".to_string(),
                unity_path: "Assets/Misnamed.png".to_string(),
                pack_path: "assets/Assets/Misnamed.png".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: None,
            },
            PackedAssetEntry {
                guid: "00000000000000000000000000000015".to_string(),
                unity_path: "Assets/ProbeSrgb.exr".to_string(),
                pack_path: "assets/Assets/ProbeSrgb.exr".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: Some(PackedTextureMeta {
                    srgb: true,
                    filter_mode: 1,
                    wrap_u: 0,
                    wrap_v: 0,
                    wrap_w: 0,
                    aniso_level: 1,
                    readable: false,
                    alpha_is_transparency: false,
                    is_cubemap: false,
                    usage_mode: 0,
                    ignore_mipmap_limit: false,
                    sprites: Vec::new(),
                }),
            },
            PackedAssetEntry {
                guid: "00000000000000000000000000000016".to_string(),
                unity_path: "Assets/ProbeLinear.exr".to_string(),
                pack_path: "assets/Assets/ProbeLinear.exr".to_string(),
                kind: "texture".to_string(),
                main_file_id: 0,
                main_name: None,
                shader_name: None,
                texture: Some(PackedTextureMeta {
                    srgb: false,
                    filter_mode: 1,
                    wrap_u: 0,
                    wrap_v: 0,
                    wrap_w: 0,
                    aniso_level: 1,
                    readable: false,
                    alpha_is_transparency: false,
                    is_cubemap: false,
                    usage_mode: 0,
                    ignore_mipmap_limit: false,
                    sprites: Vec::new(),
                }),
            },
        ];
        compress_android_textures(
            &project,
            &stage_none,
            &mut packed_none,
            &mut index_none,
            AndroidTextureCompression::None,
        )
        .unwrap();
        assert_eq!(index_none[0].pack_path, "assets/Assets/Gradient.psd.utex");
        let g_none = unbound_bundle::utex::decode(
            &fs::read(stage_none.join("assets/Assets/Gradient.psd.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(g_none.format, unbound_bundle::utex::UtexFormat::Rgba8);

        assert_eq!(index_none[1].pack_path, "assets/Assets/Misnamed.png.utex");
        let m_none = unbound_bundle::utex::decode(
            &fs::read(stage_none.join("assets/Assets/Misnamed.png.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(m_none.format, unbound_bundle::utex::UtexFormat::Rgba8);
        assert_eq!(&m_none.blocks()[0..4], &[200, 100, 50, 255]);

        // HDR EXR preserves unclamped float16 radiance (> 1.0) and stays linear (srgb == false).
        assert_eq!(index_none[2].pack_path, "assets/Assets/ProbeSrgb.exr.utex");
        let s_none = unbound_bundle::utex::decode(
            &fs::read(stage_none.join("assets/Assets/ProbeSrgb.exr.utex")).unwrap(),
        )
        .unwrap();
        assert!(!s_none.srgb);
        assert_eq!(s_none.format, unbound_bundle::utex::UtexFormat::Rgba16F);
        let s_hdr = unbound_bundle::utex::decode_to_rgba32f(
            s_none.format,
            s_none.width,
            s_none.height,
            s_none.blocks(),
        )
        .unwrap();
        assert!((f32::from_le_bytes(s_hdr[0..4].try_into().unwrap()) - 2.5).abs() < 1e-2);
        assert!((f32::from_le_bytes(s_hdr[8..12].try_into().unwrap()) - 4.75).abs() < 1e-2);

        assert_eq!(
            index_none[3].pack_path,
            "assets/Assets/ProbeLinear.exr.utex"
        );
        let l_none = unbound_bundle::utex::decode(
            &fs::read(stage_none.join("assets/Assets/ProbeLinear.exr.utex")).unwrap(),
        )
        .unwrap();
        assert!(!l_none.srgb);
        assert_eq!(l_none.format, unbound_bundle::utex::UtexFormat::Rgba16F);
        let l_hdr = unbound_bundle::utex::decode_to_rgba32f(
            l_none.format,
            l_none.width,
            l_none.height,
            l_none.blocks(),
        )
        .unwrap();
        assert!((f32::from_le_bytes(l_hdr[0..4].try_into().unwrap()) - 2.5).abs() < 1e-2);
        assert!((f32::from_le_bytes(l_hdr[12..16].try_into().unwrap()) - 0.5).abs() < 1e-2);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn android_physx_sources_and_fingerprint_are_deterministic_and_exclude_windows() {
        let root = find_workspace_root().unwrap();
        let sources = gather_android_physx_sources(&root).unwrap();
        assert!(
            !sources.physx_sources.is_empty(),
            "expected PhysX C++ sources"
        );
        assert!(
            !sources.nvcloth_sources.is_empty(),
            "expected NvCloth C++ sources"
        );
        assert!(
            !sources.mbedtls_sources.is_empty(),
            "expected Mbed TLS C sources"
        );
        assert!(
            !sources.tess_sources.is_empty(),
            "expected libtess2 C sources"
        );
        assert!(
            sources
                .physx_sources
                .iter()
                .all(|p| !p.components().any(|c| c.as_os_str() == "windows")),
            "Windows-only PhysX files must be excluded from Android builds"
        );
        assert!(sources.physx_shim.is_file());
        assert!(sources.cloth_shim.is_file());
        assert!(sources.tls_shim.is_file());

        let fp1 = compute_android_physx_fingerprint(
            &root,
            &sources,
            AndroidAbi::Arm64V8a,
            24,
            "clang-28",
        )
        .unwrap();
        let fp2 = compute_android_physx_fingerprint(
            &root,
            &sources,
            AndroidAbi::Arm64V8a,
            24,
            "clang-28",
        )
        .unwrap();
        let fp_x64 =
            compute_android_physx_fingerprint(&root, &sources, AndroidAbi::X86_64, 24, "clang-28")
                .unwrap();
        let fp_api = compute_android_physx_fingerprint(
            &root,
            &sources,
            AndroidAbi::Arm64V8a,
            28,
            "clang-28",
        )
        .unwrap();
        assert_eq!(fp1, fp2);
        assert_ne!(fp1, fp_x64);
        assert_ne!(fp1, fp_api);
    }

    #[test]
    fn android_physx_fingerprint_uses_relative_paths_not_basenames() {
        let base =
            std::env::temp_dir().join(format!("unbound-android-fp-relpath-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);

        // Place mbedtls outside every checkout root, lexicographically between `a_checkout` and
        // `z_checkout`, to exercise both `strip_prefix(&sources.mbedtls_root)` and checkout-order
        // independence when headers from both trees are combined and sorted.
        let shared_mbed_dir = base.join("m_external_mbedtls");
        fs::create_dir_all(shared_mbed_dir.join("include")).unwrap();
        let shared_mbed_src = shared_mbed_dir.join("aes.c");
        let shared_mbed_hdr = shared_mbed_dir.join("include/ssl.h");
        fs::write(&shared_mbed_src, b"int aes(void) { return 0; }\n").unwrap();
        fs::write(&shared_mbed_hdr, b"#define MBED_SSL 1\n").unwrap();

        let make_tree = |root: &Path, header_subdir: &str| -> AndroidPhysxSources {
            let shim_dir = root.join("native");
            let hdr_dir = shim_dir.join(header_subdir);
            fs::create_dir_all(&hdr_dir).unwrap();
            let hdr = hdr_dir.join("common.h");
            let physx_shim = shim_dir.join("unbound_physx.cpp");
            let cloth_shim = shim_dir.join("unbound_cloth.cpp");
            let tls_shim = shim_dir.join("unbound_tls.c");
            fs::write(&hdr, b"#define VAL 1\n").unwrap();
            fs::write(&physx_shim, b"").unwrap();
            fs::write(&cloth_shim, b"").unwrap();
            fs::write(&tls_shim, b"").unwrap();
            let mut headers = vec![hdr, shared_mbed_hdr.clone()];
            // Mimic gather_android_physx_sources sorting raw absolute paths before fingerprinting.
            headers.sort();
            AndroidPhysxSources {
                physx_includes: vec![],
                physx_sources: vec![],
                nvcloth_includes: vec![],
                nvcloth_sources: vec![],
                mbedtls_root: shared_mbed_dir.clone(),
                mbedtls_includes: vec![],
                mbedtls_sources: vec![shared_mbed_src.clone()],
                tess_includes: vec![],
                tess_sources: vec![],
                headers,
                physx_shim,
                cloth_shim,
                tls_shim,
            }
        };

        let root_a = base.join("a_checkout");
        let root_b = base.join("z_checkout");
        let src_a = make_tree(&root_a, "sub_one");
        let src_b_same = make_tree(&root_b, "sub_one");
        // Verify raw header sort orders actually differ between root_a and root_b.
        assert_ne!(
            src_a.headers[0].file_name(),
            src_b_same.headers[0].file_name(),
            "test setup must place mbedtls lexicographically between root_a and root_b"
        );
        let fp_a =
            compute_android_physx_fingerprint(&root_a, &src_a, AndroidAbi::Arm64V8a, 24, "clang")
                .unwrap();
        let fp_b_same = compute_android_physx_fingerprint(
            &root_b,
            &src_b_same,
            AndroidAbi::Arm64V8a,
            24,
            "clang",
        )
        .unwrap();
        assert_eq!(
            fp_a, fp_b_same,
            "identical relative layouts in different checkouts must share one fingerprint"
        );

        let root_c = base.join("c_checkout");
        let src_c_moved = make_tree(&root_c, "sub_two");
        let fp_c_moved = compute_android_physx_fingerprint(
            &root_c,
            &src_c_moved,
            AndroidAbi::Arm64V8a,
            24,
            "clang",
        )
        .unwrap();
        assert_ne!(
            fp_a, fp_c_moved,
            "moving a header to a different subdirectory with the same basename must change the fingerprint"
        );

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn bake_android_yaml_documents_bakes_scenes_and_assets_and_preserves_lighting_and_streaming() {
        let dir =
            std::env::temp_dir().join(format!("unbound_android_bake_udoc_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("Assets")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        fs::create_dir_all(dir.join("Packages")).unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(dir.join("Packages/manifest.json"), r#"{"dependencies":{}}"#).unwrap();
        let project = Project::open(&dir).unwrap();

        let unbound_assets = dir.join("stage/assets/unbound");
        fs::create_dir_all(unbound_assets.join("scenes")).unwrap();
        fs::create_dir_all(unbound_assets.join("assets/Assets/Data")).unwrap();
        fs::create_dir_all(unbound_assets.join("assets/Assets/StreamingAssets")).unwrap();

        let scene_yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: Root\n";
        let asset_yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Config\n";
        let lighting_yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1120 &11200000\nLightingDataAsset:\n  m_Name: LightingData\n";
        fs::write(unbound_assets.join("scenes/0.unity"), scene_yaml).unwrap();
        fs::write(
            unbound_assets.join("assets/Assets/Data/Config.asset"),
            asset_yaml,
        )
        .unwrap();
        fs::write(
            unbound_assets.join("assets/Assets/Data/LightingData.asset"),
            lighting_yaml,
        )
        .unwrap();
        fs::write(
            unbound_assets.join("assets/Assets/StreamingAssets/Raw.asset"),
            asset_yaml,
        )
        .unwrap();

        let mut packed_scenes = vec![PackedScene {
            build_index: 0,
            unity_path: "Assets/Scenes/Main.unity".into(),
            pack_path: "scenes/0.unity".into(),
        }];
        let mut packed_assets = vec![
            "assets/Assets/Data/Config.asset".into(),
            "assets/Assets/Data/LightingData.asset".into(),
            "assets/Assets/StreamingAssets/Raw.asset".into(),
        ];
        let mut asset_index = vec![
            PackedAssetEntry {
                guid: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa".into(),
                unity_path: "Assets/Data/Config.asset".into(),
                pack_path: "assets/Assets/Data/Config.asset".into(),
                kind: "yaml".into(),
                main_file_id: 11400000,
                main_name: None,
                shader_name: None,
                texture: None,
            },
            PackedAssetEntry {
                guid: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".into(),
                unity_path: "Assets/Data/LightingData.asset".into(),
                pack_path: "assets/Assets/Data/LightingData.asset".into(),
                kind: "yaml".into(),
                main_file_id: 11200000,
                main_name: None,
                shader_name: None,
                texture: None,
            },
            PackedAssetEntry {
                guid: "cccccccccccccccccccccccccccccccc".into(),
                unity_path: "Assets/StreamingAssets/Raw.asset".into(),
                pack_path: "assets/Assets/StreamingAssets/Raw.asset".into(),
                kind: "yaml".into(),
                main_file_id: 11400000,
                main_name: None,
                shader_name: None,
                texture: None,
            },
        ];

        let asset_db = project.asset_db();
        bake_android_yaml_documents(
            &project,
            &asset_db,
            &unbound_assets,
            &mut packed_scenes,
            &mut packed_assets,
            &mut asset_index,
        )
        .unwrap();

        assert_eq!(packed_scenes[0].pack_path, "scenes/0.unity.udoc");
        let scene_bytes = fs::read(unbound_assets.join("scenes/0.unity.udoc")).unwrap();
        assert!(unbound_bundle::udoc::is_udoc(&scene_bytes));
        let scene_raw = unbound_bundle::udoc::decode(&scene_bytes).unwrap();
        assert_eq!(&scene_raw[..4], unbound_scene::BINARY_MAGIC);
        assert!(!unbound_assets.join("scenes/0.unity").exists());

        assert_eq!(
            asset_index[0].pack_path,
            "assets/Assets/Data/Config.asset.udoc"
        );
        let cfg_bytes =
            fs::read(unbound_assets.join("assets/Assets/Data/Config.asset.udoc")).unwrap();
        assert!(unbound_bundle::udoc::is_udoc(&cfg_bytes));
        let cfg_raw = unbound_bundle::udoc::decode(&cfg_bytes).unwrap();
        assert_eq!(&cfg_raw[..4], unbound_scene::BINARY_MAGIC);

        // LightingDataAsset and StreamingAssets must remain unbaked YAML.
        assert_eq!(
            asset_index[1].pack_path,
            "assets/Assets/Data/LightingData.asset"
        );
        assert!(
            unbound_assets
                .join("assets/Assets/Data/LightingData.asset")
                .is_file()
        );
        assert_eq!(
            asset_index[2].pack_path,
            "assets/Assets/StreamingAssets/Raw.asset"
        );
        assert!(
            unbound_assets
                .join("assets/Assets/StreamingAssets/Raw.asset")
                .is_file()
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn android_abi_selects_coreclr_for_64bit_and_mono_for_32bit() {
        assert_eq!(AndroidAbi::Arm64V8a.dotnet_rid(), "android-arm64");
        assert!(AndroidAbi::Arm64V8a.uses_coreclr());
        assert_eq!(AndroidAbi::X86_64.dotnet_rid(), "android-x64");
        assert!(AndroidAbi::X86_64.uses_coreclr());
        assert_eq!(AndroidAbi::ArmeabiV7a.dotnet_rid(), "linux-bionic-arm");
        assert!(!AndroidAbi::ArmeabiV7a.uses_coreclr());
        assert!(validate_android_abi_combination(&[AndroidAbi::Arm64V8a]).unwrap());
        assert!(validate_android_abi_combination(&[AndroidAbi::X86_64]).unwrap());
        assert!(!validate_android_abi_combination(&[AndroidAbi::ArmeabiV7a]).unwrap());
        assert!(
            validate_android_abi_combination(&[AndroidAbi::Arm64V8a, AndroidAbi::X86_64]).is_err()
        );
        assert!(
            validate_android_abi_combination(&[AndroidAbi::Arm64V8a, AndroidAbi::ArmeabiV7a])
                .is_err()
        );
    }

    #[test]
    fn normalize_il_only_pe_clears_32bit_flags_and_updates_pe32plus_machine() {
        fn synth_pe(magic: u16, machine: u16, cli_flags: u32, r2r_rva: u32) -> Vec<u8> {
            let mut img = vec![0u8; 0x400];
            img[0..2].copy_from_slice(b"MZ");
            let pe = 0x80usize;
            img[0x3c..0x40].copy_from_slice(&(pe as u32).to_le_bytes());
            img[pe..pe + 4].copy_from_slice(b"PE\0\0");
            img[pe + 4..pe + 6].copy_from_slice(&machine.to_le_bytes());
            img[pe + 6..pe + 8].copy_from_slice(&1u16.to_le_bytes()); // 1 section
            let opt_size: u16 = if magic == 0x20b { 240 } else { 224 };
            img[pe + 20..pe + 22].copy_from_slice(&opt_size.to_le_bytes());
            let opt = pe + 24;
            img[opt..opt + 2].copy_from_slice(&magic.to_le_bytes());
            let data_dirs = opt + if magic == 0x20b { 112 } else { 96 };
            img[data_dirs - 4..data_dirs].copy_from_slice(&16u32.to_le_bytes()); // NumberOfRvaAndSizes
            // CLI header RVA = 0x2000 -> mapped to file offset 0x300
            img[data_dirs + 14 * 8..data_dirs + 14 * 8 + 4]
                .copy_from_slice(&0x2000u32.to_le_bytes());
            let sec = opt + opt_size as usize;
            img[sec + 8..sec + 12].copy_from_slice(&0x100u32.to_le_bytes()); // VirtualSize
            img[sec + 12..sec + 16].copy_from_slice(&0x2000u32.to_le_bytes()); // VirtualAddress
            img[sec + 16..sec + 20].copy_from_slice(&0x100u32.to_le_bytes()); // RawSize
            img[sec + 20..sec + 24].copy_from_slice(&0x300u32.to_le_bytes()); // RawPointer
            let cli = 0x300usize;
            img[cli + 16..cli + 20].copy_from_slice(&cli_flags.to_le_bytes());
            img[cli + 64..cli + 68].copy_from_slice(&r2r_rva.to_le_bytes());
            img
        }

        // PE32 with ILONLY | 32BITREQUIRED -> clears 32BITREQUIRED, keeps machine 0x014c
        let mut pe32 = synth_pe(0x10b, 0x014c, 0x3, 0);
        assert!(normalize_il_only_pe_bytes(&mut pe32, Some(0xAA64)));
        assert_eq!(
            u32::from_le_bytes(pe32[0x310..0x314].try_into().unwrap()),
            0x1
        );
        assert_eq!(
            u16::from_le_bytes(pe32[0x84..0x86].try_into().unwrap()),
            0x014c
        );
        // Second call is a no-op
        assert!(!normalize_il_only_pe_bytes(&mut pe32, Some(0xAA64)));

        // Non-R2R PE32+ x64 IL-only -> retargets to arm64
        let mut pe64 = synth_pe(0x20b, 0x8664, 0x1, 0);
        assert!(normalize_il_only_pe_bytes(&mut pe64, Some(0xAA64)));
        assert_eq!(
            u16::from_le_bytes(pe64[0x84..0x86].try_into().unwrap()),
            0xAA64
        );

        // ReadyToRun PE32+ x64 keeps its machine
        let mut r2r = synth_pe(0x20b, 0x8664, 0x1, 0x2040);
        assert!(!normalize_il_only_pe_bytes(&mut r2r, Some(0xAA64)));
        assert_eq!(
            u16::from_le_bytes(r2r[0x84..0x86].try_into().unwrap()),
            0x8664
        );

        // Mixed-mode (non-ILONLY) is untouched
        let mut mixed = synth_pe(0x10b, 0x014c, 0x2, 0);
        assert!(!normalize_il_only_pe_bytes(&mut mixed, Some(0xAA64)));

        // Missing MZ magic is rejected
        let mut bad_mz = synth_pe(0x10b, 0x014c, 0x3, 0);
        bad_mz[0..2].copy_from_slice(b"NO");
        assert!(!normalize_il_only_pe_bytes(&mut bad_mz, Some(0xAA64)));

        // NumberOfRvaAndSizes <= 14 is rejected
        let mut small_dirs = synth_pe(0x10b, 0x014c, 0x3, 0);
        let data_dirs = 0x80 + 24 + 96;
        small_dirs[data_dirs - 4..data_dirs].copy_from_slice(&14u32.to_le_bytes());
        assert!(!normalize_il_only_pe_bytes(&mut small_dirs, Some(0xAA64)));

        // Truncated optional header (cannot hold data directory #14) is rejected
        let mut short_opt = synth_pe(0x10b, 0x014c, 0x3, 0);
        short_opt[0x80 + 20..0x80 + 22].copy_from_slice(&128u16.to_le_bytes());
        assert!(!normalize_il_only_pe_bytes(&mut short_opt, Some(0xAA64)));

        // Truncated CLI header (< 72 bytes) is rejected
        let mut trunc_cli = synth_pe(0x20b, 0x8664, 0x1, 0);
        trunc_cli.truncate(0x300 + 64);
        assert!(!normalize_il_only_pe_bytes(&mut trunc_cli, Some(0xAA64)));
    }

    #[test]
    fn merge_precompiled_shader_headers_adds_builtin_properties_without_overwriting() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_android_shader_headers_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let bundle_path = dir.join("shaders.ushader");

        let bundle = unbound_shaders::bundle::PrecompiledShaderBundle {
            device: "Vulkan".to_string(),
            unity_version: "6000.0.71f1".to_string(),
            shaders: vec![
                unbound_shaders::bundle::PackedShaderEntry {
                    name: "Hidden/Internal-DeferredReflections".to_string(),
                    guid: None,
                    virtual_path: "precompiled/Internal-DeferredReflections.shader".to_string(),
                    stripped_shaderlab: "Shader \"Hidden/Internal-DeferredReflections\" {\nProperties {\n    _SrcBlend (\"\", Float) = 1\n    _DstBlend (\"\", Float) = 1\n}\nSubShader {\nPass {\n    Blend [_SrcBlend] [_DstBlend]\nCGPROGRAM\n// __UNBOUND_PRECOMPILED__:abc\nENDCG\n}\n}\n}".to_string(),
                },
                unbound_shaders::bundle::PackedShaderEntry {
                    name: "Custom/Existing".to_string(),
                    guid: None,
                    virtual_path: "precompiled/Existing.shader".to_string(),
                    stripped_shaderlab: "Shader \"Custom/Existing\" { Properties { _New (\"\", Float) = 2 } }".to_string(),
                },
            ],
            variants: Vec::new(),
            compute_kernels: Vec::new(),
        };
        fs::write(&bundle_path, bundle.encode().unwrap()).unwrap();

        let mut headers = BTreeMap::new();
        headers.insert(
            "Custom/Existing".to_string(),
            "Shader \"Custom/Existing\" { Properties { _Orig (\"\", Float) = 1 } }".to_string(),
        );
        merge_precompiled_shader_headers(&bundle_path, &mut headers).unwrap();

        let deferred = headers
            .get("Hidden/Internal-DeferredReflections")
            .expect("deferred shader header inserted");
        assert!(deferred.contains("_SrcBlend"), "got: {deferred}");
        assert!(deferred.contains("_DstBlend"), "got: {deferred}");
        assert!(!deferred.contains("CGPROGRAM"), "got: {deferred}");
        assert!(
            headers["Custom/Existing"].contains("_Orig"),
            "existing project header must not be overwritten"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn default_android_target_dir_isolates_distinct_workspaces() {
        let cache = Path::new("/tmp/unbound-cache-test");
        let ws_a = Path::new("/tmp/unbound-ws-a");
        let ws_b = Path::new("/tmp/unbound-ws-b");
        let dir_a1 = default_android_target_dir(ws_a, Some(cache));
        let dir_a2 = default_android_target_dir(ws_a, Some(cache));
        let dir_b = default_android_target_dir(ws_b, Some(cache));
        assert_eq!(dir_a1, dir_a2);
        assert_ne!(dir_a1, dir_b);
        assert!(dir_a1.starts_with(cache.join("unbound/builds/android-targets")));
        assert_eq!(default_android_target_dir(ws_a, None), ws_a.join("target"));
    }

    #[test]
    fn packed_asset_kind_classifies_shadervariants_and_native_yaml_assets() {
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Shaders/Warmup.shadervariants")),
            "yaml"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Physics/Slippery.physicsmaterial")),
            "yaml"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Fonts/Custom.fontsettings")),
            "yaml"
        );
        assert_eq!(
            packed_asset_kind(Path::new("Assets/Lighting/Default.giparams")),
            "yaml"
        );
    }

    #[test]
    fn compress_android_textures_encodes_exr_lightmaps_matching_target_lighting_encoding() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_android_lightmap_enc_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let settings_dir = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&settings_dir).unwrap();
        fs::create_dir_all(&packages).unwrap();
        fs::write(
            settings_dir.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();

        // Linear radiance (1.0, 0.25, 0.0, 1.0) in a 16x16 Lightmap EXR (textureType: 6).
        let exr_pixels: Vec<f32> = [1.0f32, 0.25, 0.0, 1.0].repeat(16 * 16);
        let exr_bytes =
            unbound_assets::image_io::encode_rgba_f32(16, 16, &exr_pixels, false).unwrap();
        let lm_path = assets.join("Lightmap-0_comp_light.exr");
        fs::write(&lm_path, &exr_bytes).unwrap();
        fs::write(
            format!("{}.meta", lm_path.display()),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000021\nTextureImporter:\n  serializedVersion: 12\n  textureType: 6\n  mipmaps:\n    sRGBTexture: 1\n",
        )
        .unwrap();

        // 1) Default Unity 6000.0 Android lightmap encoding quality is Low -> DoubleLDR
        //    (matching UNITY_LIGHTMAP_DLDR_ENCODING shader define).
        fs::write(
            settings_dir.join("ProjectSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  productName: Test\n",
        )
        .unwrap();
        let project_dldr = Project::open(&dir).unwrap();
        let lighting_dldr = project_dldr.settings.lighting_encodings("Android");
        assert_eq!(
            lighting_dldr.lightmap,
            unbound_compat::HdrEncoding::DoubleLdr
        );
        let meta_dldr = parse_packed_texture_meta(&lm_path, lighting_dldr).unwrap();
        assert_eq!(
            meta_dldr.usage_mode,
            unbound_assets::texture::usage_mode::LIGHTMAP_DOUBLE_LDR
        );
        assert!(meta_dldr.srgb);

        let stage_dldr = dir.join("stage_dldr");
        let dst_dldr = stage_dldr.join("assets/Assets/Lightmap-0_comp_light.exr");
        fs::create_dir_all(dst_dldr.parent().unwrap()).unwrap();
        fs::copy(&lm_path, &dst_dldr).unwrap();
        let mut packed_dldr = vec!["assets/Assets/Lightmap-0_comp_light.exr".to_string()];
        let mut index_dldr = vec![PackedAssetEntry {
            guid: "00000000000000000000000000000021".to_string(),
            unity_path: "Assets/Lightmap-0_comp_light.exr".to_string(),
            pack_path: "assets/Assets/Lightmap-0_comp_light.exr".to_string(),
            kind: "texture".to_string(),
            main_file_id: 0,
            main_name: None,
            shader_name: None,
            texture: Some(meta_dldr),
        }];
        compress_android_textures(
            &project_dldr,
            &stage_dldr,
            &mut packed_dldr,
            &mut index_dldr,
            AndroidTextureCompression::None,
        )
        .unwrap();
        let decoded_dldr = unbound_bundle::utex::decode(
            &fs::read(stage_dldr.join("assets/Assets/Lightmap-0_comp_light.exr.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded_dldr.format, unbound_bundle::utex::UtexFormat::Rgba8);
        assert!(decoded_dldr.srgb);
        // DoubleLDR encodes linear 1.0 -> sRGB 1.0 -> *0.5 -> ~128, 0.25 -> sRGB ~0.535 -> *0.5 -> ~68.
        let px = &decoded_dldr.blocks()[0..4];
        assert!(
            (120..=135).contains(&px[0]) && (60..=76).contains(&px[1]) && px[2] <= 2,
            "expected DoubleLDR encoded texel, got {px:?}"
        );

        // 2) Control: High quality (m_EncodingQuality: 2) selects Native HDR -> UtexFormat::Rgba16F,
        //    usage_mode == 0, srgb == false, and invalidates the previous DoubleLDR cache entry.
        fs::write(
            settings_dir.join("ProjectSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  productName: Test\n  m_BuildTargetGroupLightmapEncodingQuality:\n  - serializedVersion: 2\n    m_BuildTarget: Android\n    m_EncodingQuality: 2\n",
        )
        .unwrap();
        let project_hdr = Project::open(&dir).unwrap();
        let lighting_hdr = project_hdr.settings.lighting_encodings("Android");
        assert_eq!(lighting_hdr.lightmap, unbound_compat::HdrEncoding::Native);
        let meta_hdr = parse_packed_texture_meta(&lm_path, lighting_hdr).unwrap();
        assert_eq!(meta_hdr.usage_mode, 0);

        let stage_hdr = dir.join("stage_hdr");
        let dst_hdr = stage_hdr.join("assets/Assets/Lightmap-0_comp_light.exr");
        fs::create_dir_all(dst_hdr.parent().unwrap()).unwrap();
        fs::copy(&lm_path, &dst_hdr).unwrap();
        let mut packed_hdr = vec!["assets/Assets/Lightmap-0_comp_light.exr".to_string()];
        let mut index_hdr = vec![PackedAssetEntry {
            guid: "00000000000000000000000000000021".to_string(),
            unity_path: "Assets/Lightmap-0_comp_light.exr".to_string(),
            pack_path: "assets/Assets/Lightmap-0_comp_light.exr".to_string(),
            kind: "texture".to_string(),
            main_file_id: 0,
            main_name: None,
            shader_name: None,
            texture: Some(meta_hdr),
        }];
        compress_android_textures(
            &project_hdr,
            &stage_hdr,
            &mut packed_hdr,
            &mut index_hdr,
            AndroidTextureCompression::Etc2,
        )
        .unwrap();
        let decoded_hdr = unbound_bundle::utex::decode(
            &fs::read(stage_hdr.join("assets/Assets/Lightmap-0_comp_light.exr.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(
            decoded_hdr.format,
            unbound_bundle::utex::UtexFormat::Rgba16F
        );
        assert!(!decoded_hdr.srgb);

        // 3) Control: Normal quality (m_EncodingQuality: 1) selects RGBM -> UtexFormat::Rgba8,
        //    usage_mode == LIGHTMAP_RGBM, srgb == true.
        fs::write(
            settings_dir.join("ProjectSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  productName: Test\n  m_BuildTargetGroupLightmapEncodingQuality:\n  - serializedVersion: 2\n    m_BuildTarget: Android\n    m_EncodingQuality: 1\n",
        )
        .unwrap();
        let project_rgbm = Project::open(&dir).unwrap();
        let lighting_rgbm = project_rgbm.settings.lighting_encodings("Android");
        assert_eq!(lighting_rgbm.lightmap, unbound_compat::HdrEncoding::Rgbm);
        let meta_rgbm = parse_packed_texture_meta(&lm_path, lighting_rgbm).unwrap();
        assert_eq!(
            meta_rgbm.usage_mode,
            unbound_assets::texture::usage_mode::LIGHTMAP_RGBM
        );
        assert!(meta_rgbm.srgb);

        let stage_rgbm = dir.join("stage_rgbm");
        let dst_rgbm = stage_rgbm.join("assets/Assets/Lightmap-0_comp_light.exr");
        fs::create_dir_all(dst_rgbm.parent().unwrap()).unwrap();
        fs::copy(&lm_path, &dst_rgbm).unwrap();
        let mut packed_rgbm = vec!["assets/Assets/Lightmap-0_comp_light.exr".to_string()];
        let mut index_rgbm = vec![PackedAssetEntry {
            guid: "00000000000000000000000000000021".to_string(),
            unity_path: "Assets/Lightmap-0_comp_light.exr".to_string(),
            pack_path: "assets/Assets/Lightmap-0_comp_light.exr".to_string(),
            kind: "texture".to_string(),
            main_file_id: 0,
            main_name: None,
            shader_name: None,
            texture: Some(meta_rgbm),
        }];
        compress_android_textures(
            &project_rgbm,
            &stage_rgbm,
            &mut packed_rgbm,
            &mut index_rgbm,
            AndroidTextureCompression::None,
        )
        .unwrap();
        let decoded_rgbm = unbound_bundle::utex::decode(
            &fs::read(stage_rgbm.join("assets/Assets/Lightmap-0_comp_light.exr.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded_rgbm.format, unbound_bundle::utex::UtexFormat::Rgba8);
        assert!(decoded_rgbm.srgb);
        // RGBM encodes non-zero multiplier in alpha (< 255 for linear max 1.0).
        let rgbm_px = &decoded_rgbm.blocks()[0..4];
        assert!(
            rgbm_px[0] > 0 && rgbm_px[3] > 0 && rgbm_px[3] < 255,
            "expected RGBM encoded texel, got {rgbm_px:?}"
        );

        let _ = fs::remove_dir_all(&dir);
    }
}
