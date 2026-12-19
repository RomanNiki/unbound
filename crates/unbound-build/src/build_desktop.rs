//! `unbound build <macos|linux|windows>` / `unbound build --target <macos|linux|windows>`:
//! self-contained native desktop standalone player builder (`unbound-desktop-standalone-v2`).
//!
//! Produces a relocatable, self-contained native desktop player bundle with zero wrapper scripts,
//! zero raw source files (`.cs`, `.fbx`, `.psd`, `.unity`, `.shader`), and zero host dependency on
//! the Unity Editor or a system `.NET` installation:
//! - macOS: `<OutDir>/<ProductName>.app` (`Contents/Info.plist`, `Contents/PkgInfo`,
//!   `Contents/MacOS/<Executable>` (slim native `unbound-player`),
//!   `Contents/Resources/Data/{boot.ubc,pack_index.json,shaders.ushader,manifest.json,managed,facades,Assemblies,Plugins,StreamingAssets,Resources,dotnet,scenes,assets,ProjectSettings}`
//!   + optional `AppIcon.icns`/`.png`)
//! - Linux: `<OutDir>/<ProductName>/` (`<Executable>` (slim native `unbound-player`),
//!   `<Executable>_Data/{boot.ubc,pack_index.json,shaders.ushader,manifest.json,managed,facades,Assemblies,Plugins,StreamingAssets,Resources,dotnet,scenes,assets,ProjectSettings}`)
//! - Windows: `<OutDir>/<ProductName>/` (`<Executable>.exe` (slim native `unbound-player.exe`),
//!   `<Executable>_Data/{boot.ubc,pack_index.json,shaders.ushader,manifest.json,managed,facades,Assemblies,Plugins,StreamingAssets,Resources,dotnet,scenes,assets,ProjectSettings}`)

use crate::asset_discovery::{
    AssetDiscoveryOptions, discover_mobile_assets_with_scenes, has_editor_segment,
    has_native_bundle_segment, has_test_segment, is_excluded_runtime_asset,
};
use crate::build_android::{
    extract_packed_shader_metadata, is_editor_path, is_excluded_player_assembly,
    is_scripted_importer_meta, merge_precompiled_shader_headers, normalize_staged_game_dlls,
    packed_asset_kind, parse_meta_guid, read_yaml_first_file_id, resolve_unity_source_path,
};
use crate::build_android_gradle::{resize_icon_to_png, resolve_icon_path_by_guid, xml_escape};
use crate::build_ios::sanitize_bundle_id;
use crate::desktop_icns::write_icns_from_path;
use crate::desktop_pe::{
    PePatchOptions, PeSubsystem, PeVersionInfo, build_ico_from_path, patch_pe_resources,
};
use crate::desktop_templates::{
    PLAYBACK_ENGINES_ENV, PlaybackPlatform, TemplateResolveOptions, TemplateSource,
    resolve_playback_engine,
};
use crate::shader_precompile::{PrecompileTarget, precompile_project_shaders};
use crate::targets::current_host_os;
use anyhow::{Context, Result, anyhow, bail};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::fs;
use std::path::{Component, Path, PathBuf};
use std::process::Command;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Instant;
use unbound_compat::CompileMode;
use unbound_graphics::GraphicsDevice;
use unbound_project::{
    CodeOptimization, Project, assetdb::read_meta_guid, compile::CompileResponse,
};
use unbound_runtime::standalone_pack::{
    DesktopAssemblyEntry, DesktopAudioSettings, DesktopBootConfig, DesktopPackIndex,
    DesktopPackedAsset, DesktopPackedAudioMeta, DesktopPackedScene, DesktopPackedSpriteMeta,
    DesktopPackedTextureMeta, DesktopPluginScriptEntry, DesktopScriptEntry,
};
use unbound_yaml::Guid;
use walkdir::WalkDir;

/// Current desktop standalone manifest format identifier.
pub const DESKTOP_STANDALONE_FORMAT: &str = "unbound-desktop-standalone-v2";

/// Current `pack_index.json` schema version for desktop standalone players.
const DESKTOP_PACK_INDEX_VERSION: u32 = 1;

/// Cache format version for host-baked desktop `.umesh` blobs.
const DESKTOP_UMESH_CACHE_VERSION: u32 = 1;

/// Cache format version for host-baked desktop BCn/HDR `.utex` textures.
const DESKTOP_UTEX_CACHE_VERSION: u32 = 2;

/// Supported standalone desktop build targets.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum DesktopTarget {
    Macos,
    Linux,
    Windows,
}

impl DesktopTarget {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Macos => "macos",
            Self::Linux => "linux",
            Self::Windows => "windows",
        }
    }

    pub fn host_os(self) -> &'static str {
        match self {
            Self::Macos => "macos",
            Self::Linux => "linux",
            Self::Windows => "windows",
        }
    }

    pub fn graphics_device(self) -> GraphicsDevice {
        match self {
            Self::Macos => GraphicsDevice::Metal,
            Self::Linux | Self::Windows => GraphicsDevice::Vulkan,
        }
    }

    pub fn plugin_platform(self) -> &'static str {
        match self {
            Self::Macos => "OSXUniversal",
            Self::Linux => "Linux64",
            Self::Windows => "Win64",
        }
    }

    pub fn plugin_cpu(self) -> &'static str {
        match self {
            Self::Macos => "ARM64",
            Self::Linux | Self::Windows => "x86_64",
        }
    }

    pub fn standalone_os_define(self) -> &'static str {
        match self {
            Self::Macos => "UNITY_STANDALONE_OSX",
            Self::Linux => "UNITY_STANDALONE_LINUX",
            Self::Windows => "UNITY_STANDALONE_WIN",
        }
    }

    pub fn addressables_subdir(self) -> &'static str {
        match self {
            Self::Macos => "OSX",
            Self::Linux => "Linux",
            Self::Windows => "Windows",
        }
    }

    pub fn build_target_name(self) -> &'static str {
        match self {
            Self::Macos => "StandaloneOSX",
            Self::Linux => "StandaloneLinux64",
            Self::Windows => "StandaloneWindows64",
        }
    }

    pub fn native_plugin_extensions(self) -> &'static [&'static str] {
        match self {
            Self::Macos => &["bundle", "dylib"],
            Self::Linux => &["so"],
            Self::Windows => &["dll"],
        }
    }

    pub fn physx_library_name(self) -> &'static str {
        match self {
            Self::Macos => "libunbound_physx.dylib",
            Self::Linux => "libunbound_physx.so",
            Self::Windows => "unbound_physx.dll",
        }
    }

    pub fn is_current_host(self) -> bool {
        let normalized = match current_host_os().trim() {
            "darwin" | "osx" => "macos",
            other => other,
        };
        normalized == self.host_os()
    }

    pub fn pe_machine(self) -> Option<u16> {
        match self {
            Self::Macos => Some(0xAA64),
            Self::Linux | Self::Windows => Some(0x8664),
        }
    }
}

/// CLI and library arguments for a standalone desktop player build.
#[derive(Debug, Clone)]
pub struct DesktopBuildArgs {
    pub target: DesktopTarget,
    pub project: PathBuf,
    pub out: PathBuf,
    pub release: bool,
    pub development: bool,
    pub bundle_id: Option<String>,
    pub product_name: Option<String>,
    pub min_macos_version: Option<String>,
    /// Optional explicit PlaybackEngine template directory (`--playback-engine <PATH>`).
    pub playback_engine_dir: Option<PathBuf>,
    pub scenes: Vec<String>,
    pub skip_scripts: bool,
    /// Extra C# preprocessor defines forwarded from `BuildPlayerOptions.extraScriptingDefines`.
    pub extra_scripting_defines: Vec<String>,
    /// Skip invoking registered `BuildPlayerWindow` handlers (set automatically during re-entrant
    /// `BuildPipeline.BuildPlayer` execution).
    pub no_build_player_handler: bool,
    /// Force running Editor build callbacks even when auto-discovery finds no markers.
    pub run_build_callbacks: bool,
    /// Disable Editor build callbacks even when Editor scripts/plugins implement them.
    pub no_build_callbacks: bool,
}

/// Structured result produced by [`build_desktop`].
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DesktopBuildReport {
    pub target: String,
    pub artifact_path: PathBuf,
    pub executable_path: PathBuf,
    pub product_name: String,
    pub bundle_id: String,
    pub version: String,
    pub development: bool,
    pub scenes: Vec<String>,
    pub compiled_assemblies: Vec<String>,
    pub packed_assets: usize,
    pub duration_ms: u64,
}

/// Computed output paths for a desktop standalone v2 bundle.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DesktopOutputPaths {
    pub bundle_root: PathBuf,
    pub contents_dir: Option<PathBuf>,
    pub executable_path: PathBuf,
    pub resources_dir: PathBuf,
    pub data_dir: PathBuf,
    pub managed_dir: PathBuf,
    pub facades_dir: PathBuf,
    pub assemblies_dir: PathBuf,
    pub plugins_dir: PathBuf,
    pub streaming_assets_dir: PathBuf,
    pub dotnet_dir: PathBuf,
    pub executable_name: String,
}

/// Metadata written into a macOS `.app` bundle's `Contents/Info.plist`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MacosPlistMetadata {
    pub product_name: String,
    pub executable_name: String,
    pub bundle_id: String,
    pub version: String,
    pub min_macos_version: String,
    pub icon_file: Option<String>,
}

/// Sanitizes a Unity `ProductName` into a safe single directory/bundle component
/// (never contains path separators, `..`, NUL, control characters, or a leading dot).
pub fn sanitize_bundle_name(product_name: &str) -> String {
    let mut out = String::with_capacity(product_name.len());
    for ch in product_name.trim().chars() {
        if ch.is_control()
            || matches!(
                ch,
                '/' | '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|' | '\0'
            )
        {
            out.push('_');
        } else {
            out.push(ch);
        }
    }
    while out.contains("..") {
        out = out.replace("..", "_");
    }
    while out.contains("__") {
        out = out.replace("__", "_");
    }
    let trimmed = out.trim_matches(|c: char| c == '.' || c == '_' || c.is_whitespace());
    if trimmed.is_empty() {
        "UnboundPlayer".to_string()
    } else {
        trimmed.to_string()
    }
}

/// Sanitizes a Unity `ProductName` into a safe executable filename with no whitespace,
/// path separators, or shell metacharacters.
pub fn sanitize_executable_name(product_name: &str) -> String {
    let mut out = String::with_capacity(product_name.len());
    let mut prev_sep = false;
    for ch in product_name.trim().chars() {
        if ch.is_ascii_alphanumeric() {
            out.push(ch);
            prev_sep = false;
        } else if matches!(ch, '-' | '_') {
            if !out.is_empty() && !prev_sep {
                out.push(ch);
                prev_sep = true;
            }
        } else if !out.is_empty() && !prev_sep {
            out.push('-');
            prev_sep = true;
        }
    }
    let trimmed = out.trim_matches(|c| c == '-' || c == '_');
    if trimmed.is_empty() {
        "UnboundPlayer".to_string()
    } else {
        trimmed.to_string()
    }
}

/// Resolves all internal paths for a desktop standalone v2 bundle from `--out` and product metadata.
pub fn resolve_desktop_output_paths(
    target: DesktopTarget,
    out: &Path,
    product_name: &str,
) -> Result<DesktopOutputPaths> {
    if out.as_os_str().is_empty() {
        bail!("output path (--out) must not be empty");
    }
    let safe_bundle = sanitize_bundle_name(product_name);
    let safe_exec = sanitize_executable_name(product_name);

    match target {
        DesktopTarget::Macos => {
            let is_explicit_app = out
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("app"));
            let bundle_root = if is_explicit_app {
                out.to_path_buf()
            } else {
                out.join(format!("{safe_bundle}.app"))
            };
            let contents_dir = bundle_root.join("Contents");
            let macos_dir = contents_dir.join("MacOS");
            let resources_dir = contents_dir.join("Resources");
            let data_dir = resources_dir.join("Data");
            Ok(DesktopOutputPaths {
                executable_path: macos_dir.join(&safe_exec),
                managed_dir: data_dir.join("managed"),
                facades_dir: data_dir.join("facades"),
                assemblies_dir: data_dir.join("Assemblies"),
                plugins_dir: data_dir.join("Plugins"),
                streaming_assets_dir: data_dir.join("StreamingAssets"),
                dotnet_dir: data_dir.join("dotnet"),
                data_dir,
                resources_dir,
                contents_dir: Some(contents_dir),
                bundle_root,
                executable_name: safe_exec,
            })
        }
        DesktopTarget::Linux => {
            let bundle_root = out.join(&safe_bundle);
            let resources_dir = bundle_root.clone();
            let data_dir = bundle_root.join(format!("{safe_exec}_Data"));
            Ok(DesktopOutputPaths {
                executable_path: bundle_root.join(&safe_exec),
                managed_dir: data_dir.join("managed"),
                facades_dir: data_dir.join("facades"),
                assemblies_dir: data_dir.join("Assemblies"),
                plugins_dir: data_dir.join("Plugins"),
                streaming_assets_dir: data_dir.join("StreamingAssets"),
                dotnet_dir: data_dir.join("dotnet"),
                data_dir,
                resources_dir,
                contents_dir: None,
                bundle_root,
                executable_name: safe_exec,
            })
        }
        DesktopTarget::Windows => {
            let bundle_root = out.join(&safe_bundle);
            let resources_dir = bundle_root.clone();
            let data_dir = bundle_root.join(format!("{safe_exec}_Data"));
            Ok(DesktopOutputPaths {
                executable_path: bundle_root.join(format!("{safe_exec}.exe")),
                managed_dir: data_dir.join("managed"),
                facades_dir: data_dir.join("facades"),
                assemblies_dir: data_dir.join("Assemblies"),
                plugins_dir: data_dir.join("Plugins"),
                streaming_assets_dir: data_dir.join("StreamingAssets"),
                dotnet_dir: data_dir.join("dotnet"),
                data_dir,
                resources_dir,
                contents_dir: None,
                bundle_root,
                executable_name: safe_exec,
            })
        }
    }
}

/// Ensures the requested bundle output path never overlaps the project's own source trees
/// (`Assets/`, `Packages/`, `ProjectSettings/`), the project root itself, or any ancestor of the
/// project root (preventing accidental deletion of the project).
pub fn validate_output_not_inside_project_sources(
    project_root: &Path,
    bundle_root: &Path,
) -> Result<()> {
    let canon_project =
        fs::canonicalize(project_root).unwrap_or_else(|_| project_root.to_path_buf());
    let resolved_bundle = resolve_lexically_against_existing_ancestor(bundle_root)?;

    if resolved_bundle == canon_project || canon_project.starts_with(&resolved_bundle) {
        bail!(
            "output bundle path '{}' cannot be the Unity project root or an ancestor containing it",
            bundle_root.display()
        );
    }
    for forbidden in ["Assets", "Packages", "ProjectSettings"] {
        let dir = canon_project.join(forbidden);
        if resolved_bundle == dir || resolved_bundle.starts_with(&dir) {
            bail!(
                "output bundle path '{}' cannot be placed inside project '{forbidden}/'",
                bundle_root.display()
            );
        }
    }
    Ok(())
}

fn resolve_lexically_against_existing_ancestor(path: &Path) -> Result<PathBuf> {
    let abs = if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()?.join(path)
    };

    let mut cur = PathBuf::new();
    for comp in abs.components() {
        match comp {
            Component::CurDir => {}
            Component::ParentDir => {
                if cur.exists() {
                    cur = fs::canonicalize(&cur).unwrap_or(cur);
                }
                cur.pop();
            }
            Component::Prefix(_) | Component::RootDir => {
                cur.push(comp.as_os_str());
            }
            Component::Normal(seg) => {
                cur.push(seg);
                if let Ok(meta) = fs::symlink_metadata(&cur)
                    && meta.file_type().is_symlink()
                    && let Ok(canon) = fs::canonicalize(&cur)
                {
                    cur = canon;
                }
            }
        }
    }

    let mut existing = cur.clone();
    let mut tail: Vec<std::ffi::OsString> = Vec::new();
    while !existing.exists() {
        let Some(last) = existing.components().next_back() else {
            break;
        };
        match last {
            Component::Normal(seg) => {
                tail.push(seg.to_os_string());
                existing.pop();
            }
            _ => break,
        }
    }
    let mut resolved = fs::canonicalize(&existing).unwrap_or(existing);
    for seg in tail.into_iter().rev() {
        resolved.push(seg);
    }
    Ok(resolved)
}

/// Generates a standard macOS `Contents/Info.plist` for a standalone `.app` player bundle.
pub fn generate_macos_info_plist(meta: &MacosPlistMetadata) -> String {
    let name = xml_escape(&meta.product_name);
    let exec = xml_escape(&meta.executable_name);
    let bundle_id = xml_escape(&meta.bundle_id);
    let version = xml_escape(&meta.version);
    let min_os = xml_escape(&meta.min_macos_version);
    let icon_block = match meta.icon_file.as_deref() {
        Some(icon) if !icon.is_empty() => format!(
            "\t<key>CFBundleIconFile</key>\n\t<string>{}</string>\n",
            xml_escape(icon)
        ),
        _ => String::new(),
    };

    format!(
        r#"<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleDevelopmentRegion</key>
	<string>en</string>
	<key>CFBundleDisplayName</key>
	<string>{name}</string>
	<key>CFBundleExecutable</key>
	<string>{exec}</string>
	<key>CFBundleIdentifier</key>
	<string>{bundle_id}</string>
	<key>CFBundleInfoDictionaryVersion</key>
	<string>6.0</string>
	<key>CFBundleName</key>
	<string>{name}</string>
	<key>CFBundlePackageType</key>
	<string>APPL</string>
	<key>CFBundleShortVersionString</key>
	<string>{version}</string>
	<key>CFBundleVersion</key>
	<string>{version}</string>
{icon_block}	<key>LSMinimumSystemVersion</key>
	<string>{min_os}</string>
	<key>NSHighResolutionCapable</key>
	<true/>
	<key>NSPrincipalClass</key>
	<string>NSApplication</string>
</dict>
</plist>
"#
    )
}

/// Builds a self-contained standalone desktop player package for any supported target OS
/// (Linux, Windows, or macOS) from any host OS using local or PlaybackEngine templates.
pub fn build_desktop(args: &DesktopBuildArgs) -> Result<DesktopBuildReport> {
    build_desktop_with_runtime(
        args,
        crate::execute_method::RuntimeHandle::Owned(None),
        false,
    )
}

pub(crate) fn build_desktop_with_runtime(
    args: &DesktopBuildArgs,
    mut managed_runtime: crate::execute_method::RuntimeHandle<'_>,
    from_build_pipeline: bool,
) -> Result<DesktopBuildReport> {
    let started = Instant::now();

    let is_dev = args.development || !args.release;
    let config_label = if is_dev { "Development" } else { "Release" };
    let device = args.target.graphics_device();

    let project_root = fs::canonicalize(&args.project)
        .with_context(|| format!("opening Unity project at {}", args.project.display()))?;
    let project = Project::open_with_options(
        &project_root,
        &unbound_project::OpenOptions {
            allow_unreplaced_unity: true,
            ..Default::default()
        },
    )?;
    crate::package_gate::enforce_strict_package_gate(&project)?;

    // Check for registered BuildPlayerWindow handlers before running the standard build.
    let mut preloaded_callbacks: Option<crate::build_callbacks::PreparedBuildCallbacks> = None;
    let mut _preloaded_native_api: Option<Box<unbound_runtime::native_api::NativeApi>> = None;
    if !from_build_pipeline
        && !args.no_build_player_handler
        && !args.no_build_callbacks
        && !(args.skip_scripts && !args.run_build_callbacks)
        && let crate::execute_method::RuntimeHandle::Owned(ref mut owned_slot) = managed_runtime
    {
        let unity_target = match args.target {
            DesktopTarget::Macos => crate::execute_method::BUILD_TARGET_STANDALONE_OSX,
            DesktopTarget::Linux => crate::execute_method::BUILD_TARGET_STANDALONE_LINUX64,
            DesktopTarget::Windows => crate::execute_method::BUILD_TARGET_STANDALONE_WINDOWS64,
        };
        let overrides = crate::execute_method::BuildContextOverrides {
            default_out: Some(args.out.clone()),
            release: Some(!is_dev),
            bundle_id: args.bundle_id.clone(),
            product_name: args.product_name.clone(),
            min_macos_version: args.min_macos_version.clone(),
            playback_engine_dir: args.playback_engine_dir.clone(),
            skip_scripts: args.skip_scripts,
            run_build_callbacks: args.run_build_callbacks,
            no_build_callbacks: args.no_build_callbacks,
            ..Default::default()
        };
        match crate::execute_method::try_run_build_player_handler(
            &project,
            args.target.build_target_name(),
            unity_target,
            crate::execute_method::BUILD_TARGET_GROUP_STANDALONE,
            &args.out,
            &args.scenes,
            is_dev,
            &args.extra_scripting_defines,
            overrides,
            owned_slot,
        )? {
            crate::execute_method::BuildHandlerCheck::Handled(outcome) => {
                let artifact_path = outcome.last_output_path.unwrap_or_else(|| args.out.clone());
                let product_name = args
                    .product_name
                    .clone()
                    .unwrap_or_else(|| project.settings.product_name.trim().to_string());
                let bundle_id = args.bundle_id.clone().unwrap_or_default();
                return Ok(DesktopBuildReport {
                    target: args.target.as_str().to_string(),
                    executable_path: artifact_path.clone(),
                    artifact_path,
                    product_name,
                    bundle_id,
                    version: project.settings.bundle_version.clone(),
                    development: is_dev,
                    scenes: args.scenes.clone(),
                    compiled_assemblies: Vec::new(),
                    packed_assets: 0,
                    duration_ms: started.elapsed().as_millis() as u64,
                });
            }
            crate::execute_method::BuildHandlerCheck::DomainPreparedWithoutHandler {
                preprocess_count,
                postprocess_count,
                native_api,
                ..
            } => {
                _preloaded_native_api = Some(native_api);
                preloaded_callbacks = Some(crate::build_callbacks::PreparedBuildCallbacks {
                    preprocess_count,
                    post_generate_gradle_count: 0,
                    postprocess_count,
                    excluded_plugins: Vec::new(),
                });
            }
            crate::execute_method::BuildHandlerCheck::NotPresent => {}
        }
    }

    let product_name = args
        .product_name
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .or_else(|| {
            let s = project.settings.product_name.trim();
            (!s.is_empty()).then(|| s.to_string())
        })
        .unwrap_or_else(|| {
            project_root
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("UnboundPlayer")
                .to_string()
        });

    let bundle_id = args
        .bundle_id
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .or_else(|| {
            project
                .settings
                .identifier_for("Standalone")
                .or_else(|| project.settings.identifier_for("macOS"))
                .or_else(|| project.settings.identifier_for("OSX"))
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string)
        })
        .unwrap_or_else(|| sanitize_bundle_id(&project.settings.company_name, &product_name));

    let version = if project.settings.bundle_version.trim().is_empty() {
        "1.0.0".to_string()
    } else {
        project.settings.bundle_version.trim().to_string()
    };
    let min_macos_version = args
        .min_macos_version
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or("13.0")
        .to_string();

    let paths = resolve_desktop_output_paths(args.target, &args.out, &product_name)?;
    validate_output_not_inside_project_sources(&project_root, &paths.bundle_root)?;

    // Resolve target PlaybackEngine early so missing cross-OS templates fail fast before baking.
    let playback =
        resolve_desktop_playback_payload(args.target, args.playback_engine_dir.as_deref())?;

    let callback_platform = args.target.build_target_name();
    let mut editor_domain_prepared = preloaded_callbacks.is_some()
        || matches!(
            managed_runtime,
            crate::execute_method::RuntimeHandle::Shared(_)
        );
    let callbacks_state = if let Some(preloaded) = preloaded_callbacks {
        preloaded
    } else if args.no_build_callbacks || (args.skip_scripts && !args.run_build_callbacks) {
        crate::build_callbacks::PreparedBuildCallbacks::default()
    } else {
        match &mut managed_runtime {
            crate::execute_method::RuntimeHandle::Shared(_) => {
                crate::build_callbacks::PreparedBuildCallbacks {
                    preprocess_count: 1,
                    post_generate_gradle_count: 0,
                    postprocess_count: 1,
                    excluded_plugins: Vec::new(),
                }
            }
            crate::execute_method::RuntimeHandle::Owned(owned_slot) => {
                let prepared = crate::build_callbacks::prepare_editor_build_callbacks(
                    &project,
                    callback_platform,
                    None,
                    &[],
                    args.run_build_callbacks,
                    args.no_build_callbacks,
                    args.skip_scripts,
                    owned_slot,
                )?;
                if prepared.has_preprocess()
                    || prepared.has_postprocess()
                    || args.run_build_callbacks
                {
                    editor_domain_prepared = true;
                }
                prepared
            }
        }
    };
    let mut additional_streaming_assets = Vec::new();
    let mut callback_preloaded_assets: Vec<(String, i64)> = Vec::new();
    if callbacks_state.has_preprocess() {
        let rt = managed_runtime.get_or_init()?;
        let pre = crate::build_callbacks::invoke_build_callbacks_detailed(
            rt,
            "preprocess",
            callback_platform,
            None,
            &paths.bundle_root,
            None,
            !is_dev,
            false,
            0,
            started.elapsed().as_secs_f64() * 1000.0,
            true,
        )?;
        if !pre.invoked.is_empty() {
            println!("Preprocess build callbacks: {}", pre.invoked.join(", "));
        }
        additional_streaming_assets = pre.additional_streaming_assets;
        callback_preloaded_assets = pre
            .preloaded_assets
            .into_iter()
            .map(|p| (p.guid, p.file_id))
            .collect();
    }

    println!(
        "Building standalone {} player ({config_label}, {DESKTOP_STANDALONE_FORMAT}) for '{}' ({bundle_id}) -> {}",
        args.target.as_str(),
        product_name,
        paths.bundle_root.display()
    );

    // Prepare clean bundle directory tree (refuse replacing a symlink target).
    if let Ok(meta) = fs::symlink_metadata(&paths.bundle_root) {
        if meta.file_type().is_symlink() {
            bail!(
                "refusing to remove symlink at output bundle path '{}'",
                paths.bundle_root.display()
            );
        }
        fs::remove_dir_all(&paths.bundle_root).with_context(|| {
            format!(
                "removing previous bundle at {}",
                paths.bundle_root.display()
            )
        })?;
    }
    if let Some(parent) = paths.executable_path.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::create_dir_all(&paths.data_dir)?;
    fs::create_dir_all(&paths.managed_dir)?;
    fs::create_dir_all(&paths.facades_dir)?;
    fs::create_dir_all(&paths.assemblies_dir)?;
    fs::create_dir_all(&paths.plugins_dir)?;
    fs::create_dir_all(&paths.streaming_assets_dir)?;

    // 1. Resolve scenes & discover all reachable runtime assets (including UPM packages).
    let asset_db = project.asset_db();
    let explicit_resolved = if !args.scenes.is_empty() {
        Some(resolve_explicit_scenes(
            &project_root,
            &asset_db,
            &args.scenes,
        )?)
    } else {
        None
    };
    let override_discovery_scenes: Option<Vec<(String, PathBuf)>> =
        explicit_resolved.as_ref().map(|scenes| {
            scenes
                .iter()
                .map(|(rel, _)| (rel.clone(), project_root.join(rel)))
                .collect()
        });

    let discovered = discover_mobile_assets_with_scenes(
        &project,
        &asset_db,
        AssetDiscoveryOptions {
            exclude_builtin_packages: false,
            exclude_samples: false,
            seed_shaders: true,
            seed_streaming_assets: true,
            seed_project_settings: true,
        },
        override_discovery_scenes.as_deref(),
    );
    let discovered_sources = crate::package_gate::collect_discovered_asset_paths(&discovered);
    crate::package_gate::verify_player_outputs(&project, &discovered_sources)?;

    let resolved_scenes = match explicit_resolved {
        Some(scenes) => scenes,
        None => {
            resolve_default_build_scenes(&project_root, &project, &asset_db, &discovered.scenes)
        }
    };
    if resolved_scenes.is_empty() {
        bail!(
            "no scenes to include in standalone build: add at least one enabled scene to \
             ProjectSettings/EditorBuildSettings.asset or pass --scene"
        );
    }

    // 2. Compile managed player scripts, stage UnityEngine facades + precompiled desktop managed
    //    plugins, apply Cecil IL passes, and collect prebaked assembly & initializer metadata.
    let (
        desktop_assemblies,
        compiled_assemblies,
        has_runtime_initializer_manifest,
        runtime_initializers,
        native_plugins,
        preloaded_native_plugins,
    ) = if args.skip_scripts {
        (
            Vec::new(),
            Vec::new(),
            true,
            Vec::new(),
            Vec::new(),
            Vec::new(),
        )
    } else {
        compile_and_stage_desktop_managed(
            &project,
            &asset_db,
            args.target,
            is_dev,
            &args.extra_scripting_defines,
            &paths,
            &playback.managed_dir,
            &mut managed_runtime,
        )?
    };

    // 3. Stage & index reachable scenes and assets, then populate RenderPipelineGlobalSettings
    //    (e.g. URP SSAO shaders & BlueNoise textures) and run Editor ScriptedImporters
    //    (`.shadergraph` -> `GeneratedShaders/*.shader`, `.inputactions` -> Unity YAML)
    //    BEFORE shader precompilation and `.udoc` / `.utex` baking.
    let mut pack_result =
        stage_desktop_scenes_and_assets(&project, &discovered, &resolved_scenes, &paths.data_dir)?;
    let mut extra_shader_files: Vec<PathBuf> = discovered
        .all_reachable_files
        .iter()
        .filter(|p| {
            p.is_file()
                && p.extension().and_then(|e| e.to_str()).is_some_and(|e| {
                    matches!(
                        e.to_ascii_lowercase().as_str(),
                        "shader" | "shadergraph" | "compute"
                    )
                })
        })
        .cloned()
        .collect();
    let post_preprocess_preloaded =
        crate::desktop_pack_helpers::stage_post_preprocess_preloaded_assets(
            &project,
            &asset_db,
            &discovered,
            &paths.data_dir,
            &callback_preloaded_assets,
            &mut pack_result,
            &mut extra_shader_files,
        )?;
    let _ = crate::desktop_pack_helpers::stage_ui_toolkit_text_references(
        &project,
        &asset_db,
        &discovered,
        &paths.data_dir,
        &mut pack_result,
        &mut extra_shader_files,
    )?;
    let mut synthesized_rp_globals: Vec<(String, String, i64)> = Vec::new();
    let mut sico_hierarchy_overrides: HashMap<Guid, PathBuf> = HashMap::new();
    struct TempDirCleanup(PathBuf);
    impl Drop for TempDirCleanup {
        fn drop(&mut self) {
            if self.0.exists() {
                let _ = fs::remove_dir_all(&self.0);
            }
        }
    }
    let sico_hierarchy_scratch = TempDirCleanup(
        std::env::temp_dir().join(format!("unbound-desktop-sico-hier-{}", std::process::id())),
    );
    if !args.skip_scripts {
        let needs_editor_bake = !collect_rp_global_settings_guids(&project).is_empty()
            || crate::desktop_pack_helpers::project_uses_custom_render_pipeline(&project)
            || has_desktop_scripted_importer_assets(&project_root, &pack_result.assets);
        if needs_editor_bake && !editor_domain_prepared {
            if let crate::execute_method::RuntimeHandle::Owned(owned_slot) = &mut managed_runtime {
                let _ = crate::build_callbacks::prepare_editor_build_callbacks(
                    &project,
                    callback_platform,
                    None,
                    &[],
                    true,
                    false,
                    false,
                    owned_slot,
                )?;
                editor_domain_prepared = true;
            }
        }
        if editor_domain_prepared && let Some(rt) = managed_runtime.as_ref() {
            synthesized_rp_globals = bake_desktop_rp_global_settings(
                rt,
                &project,
                &asset_db,
                &discovered,
                &paths.data_dir,
                &mut pack_result,
                &mut extra_shader_files,
            )?;
            sico_hierarchy_overrides = bake_desktop_scripted_importer_assets(
                rt,
                &project,
                &asset_db,
                &discovered,
                &paths.data_dir,
                &sico_hierarchy_scratch.0,
                &mut pack_result,
                &mut extra_shader_files,
            )?;
        }
    }

    // 4. Precompile shaders into `<Data>/shaders.ushader` (v3) targeting the desktop GPU backend
    //    (now including all `.shader` files generated by ShaderGraphImporter and RP resources).
    let mut post_pack_sources = extra_shader_files.clone();
    post_pack_sources.extend(
        additional_streaming_assets
            .iter()
            .map(|a| a.source_path.clone()),
    );
    crate::package_gate::verify_player_outputs(&project, &post_pack_sources)?;

    let shader_bundle_path = paths.data_dir.join("shaders.ushader");
    let shader_summary = precompile_project_shaders(
        &project,
        &PrecompileTarget {
            target_name: "Standalone",
            device,
            extra_shader_files,
        },
        &shader_bundle_path,
    )?;
    println!(
        "Precompiled {} desktop shader(s) ({} variant(s), {} compute kernel(s), {:.2} MB{})",
        shader_summary.shader_count,
        shader_summary.variant_count,
        shader_summary.compute_kernel_count,
        shader_summary.bundle_bytes as f64 / (1024.0 * 1024.0),
        if shader_summary.from_cache {
            ", cached"
        } else {
            ""
        }
    );
    merge_precompiled_shader_headers(&shader_bundle_path, &mut pack_result.shader_headers)?;
    crate::desktop_pack_helpers::reconcile_shadergraph_entries(&mut pack_result);

    // 4a. Bake models (.umesh v3), pre-flatten YAML/scenes (.udoc LZ4), and BCn/HDR textures (.utex v3).
    bake_desktop_models(
        &project,
        &asset_db,
        &paths.data_dir,
        &mut pack_result.assets,
    )?;
    bake_desktop_yaml_documents(
        &asset_db,
        &paths.data_dir,
        &sico_hierarchy_overrides,
        &mut pack_result.scenes,
        &mut pack_result.assets,
    )?;
    drop(sico_hierarchy_scratch);
    bake_desktop_textures(&project, &paths.data_dir, &mut pack_result.assets)?;
    bake_desktop_audio_metadata(&project, &paths.data_dir, &mut pack_result.assets)?;

    // 4a2. Append `unbound-compat.json` GUID alias rows after all baking so replaced `com.unbound.*`
    //      package assets and shaders resolve by their original Unity GUIDs at runtime.
    append_compat_desktop_asset_aliases(
        &asset_db,
        &mut pack_result.assets,
        &mut pack_result.shader_guids,
    );

    // 4b. Bake `ProjectSettings/*.asset` into `<Data>/ProjectSettings/*.asset.udoc`.
    let project_settings_docs = bake_project_settings_docs(&project_root, &paths.data_dir)?;

    // 4c. Bake built-in `LegacyRuntime.ttf` and UI Toolkit default theme subset into `<Data>/Resources/`.
    stage_builtin_legacy_font(&project, &paths.data_dir)?;
    let _ = crate::desktop_pack_helpers::stage_ui_default_theme(
        &project,
        &pack_result.assets,
        &paths.data_dir,
    )?;

    // 4d. Stage StreamingAssets (project + build processor callbacks + Addressables).
    let streaming_count = stage_desktop_streaming_assets(
        &project_root,
        &project,
        args.target,
        &additional_streaming_assets,
        &paths.streaming_assets_dir,
    )?;

    // 5. Write `<Data>/pack_index.json` and binary `<Data>/boot.ubc` (`UBC1` v100).
    let audio_settings = DesktopAudioSettings::from(
        &unbound_runtime::audio::ProjectAudioSettings::read(&project_root),
    );
    let pack_index = DesktopPackIndex {
        format_version: DESKTOP_PACK_INDEX_VERSION,
        unity_version: project.version.to_string(),
        scenes: pack_result.scenes.clone(),
        assets: pack_result.assets.clone(),
        project_settings_docs,
        audio_settings,
        shader_headers: pack_result.shader_headers.clone(),
    };
    fs::write(
        paths.data_dir.join("pack_index.json"),
        serde_json::to_vec(&pack_index)?,
    )?;

    let mut boot_cfg = DesktopBootConfig {
        target_os: args.target.as_str().to_string(),
        product_name: product_name.clone(),
        bundle_id: bundle_id.clone(),
        version: version.clone(),
        is_development_build: is_dev,
        first_scene: resolved_scenes[0].0.clone(),
        build_scenes: resolved_scenes.clone(),
        disabled_modules: Vec::new(),
        shader_guids: pack_result.shader_guids.into_iter().collect(),
        shader_headers: pack_result.shader_headers.into_iter().collect(),
        assemblies: desktop_assemblies,
        has_runtime_initializer_manifest,
        runtime_initializers,
        native_plugins,
        preloaded_native_plugins,
        ..Default::default()
    };
    unbound_runtime::config::populate_desktop_boot_config(
        &project,
        "Standalone",
        device,
        &mut boot_cfg,
    );
    crate::desktop_pack_helpers::apply_post_preprocess_boot_overrides(
        &post_preprocess_preloaded,
        &synthesized_rp_globals,
        &mut boot_cfg,
    )?;
    // Ensure Standalone OS & build-mode scripting defines match the compiled player assemblies.
    normalize_standalone_target_defines(
        &mut boot_cfg.scripting_defines,
        args.target,
        is_dev,
        &args.extra_scripting_defines,
    );
    fs::write(paths.data_dir.join("boot.ubc"), boot_cfg.encode_ubc1())?;

    // 6. Stage slim native `unbound-player` binary directly as `<ProductName>[.exe]` (stripping
    //    debug info only for local host release builds), slim `managed-player/`, and target CoreCLR `dotnet/`.
    stage_player_binary(
        &paths,
        args.target,
        &playback.player_binary,
        is_dev,
        playback.from_template,
    )?;
    stage_managed_player(&paths, args.target, &playback.managed_dir, is_dev)?;
    stage_bundled_dotnet(&playback.dotnet_dir, args.target, &paths.dotnet_dir)?;

    // 7. Pure-Rust cross-OS icon/metadata injection and macOS `.app` bundle metadata (zero wrapper scripts!).
    stage_window_icon(&project_root, &project, &paths.data_dir);
    if args.target == DesktopTarget::Windows {
        patch_windows_player_executable(
            &project_root,
            &project,
            &paths,
            &product_name,
            &version,
            is_dev,
        )?;
    }
    let icon_file = if args.target == DesktopTarget::Macos {
        stage_macos_app_icon(&project_root, &project, &paths.resources_dir)
    } else {
        None
    };
    if args.target == DesktopTarget::Macos {
        write_macos_bundle_metadata(
            &paths,
            &MacosPlistMetadata {
                product_name: product_name.clone(),
                executable_name: paths.executable_name.clone(),
                bundle_id: bundle_id.clone(),
                version: version.clone(),
                min_macos_version,
                icon_file,
            },
        )?;
    }

    let artifact_path =
        fs::canonicalize(&paths.bundle_root).unwrap_or_else(|_| paths.bundle_root.clone());
    let executable_path =
        fs::canonicalize(&paths.executable_path).unwrap_or_else(|_| paths.executable_path.clone());
    let scene_paths: Vec<String> = resolved_scenes.iter().map(|(p, _)| p.clone()).collect();
    let packed_assets = pack_index.scenes.len() + pack_index.assets.len() + streaming_count;
    let duration_ms = started.elapsed().as_millis() as u64;

    let manifest = json!({
        "format": DESKTOP_STANDALONE_FORMAT,
        "target": args.target.as_str(),
        "productName": product_name,
        "bundleId": bundle_id,
        "version": version,
        "configuration": config_label,
        "development": is_dev,
        "scenes": scene_paths,
        "compiledAssemblies": compiled_assemblies,
        "packedAssets": packed_assets,
        "shaderCount": shader_summary.shader_count,
        "shaderVariantCount": shader_summary.variant_count,
        "executable": paths.executable_name,
    });
    fs::write(
        paths.data_dir.join("manifest.json"),
        serde_json::to_string_pretty(&manifest)?,
    )?;

    // Ad-hoc sign the completed macOS `.app` bundle on macOS hosts after all bundle files
    // (`Contents/MacOS/<Executable>`, `Info.plist`, `PkgInfo`, and `Contents/Resources/**`)
    // have been written so `codesign --verify --deep --strict` passes without re-signing
    // nested already-signed `.NET` dylibs.
    if args.target == DesktopTarget::Macos {
        sign_macos_app_bundle(&paths.bundle_root)?;
    }

    if callbacks_state.has_postprocess() {
        let rt = managed_runtime.get_or_init()?;
        let invoked = crate::build_callbacks::invoke_build_callbacks(
            rt,
            "postprocess",
            callback_platform,
            None,
            &artifact_path,
            None,
            !is_dev,
            false,
            0,
            started.elapsed().as_secs_f64() * 1000.0,
            true,
        )?;
        if !invoked.is_empty() {
            println!("Postprocess build callbacks: {}", invoked.join(", "));
        }
    }

    println!(
        "Built standalone {} player in {:.2}s ({} scene(s), {} assembly(ies), {} packed item(s))",
        args.target.as_str(),
        duration_ms as f64 / 1000.0,
        scene_paths.len(),
        compiled_assemblies.len(),
        packed_assets
    );
    println!("Artifact: {}", artifact_path.display());

    Ok(DesktopBuildReport {
        target: args.target.as_str().to_string(),
        artifact_path,
        executable_path,
        product_name,
        bundle_id,
        version,
        development: is_dev,
        scenes: scene_paths,
        compiled_assemblies,
        packed_assets,
        duration_ms,
    })
}

fn ensure_define(defines: &mut Vec<String>, name: &str) {
    if !defines.iter().any(|d| d == name) {
        defines.push(name.to_string());
    }
}

/// Ensures target-OS Standalone scripting defines (`UNITY_STANDALONE`, `UNITY_64`, and the
/// target OS's `UNITY_STANDALONE_{LINUX,WIN,OSX}`) match `target`, stripping any other desktop
/// OS defines so cross-OS builds never mix host and target defines.
fn normalize_standalone_target_defines(
    defines: &mut Vec<String>,
    target: DesktopTarget,
    development: bool,
    extra_scripting_defines: &[String],
) {
    let target_os_define = target.standalone_os_define();
    let target_platform_define = match target {
        DesktopTarget::Macos => "PLATFORM_STANDALONE_OSX",
        DesktopTarget::Linux => "PLATFORM_STANDALONE_LINUX",
        DesktopTarget::Windows => "PLATFORM_STANDALONE_WIN",
    };
    defines.retain(|d| {
        if matches!(
            d.as_str(),
            "UNITY_STANDALONE_LINUX" | "UNITY_STANDALONE_WIN" | "UNITY_STANDALONE_OSX"
        ) {
            return d == target_os_define;
        }
        if matches!(
            d.as_str(),
            "PLATFORM_STANDALONE_LINUX" | "PLATFORM_STANDALONE_WIN" | "PLATFORM_STANDALONE_OSX"
        ) {
            return d == target_platform_define;
        }
        if d == "UNITY_STANDALONE_LINUX_API" && target != DesktopTarget::Linux {
            return false;
        }
        true
    });
    ensure_define(defines, "UNITY_STANDALONE");
    ensure_define(defines, "UNITY_64");
    ensure_define(defines, target_os_define);
    if development {
        ensure_define(defines, "DEVELOPMENT_BUILD");
        ensure_define(defines, "DEBUG");
    } else {
        defines.retain(|d| d != "DEVELOPMENT_BUILD" && d != "DEBUG");
    }
    for extra in extra_scripting_defines {
        let trimmed = extra.trim();
        if !trimmed.is_empty() {
            ensure_define(defines, trimmed);
        }
    }
}

fn resolve_explicit_scenes(
    project_root: &Path,
    asset_db: &unbound_project::AssetDb,
    explicit_scenes: &[String],
) -> Result<Vec<(String, String)>> {
    let canon_root = fs::canonicalize(project_root).unwrap_or_else(|_| project_root.to_path_buf());
    let mut out = Vec::with_capacity(explicit_scenes.len());
    let mut seen = BTreeSet::new();
    for raw in explicit_scenes {
        let unity_path = validate_relative_unity_path(raw)?;
        if !unity_path.to_ascii_lowercase().ends_with(".unity") {
            bail!("scene override '{raw}' must be a .unity scene path");
        }
        let abs = project_root.join(&unity_path);
        if !abs.is_file() {
            bail!("scene override '{unity_path}' does not exist in project");
        }
        let canon = fs::canonicalize(&abs)?;
        if !canon.starts_with(&canon_root) {
            bail!("scene override '{raw}' resolves outside the project root");
        }
        if !seen.insert(unity_path.clone()) {
            continue;
        }
        let guid = asset_db
            .by_path(&unity_path)
            .map(|a| a.guid.to_string())
            .or_else(|| {
                read_meta_guid(Path::new(&format!("{}.meta", abs.display()))).map(|g| g.to_string())
            })
            .unwrap_or_else(|| synthetic_guid_for_path(&unity_path));
        out.push((unity_path, guid));
    }
    Ok(out)
}

fn resolve_default_build_scenes(
    project_root: &Path,
    project: &Project,
    asset_db: &unbound_project::AssetDb,
    discovered_scenes: &[(String, PathBuf)],
) -> Vec<(String, String)> {
    let enabled_from_settings: Vec<(String, String)> = project
        .settings
        .build_scenes
        .iter()
        .filter(|s| s.enabled && !s.path.is_empty() && project_root.join(&s.path).is_file())
        .map(|s| (s.path.replace('\\', "/"), s.guid.to_string()))
        .collect();
    if !enabled_from_settings.is_empty() {
        return enabled_from_settings;
    }

    discovered_scenes
        .iter()
        .map(|(unity_path, abs)| {
            let guid = asset_db
                .by_path(unity_path)
                .map(|a| a.guid.to_string())
                .or_else(|| {
                    read_meta_guid(Path::new(&format!("{}.meta", abs.display())))
                        .map(|g| g.to_string())
                })
                .unwrap_or_else(|| synthetic_guid_for_path(unity_path));
            (unity_path.clone(), guid)
        })
        .collect()
}

fn validate_relative_unity_path(raw: &str) -> Result<String> {
    let trimmed = raw.trim().replace('\\', "/");
    if trimmed.is_empty() {
        bail!("scene path must not be empty");
    }
    let path = Path::new(&trimmed);
    if path.is_absolute() {
        bail!("scene path '{raw}' must be relative to the project root (e.g. Assets/Main.unity)");
    }
    for comp in path.components() {
        if matches!(
            comp,
            Component::ParentDir | Component::RootDir | Component::Prefix(_)
        ) {
            bail!("scene path '{raw}' must not contain path traversal segments");
        }
    }
    Ok(trimmed)
}

fn synthetic_guid_for_path(unity_path: &str) -> String {
    let hash = blake3::hash(unity_path.as_bytes());
    let bytes = hash.as_bytes();
    let mut s = String::with_capacity(32);
    for b in &bytes[..16] {
        use std::fmt::Write as _;
        let _ = write!(&mut s, "{b:02x}");
    }
    s
}

fn ensure_safe_relative_path(rel: &Path) -> Result<()> {
    for comp in rel.components() {
        if matches!(
            comp,
            Component::ParentDir | Component::RootDir | Component::Prefix(_)
        ) {
            bail!(
                "unsafe path component encountered while staging '{}'",
                rel.display()
            );
        }
    }
    Ok(())
}

fn is_desktop_source_only_asset(path: &Path) -> bool {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    matches!(
        ext.as_str(),
        "cs" | "asmdef"
            | "asmref"
            | "rsp"
            | "meta"
            | "dll"
            | "so"
            | "dylib"
            | "bundle"
            | "a"
            | "lib"
            | "pdb"
            | "mdb"
            | "cginc"
            | "hlsl"
            | "glslinc"
            | "shadersubgraph"
            | "raytrace"
    )
}

pub(crate) fn is_desktop_shader_source(path: &Path) -> bool {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    matches!(ext.as_str(), "shader" | "shadergraph" | "compute")
}

/// Extracts only `#pragma kernel ...` declaration lines from a `.compute` shader source so
/// standalone players register kernel names without shipping raw HLSL source files.
fn extract_compute_kernel_pragmas(path: &Path) -> String {
    let Ok(text) = fs::read_to_string(path) else {
        return String::new();
    };
    let mut out = String::new();
    for line in text.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("#pragma")
            && rest.trim_start().starts_with("kernel")
        {
            out.push_str(trimmed);
            out.push('\n');
        }
    }
    out
}

pub(crate) struct DesktopPackResult {
    pub(crate) scenes: Vec<DesktopPackedScene>,
    pub(crate) assets: Vec<DesktopPackedAsset>,
    pub(crate) shader_guids: BTreeMap<String, String>,
    pub(crate) shader_headers: BTreeMap<String, String>,
}

fn stage_desktop_scenes_and_assets(
    project: &Project,
    discovered: &crate::asset_discovery::DiscoveredAssets,
    resolved_scenes: &[(String, String)],
    data_dir: &Path,
) -> Result<DesktopPackResult> {
    let scenes_dir = data_dir.join("scenes");
    fs::create_dir_all(&scenes_dir)?;

    let mut packed_scenes = Vec::with_capacity(resolved_scenes.len());
    let mut scene_file_set = BTreeSet::new();
    for (idx, (unity_path, guid)) in resolved_scenes.iter().enumerate() {
        let src = project.root.join(unity_path);
        if !src.is_file() {
            bail!("build scene '{unity_path}' does not exist");
        }
        scene_file_set.insert(src.clone());
        let pack_rel = format!("scenes/{idx}.unity");
        fs::copy(&src, data_dir.join(&pack_rel))
            .with_context(|| format!("staging scene {}", src.display()))?;
        packed_scenes.push(DesktopPackedScene {
            build_index: idx,
            unity_path: unity_path.clone(),
            pack_path: pack_rel,
            guid: guid.clone(),
        });
    }

    let standalone_lighting = project.settings.lighting_encodings("Standalone");
    let mut pack_result = DesktopPackResult {
        scenes: packed_scenes,
        assets: Vec::new(),
        shader_guids: BTreeMap::new(),
        shader_headers: BTreeMap::new(),
    };
    let mut seen_guids = BTreeSet::new();

    for asset_path in &discovered.all_reachable_files {
        if scene_file_set.contains(asset_path) {
            continue;
        }
        stage_desktop_asset_entry(
            project,
            discovered,
            asset_path,
            data_dir,
            standalone_lighting,
            &mut seen_guids,
            &mut pack_result,
        )?;
    }

    pack_result
        .assets
        .sort_by(|a, b| a.unity_path.cmp(&b.unity_path));

    Ok(pack_result)
}

pub(crate) fn stage_desktop_asset_entry(
    project: &Project,
    discovered: &crate::asset_discovery::DiscoveredAssets,
    asset_path: &Path,
    data_dir: &Path,
    standalone_lighting: unbound_compat::LightingEncodings,
    seen_guids: &mut BTreeSet<String>,
    pack_result: &mut DesktopPackResult,
) -> Result<bool> {
    if !asset_path.is_file()
        || is_excluded_runtime_asset(asset_path)
        || is_desktop_source_only_asset(asset_path)
    {
        return Ok(false);
    }
    let unity_path = if let Some(u) = discovered.path_to_unity.get(asset_path) {
        u.clone()
    } else if let Ok(rel) = asset_path.strip_prefix(&project.root) {
        rel.to_string_lossy().replace('\\', "/")
    } else {
        return Ok(false);
    };
    if has_editor_segment(&unity_path)
        || has_test_segment(&unity_path, false)
        || has_native_bundle_segment(&unity_path)
        || unity_path.starts_with("Assets/StreamingAssets/")
    {
        return Ok(false);
    }
    let Some(guid) = discovered.path_to_guid.get(asset_path) else {
        return Ok(false);
    };
    let guid_str = guid.to_string();
    if !seen_guids.insert(guid_str.clone()) {
        return Ok(false);
    }

    // Shader & compute sources are never written as raw files into `<Data>/`; their names,
    // GUIDs, and stripped ShaderLab headers are stored in `boot.ubc` / `pack_index.json`,
    // while compiled WGSL programs live in `shaders.ushader`.
    if is_desktop_shader_source(asset_path) {
        let ext = asset_path
            .extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
            .unwrap_or_default();
        if ext == "compute" {
            let kernel_stub = extract_compute_kernel_pragmas(asset_path);
            if !kernel_stub.is_empty() {
                pack_result
                    .shader_headers
                    .insert(unity_path.clone(), kernel_stub);
            }
            pack_result.assets.push(DesktopPackedAsset {
                guid: guid_str,
                unity_path,
                pack_path: String::new(),
                kind: "compute".to_string(),
                main_file_id: 7200000,
                main_name: asset_path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .map(str::to_string),
                shader_name: None,
                texture: None,
                audio: None,
            });
        } else {
            let shader_name =
                extract_packed_shader_metadata(asset_path, &mut pack_result.shader_headers);
            if let Some(ref sname) = shader_name {
                pack_result
                    .shader_guids
                    .insert(guid_str.clone(), sname.clone());
            }
            pack_result.assets.push(DesktopPackedAsset {
                guid: guid_str,
                unity_path,
                pack_path: String::new(),
                kind: "shader".to_string(),
                main_file_id: 4800000,
                main_name: shader_name.clone(),
                shader_name,
                texture: None,
                audio: None,
            });
        }
        return Ok(true);
    }

    let mut kind = packed_asset_kind(asset_path);
    if kind == "unknown" && is_scripted_importer_meta(asset_path) {
        kind = "text";
    }

    let pack_rel = format!("assets/{unity_path}");
    ensure_safe_relative_path(Path::new(&pack_rel))?;

    // Models and textures are baked directly from their source paths into `.umesh`/`.utex`
    // (never leaving raw `.fbx`/`.psd`/image copies behind); all other assets copy to `<Data>/`.
    let deferred_bake = matches!(kind, "model" | "texture");
    if !deferred_bake {
        let dest = data_dir.join(&pack_rel);
        if let Some(parent) = dest.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::copy(asset_path, &dest)
            .with_context(|| format!("packing asset {}", asset_path.display()))?;
    }

    let texture = if kind == "texture" {
        parse_desktop_texture_meta(asset_path, standalone_lighting)
    } else {
        None
    };
    let main_file_id = if kind == "yaml" {
        read_yaml_first_file_id(asset_path)
    } else {
        0
    };

    pack_result.assets.push(DesktopPackedAsset {
        guid: guid_str,
        unity_path,
        pack_path: pack_rel,
        kind: kind.to_string(),
        main_file_id,
        main_name: None,
        shader_name: None,
        texture,
        audio: None,
    });
    Ok(true)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DesktopBakeScriptedAssetsResponse {
    #[serde(default)]
    baked_guids: Vec<String>,
    #[serde(default)]
    baked_sico_assets: Vec<crate::desktop_pack_helpers::BakedSicoAsset>,
    #[serde(default)]
    synthesized_rp_globals: Vec<crate::desktop_pack_helpers::SynthesizedRpGlobal>,
}

fn is_desktop_scripted_importer_entry(project_root: &Path, entry: &DesktopPackedAsset) -> bool {
    let lower_path = entry.unity_path.to_ascii_lowercase();
    let is_shadergraph =
        lower_path.ends_with(".shadergraph") || lower_path.ends_with(".shadersubgraph");
    if is_shadergraph {
        return true;
    }
    if !matches!(entry.kind.as_str(), "text" | "unknown" | "texture") {
        return false;
    }
    let src_path = project_root.join(&entry.unity_path);
    if is_scripted_importer_meta(&src_path) {
        return true;
    }
    entry.kind != "texture"
        && !src_path.is_file()
        && entry.unity_path.starts_with("Packages/")
        && !matches!(
            Path::new(&entry.unity_path)
                .extension()
                .and_then(|e| e.to_str())
                .map(|s| s.to_ascii_lowercase())
                .as_deref(),
            Some("txt" | "json" | "xml" | "bytes" | "yaml" | "yml" | "csv" | "md")
        )
}

fn has_desktop_scripted_importer_assets(
    project_root: &Path,
    assets: &[DesktopPackedAsset],
) -> bool {
    assets
        .iter()
        .any(|entry| is_desktop_scripted_importer_entry(project_root, entry))
}

/// Runs Editor `ScriptedImporter`s (`.shadergraph`, `.inputactions`, custom `ScriptedImporter`
/// assets) so ShaderGraph generates `.shader` files into `Library/Unbound/GeneratedShaders/`
/// before shader precompilation and custom scripted assets become standard Unity YAML documents
/// baked into `.udoc` binaries.
fn bake_desktop_scripted_importer_assets(
    runtime: &unbound_host::ManagedRuntime,
    project: &Project,
    asset_db: &unbound_project::AssetDb,
    discovered: &crate::asset_discovery::DiscoveredAssets,
    data_dir: &Path,
    hierarchy_scratch_dir: &Path,
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<HashMap<Guid, PathBuf>> {
    let mut items = Vec::new();
    let mut shadergraph_guids: BTreeSet<String> = BTreeSet::new();
    let scratch_dir =
        std::env::temp_dir().join(format!("unbound-desktop-scripted-{}", std::process::id()));
    let mut created_scratch = false;

    for entry in pack_result.assets.iter() {
        if !is_desktop_scripted_importer_entry(&project.root, entry) {
            continue;
        }
        let lower_path = entry.unity_path.to_ascii_lowercase();
        let is_shadergraph =
            lower_path.ends_with(".shadergraph") || lower_path.ends_with(".shadersubgraph");
        let (output_path, sico_output_path, hierarchy_output_path) = if is_shadergraph {
            shadergraph_guids.insert(entry.guid.to_ascii_lowercase());
            if !created_scratch {
                fs::create_dir_all(&scratch_dir)?;
                created_scratch = true;
            }
            (
                scratch_dir.join(format!("{}.yaml", entry.guid)),
                String::new(),
                String::new(),
            )
        } else if !entry.pack_path.is_empty() {
            let out = data_dir.join(&entry.pack_path);
            let sico_out = data_dir.join(format!("{}.sico", entry.pack_path));
            let hier_out = hierarchy_scratch_dir.join(format!("{}.prefab.yaml", entry.guid));
            (
                out,
                sico_out.to_string_lossy().into_owned(),
                hier_out.to_string_lossy().into_owned(),
            )
        } else {
            continue;
        };
        items.push(json!({
            "guid": entry.guid,
            "outputPath": output_path.to_string_lossy(),
            "sicoOutputPath": sico_output_path,
            "hierarchyOutputPath": hierarchy_output_path,
        }));
    }
    if items.is_empty() {
        return Ok(HashMap::new());
    }
    let resp_res: Result<DesktopBakeScriptedAssetsResponse> = runtime
        .call("bake-scripted-assets", &json!({ "assets": items }))
        .context("baking ScriptedImporter assets for desktop player");
    if created_scratch {
        let _ = fs::remove_dir_all(&scratch_dir);
    }
    let resp = resp_res?;
    if !resp.baked_guids.is_empty() {
        let baked: BTreeSet<String> = resp
            .baked_guids
            .into_iter()
            .map(|g| g.to_ascii_lowercase())
            .collect();
        for entry in pack_result.assets.iter_mut() {
            let lower = entry.guid.to_ascii_lowercase();
            if baked.contains(&lower)
                && !shadergraph_guids.contains(&lower)
                && !entry.pack_path.is_empty()
            {
                entry.kind = "yaml".to_string();
                entry.main_file_id = read_yaml_first_file_id(&data_dir.join(&entry.pack_path));
            }
        }
        println!(
            "Baked {} ScriptedImporter asset(s) for desktop player",
            baked.len()
        );
    }
    if resp.baked_sico_assets.is_empty() {
        return Ok(HashMap::new());
    }
    crate::desktop_pack_helpers::apply_baked_sico_assets(
        project,
        asset_db,
        discovered,
        data_dir,
        &resp.baked_sico_assets,
        pack_result,
        extra_shader_files,
    )
}

fn collect_rp_global_settings_guids(project: &Project) -> BTreeSet<String> {
    let graphics_path = project.root.join("ProjectSettings/GraphicsSettings.asset");
    let Ok(docs) = unbound_scene::read_documents(&graphics_path) else {
        return BTreeSet::new();
    };
    let mut global_guids: BTreeSet<String> = BTreeSet::new();
    for doc in &docs {
        if let Some(map) = doc
            .body
            .get("m_RenderPipelineGlobalSettingsMap")
            .and_then(unbound_yaml::Value::as_map)
        {
            for (_, val) in map.iter() {
                if let Some(g) = val
                    .get("guid")
                    .and_then(unbound_yaml::Value::as_str)
                    .map(|s| s.trim().to_ascii_lowercase())
                    .filter(|s| s.len() == 32)
                {
                    global_guids.insert(g);
                }
            }
        }
    }
    global_guids
}

/// Populates missing `IRenderPipelineGraphicsSettings` containers on every
/// `RenderPipelineGlobalSettings` asset registered in `ProjectSettings/GraphicsSettings.asset`
/// (matching the Editor's build pipeline) and stages any newly referenced resources (such as
/// URP SSAO shaders and BlueNoise textures) before shader precompilation and `.utex`/`.udoc` baking.
fn bake_desktop_rp_global_settings(
    runtime: &unbound_host::ManagedRuntime,
    project: &Project,
    asset_db: &unbound_project::AssetDb,
    discovered: &crate::asset_discovery::DiscoveredAssets,
    data_dir: &Path,
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<Vec<(String, String, i64)>> {
    let global_guids = collect_rp_global_settings_guids(project);
    let custom_rp_guids =
        crate::desktop_pack_helpers::collect_custom_render_pipeline_guids(project);
    let uses_custom_rp = !custom_rp_guids.is_empty();
    if global_guids.is_empty() && !uses_custom_rp {
        return Ok(Vec::new());
    }

    let mut items = Vec::new();
    let mut staged_outputs: Vec<PathBuf> = Vec::new();
    for entry in &pack_result.assets {
        let lower = entry.guid.to_ascii_lowercase();
        if global_guids.contains(&lower) && !entry.pack_path.is_empty() {
            let out_path = data_dir.join(&entry.pack_path);
            items.push(json!({
                "guid": entry.guid,
                "outputPath": out_path.to_string_lossy(),
            }));
            staged_outputs.push(out_path);
        }
    }
    let fallback_dir = data_dir.join("assets/UnboundGenerated/RPGlobalSettings");
    if items.is_empty() && !uses_custom_rp {
        return Ok(Vec::new());
    }

    let resp: DesktopBakeScriptedAssetsResponse = runtime
        .call(
            "bake-rp-global-settings",
            &json!({
                "assets": items,
                "fallbackOutputDir": fallback_dir.to_string_lossy(),
                "customPipelineGuids": custom_rp_guids,
            }),
        )
        .context("populating RenderPipelineGlobalSettings assets for desktop player")?;

    if !resp.baked_guids.is_empty() {
        let mut ref_guids = Vec::new();
        for path in &staged_outputs {
            if let Ok(yaml) = fs::read_to_string(path) {
                ref_guids.extend(scan_yaml_guid_references(&yaml));
            }
        }
        let extra_staged = crate::desktop_pack_helpers::stage_transitive_guids(
            project,
            asset_db,
            discovered,
            data_dir,
            ref_guids,
            pack_result,
            extra_shader_files,
        )?;
        if extra_staged > 0 {
            pack_result
                .assets
                .sort_by(|a, b| a.unity_path.cmp(&b.unity_path));
        }
        println!(
            "Populated {} RenderPipelineGlobalSettings asset(s) (+{} resource(s)) for desktop player",
            resp.baked_guids.len(),
            extra_staged
        );
    }

    if resp.synthesized_rp_globals.is_empty() {
        return Ok(Vec::new());
    }
    crate::desktop_pack_helpers::stage_synthesized_rp_globals(
        project,
        asset_db,
        discovered,
        data_dir,
        &resp.synthesized_rp_globals,
        pack_result,
        extra_shader_files,
    )
}

/// Scans a Unity YAML document for 32-hex `guid: <hex>` asset references.
pub(crate) fn scan_yaml_guid_references(text: &str) -> BTreeSet<String> {
    let mut out = BTreeSet::new();
    let bytes = text.as_bytes();
    let mut i = 0usize;
    while i + 37 <= bytes.len() {
        if &bytes[i..i + 5] == b"guid:" {
            let mut j = i + 5;
            while j < bytes.len() && bytes[j] == b' ' {
                j += 1;
            }
            if j + 32 <= bytes.len()
                && bytes[j..j + 32].iter().all(|b| b.is_ascii_hexdigit())
                && (j + 32 == bytes.len() || !bytes[j + 32].is_ascii_hexdigit())
            {
                if let Ok(s) = std::str::from_utf8(&bytes[j..j + 32]) {
                    out.insert(s.to_ascii_lowercase());
                }
                i = j + 32;
                continue;
            }
        }
        i += 1;
    }
    out
}

fn parse_desktop_texture_meta(
    asset_path: &Path,
    lighting: unbound_compat::LightingEncodings,
) -> Option<DesktopPackedTextureMeta> {
    let meta_path = PathBuf::from(format!("{}.meta", asset_path.display()));
    let meta_text = fs::read_to_string(&meta_path).ok()?;
    let meta = unbound_yaml::parse_meta_value(&meta_text).ok()?;
    let settings = unbound_assets::texture::TextureSettings::read(&meta, "Standalone");
    let mut sprites = Vec::new();
    if let Some(imp) = meta.get("TextureImporter")
        && settings.texture_type == unbound_assets::texture::TextureType::Sprite
    {
        let dims = fs::read(asset_path)
            .ok()
            .and_then(|bytes| unbound_assets::texture::guid_only_image_size(asset_path, &bytes))
            .unwrap_or((1, 1));
        let imported_dims =
            unbound_assets::texture::imported_2d_dimensions(dims.0, dims.1, &settings);
        let tex_name = asset_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("");
        let defs = unbound_assets::sprite::read_sprites(
            imp,
            &settings.sprite,
            tex_name,
            dims,
            imported_dims,
        );
        let is_polygon = settings.sprite.mode == unbound_assets::sprite::SpriteMode::Polygon;
        sprites.reserve(defs.len());
        for d in defs {
            sprites.push(DesktopPackedSpriteMeta {
                file_id: d.file_id,
                name: d.name,
                sprite_id: d.sprite_id,
                rect: [
                    d.texture_rect.x,
                    d.texture_rect.y,
                    d.texture_rect.width,
                    d.texture_rect.height,
                ],
                pivot: d.pivot,
                border: d.border,
                pixels_per_unit: d.texture_pixels_per_unit,
                mesh_type: d.mesh_type as i32,
                polygon: is_polygon,
            });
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
            unbound_assets::texture::usage_mode::NORMALMAP_DXT5NM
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
    Some(DesktopPackedTextureMeta {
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

fn bake_desktop_models(
    project: &Project,
    db: &unbound_project::AssetDb,
    data_dir: &Path,
    assets: &mut [DesktopPackedAsset],
) -> Result<()> {
    use unbound_assets::Importer as _;

    struct ModelJob {
        index: usize,
        guid: Guid,
        unity_path: String,
        old_pack_path: String,
        source_path: PathBuf,
    }

    let mut jobs = Vec::new();
    for (idx, entry) in assets.iter().enumerate() {
        if entry.kind != "model" {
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

    let cache_dir = project.unbound_dir().join("desktop-model-cache");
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

    let results: Vec<Result<(usize, String, Vec<u8>)>> = jobs
        .into_par_iter()
        .map(|job| {
            let source_bytes = fs::read(&job.source_path)
                .with_context(|| format!("reading model {}", job.source_path.display()))?;
            let meta_path = PathBuf::from(format!("{}.meta", job.source_path.display()));
            let meta_bytes = fs::read(&meta_path).unwrap_or_default();

            let mut hasher = blake3::Hasher::new();
            hasher.update(&DESKTOP_UMESH_CACHE_VERSION.to_le_bytes());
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
                    unbound_runtime::models::documents(job.guid, &job.unity_path, &imported, db);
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
            Ok((job.index, new_pack_path, umesh_bytes))
        })
        .collect();

    let mut baked = 0usize;
    for res in results {
        let (idx, new_pack, bytes) =
            res.context("baking model asset into desktop .umesh v3 blob")?;
        let new_file = data_dir.join(&new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &bytes)?;
        assets[idx].pack_path = new_pack;
        if let Ok(fid) = unbound_bundle::umesh::read_main_file_id(&bytes) {
            assets[idx].main_file_id = fid;
        }
        baked += 1;
    }
    if baked > 0 {
        println!(
            "Baked {baked} model(s) into .umesh v3 blobs ({} cached)",
            cached_hits.load(Ordering::Relaxed)
        );
    }
    Ok(())
}

fn append_compat_desktop_asset_aliases(
    asset_db: &unbound_project::AssetDb,
    assets: &mut Vec<DesktopPackedAsset>,
    shader_guids: &mut BTreeMap<String, String>,
) {
    let by_primary_guid: HashMap<String, usize> = assets
        .iter()
        .enumerate()
        .map(|(idx, entry)| (entry.guid.to_ascii_lowercase(), idx))
        .collect();
    let mut existing_guids: BTreeSet<String> = by_primary_guid.keys().cloned().collect();
    let mut additions: Vec<DesktopPackedAsset> = Vec::new();
    for (alias_guid, target_asset) in asset_db.guid_aliases() {
        let alias_key = alias_guid.to_string().to_ascii_lowercase();
        let primary_key = target_asset.guid.to_string().to_ascii_lowercase();
        if let Some(shader_name) = shader_guids.get(&primary_key).cloned() {
            shader_guids.entry(alias_key.clone()).or_insert(shader_name);
        }
        if existing_guids.contains(&alias_key) {
            continue;
        }
        if let Some(&idx) = by_primary_guid.get(&primary_key) {
            let src = &assets[idx];
            additions.push(DesktopPackedAsset {
                guid: alias_key.clone(),
                unity_path: src.unity_path.clone(),
                pack_path: src.pack_path.clone(),
                kind: src.kind.clone(),
                main_file_id: src.main_file_id,
                main_name: src.main_name.clone(),
                shader_name: src.shader_name.clone(),
                texture: src.texture.clone(),
                audio: src.audio.clone(),
            });
            existing_guids.insert(alias_key);
        }
    }
    additions.sort_by(|a, b| a.unity_path.cmp(&b.unity_path).then(a.guid.cmp(&b.guid)));
    assets.extend(additions);
}

fn bake_desktop_yaml_documents(
    asset_db: &unbound_project::AssetDb,
    data_dir: &Path,
    sico_hierarchy_overrides: &HashMap<Guid, PathBuf>,
    packed_scenes: &mut [DesktopPackedScene],
    assets: &mut [DesktopPackedAsset],
) -> Result<()> {
    let mut by_guid: HashMap<Guid, PathBuf> = HashMap::with_capacity(assets.len());
    for entry in assets.iter() {
        if !entry.pack_path.is_empty()
            && let Some(guid) = Guid::parse(&entry.guid)
        {
            by_guid.insert(guid, data_dir.join(&entry.pack_path));
        }
    }
    // Override baked SICO asset GUIDs with their exported GameObject hierarchy YAML so Prefab
    // Variants and scene instances targeting ScriptedImporter prefabs (e.g. `.psb`) flatten cleanly.
    for (guid, hierarchy_path) in sico_hierarchy_overrides {
        by_guid.insert(*guid, hierarchy_path.clone());
    }
    // Seed `unbound-compat.json` alias GUIDs into `by_guid` so PrefabInstance flattening resolves
    // references to replaced `com.unbound.*` packages via their original Unity GUIDs.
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

    // 1. Pre-flatten and encode scenes into `.udoc` while all `.prefab` YAML sources are still present.
    let scene_results: Vec<Option<(usize, String, String, Vec<u8>)>> = packed_scenes
        .par_iter()
        .enumerate()
        .map(|(idx, scene)| {
            let src = data_dir.join(&scene.pack_path);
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

    // 2. Pre-flatten and encode YAML assets and prefabs in parallel.
    let asset_jobs: Vec<(usize, String, String, String, PathBuf)> = assets
        .iter()
        .enumerate()
        .filter_map(|(idx, entry)| {
            if !matches!(entry.kind.as_str(), "yaml" | "prefab") {
                return None;
            }
            if entry.pack_path.is_empty()
                || entry.pack_path.ends_with(".udoc")
                || entry.pack_path.ends_with(".umesh")
            {
                return None;
            }
            let src = data_dir.join(&entry.pack_path);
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
            // Keep LightingDataAsset (1120) and LightProbes (258) as raw YAML/binary so the
            // `lighting-data` native RPC parses them directly.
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
    for (idx, old_pack, new_pack, bytes) in scene_results.into_iter().flatten() {
        let old_file = data_dir.join(&old_pack);
        let new_file = data_dir.join(&new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &bytes)?;
        let _ = fs::remove_file(&old_file);
        packed_scenes[idx].pack_path = new_pack;
        baked_scenes += 1;
    }

    let mut baked_assets = 0usize;
    for item in asset_results.into_iter().flatten() {
        let old_file = data_dir.join(&item.old_pack);
        let new_file = data_dir.join(&item.new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &item.bytes)?;
        let _ = fs::remove_file(&old_file);
        assets[item.idx].pack_path = item.new_pack;
        if item.prefab_root_id != 0 {
            assets[item.idx].main_file_id = item.prefab_root_id;
            assets[item.idx].main_name = item.prefab_root_name;
        }
        baked_assets += 1;
    }
    if baked_scenes > 0 || baked_assets > 0 {
        println!(
            "Baked {baked_scenes} scene(s) and {baked_assets} YAML asset(s) into .udoc binaries"
        );
    }
    Ok(())
}

fn bake_desktop_textures(
    project: &Project,
    data_dir: &Path,
    assets: &mut [DesktopPackedAsset],
) -> Result<()> {
    use unbound_assets::texture::{BlockFormat, TextureFormat, TextureSettings, TextureType};
    use unbound_bundle::utex::{UTEX_FORMAT_VERSION, UtexDimension, UtexFormat};

    let lighting = project.settings.lighting_encodings("Standalone");
    let hdr_encoding_tag = |enc: unbound_compat::HdrEncoding| -> u8 {
        match enc {
            unbound_compat::HdrEncoding::Native => 0,
            unbound_compat::HdrEncoding::DoubleLdr => 1,
            unbound_compat::HdrEncoding::Rgbm => 2,
        }
    };

    struct TexJob {
        index: usize,
        old_pack_path: String,
        source_path: PathBuf,
    }

    let mut jobs = Vec::new();
    for (idx, entry) in assets.iter().enumerate() {
        if entry.kind != "texture" {
            continue;
        }
        let source_path = resolve_unity_source_path(project, &entry.unity_path);
        if !source_path.is_file() {
            continue;
        }
        jobs.push(TexJob {
            index: idx,
            old_pack_path: entry.pack_path.clone(),
            source_path,
        });
    }
    if jobs.is_empty() {
        return Ok(());
    }

    let cache_dir = project.unbound_dir().join("desktop-tex-cache");
    fs::create_dir_all(&cache_dir)?;
    let cached_hits = AtomicUsize::new(0);
    let total_rgba_bytes = AtomicUsize::new(0);
    let total_packed_bytes = AtomicUsize::new(0);

    let results: Vec<Option<(usize, String, Vec<u8>)>> = jobs
        .into_par_iter()
        .map(|job| {
            let source_bytes = fs::read(&job.source_path).ok()?;
            let meta_path = PathBuf::from(format!("{}.meta", job.source_path.display()));
            let meta_bytes = fs::read(&meta_path).unwrap_or_default();

            let mut hasher = blake3::Hasher::new();
            hasher.update(&DESKTOP_UTEX_CACHE_VERSION.to_le_bytes());
            hasher.update(&UTEX_FORMAT_VERSION.to_le_bytes());
            hasher.update(&[
                hdr_encoding_tag(lighting.lightmap),
                hdr_encoding_tag(lighting.cubemap),
            ]);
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
                total_packed_bytes.fetch_add(hit.len(), Ordering::Relaxed);
                hit
            } else {
                let meta_val = std::str::from_utf8(&meta_bytes)
                    .ok()
                    .and_then(|t| unbound_yaml::parse_meta_value(t).ok())
                    .unwrap_or(unbound_yaml::Value::Null);
                let mut settings = TextureSettings::read(&meta_val, "Standalone");
                let allow_compression = !settings.uncompressed && settings.compression != 0;
                settings.uncompressed = true;
                settings.hdr_encoding = settings.resolve_hdr_encoding(lighting);
                let is_normal_map = settings.texture_type == TextureType::NormalMap;

                let mut imported = match unbound_assets::texture::import_texture(
                    &job.source_path,
                    &source_bytes,
                    &meta_val,
                    settings,
                ) {
                    Ok(img) => img,
                    Err(err) => {
                        tracing::warn!(
                            "desktop .utex import failed for {}: {err:#}",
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
                                "desktop .utex layout failed for {}: {err:#}",
                                job.source_path.display()
                            );
                            return None;
                        }
                    };
                let wrap_u = imported.wrap_u as u32;
                let wrap_v = imported.wrap_v as u32;
                let wrap_w = imported.wrap_w as u32;
                let filter_mode = imported.filter as u32;

                let encoded = if imported.format == TextureFormat::Rgba32F {
                    let mut subs = Vec::with_capacity(flat_subs.len());
                    for &(mw, mh, _level_idx, slice_data) in &flat_subs {
                        subs.push((mw, mh, unbound_bundle::utex::rgba32f_to_rgba16f(slice_data)));
                    }
                    total_rgba_bytes.fetch_add(
                        (tw as usize) * (th as usize) * 8 * (layer_count as usize),
                        Ordering::Relaxed,
                    );
                    unbound_bundle::utex::encode_layered(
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
                    )
                    .ok()?
                } else {
                    let opaque = !is_normal_map
                        && flat_subs
                            .iter()
                            .all(|&(_, _, _, d)| d.chunks_exact(4).all(|p| p[3] == 255));
                    let can_bcn = dim != UtexDimension::Tex3D
                        && allow_compression
                        && !imported.is_readable
                        && tw >= 4
                        && th >= 4
                        && tw % 4 == 0
                        && th % 4 == 0;
                    let (fmt, subs): (UtexFormat, Vec<(u32, u32, Vec<u8>)>) = if can_bcn {
                        let (block_fmt, utex_fmt) = if is_normal_map || !opaque {
                            (BlockFormat::Bc3, UtexFormat::Bc3)
                        } else {
                            (BlockFormat::Bc1, UtexFormat::Bc1)
                        };
                        let flip_cube = dim == UtexDimension::Cube;
                        let mut out_subs = Vec::with_capacity(flat_subs.len());
                        for &(mw, mh, _level_idx, slice_data) in &flat_subs {
                            let compressed = if flip_cube && mh > 1 {
                                let mut flipped = slice_data.to_vec();
                                let row = flipped.len() / mh as usize;
                                unbound_assets::texture::flip_rows(&mut flipped, row);
                                unbound_assets::texture::compress_bcn_level(
                                    &flipped, mw, mh, block_fmt,
                                )?
                            } else {
                                unbound_assets::texture::compress_bcn_level(
                                    slice_data, mw, mh, block_fmt,
                                )?
                            };
                            out_subs.push((mw, mh, compressed));
                        }
                        (utex_fmt, out_subs)
                    } else {
                        let out_subs = flat_subs
                            .iter()
                            .map(|&(mw, mh, _, d)| (mw, mh, d.to_vec()))
                            .collect();
                        (UtexFormat::Rgba8, out_subs)
                    };
                    total_rgba_bytes.fetch_add(
                        (tw as usize) * (th as usize) * 4 * (layer_count as usize),
                        Ordering::Relaxed,
                    );
                    unbound_bundle::utex::encode_layered(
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
                    )
                    .ok()?
                };

                let encoded = unbound_bundle::utex::compress_envelope(encoded);
                total_packed_bytes.fetch_add(encoded.len(), Ordering::Relaxed);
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
            Some((job.index, new_pack_path, utex_bytes))
        })
        .collect();

    let mut baked = 0usize;
    let mut baked_indices: BTreeSet<usize> = BTreeSet::new();
    for (idx, new_pack, bytes) in results.into_iter().flatten() {
        let new_file = data_dir.join(&new_pack);
        if let Some(parent) = new_file.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&new_file, &bytes)?;
        assets[idx].pack_path = new_pack;
        baked_indices.insert(idx);
        baked += 1;
    }
    // Any texture that could not be pre-baked into `.utex` gets its raw source copied to its
    // `pack_path` so `pack_index.json` never points to a missing file and runtime decode works.
    for (idx, entry) in assets.iter().enumerate() {
        if entry.kind != "texture" || baked_indices.contains(&idx) || entry.pack_path.is_empty() {
            continue;
        }
        let dest = data_dir.join(&entry.pack_path);
        if dest.is_file() {
            continue;
        }
        let src = resolve_unity_source_path(project, &entry.unity_path);
        if !src.is_file() {
            bail!(
                "texture '{}' failed .utex baking and source '{}' is missing",
                entry.unity_path,
                src.display()
            );
        }
        if let Some(parent) = dest.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::copy(&src, &dest).with_context(|| {
            format!(
                "staging raw fallback texture '{}' after .utex bake skip",
                src.display()
            )
        })?;
    }
    if baked > 0 {
        let rgba_mb = total_rgba_bytes.load(Ordering::Relaxed) as f64 / (1024.0 * 1024.0);
        let packed_mb = total_packed_bytes.load(Ordering::Relaxed) as f64 / (1024.0 * 1024.0);
        println!(
            "Baked {baked} desktop texture(s) into .utex v3 ({packed_mb:.1} MB packed vs {rgba_mb:.1} MB RGBA, {} cached)",
            cached_hits.load(Ordering::Relaxed)
        );
    }
    Ok(())
}

/// Probes each packed audio asset's dimensions and `.meta` `AudioImporter` settings at build time
/// into `DesktopPackedAudioMeta` so `unbound-player` registers unloaded backed `AudioClip`s with
/// zero eager PCM decoding or RAM allocation on scene load.
fn bake_desktop_audio_metadata(
    project: &Project,
    data_dir: &Path,
    assets: &mut [DesktopPackedAsset],
) -> Result<()> {
    use rayon::prelude::*;
    use unbound_assets::Importer as _;

    struct AudioMetaJob {
        index: usize,
        packed_file: PathBuf,
        source_meta: Option<PathBuf>,
        unity_path: String,
    }

    let mut jobs = Vec::new();
    for (idx, entry) in assets.iter().enumerate() {
        if entry.kind != "audio" || entry.pack_path.is_empty() {
            continue;
        }
        let packed_file = data_dir.join(&entry.pack_path);
        if !packed_file.is_file() {
            continue;
        }
        let source_path = resolve_unity_source_path(project, &entry.unity_path);
        let source_meta =
            Some(PathBuf::from(format!("{}.meta", source_path.display()))).filter(|p| p.is_file());
        jobs.push(AudioMetaJob {
            index: idx,
            packed_file,
            source_meta,
            unity_path: entry.unity_path.clone(),
        });
    }
    if jobs.is_empty() {
        return Ok(());
    }

    let importer = unbound_assets::audio::AudioImporter::default();
    let results: Vec<(usize, Option<DesktopPackedAudioMeta>)> = jobs
        .par_iter()
        .map(|job| {
            let Ok(bytes) = fs::read(&job.packed_file) else {
                return (job.index, None);
            };
            // Decode with Value::Null so `frames`/`channels`/`frequency` match runtime on-demand
            // hydration in `StandalonePack::load_audio_clip_data` identically.
            let Ok(imported) =
                importer.import(&job.packed_file, &bytes, &unbound_yaml::Value::Null)
            else {
                tracing::warn!(
                    "desktop audio metadata probe failed for {}; runtime will fall back",
                    job.unity_path
                );
                return (job.index, None);
            };
            let settings = job
                .source_meta
                .as_deref()
                .and_then(|p| fs::read_to_string(p).ok())
                .and_then(|s| unbound_yaml::parse_meta_value(&s).ok())
                .map(|v| unbound_assets::audio::AudioSettings::read(&v, "Standalone"));
            let (load_type, preload, load_in_background, ambisonic, compression_format) =
                if let Some(s) = settings {
                    (
                        match s.sample.load_type {
                            unbound_assets::audio::LoadType::DecompressOnLoad => 0,
                            unbound_assets::audio::LoadType::CompressedInMemory => 1,
                            unbound_assets::audio::LoadType::Streaming => 2,
                        },
                        i32::from(s.sample.preload_audio_data),
                        i32::from(s.load_in_background),
                        i32::from(s.ambisonic),
                        s.sample.compression_format,
                    )
                } else {
                    (0, 1, 0, 0, 0)
                };
            let meta = DesktopPackedAudioMeta {
                frames: imported.frames() as i32,
                channels: imported.channels as i32,
                frequency: imported.sample_rate as i32,
                load_type,
                preload,
                load_in_background,
                ambisonic,
                compression_format,
                is_tracker: i32::from(imported.is_tracker),
            };
            (job.index, Some(meta))
        })
        .collect();

    let mut probed = 0usize;
    for (idx, meta) in results {
        if let Some(m) = meta {
            assets[idx].audio = Some(m);
            probed += 1;
        }
    }
    if probed > 0 {
        println!("Baked metadata for {probed} desktop audio clip(s)");
    }
    Ok(())
}

fn bake_project_settings_docs(
    project_root: &Path,
    data_dir: &Path,
) -> Result<BTreeMap<String, String>> {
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
    let dst_dir = data_dir.join("ProjectSettings");
    fs::create_dir_all(&dst_dir)?;
    let mut map = BTreeMap::new();
    for name in FILES {
        let src = src_dir.join(name);
        if !src.is_file() {
            continue;
        }
        let Ok(docs) = unbound_scene::read_documents(&src) else {
            continue;
        };
        if docs.is_empty() {
            continue;
        }
        let encoded = unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs))?;
        let rel = format!("ProjectSettings/{name}.udoc");
        fs::write(data_dir.join(&rel), &encoded)?;
        map.insert((*name).to_string(), rel);
    }
    Ok(map)
}

fn stage_builtin_legacy_font(project: &Project, data_dir: &Path) -> Result<()> {
    if let Some(bytes) =
        unbound_runtime::fonts::extract_builtin_legacy_runtime_ttf(&project.install.data)
    {
        let dst = data_dir.join("Resources/LegacyRuntime.ttf");
        if let Some(parent) = dst.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(&dst, &bytes)?;
    }
    Ok(())
}

fn stage_desktop_streaming_assets(
    project_root: &Path,
    project: &Project,
    target: DesktopTarget,
    additional: &[crate::build_callbacks::AdditionalStreamingAsset],
    streaming_dst: &Path,
) -> Result<usize> {
    let mut copied = BTreeSet::new();
    let streaming_src = project_root.join("Assets/StreamingAssets");
    if streaming_src.is_dir() {
        copy_tree_filtered(
            project_root,
            &streaming_src,
            streaming_dst,
            false,
            true,
            &mut copied,
        )?;
    }
    let mut count = copied.len();
    let extra =
        crate::build_callbacks::stage_additional_streaming_assets(additional, streaming_dst)?;
    if extra > 0 {
        println!("Staged {extra} additional StreamingAssets file(s) from build processors");
        count += extra;
    }
    if !streaming_dst.join("aa/settings.json").is_file() {
        let aa_sub = target.addressables_subdir();
        let fallback_candidates = [
            project
                .unbound_dir()
                .join(format!("Library/com.unity.addressables/aa/{aa_sub}")),
            project
                .root
                .join(format!("Library/com.unity.addressables/aa/{aa_sub}")),
        ];
        if let Some(src) = fallback_candidates
            .into_iter()
            .find(|p| p.join("settings.json").is_file())
        {
            count += crate::build_callbacks::stage_additional_streaming_assets(
                &[crate::build_callbacks::AdditionalStreamingAsset {
                    source_path: src,
                    target_relative_path: "aa".to_string(),
                }],
                streaming_dst,
            )?;
        }
    }
    Ok(count)
}

fn compile_and_stage_desktop_managed(
    project: &Project,
    asset_db: &unbound_project::AssetDb,
    target: DesktopTarget,
    development: bool,
    extra_scripting_defines: &[String],
    paths: &DesktopOutputPaths,
    playback_managed_dir: &Path,
    managed_runtime: &mut crate::execute_method::RuntimeHandle<'_>,
) -> Result<(
    Vec<DesktopAssemblyEntry>,
    Vec<String>,
    bool,
    Vec<(String, String, String)>,
    Vec<String>,
    Vec<String>,
)> {
    let plugins = unbound_runtime::prepare_plugins(project);
    let graph = project.script_graph_with_plugins(
        CompileMode::Player,
        target.build_target_name(),
        &plugins,
    )?;
    let mut graph_sources = crate::package_gate::collect_graph_source_paths(&graph);
    let runtime = managed_runtime
        .get_or_init()
        .context("starting CoreCLR to compile standalone player scripts")?;

    // 1. Stage UnityEngine module facades (`<Data>/facades/`).
    let mut facade_cache_dir = None;
    if let Ok(facades) = unbound_runtime::config::ensure_facades(project, runtime) {
        facade_cache_dir = Some(facades.output_dir.clone());
        fs::create_dir_all(&paths.facades_dir)?;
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
                fs::copy(&p, paths.facades_dir.join(name))?;
            }
        }
    }

    // 2. Compile game script assemblies for Standalone Player mode.
    let mut desktop_assemblies: Vec<DesktopAssemblyEntry> = Vec::new();
    let mut compiled_names: Vec<String> = Vec::new();
    if !graph.assemblies.is_empty() {
        let mut request = project.compile_request(
            &graph,
            CompileMode::Player,
            false,
            if development {
                CodeOptimization::Debug
            } else {
                CodeOptimization::Release
            },
        );
        for asm in &mut request.assemblies {
            normalize_standalone_target_defines(
                &mut asm.defines,
                target,
                development,
                extra_scripting_defines,
            );
            // Player compiles reference the Editor's `UnityEngine.CoreModule.dll` (and run on
            // Unbound's `UnityEngine.CoreModule.dll`), both of which define
            // `ENABLE_UNITY_COLLECTIONS_CHECKS` (`NativeArray<T>.ReadOnly(..., ref AtomicSafetyHandle)`).
            ensure_define(&mut asm.defines, "ENABLE_UNITY_COLLECTIONS_CHECKS");
        }

        if !request.assemblies.is_empty() {
            let compile_cache = project
                .unbound_dir()
                .join("DesktopPlayerScriptAssemblies")
                .join(target.as_str())
                .join(if development { "dev" } else { "release" });
            fs::create_dir_all(&compile_cache)?;
            request.cache_dir = compile_cache;

            println!(
                "Compiling {} managed player assembly(ies) for {}...",
                request.assemblies.len(),
                target.as_str()
            );
            let compiled: CompileResponse = runtime.call("compile", &request)?;
            if compiled.failed > 0 {
                let mut message = String::new();
                for asm in compiled.assemblies.iter().filter(|a| a.status == "failed") {
                    message.push_str(&format!("\n{}:", asm.name));
                    for err in asm.errors.iter().take(12) {
                        message.push_str(&format!("\n  {err}"));
                    }
                }
                bail!("standalone player script compilation failed:{message}");
            }

            let editor_only_assemblies: BTreeSet<String> = graph
                .assemblies
                .iter()
                .filter(|a| a.editor_only)
                .map(|a| a.name.to_ascii_lowercase())
                .collect();

            let file_aliases = project.compat_guid_aliases_by_file();
            for asm in &compiled.assemblies {
                let simple = asm.name.trim_end_matches(".dll");
                if is_excluded_player_assembly(simple)
                    || editor_only_assemblies.contains(&simple.to_ascii_lowercase())
                {
                    continue;
                }
                let Some(dll) = &asm.dll else {
                    continue;
                };
                if !dll.is_file() {
                    continue;
                }
                let file_name = if asm.name.ends_with(".dll") {
                    asm.name.clone()
                } else {
                    format!("{}.dll", asm.name)
                };
                fs::copy(dll, paths.assemblies_dir.join(&file_name))?;
                if development
                    && let Some(pdb) = &asm.pdb
                    && pdb.is_file()
                {
                    let pdb_name = format!("{}.pdb", file_name.trim_end_matches(".dll"));
                    let _ = fs::copy(pdb, paths.assemblies_dir.join(pdb_name));
                }
                compiled_names.push(asm.name.clone());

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
                                    scripts.push(DesktopScriptEntry {
                                        file_name: stem.to_string(),
                                        class_name: Some(class_name.clone()),
                                        guid: alias.clone(),
                                        namespace: namespace.clone(),
                                        execution_order,
                                    });
                                }
                            }
                        }
                        scripts.push(DesktopScriptEntry {
                            file_name: stem.to_string(),
                            class_name: Some(class_name),
                            guid: primary_guid,
                            namespace,
                            execution_order,
                        });
                    }
                }
                desktop_assemblies.push(DesktopAssemblyEntry {
                    name: asm.name.clone(),
                    dll_file_name: file_name,
                    plugin_guid: None,
                    has_prebaked_identity: false,
                    identity_name: String::new(),
                    identity_version: String::new(),
                    is_reference_assembly: false,
                    scripts,
                    has_prebaked_plugin_scripts: false,
                    plugin_scripts: Vec::new(),
                });
            }
        }
    }

    // 3. Stage desktop-compatible precompiled managed plugin DLLs.
    let plugin_platform = target.plugin_platform();
    let eligible_managed_plugins: Vec<&unbound_project::plugins::Plugin> = plugins
        .iter()
        .filter(|plugin| {
            if plugin.analyzer
                || !plugin.compatible_with(plugin_platform)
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
    let selected_managed = unbound_project::assemblies::select_staged_plugins(
        eligible_managed_plugins,
        &graph,
        &project.profile,
    );
    let mut plugin_dll_names = Vec::new();
    for plugin in selected_managed {
        graph_sources.push(plugin.file.clone());
        let name_str = plugin.file_name().to_string();
        let asm_name = name_str.trim_end_matches(".dll").to_string();
        fs::copy(&plugin.file, paths.assemblies_dir.join(&name_str))?;
        plugin_dll_names.push(name_str.clone());
        let plugin_meta = PathBuf::from(format!("{}.meta", plugin.file.display()));
        let plugin_guid = fs::read_to_string(&plugin_meta)
            .ok()
            .and_then(|t| parse_meta_guid(&t))
            .map(|g| g.to_string());
        if !desktop_assemblies.iter().any(|a| a.name == asm_name) {
            desktop_assemblies.push(DesktopAssemblyEntry {
                name: asm_name,
                dll_file_name: name_str,
                plugin_guid,
                has_prebaked_identity: false,
                identity_name: String::new(),
                identity_version: String::new(),
                is_reference_assembly: false,
                scripts: Vec::new(),
                has_prebaked_plugin_scripts: false,
                plugin_scripts: Vec::new(),
            });
        }
    }

    // 4. Apply Cecil IL passes + extract prebaked identity/plugin-script/RuntimeInitializer metadata.
    let mut has_boot_meta = false;
    let mut runtime_initializers: Vec<(String, String, String)> = Vec::new();
    let mut search_dirs = vec![paths.facades_dir.clone()];
    if let Some(ref fdir) = facade_cache_dir {
        search_dirs.push(fdir.clone());
    }
    if let Ok(managed_player) = unbound_host::player_managed_dir() {
        search_dirs.push(managed_player);
    }
    if playback_managed_dir.is_dir() && !search_dirs.iter().any(|d| d == playback_managed_dir) {
        search_dirs.push(playback_managed_dir.to_path_buf());
    }
    let report = crate::il_passes::rewrite_mobile_assemblies(
        runtime,
        target.as_str(),
        &paths.assemblies_dir,
        facade_cache_dir.as_deref(),
        &project.version.to_string(),
        &search_dirs,
        &plugin_dll_names,
    )?;
    if let Some(engine_math_file) = report.engine_math_dll {
        let name = engine_math_file.trim_end_matches(".dll").to_string();
        if !desktop_assemblies.iter().any(|a| a.name == name) {
            desktop_assemblies.push(DesktopAssemblyEntry {
                name,
                dll_file_name: engine_math_file,
                plugin_guid: None,
                has_prebaked_identity: false,
                identity_name: String::new(),
                identity_version: String::new(),
                is_reference_assembly: false,
                scripts: Vec::new(),
                has_prebaked_plugin_scripts: false,
                plugin_scripts: Vec::new(),
            });
        }
    }
    if report.has_boot_metadata {
        has_boot_meta = true;
        let mut meta_by_lower: HashMap<String, &crate::il_passes::MobileAssemblyBootMetadata> =
            HashMap::with_capacity(report.assembly_metadata.len());
        for (fname, meta) in &report.assembly_metadata {
            meta_by_lower.insert(fname.to_ascii_lowercase(), meta);
        }
        for asm in &mut desktop_assemblies {
            if let Some(meta) = meta_by_lower.get(&asm.dll_file_name.to_ascii_lowercase()) {
                if !meta.identity_name.is_empty() {
                    asm.has_prebaked_identity = true;
                    asm.identity_name = meta.identity_name.clone();
                    asm.identity_version = meta.identity_version.clone();
                }
                asm.is_reference_assembly = meta.is_reference_assembly;
                if asm.plugin_guid.is_some() {
                    asm.has_prebaked_plugin_scripts = true;
                    asm.plugin_scripts = meta
                        .plugin_scripts
                        .iter()
                        .map(|ps| DesktopPluginScriptEntry {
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
                .unwrap_or_else(|| init.assembly_file_name.trim_end_matches(".dll").to_string());
            runtime_initializers.push((
                asm_name,
                init.type_full_name.clone(),
                init.method_name.clone(),
            ));
        }
    }

    let _ = normalize_staged_game_dlls(&paths.assemblies_dir, target.pe_machine());

    // 5. Stage target-OS desktop native plugins (`.so` / `.dylib` / `.bundle` / native `.dll`).
    const ALL_DESKTOP_NATIVE_EXTS: &[&str] = &["so", "dylib", "bundle", "dll"];
    let target_native_exts = target.native_plugin_extensions();
    let mut native_plugins = Vec::new();
    let mut preloaded_native_plugins = Vec::new();
    let mut copied_native = BTreeSet::new();
    for asset in asset_db.iter() {
        if asset.is_root() {
            continue;
        }
        let path = asset.file.as_path();
        let ext_lower = path
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.to_ascii_lowercase());
        let is_native_ext = ext_lower
            .as_deref()
            .is_some_and(|e| target_native_exts.contains(&e));
        if !is_native_ext || is_editor_path(path) {
            continue;
        }
        // On Windows, managed `.dll` plugins are staged in `Assemblies/` above; only native DLLs
        // belong in `Plugins/`.
        if target == DesktopTarget::Windows
            && path.is_file()
            && unbound_project::plugins::is_managed_assembly(path)
        {
            continue;
        }
        let inside_native_bundle = Path::new(&asset.path)
            .parent()
            .into_iter()
            .flat_map(Path::ancestors)
            .any(|ancestor| {
                ancestor
                    .extension()
                    .and_then(|e| e.to_str())
                    .map(|e| e.to_ascii_lowercase())
                    .is_some_and(|e| ALL_DESKTOP_NATIVE_EXTS.contains(&e.as_str()))
            });
        if inside_native_bundle
            || unbound_project::assetdb::is_special_default_imported_folder(&asset.path)
        {
            continue;
        }
        let Some(plugin) = unbound_project::plugins::native_plugin(path, &asset.path) else {
            continue;
        };
        if !plugin.compatible_with(plugin_platform) || !plugin_matches_desktop_cpu(&plugin, target)
        {
            continue;
        }
        let Some(library) = unbound_project::plugins::native_library_file(path) else {
            continue;
        };
        let Some(file_name) = path.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        graph_sources.push(path.to_path_buf());
        if path.is_dir() {
            let dst_dir = paths.plugins_dir.join(file_name);
            copy_tree_filtered(path, path, &dst_dir, false, true, &mut copied_native)?;
            let rel_lib = library
                .strip_prefix(path)
                .map(|r| Path::new(file_name).join(r))
                .unwrap_or_else(|_| PathBuf::from(file_name));
            let rel_str = rel_lib.to_string_lossy().replace('\\', "/");
            if !native_plugins.contains(&rel_str) {
                native_plugins.push(rel_str.clone());
            }
            if plugin.is_preloaded() && !preloaded_native_plugins.contains(&rel_str) {
                preloaded_native_plugins.push(rel_str);
            }
        } else if path.is_file() {
            let dst = paths.plugins_dir.join(file_name);
            fs::copy(path, &dst)?;
            let rel_str = file_name.to_string();
            if !native_plugins.contains(&rel_str) {
                native_plugins.push(rel_str.clone());
            }
            if plugin.is_preloaded() && !preloaded_native_plugins.contains(&rel_str) {
                preloaded_native_plugins.push(rel_str);
            }
        }
    }

    crate::package_gate::verify_player_outputs(project, &graph_sources)?;

    Ok((
        desktop_assemblies,
        compiled_names,
        has_boot_meta,
        runtime_initializers,
        native_plugins,
        preloaded_native_plugins,
    ))
}

fn plugin_matches_desktop_cpu(
    plugin: &unbound_project::plugins::Plugin,
    target: DesktopTarget,
) -> bool {
    let Some(cpu) = plugin.desktop_cpu(target.plugin_platform()) else {
        return true;
    };
    let trimmed = cpu.trim();
    trimmed.is_empty()
        || trimmed.eq_ignore_ascii_case("AnyCPU")
        || trimmed.eq_ignore_ascii_case(target.plugin_cpu())
}

struct DesktopPlaybackPayload {
    player_binary: PathBuf,
    managed_dir: PathBuf,
    dotnet_dir: PathBuf,
    from_template: bool,
}

fn validate_managed_payload_ready(managed_dir: &Path, target: DesktopTarget) -> Result<()> {
    if managed_dir.join("Unbound.PlayerHost.dll").is_file() {
        return Ok(());
    }
    let _ = unbound_host::player_managed_dir().with_context(|| {
        format!(
            "PlaybackEngine template managed directory '{}' lacks Unbound.PlayerHost.dll \
             and no local slim managed-player/ host was found to bridge it",
            managed_dir.display()
        )
    })?;
    let target_physx = managed_dir.join(target.physx_library_name());
    if !target_physx.is_file() {
        bail!(
            "legacy PlaybackEngine template managed directory '{}' is missing target native library '{}'",
            managed_dir.display(),
            target.physx_library_name()
        );
    }
    Ok(())
}

fn resolve_desktop_playback_payload(
    target: DesktopTarget,
    playback_engine_dir: Option<&Path>,
) -> Result<DesktopPlaybackPayload> {
    let platform = PlaybackPlatform::from_desktop_target(target);
    let has_env_override = std::env::var_os(PLAYBACK_ENGINES_ENV).is_some_and(|v| !v.is_empty());

    // Surface an explicit but broken `UNBOUND_PLAYER_BIN` override immediately rather than
    // falling through silently to a different PlaybackEngine binary.
    if target.is_current_host()
        && playback_engine_dir.is_none()
        && !has_env_override
        && let Some(explicit) = std::env::var_os("UNBOUND_PLAYER_BIN").filter(|v| !v.is_empty())
    {
        let p = PathBuf::from(explicit);
        if !p.is_file() {
            bail!(
                "UNBOUND_PLAYER_BIN points to '{}', which does not exist",
                p.display()
            );
        }
    }

    // Fast local dev path when targeting the current host OS with no explicit PlaybackEngine
    // override (falls back to `desktop_templates::resolve_playback_engine` when running from a
    // packaged release without a local Cargo dev target).
    if target.is_current_host()
        && playback_engine_dir.is_none()
        && !has_env_override
        && let (Ok(player_binary), Ok(managed_dir), Ok(dotnet_dir)) = (
            locate_local_player_binary(),
            unbound_host::player_managed_dir(),
            unbound_host::dotnet_root(),
        )
    {
        return Ok(DesktopPlaybackPayload {
            player_binary,
            managed_dir,
            dotnet_dir,
            from_template: false,
        });
    }

    let mut opts = TemplateResolveOptions::for_platform(platform);
    opts.override_dir = playback_engine_dir.map(Path::to_path_buf);
    let template = resolve_playback_engine(&opts)?;
    validate_managed_payload_ready(&template.managed_dir, target)?;
    let dotnet_dir = match template.dotnet_dir {
        Some(dir) => dir,
        None if target.is_current_host() => unbound_host::dotnet_root().with_context(|| {
            format!(
                "locating host .NET runtime for PlaybackEngine template at {}",
                template.root.display()
            )
        })?,
        None => bail!(
            "PlaybackEngine template {} for {} is missing self-contained dotnet/ runtime",
            template.root.display(),
            platform
        ),
    };
    Ok(DesktopPlaybackPayload {
        player_binary: template.player_binary,
        managed_dir: template.managed_dir,
        dotnet_dir,
        from_template: template.source != TemplateSource::DevTargetDir,
    })
}

fn locate_local_player_binary() -> Result<PathBuf> {
    let bin_name = if cfg!(windows) {
        "unbound-player.exe"
    } else {
        "unbound-player"
    };
    if let Some(explicit) = std::env::var_os("UNBOUND_PLAYER_BIN").filter(|v| !v.is_empty()) {
        let p = PathBuf::from(explicit);
        if p.is_file() {
            return Ok(p);
        }
        bail!(
            "UNBOUND_PLAYER_BIN points to '{}', which does not exist",
            p.display()
        );
    }

    let mut candidates = Vec::new();
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            candidates.push(dir.join(bin_name));
            candidates.push(dir.join("../Resources").join(bin_name));
        }
        if let Ok(canon) = fs::canonicalize(&exe)
            && canon != exe
            && let Some(dir) = canon.parent()
        {
            candidates.push(dir.join(bin_name));
            candidates.push(dir.join("../Resources").join(bin_name));
        }
    }
    if let Some(target_dir) = std::env::var_os("CARGO_TARGET_DIR") {
        let t = PathBuf::from(target_dir);
        candidates.push(t.join("release").join(bin_name));
        candidates.push(t.join("debug").join(bin_name));
    }
    let workspace_target = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../target");
    candidates.push(workspace_target.join("release").join(bin_name));
    candidates.push(workspace_target.join("debug").join(bin_name));

    candidates
        .into_iter()
        .find(|p| p.is_file())
        .with_context(|| {
            format!(
                "slim standalone player binary '{bin_name}' was not found next to `unbound`; \
                 build it with `cargo build --release -p unbound-player`, set UNBOUND_PLAYER_BIN, \
                 or pass --playback-engine <dir>"
            )
        })
}

/// Returns `true` when the staged player executable should be stripped on this host.
///
/// Only local host release builds built outside a pre-packaged PlaybackEngine template are
/// stripped: cross-OS binaries cannot be passed to the host `strip` tool, development builds
/// retain debug data, and pre-packaged templates are already stripped by `tools/release/package.py`
/// (re-stripping a macOS template binary would invalidate its ad-hoc Mach-O code signature).
fn should_strip_staged_binary(
    target: DesktopTarget,
    development: bool,
    from_template: bool,
) -> bool {
    !development && !from_template && target.is_current_host()
}

fn stage_player_binary(
    paths: &DesktopOutputPaths,
    target: DesktopTarget,
    player_src: &Path,
    development: bool,
    from_template: bool,
) -> Result<()> {
    let player_src = fs::canonicalize(player_src).unwrap_or_else(|_| player_src.to_path_buf());
    if let Some(parent) = paths.executable_path.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::copy(&player_src, &paths.executable_path).with_context(|| {
        format!(
            "copying slim player binary {} -> {}",
            player_src.display(),
            paths.executable_path.display()
        )
    })?;
    if target != DesktopTarget::Windows {
        set_executable(&paths.executable_path)?;
    }

    if should_strip_staged_binary(target, development, from_template) {
        strip_staged_binary(&paths.executable_path)?;
    }
    Ok(())
}

#[cfg(target_os = "macos")]
fn ad_hoc_codesign_macos(path: &Path, label: &str) -> Result<()> {
    let output = Command::new("codesign")
        .args(["--force", "--sign", "-"])
        .arg(path)
        .output()
        .with_context(|| format!("invoking `codesign` for {label} at {}", path.display()))?;
    if !output.status.success() {
        let stderr = String::from_utf8_lossy(&output.stderr);
        let stdout = String::from_utf8_lossy(&output.stdout);
        let detail = if !stderr.trim().is_empty() {
            stderr.trim()
        } else {
            stdout.trim()
        };
        bail!(
            "`codesign --force --sign -` failed for {label} at {} (status: {}){}",
            path.display(),
            output.status,
            if detail.is_empty() {
                String::new()
            } else {
                format!(": {detail}")
            }
        );
    }
    Ok(())
}

/// Ad-hoc signs a staged macOS `.app` bundle on macOS hosts so `Contents/MacOS/<Executable>`,
/// `Info.plist`, and `Contents/Resources/**` are sealed into `Contents/_CodeSignature/CodeResources`
/// without touching nested already-signed `.NET` dylibs.
fn sign_macos_app_bundle(bundle_root: &Path) -> Result<()> {
    #[cfg(target_os = "macos")]
    {
        ad_hoc_codesign_macos(bundle_root, "macOS .app bundle")?;
    }
    #[cfg(not(target_os = "macos"))]
    {
        let _ = bundle_root;
    }
    Ok(())
}

fn strip_staged_binary(path: &Path) -> Result<()> {
    #[cfg(target_os = "macos")]
    {
        match Command::new("strip").arg("-x").arg(path).status() {
            Ok(status) if status.success() => {
                ad_hoc_codesign_macos(path, "stripped player executable")?;
            }
            Ok(status) => {
                tracing::warn!(
                    "strip -x failed for {} (status: {status}); leaving executable unstripped",
                    path.display()
                );
            }
            Err(err) => {
                tracing::warn!(
                    "failed to invoke `strip -x` for {}: {err}; leaving executable unstripped",
                    path.display()
                );
            }
        }
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        let ok = Command::new("strip")
            .arg("-s")
            .arg(path)
            .status()
            .is_ok_and(|s| s.success());
        if !ok {
            let _ = Command::new("llvm-strip").arg("-s").arg(path).status();
        }
    }
    #[cfg(windows)]
    {
        let _ = path;
    }
    Ok(())
}

fn is_physx_native_library(file_name: &str) -> bool {
    let lower = file_name.to_ascii_lowercase();
    lower == "unbound_physx.dll"
        || lower == "libunbound_physx.so"
        || lower == "libunbound_physx.dylib"
}

fn stage_managed_player(
    paths: &DesktopOutputPaths,
    target: DesktopTarget,
    managed_src: &Path,
    development: bool,
) -> Result<()> {
    let mut copied = BTreeSet::new();
    if managed_src.join("Unbound.PlayerHost.dll").is_file() {
        copy_tree_filtered(
            managed_src,
            managed_src,
            &paths.managed_dir,
            false,
            !development,
            &mut copied,
        )?;
    } else if let Ok(local_player_managed) = unbound_host::player_managed_dir() {
        // Compatibility bridge for PlaybackEngine templates whose `managed/` contains legacy
        // `Unbound.Host.dll` + the target OS's native `unbound_physx.*`: stage the AnyCPU
        // `Unbound.PlayerHost` assemblies locally and overlay the target OS's native physx library
        // from the PlaybackEngine template.
        copy_tree_filtered(
            &local_player_managed,
            &local_player_managed,
            &paths.managed_dir,
            false,
            !development,
            &mut copied,
        )?;
        // Remove any host native physx library before overlaying the target OS library.
        for entry in fs::read_dir(&paths.managed_dir)?.flatten() {
            let p = entry.path();
            if p.is_file()
                && p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(is_physx_native_library)
            {
                let _ = fs::remove_file(&p);
            }
        }
        let target_physx = managed_src.join(target.physx_library_name());
        if !target_physx.is_file() {
            bail!(
                "legacy PlaybackEngine managed directory '{}' is missing target native library '{}'",
                managed_src.display(),
                target.physx_library_name()
            );
        }
        fs::copy(
            &target_physx,
            paths.managed_dir.join(target.physx_library_name()),
        )
        .with_context(|| {
            format!(
                "staging target native library {} -> {}",
                target_physx.display(),
                paths.managed_dir.display()
            )
        })?;
    } else {
        bail!(
            "PlaybackEngine managed directory '{}' is missing Unbound.PlayerHost.dll",
            managed_src.display()
        );
    }

    if !paths.managed_dir.join("Unbound.PlayerHost.dll").is_file() {
        bail!(
            "staged managed directory '{}' is missing Unbound.PlayerHost.dll",
            paths.managed_dir.display()
        );
    }
    Ok(())
}

fn pick_latest_semver_subdir(
    parent: &Path,
    required_major: Option<u32>,
    min_major: Option<u32>,
) -> Result<(String, PathBuf)> {
    let mut versions: Vec<(Vec<u32>, String, PathBuf)> = fs::read_dir(parent)
        .with_context(|| format!("reading {}", parent.display()))?
        .flatten()
        .filter(|e| e.file_type().is_ok_and(|ft| ft.is_dir()))
        .filter_map(|e| {
            let name = e.file_name().to_string_lossy().to_string();
            let nums: Vec<u32> = name
                .split(['.', '-'])
                .map_while(|p| p.parse::<u32>().ok())
                .collect();
            let major = *nums.first()?;
            if let Some(req) = required_major
                && major != req
            {
                return None;
            }
            if let Some(min) = min_major
                && major < min
            {
                return None;
            }
            Some((nums, name, e.path()))
        })
        .collect();
    versions.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
    let (_, name, path) = versions.pop().with_context(|| {
        format!(
            "no compatible .NET runtime version directory found in {}",
            parent.display()
        )
    })?;
    Ok((name, path))
}

fn is_skippable_dotnet_runtime_file(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower == "createdump"
        || lower == "createdump.exe"
        || lower.starts_with("libmscordaccore.")
        || lower == "mscordaccore.dll"
        || lower.starts_with("libmscordbi.")
        || lower == "mscordbi.dll"
        || lower.starts_with("libcoreclrtraceptprovider.")
        || lower.ends_with(".pdb")
        || lower.ends_with(".xml")
        || lower.ends_with(".dbg")
        || lower.ends_with(".dwarf")
}

/// Stages a minimal self-contained `.NET` CoreCLR runtime (`host/fxr/<ver>/` +
/// `shared/Microsoft.NETCore.App/<ver>/`) for `target` from `dotnet_src` into `<Data>/dotnet/`
/// so built standalone players boot cleanly even when `DOTNET_ROOT` is unset or invalid.
fn stage_bundled_dotnet(dotnet_src: &Path, target: DesktopTarget, dotnet_dst: &Path) -> Result<()> {
    let major = unbound_host::DOTNET_MAJOR;
    let fxr_parent = dotnet_src.join("host/fxr");
    let (fxr_ver, fxr_src) = pick_latest_semver_subdir(&fxr_parent, Some(major), None)
        .or_else(|_| pick_latest_semver_subdir(&fxr_parent, None, Some(major)))?;
    let (app_ver, app_src) = pick_latest_semver_subdir(
        &dotnet_src.join("shared/Microsoft.NETCore.App"),
        Some(major),
        None,
    )?;

    let fxr_dst = dotnet_dst.join("host/fxr").join(&fxr_ver);
    let app_dst = dotnet_dst
        .join("shared/Microsoft.NETCore.App")
        .join(&app_ver);
    fs::create_dir_all(&fxr_dst)?;
    fs::create_dir_all(&app_dst)?;

    for entry in fs::read_dir(&fxr_src)?.flatten() {
        let src = entry.path();
        if !src.is_file() {
            continue;
        }
        let Some(name) = src.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        if is_skippable_dotnet_runtime_file(name) {
            continue;
        }
        fs::copy(&src, fxr_dst.join(name))?;
    }

    let expected_fxr = PlaybackPlatform::from_desktop_target(target).hostfxr_filename();
    if !fxr_dst.join(expected_fxr).is_file() {
        bail!(
            "bundled .NET runtime from {} is missing {} for {}",
            dotnet_src.display(),
            expected_fxr,
            target.as_str()
        );
    }

    for entry in fs::read_dir(&app_src)?.flatten() {
        let src = entry.path();
        if !src.is_file() {
            continue;
        }
        let Some(name) = src.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        if is_skippable_dotnet_runtime_file(name) {
            continue;
        }
        fs::copy(&src, app_dst.join(name))?;
    }
    Ok(())
}

/// Patches the staged Windows PE32+ executable (`<ProductName>.exe`) in pure Rust with
/// `VS_VERSION_INFO`, optional `.ico` (`RT_ICON`/`RT_GROUP_ICON`), and target subsystem
/// (`WINDOWS_GUI` for release builds, `WINDOWS_CUI` for development builds).
fn patch_windows_player_executable(
    project_root: &Path,
    project: &Project,
    paths: &DesktopOutputPaths,
    product_name: &str,
    version: &str,
    development: bool,
) -> Result<()> {
    let company_name = if project.settings.company_name.trim().is_empty() {
        "DefaultCompany"
    } else {
        project.settings.company_name.trim()
    };
    let mut version_info = PeVersionInfo::new(product_name, company_name, version, product_name);
    version_info.original_filename = Some(format!("{}.exe", paths.executable_name));
    version_info.internal_name = Some(paths.executable_name.clone());

    let ico_bytes = match project
        .settings
        .default_icon_guid
        .as_deref()
        .and_then(|guid| resolve_icon_path_by_guid(project_root, guid))
    {
        Some(src_icon) => match build_ico_from_path(&src_icon) {
            Ok(bytes) => Some(bytes),
            Err(err) => {
                tracing::warn!(
                    "failed to encode Windows .ico from {}: {err:#}; continuing without embedded icon",
                    src_icon.display()
                );
                None
            }
        },
        None => None,
    };

    let pe_bytes = fs::read(&paths.executable_path).with_context(|| {
        format!(
            "reading staged Windows executable {}",
            paths.executable_path.display()
        )
    })?;
    let patched = patch_pe_resources(
        &pe_bytes,
        &PePatchOptions {
            ico_bytes,
            version_info: Some(version_info),
            subsystem: Some(if development {
                PeSubsystem::WindowsCui
            } else {
                PeSubsystem::WindowsGui
            }),
        },
    )
    .with_context(|| {
        format!(
            "patching PE32+ icon/metadata resources on {}",
            paths.executable_path.display()
        )
    })?;
    fs::write(&paths.executable_path, patched).with_context(|| {
        format!(
            "writing patched Windows executable {}",
            paths.executable_path.display()
        )
    })?;
    Ok(())
}

fn stage_window_icon(project_root: &Path, project: &Project, data_dir: &Path) {
    let Some(guid) = project.settings.default_icon_guid.as_deref() else {
        return;
    };
    let Some(src_icon) = resolve_icon_path_by_guid(project_root, guid) else {
        return;
    };
    let _ = resize_icon_to_png(&src_icon, &data_dir.join("app_icon.png"), 256, false);
}

/// Generates `<ProductName>.app/Contents/Resources/AppIcon.icns` in pure Rust from the project's
/// default icon (works identically on Linux, Windows, and macOS without `iconutil`).
fn stage_macos_app_icon(
    project_root: &Path,
    project: &Project,
    resources_dir: &Path,
) -> Option<String> {
    let guid = project.settings.default_icon_guid.as_deref()?;
    let src_icon = resolve_icon_path_by_guid(project_root, guid)?;
    let icns_path = resources_dir.join("AppIcon.icns");
    match write_icns_from_path(&src_icon, &icns_path) {
        Ok(()) => Some("AppIcon".to_string()),
        Err(err) => {
            tracing::warn!(
                "failed to encode macOS AppIcon.icns from {}: {err:#}",
                src_icon.display()
            );
            None
        }
    }
}

/// Writes macOS `.app` bundle metadata (`Contents/Info.plist` and `Contents/PkgInfo`).
pub fn write_macos_bundle_metadata(
    paths: &DesktopOutputPaths,
    plist_meta: &MacosPlistMetadata,
) -> Result<()> {
    let contents = paths
        .contents_dir
        .as_ref()
        .ok_or_else(|| anyhow!("missing Contents directory for macOS bundle"))?;
    fs::create_dir_all(contents)?;
    fs::write(
        contents.join("Info.plist"),
        generate_macos_info_plist(plist_meta),
    )?;
    fs::write(contents.join("PkgInfo"), b"APPL????")?;
    Ok(())
}

fn copy_single_file_if_new(src: &Path, dst: &Path, copied: &mut BTreeSet<PathBuf>) -> Result<()> {
    if !copied.insert(dst.to_path_buf()) {
        return Ok(());
    }
    if let Some(parent) = dst.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::copy(src, dst)
        .with_context(|| format!("copying {} -> {}", src.display(), dst.display()))?;
    Ok(())
}

fn copy_tree_filtered(
    allowed_root: &Path,
    src_dir: &Path,
    dst_dir: &Path,
    skip_editor_and_tests: bool,
    skip_meta_and_pdb: bool,
    copied: &mut BTreeSet<PathBuf>,
) -> Result<()> {
    let canon_root = fs::canonicalize(allowed_root).unwrap_or_else(|_| allowed_root.to_path_buf());
    for entry in WalkDir::new(src_dir)
        .follow_links(false)
        .into_iter()
        .filter_map(|e| e.ok())
    {
        if !entry.file_type().is_file() {
            continue;
        }
        let path = entry.path();
        let Ok(rel) = path.strip_prefix(src_dir) else {
            continue;
        };
        ensure_safe_relative_path(rel)?;
        if skip_meta_and_pdb
            && path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("meta") || e.eq_ignore_ascii_case("pdb"))
        {
            continue;
        }
        if skip_editor_and_tests {
            let rel_str = rel.to_string_lossy().replace('\\', "/");
            if has_editor_segment(&rel_str) || has_test_segment(&rel_str, true) {
                continue;
            }
        }
        if let Ok(canon_file) = fs::canonicalize(path)
            && !canon_file.starts_with(&canon_root)
        {
            continue;
        }
        copy_single_file_if_new(path, &dst_dir.join(rel), copied)?;
    }
    Ok(())
}

fn set_executable(path: &Path) -> Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mut perms = fs::metadata(path)?.permissions();
        perms.set_mode(0o755);
        fs::set_permissions(path, perms)?;
    }
    #[cfg(not(unix))]
    {
        let _ = path;
    }
    Ok(())
}

/// Helper used by tests or tooling to inspect a staged bundle's `manifest.json`.
pub fn read_bundle_manifest(
    bundle_root: &Path,
    target: DesktopTarget,
) -> Result<BTreeMap<String, serde_json::Value>> {
    let manifest_path = match target {
        DesktopTarget::Macos => bundle_root.join("Contents/Resources/Data/manifest.json"),
        DesktopTarget::Linux | DesktopTarget::Windows => {
            let mut found = None;
            if let Ok(entries) = fs::read_dir(bundle_root) {
                for entry in entries.flatten() {
                    let p = entry.path();
                    if p.is_dir()
                        && p.file_name()
                            .and_then(|n| n.to_str())
                            .is_some_and(|n| n.ends_with("_Data"))
                    {
                        let cand = p.join("manifest.json");
                        if cand.is_file() {
                            found = Some(cand);
                            break;
                        }
                    }
                }
            }
            found.unwrap_or_else(|| bundle_root.join("Data/manifest.json"))
        }
    };
    let text = fs::read_to_string(&manifest_path)?;
    Ok(serde_json::from_str(&text)?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn macos_info_plist_contains_required_keys_and_escapes_xml() {
        let plist = generate_macos_info_plist(&MacosPlistMetadata {
            product_name: "Star & Blade <Demo>".into(),
            executable_name: "Star-Blade-Demo".into(),
            bundle_id: "com.acme.starblade".into(),
            version: "2.3.4".into(),
            min_macos_version: "13.0".into(),
            icon_file: Some("AppIcon".into()),
        });
        assert!(
            plist.contains(
                "<key>CFBundleName</key>\n\t<string>Star &amp; Blade &lt;Demo&gt;</string>"
            )
        );
        assert!(plist.contains(
            "<key>CFBundleDisplayName</key>\n\t<string>Star &amp; Blade &lt;Demo&gt;</string>"
        ));
        assert!(
            plist.contains("<key>CFBundleExecutable</key>\n\t<string>Star-Blade-Demo</string>")
        );
        assert!(
            plist.contains("<key>CFBundleIdentifier</key>\n\t<string>com.acme.starblade</string>")
        );
        assert!(plist.contains("<key>CFBundleShortVersionString</key>\n\t<string>2.3.4</string>"));
        assert!(plist.contains("<key>CFBundlePackageType</key>\n\t<string>APPL</string>"));
        assert!(plist.contains("<key>LSMinimumSystemVersion</key>\n\t<string>13.0</string>"));
        assert!(plist.contains("<key>NSHighResolutionCapable</key>\n\t<true/>"));
        assert!(plist.contains("<key>CFBundleIconFile</key>\n\t<string>AppIcon</string>"));

        let no_icon = generate_macos_info_plist(&MacosPlistMetadata {
            product_name: "Minimal".into(),
            executable_name: "Minimal".into(),
            bundle_id: "com.acme.minimal".into(),
            version: "1.0.0".into(),
            min_macos_version: "13.0".into(),
            icon_file: None,
        });
        assert!(!no_icon.contains("CFBundleIconFile"));
    }

    #[test]
    fn sanitize_names_prevent_path_traversal_and_special_chars() {
        assert_eq!(sanitize_bundle_name("../Evil/App"), "Evil_App");
        assert_eq!(sanitize_bundle_name(".."), "UnboundPlayer");
        assert_eq!(sanitize_bundle_name("   ...  "), "UnboundPlayer");
        assert_eq!(sanitize_bundle_name("My Cool Game"), "My Cool Game");

        assert_eq!(
            sanitize_executable_name("../Evil/App; rm -rf /"),
            "Evil-App-rm-rf"
        );
        assert_eq!(sanitize_executable_name("My Cool Game"), "My-Cool-Game");
        assert_eq!(sanitize_executable_name("///"), "UnboundPlayer");
    }

    #[test]
    fn resolve_output_paths_matches_v2_native_unity_layouts() {
        let mac_dir =
            resolve_desktop_output_paths(DesktopTarget::Macos, Path::new("/tmp/out"), "My Game")
                .unwrap();
        assert_eq!(mac_dir.bundle_root, PathBuf::from("/tmp/out/My Game.app"));
        assert_eq!(
            mac_dir.executable_path,
            PathBuf::from("/tmp/out/My Game.app/Contents/MacOS/My-Game")
        );
        assert_eq!(
            mac_dir.data_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/Data")
        );
        assert_eq!(
            mac_dir.managed_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/Data/managed")
        );
        assert_eq!(
            mac_dir.assemblies_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/Data/Assemblies")
        );
        assert_eq!(
            mac_dir.dotnet_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/Data/dotnet")
        );

        let mac_explicit = resolve_desktop_output_paths(
            DesktopTarget::Macos,
            Path::new("/tmp/out/Custom.app"),
            "My Game",
        )
        .unwrap();
        assert_eq!(
            mac_explicit.bundle_root,
            PathBuf::from("/tmp/out/Custom.app")
        );

        let linux =
            resolve_desktop_output_paths(DesktopTarget::Linux, Path::new("/tmp/out"), "My Game")
                .unwrap();
        assert_eq!(linux.bundle_root, PathBuf::from("/tmp/out/My Game"));
        assert_eq!(
            linux.executable_path,
            PathBuf::from("/tmp/out/My Game/My-Game")
        );
        assert_eq!(
            linux.data_dir,
            PathBuf::from("/tmp/out/My Game/My-Game_Data")
        );
        assert_eq!(
            linux.managed_dir,
            PathBuf::from("/tmp/out/My Game/My-Game_Data/managed")
        );
        assert_eq!(
            linux.dotnet_dir,
            PathBuf::from("/tmp/out/My Game/My-Game_Data/dotnet")
        );

        let win =
            resolve_desktop_output_paths(DesktopTarget::Windows, Path::new("/tmp/out"), "My Game")
                .unwrap();
        assert_eq!(win.bundle_root, PathBuf::from("/tmp/out/My Game"));
        assert_eq!(
            win.executable_path,
            PathBuf::from("/tmp/out/My Game/My-Game.exe")
        );
        assert_eq!(win.data_dir, PathBuf::from("/tmp/out/My Game/My-Game_Data"));
    }

    #[test]
    fn write_macos_bundle_metadata_creates_plist_and_pkginfo() {
        let base = std::env::temp_dir().join(format!(
            "unbound-desktop-v2-layout-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);
        fs::create_dir_all(&base).unwrap();

        let paths = resolve_desktop_output_paths(DesktopTarget::Macos, &base, "Test Game").unwrap();
        let meta = MacosPlistMetadata {
            product_name: "Test Game".into(),
            executable_name: paths.executable_name.clone(),
            bundle_id: "com.unbound.testgame".into(),
            version: "1.2.0".into(),
            min_macos_version: "13.0".into(),
            icon_file: None,
        };
        write_macos_bundle_metadata(&paths, &meta).unwrap();

        let plist =
            fs::read_to_string(paths.contents_dir.as_ref().unwrap().join("Info.plist")).unwrap();
        assert!(plist.contains("com.unbound.testgame"));
        assert!(plist.contains("Test-Game"));
        assert_eq!(
            fs::read(paths.contents_dir.as_ref().unwrap().join("PkgInfo")).unwrap(),
            b"APPL????"
        );

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn output_path_guard_blocks_project_source_trees() {
        let base = std::env::temp_dir().join(format!(
            "unbound-desktop-outguard-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);
        let proj = base.join("Proj");
        fs::create_dir_all(proj.join("Assets")).unwrap();
        fs::create_dir_all(proj.join("Packages")).unwrap();
        fs::create_dir_all(proj.join("ProjectSettings")).unwrap();

        assert!(validate_output_not_inside_project_sources(&proj, &proj).is_err());
        assert!(validate_output_not_inside_project_sources(&proj, &base).is_err());
        assert!(
            validate_output_not_inside_project_sources(&proj, &proj.join("Assets/Out.app"))
                .is_err()
        );
        assert!(
            validate_output_not_inside_project_sources(
                &proj,
                &proj.join("nonexistent/../Assets/Out.app")
            )
            .is_err()
        );
        assert!(
            validate_output_not_inside_project_sources(&proj, &proj.join("Packages/Out.app"))
                .is_err()
        );
        assert!(
            validate_output_not_inside_project_sources(
                &proj,
                &proj.join("ProjectSettings/Out.app")
            )
            .is_err()
        );

        #[cfg(unix)]
        {
            let link_proj = base.join("ProjLink");
            std::os::unix::fs::symlink(&proj, &link_proj).unwrap();
            assert!(
                validate_output_not_inside_project_sources(
                    &proj,
                    &link_proj.join("nonexistent/../Assets/Out.app")
                )
                .is_err()
            );
        }

        assert!(
            validate_output_not_inside_project_sources(
                &proj,
                &unbound_project::unbound_dir_at(&proj, None).join("Builds/Out.app")
            )
            .is_ok()
        );
        assert!(
            validate_output_not_inside_project_sources(&proj, &base.join("Out/Game.app")).is_ok()
        );

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn scene_override_validation_rejects_traversal() {
        assert!(validate_relative_unity_path("../Secret.unity").is_err());
        assert!(validate_relative_unity_path("/etc/passwd").is_err());
        assert!(validate_relative_unity_path("").is_err());
        assert_eq!(
            validate_relative_unity_path("Assets\\Scenes\\Main.unity").unwrap(),
            "Assets/Scenes/Main.unity"
        );
    }

    #[test]
    fn skippable_dotnet_runtime_files_excludes_diagnostics_and_keeps_coreclr() {
        assert!(is_skippable_dotnet_runtime_file("createdump"));
        assert!(is_skippable_dotnet_runtime_file("libmscordaccore.so"));
        assert!(is_skippable_dotnet_runtime_file("libmscordbi.so"));
        assert!(is_skippable_dotnet_runtime_file(
            "libcoreclrtraceptprovider.so"
        ));
        assert!(is_skippable_dotnet_runtime_file(
            "System.Private.CoreLib.pdb"
        ));
        assert!(!is_skippable_dotnet_runtime_file("libcoreclr.so"));
        assert!(!is_skippable_dotnet_runtime_file("libclrjit.so"));
        assert!(!is_skippable_dotnet_runtime_file(
            "System.Private.CoreLib.dll"
        ));
        assert!(!is_skippable_dotnet_runtime_file("libhostfxr.so"));
    }

    #[test]
    fn desktop_pack_excludes_raw_sources_and_bakes_udoc() {
        let base = std::env::temp_dir().join(format!(
            "unbound-desktop-v2-pack-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        fs::create_dir_all(proj_dir.join("Assets/Scenes")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Materials")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Scripts")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Shaders")).unwrap();
        fs::create_dir_all(proj_dir.join("Packages")).unwrap();
        fs::create_dir_all(proj_dir.join("ProjectSettings")).unwrap();

        fs::write(
            proj_dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();

        let guid_scene = "11111111111111111111111111111111";
        let guid_mat = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let guid_shader = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        let guid_script = "cccccccccccccccccccccccccccccccc";

        fs::write(
            proj_dir.join("ProjectSettings/EditorBuildSettings.asset"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: {guid_scene}\n"
            ),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/Main.unity"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &10\nGameObject:\n  m_Name: Root\n  m_Material: {{fileID: 2100000, guid: {guid_mat}, type: 2}}\n  m_Script: {{fileID: 11500000, guid: {guid_script}, type: 3}}\n"
            ),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/Main.unity.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_scene}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Materials/Demo.mat"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Name: Demo\n  m_Shader: {{fileID: 4800000, guid: {guid_shader}, type: 3}}\n"
            ),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Materials/Demo.mat.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_mat}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Shaders/Demo.shader"),
            "Shader \"Custom/Demo\" { Properties {} SubShader { Pass {} } }\n",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Shaders/Demo.shader.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_shader}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scripts/Demo.cs"),
            "public class Demo : UnityEngine.MonoBehaviour {}\n",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scripts/Demo.cs.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_script}\n"),
        )
        .unwrap();

        let project = Project::open(&proj_dir).unwrap();
        let asset_db = project.asset_db();
        let discovered = discover_mobile_assets_with_scenes(
            &project,
            &asset_db,
            AssetDiscoveryOptions {
                exclude_builtin_packages: false,
                exclude_samples: false,
                seed_shaders: true,
                seed_streaming_assets: true,
                seed_project_settings: true,
            },
            None,
        );
        let scenes =
            resolve_default_build_scenes(&proj_dir, &project, &asset_db, &discovered.scenes);
        let data_dir = base.join("Data");
        fs::create_dir_all(&data_dir).unwrap();

        let mut packed =
            stage_desktop_scenes_and_assets(&project, &discovered, &scenes, &data_dir).unwrap();
        bake_desktop_models(&project, &asset_db, &data_dir, &mut packed.assets).unwrap();
        bake_desktop_yaml_documents(
            &asset_db,
            &data_dir,
            &HashMap::new(),
            &mut packed.scenes,
            &mut packed.assets,
        )
        .unwrap();
        bake_desktop_textures(&project, &data_dir, &mut packed.assets).unwrap();

        assert_eq!(packed.scenes.len(), 1);
        assert!(packed.scenes[0].pack_path.ends_with(".unity.udoc"));
        assert!(data_dir.join(&packed.scenes[0].pack_path).is_file());
        assert!(!data_dir.join("scenes/0.unity").exists());

        let mat = packed
            .assets
            .iter()
            .find(|a| a.guid == guid_mat)
            .expect("material packed");
        assert!(mat.pack_path.ends_with(".mat.udoc"));
        assert!(data_dir.join(&mat.pack_path).is_file());
        assert!(!data_dir.join("assets/Assets/Materials/Demo.mat").exists());

        // Shader metadata is preserved while raw .shader source is never written.
        assert_eq!(
            packed.shader_guids.get(guid_shader).map(String::as_str),
            Some("Custom/Demo")
        );
        assert!(!data_dir.join("assets/Assets/Shaders/Demo.shader").exists());

        // Raw .cs scripts are never written into `<Data>/`.
        assert!(!data_dir.join("assets/Assets/Scripts/Demo.cs").exists());

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn extract_compute_kernel_pragmas_keeps_only_kernel_declarations() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-desktop-compute-pragma-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let file = dir.join("Test.compute");
        fs::write(
            &file,
            "// comment\n#pragma kernel CSMain\n  #pragma kernel CSSetup ENABLE_DEBUG\n#pragma multi_compile _ FOO\n[numthreads(8,8,1)]\nvoid CSMain() {}\n",
        )
        .unwrap();

        let stub = extract_compute_kernel_pragmas(&file);
        assert_eq!(
            stub,
            "#pragma kernel CSMain\n#pragma kernel CSSetup ENABLE_DEBUG\n"
        );
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn scan_yaml_guid_references_finds_exact_32_hex_guids() {
        let yaml = "\
m_Shader: {fileID: 4800000, guid: A1B2C3D4E5F60718293A4B5C6D7E8F90, type: 3}
m_Tex: {fileID: 2800000, guid: 0123456789abcdef0123456789abcdef, type: 3}
m_TooShort: {guid: 12345}
m_TooLong: {guid: 0123456789abcdef0123456789abcdef0}
m_NonHex: {guid: z123456789abcdef0123456789abcdef}
";
        let guids = scan_yaml_guid_references(yaml);
        assert_eq!(guids.len(), 2);
        assert!(guids.contains("a1b2c3d4e5f60718293a4b5c6d7e8f90"));
        assert!(guids.contains("0123456789abcdef0123456789abcdef"));
    }

    #[test]
    fn pick_latest_semver_subdir_filters_by_major_version() {
        let dir =
            std::env::temp_dir().join(format!("unbound-desktop-dotnet-ver-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("9.0.12")).unwrap();
        fs::create_dir_all(dir.join("10.0.1")).unwrap();
        fs::create_dir_all(dir.join("10.0.5")).unwrap();
        fs::create_dir_all(dir.join("11.0.0")).unwrap();

        let (exact_ver, _) = pick_latest_semver_subdir(&dir, Some(10), None).unwrap();
        assert_eq!(exact_ver, "10.0.5");

        let (min_ver, _) = pick_latest_semver_subdir(&dir, None, Some(10)).unwrap();
        assert_eq!(min_ver, "11.0.0");

        assert!(pick_latest_semver_subdir(&dir, Some(12), None).is_err());
        let _ = fs::remove_dir_all(&dir);
    }

    fn write_sample_icon_png(path: &Path, size: u32) {
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent).unwrap();
        }
        let mut img = image::RgbaImage::new(size, size);
        for (x, y, px) in img.enumerate_pixels_mut() {
            *px = image::Rgba([
                ((x * 255) / size.max(1)) as u8,
                ((y * 255) / size.max(1)) as u8,
                160,
                255,
            ]);
        }
        img.save(path).unwrap();
    }

    fn write_cross_os_project_fixture(
        proj_dir: &Path,
        product_name: &str,
        company_name: &str,
        bundle_version: &str,
        with_icon: bool,
    ) {
        fs::create_dir_all(proj_dir.join("Assets/Scenes")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Scripts")).unwrap();
        fs::create_dir_all(proj_dir.join("Packages")).unwrap();
        fs::create_dir_all(proj_dir.join("ProjectSettings")).unwrap();

        fs::write(
            proj_dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();

        let guid_scene = "11111111111111111111111111111111";
        let guid_icon = "22222222222222222222222222222222";
        let guid_script = "33333333333333333333333333333333";

        let icon_yaml = if with_icon {
            write_sample_icon_png(&proj_dir.join("Assets/Icons/AppIcon.png"), 64);
            fs::write(
                proj_dir.join("Assets/Icons/AppIcon.png.meta"),
                format!("fileFormatVersion: 2\nguid: {guid_icon}\n"),
            )
            .unwrap();
            format!(
                "  m_BuildTargetIcons:\n  - m_BuildTarget: \n    m_Icons:\n    - m_Icon: {{fileID: 2800000, guid: {guid_icon}, type: 3}}\n      m_Width: 0\n      m_Height: 0\n      m_Kind: 0\n"
            )
        } else {
            String::new()
        };

        fs::write(
            proj_dir.join("ProjectSettings/ProjectSettings.asset"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  companyName: {company_name}\n  productName: {product_name}\n  bundleVersion: {bundle_version}\n{icon_yaml}"
            ),
        )
        .unwrap();
        fs::write(
            proj_dir.join("ProjectSettings/EditorBuildSettings.asset"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: {guid_scene}\n"
            ),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/Main.unity"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &10\nGameObject:\n  m_Name: Root\n",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/Main.unity.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_scene}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scripts/Hello.cs"),
            "public class Hello : UnityEngine.MonoBehaviour {}\n",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scripts/Hello.cs.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_script}\n"),
        )
        .unwrap();
    }

    fn write_synthetic_playback_engine(
        template_dir: &Path,
        platform: PlaybackPlatform,
        player_bytes: &[u8],
    ) {
        let version = env!("CARGO_PKG_VERSION");
        fs::create_dir_all(template_dir.join("bin")).unwrap();
        fs::create_dir_all(template_dir.join("managed")).unwrap();
        fs::create_dir_all(template_dir.join("dotnet/host/fxr/10.0.12")).unwrap();
        fs::create_dir_all(template_dir.join("dotnet/shared/Microsoft.NETCore.App/10.0.12"))
            .unwrap();

        fs::write(
            template_dir.join("bin").join(platform.player_binary_name()),
            player_bytes,
        )
        .unwrap();
        fs::write(
            template_dir.join("managed/Unbound.PlayerHost.dll"),
            b"PLAYER_HOST_DLL",
        )
        .unwrap();
        fs::write(
            template_dir.join("managed/Unbound.PlayerHost.runtimeconfig.json"),
            b"{}",
        )
        .unwrap();
        fs::write(
            template_dir.join("managed/UnityEngine.CoreModule.dll"),
            b"CORE_MODULE_DLL",
        )
        .unwrap();
        let physx_name = match platform {
            PlaybackPlatform::MacosArm64 => "libunbound_physx.dylib",
            PlaybackPlatform::LinuxX86_64 => "libunbound_physx.so",
            PlaybackPlatform::WindowsX86_64 => "unbound_physx.dll",
        };
        fs::write(template_dir.join("managed").join(physx_name), b"PHYSX").unwrap();
        fs::write(
            template_dir
                .join("dotnet/host/fxr/10.0.12")
                .join(platform.hostfxr_filename()),
            b"HOSTFXR",
        )
        .unwrap();
        fs::write(
            template_dir
                .join("dotnet/shared/Microsoft.NETCore.App/10.0.12/System.Private.CoreLib.dll"),
            b"CORELIB",
        )
        .unwrap();
        fs::write(template_dir.join("VERSION"), format!("{version}\n")).unwrap();
        let manifest = crate::desktop_templates::PlaybackEngineManifest {
            platform: platform.as_str().to_string(),
            version: version.to_string(),
            format: crate::desktop_templates::PLAYBACK_ENGINE_FORMAT.to_string(),
            dotnet_rid: Some(platform.dotnet_rid().to_string()),
            dotnet_runtime_version: Some("10.0.12".to_string()),
        };
        fs::write(
            template_dir.join("manifest.json"),
            serde_json::to_string_pretty(&manifest).unwrap(),
        )
        .unwrap();
    }

    fn contains_utf16le(haystack: &[u8], needle: &str) -> bool {
        let encoded: Vec<u8> = needle
            .encode_utf16()
            .flat_map(|u| u.to_le_bytes())
            .collect();
        haystack.windows(encoded.len()).any(|w| w == encoded)
    }

    #[test]
    fn cross_build_windows_bundle_from_any_host_injects_pe_icon_version_and_win_defines() {
        let base =
            std::env::temp_dir().join(format!("unbound-ds04-cross-win-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        let tpl_dir = base.join("Templates/windows-x86_64");
        let out_release = base.join("OutRelease");
        let out_dev = base.join("OutDev");

        write_cross_os_project_fixture(&proj_dir, "Cross Win App", "Unbound Studio", "2.4.7", true);
        let minimal_pe =
            crate::desktop_pe::tests::build_minimal_pe32_plus(PeSubsystem::WindowsCui, true, true);
        write_synthetic_playback_engine(&tpl_dir, PlaybackPlatform::WindowsX86_64, &minimal_pe);

        // 1. Release Windows cross-build (GUI subsystem + icon + VS_VERSION_INFO).
        let report = build_desktop(&DesktopBuildArgs {
            target: DesktopTarget::Windows,
            project: proj_dir.clone(),
            out: out_release.clone(),
            release: true,
            development: false,
            bundle_id: None,
            product_name: None,
            min_macos_version: None,
            playback_engine_dir: Some(base.join("Templates")),
            scenes: Vec::new(),
            skip_scripts: true,
            extra_scripting_defines: vec!["CUSTOM_WIN_FLAG".into()],
            no_build_player_handler: true,
            run_build_callbacks: false,
            no_build_callbacks: true,
        })
        .unwrap();

        let exe = report.executable_path;
        assert!(exe.is_file(), "expected {}", exe.display());
        assert_eq!(
            exe.file_name().and_then(|n| n.to_str()),
            Some("Cross-Win-App.exe")
        );
        let data_dir = report.artifact_path.join("Cross-Win-App_Data");
        assert!(data_dir.join("boot.ubc").is_file());
        assert!(data_dir.join("pack_index.json").is_file());
        assert!(data_dir.join("shaders.ushader").is_file());
        assert!(data_dir.join("manifest.json").is_file());
        assert!(data_dir.join("managed/Unbound.PlayerHost.dll").is_file());
        assert!(data_dir.join("managed/unbound_physx.dll").is_file());
        assert!(
            data_dir
                .join("dotnet/host/fxr/10.0.12/hostfxr.dll")
                .is_file()
        );

        // Inspect patched PE32+ binary: valid invariants, GUI subsystem, icon, VS_VERSION_INFO,
        // and preserved RT_MANIFEST.
        let patched_pe = fs::read(&exe).unwrap();
        crate::desktop_pe::validate_pe_invariants(&patched_pe).unwrap();
        let pe_info = crate::desktop_pe::inspect_pe(&patched_pe).unwrap();
        assert_eq!(pe_info.subsystem, PeSubsystem::WindowsGui);
        let tree = crate::desktop_pe::parse_pe_resources(&patched_pe).unwrap();
        assert!(tree.contains_key(&crate::desktop_pe::ResourceKey::Id(
            crate::desktop_pe::RT_GROUP_ICON
        )));
        let icons = tree
            .get(&crate::desktop_pe::ResourceKey::Id(
                crate::desktop_pe::RT_ICON,
            ))
            .expect("RT_ICON entries");
        assert_eq!(icons.len(), crate::desktop_pe::STANDARD_ICO_SIZES.len());
        assert!(tree.contains_key(&crate::desktop_pe::ResourceKey::Id(
            crate::desktop_pe::RT_MANIFEST
        )));
        let ver_leaf = &tree[&crate::desktop_pe::ResourceKey::Id(crate::desktop_pe::RT_VERSION)]
            [&crate::desktop_pe::ResourceKey::Id(1)]
            [&crate::desktop_pe::ResourceKey::Id(crate::desktop_pe::LANG_EN_US)];
        assert!(contains_utf16le(&ver_leaf.data, "Cross Win App"));
        assert!(contains_utf16le(&ver_leaf.data, "Unbound Studio"));
        assert!(contains_utf16le(&ver_leaf.data, "2.4.7"));

        // Verify boot.ubc defines & graphics backend.
        let boot =
            DesktopBootConfig::decode_ubc1(&fs::read(data_dir.join("boot.ubc")).unwrap()).unwrap();
        assert_eq!(boot.target_os, "windows");
        assert_eq!(boot.graphics_device, "Vulkan");
        assert!(
            boot.scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_WIN")
        );
        assert!(
            boot.scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE")
        );
        assert!(boot.scripting_defines.iter().any(|d| d == "UNITY_64"));
        assert!(
            boot.scripting_defines
                .iter()
                .any(|d| d == "CUSTOM_WIN_FLAG")
        );
        assert!(
            !boot
                .scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_LINUX")
        );
        assert!(
            !boot
                .scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_OSX")
        );
        assert!(
            boot.shader_defines
                .iter()
                .any(|d| d == "SHADER_API_DESKTOP")
        );

        // Zero wrapper scripts or raw Unity source files anywhere in the bundle.
        for entry in WalkDir::new(&report.artifact_path)
            .into_iter()
            .filter_map(|e| e.ok())
            .filter(|e| e.file_type().is_file())
        {
            let ext = entry
                .path()
                .extension()
                .and_then(|e| e.to_str())
                .map(|s| s.to_ascii_lowercase())
                .unwrap_or_default();
            assert!(
                !matches!(
                    ext.as_str(),
                    "cmd" | "bat" | "sh" | "cs" | "unity" | "shader"
                ),
                "unexpected wrapper or raw source file in Windows bundle: {}",
                entry.path().display()
            );
        }

        // 2. Development Windows cross-build keeps CUI subsystem for live console/log behavior.
        let dev_report = build_desktop(&DesktopBuildArgs {
            target: DesktopTarget::Windows,
            project: proj_dir.clone(),
            out: out_dev,
            release: false,
            development: true,
            bundle_id: None,
            product_name: None,
            min_macos_version: None,
            playback_engine_dir: Some(tpl_dir),
            scenes: Vec::new(),
            skip_scripts: true,
            extra_scripting_defines: Vec::new(),
            no_build_player_handler: true,
            run_build_callbacks: false,
            no_build_callbacks: true,
        })
        .unwrap();
        let dev_pe = fs::read(&dev_report.executable_path).unwrap();
        assert_eq!(
            crate::desktop_pe::inspect_pe(&dev_pe).unwrap().subsystem,
            PeSubsystem::WindowsCui
        );

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn cross_build_macos_app_bundle_from_any_host_generates_icns_plist_and_osx_defines() {
        let base =
            std::env::temp_dir().join(format!("unbound-ds04-cross-mac-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        let tpl_dir = base.join("Templates/macos-arm64");
        let out_dir = base.join("Out");

        write_cross_os_project_fixture(&proj_dir, "Cross Mac App", "Unbound Studio", "3.1.0", true);
        let macos_player_bytes: Vec<u8> = {
            #[cfg(target_os = "macos")]
            {
                // On macOS hosts `build_desktop` ad-hoc signs the resulting `.app` bundle via
                // `codesign`, which requires a valid Mach-O executable.
                fs::read(std::env::current_exe().unwrap()).unwrap()
            }
            #[cfg(not(target_os = "macos"))]
            {
                b"\xCF\xFA\xED\xFEMACH_O_ARM64_PLAYER".to_vec()
            }
        };
        write_synthetic_playback_engine(
            &tpl_dir,
            PlaybackPlatform::MacosArm64,
            &macos_player_bytes,
        );

        let report = build_desktop(&DesktopBuildArgs {
            target: DesktopTarget::Macos,
            project: proj_dir,
            out: out_dir,
            release: true,
            development: false,
            bundle_id: Some("com.unbound.crossmac".into()),
            product_name: None,
            min_macos_version: Some("14.0".into()),
            playback_engine_dir: Some(base.join("Templates")),
            scenes: Vec::new(),
            skip_scripts: true,
            extra_scripting_defines: Vec::new(),
            no_build_player_handler: true,
            run_build_callbacks: false,
            no_build_callbacks: true,
        })
        .unwrap();

        assert_eq!(
            report.artifact_path.file_name().and_then(|n| n.to_str()),
            Some("Cross Mac App.app")
        );
        let contents = report.artifact_path.join("Contents");
        let plist = fs::read_to_string(contents.join("Info.plist")).unwrap();
        assert!(plist.contains("<key>CFBundleExecutable</key>\n\t<string>Cross-Mac-App</string>"));
        assert!(
            plist
                .contains("<key>CFBundleIdentifier</key>\n\t<string>com.unbound.crossmac</string>")
        );
        assert!(plist.contains("<key>CFBundleIconFile</key>\n\t<string>AppIcon</string>"));
        assert!(plist.contains("<key>LSMinimumSystemVersion</key>\n\t<string>14.0</string>"));
        assert_eq!(fs::read(contents.join("PkgInfo")).unwrap(), b"APPL????");

        let macos_exec = contents.join("MacOS/Cross-Mac-App");
        assert!(macos_exec.is_file());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = fs::metadata(&macos_exec).unwrap().permissions().mode() & 0o777;
            assert_eq!(mode, 0o755, "macOS executable must have 0o755 permissions");
        }
        #[cfg(not(target_os = "macos"))]
        assert_eq!(
            fs::read(&macos_exec).unwrap(),
            macos_player_bytes,
            "cross-OS macOS template binary bytes must be preserved verbatim"
        );
        #[cfg(target_os = "macos")]
        {
            assert!(
                contents.join("_CodeSignature/CodeResources").is_file(),
                "macOS host build must ad-hoc sign the .app bundle"
            );
            let verify = Command::new("codesign")
                .args(["--verify", "--deep", "--strict"])
                .arg(&report.artifact_path)
                .output()
                .unwrap();
            assert!(
                verify.status.success(),
                "codesign --verify --deep --strict failed: {}",
                String::from_utf8_lossy(&verify.stderr)
            );
        }

        // Pure-Rust .icns generated cleanly without iconutil.
        let icns_path = contents.join("Resources/AppIcon.icns");
        assert!(icns_path.is_file());
        let icns_bytes = fs::read(&icns_path).unwrap();
        let chunks = crate::desktop_icns::parse_icns(&icns_bytes).unwrap();
        assert_eq!(chunks.len(), crate::desktop_icns::STANDARD_ICNS_SPECS.len());
        assert!(
            chunks
                .iter()
                .all(|c| crate::desktop_icns::is_png_payload(&c.data))
        );

        let data_dir = contents.join("Resources/Data");
        assert!(data_dir.join("boot.ubc").is_file());
        assert!(data_dir.join("pack_index.json").is_file());
        assert!(data_dir.join("shaders.ushader").is_file());
        assert!(data_dir.join("managed/Unbound.PlayerHost.dll").is_file());
        assert!(data_dir.join("managed/libunbound_physx.dylib").is_file());
        assert!(
            data_dir
                .join("dotnet/host/fxr/10.0.12/libhostfxr.dylib")
                .is_file()
        );

        let boot =
            DesktopBootConfig::decode_ubc1(&fs::read(data_dir.join("boot.ubc")).unwrap()).unwrap();
        assert_eq!(boot.target_os, "macos");
        assert_eq!(boot.graphics_device, "Metal");
        assert!(
            boot.scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_OSX")
        );
        assert!(
            boot.scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE")
        );
        assert!(boot.scripting_defines.iter().any(|d| d == "UNITY_64"));
        assert!(
            !boot
                .scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_LINUX")
        );
        assert!(
            !boot
                .scripting_defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_WIN")
        );
        assert!(
            boot.shader_defines
                .iter()
                .any(|d| d == "SHADER_API_DESKTOP")
        );
        assert!(
            boot.shader_defines
                .iter()
                .any(|d| d == "UNITY_FRAMEBUFFER_FETCH_AVAILABLE")
        );

        // Zero wrapper scripts or raw source leaks in the .app bundle.
        for entry in WalkDir::new(&report.artifact_path)
            .into_iter()
            .filter_map(|e| e.ok())
            .filter(|e| e.file_type().is_file())
        {
            let ext = entry
                .path()
                .extension()
                .and_then(|e| e.to_str())
                .map(|s| s.to_ascii_lowercase())
                .unwrap_or_default();
            assert!(
                !matches!(
                    ext.as_str(),
                    "sh" | "cmd" | "bat" | "cs" | "unity" | "shader"
                ),
                "unexpected wrapper or raw source file in macOS bundle: {}",
                entry.path().display()
            );
        }

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn cross_os_script_graph_selects_target_defines_and_asmdefs() {
        let base =
            std::env::temp_dir().join(format!("unbound-ds04-script-graph-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        write_cross_os_project_fixture(&proj_dir, "Graph App", "Unbound", "1.0.0", false);

        for (dir, asm_name, platform, define_constraint) in [
            (
                "Assets/WinOnly",
                "WinOnly",
                "WindowsStandalone64",
                "UNITY_STANDALONE_WIN",
            ),
            (
                "Assets/MacOnly",
                "MacOnly",
                "macOSStandalone",
                "UNITY_STANDALONE_OSX",
            ),
            (
                "Assets/LinuxOnly",
                "LinuxOnly",
                "LinuxStandalone64",
                "UNITY_STANDALONE_LINUX",
            ),
        ] {
            let d = proj_dir.join(dir);
            fs::create_dir_all(&d).unwrap();
            fs::write(
                d.join(format!("{asm_name}.asmdef")),
                serde_json::json!({
                    "name": asm_name,
                    "includePlatforms": [platform],
                    "defineConstraints": [define_constraint]
                })
                .to_string(),
            )
            .unwrap();
            fs::write(
                d.join(format!("{asm_name}.cs")),
                format!("public class {asm_name} {{}}\n"),
            )
            .unwrap();
        }

        let project = Project::open(&proj_dir).unwrap();
        let plugins = unbound_runtime::prepare_plugins(&project);

        let win_graph = project
            .script_graph_with_plugins(
                CompileMode::Player,
                DesktopTarget::Windows.build_target_name(),
                &plugins,
            )
            .unwrap();
        let win_names: Vec<&str> = win_graph
            .assemblies
            .iter()
            .map(|a| a.name.as_str())
            .collect();
        assert!(win_names.contains(&"WinOnly"), "{win_names:?}");
        assert!(!win_names.contains(&"MacOnly"), "{win_names:?}");
        assert!(!win_names.contains(&"LinuxOnly"), "{win_names:?}");
        let win_asm = win_graph
            .assemblies
            .iter()
            .find(|a| a.name == "WinOnly")
            .unwrap();
        assert!(win_asm.defines.iter().any(|d| d == "UNITY_STANDALONE_WIN"));
        assert!(win_asm.defines.iter().any(|d| d == "UNITY_STANDALONE"));
        assert!(win_asm.defines.iter().any(|d| d == "UNITY_64"));
        assert!(
            !win_asm
                .defines
                .iter()
                .any(|d| d == "UNITY_STANDALONE_LINUX")
        );

        let mac_graph = project
            .script_graph_with_plugins(
                CompileMode::Player,
                DesktopTarget::Macos.build_target_name(),
                &plugins,
            )
            .unwrap();
        let mac_names: Vec<&str> = mac_graph
            .assemblies
            .iter()
            .map(|a| a.name.as_str())
            .collect();
        assert!(mac_names.contains(&"MacOnly"), "{mac_names:?}");
        assert!(!mac_names.contains(&"WinOnly"), "{mac_names:?}");
        assert!(!mac_names.contains(&"LinuxOnly"), "{mac_names:?}");

        let linux_graph = project
            .script_graph_with_plugins(
                CompileMode::Player,
                DesktopTarget::Linux.build_target_name(),
                &plugins,
            )
            .unwrap();
        let linux_names: Vec<&str> = linux_graph
            .assemblies
            .iter()
            .map(|a| a.name.as_str())
            .collect();
        assert!(linux_names.contains(&"LinuxOnly"), "{linux_names:?}");
        assert!(!linux_names.contains(&"WinOnly"), "{linux_names:?}");
        assert!(!linux_names.contains(&"MacOnly"), "{linux_names:?}");

        assert_eq!(DesktopTarget::Windows.native_plugin_extensions(), &["dll"]);
        assert_eq!(DesktopTarget::Linux.native_plugin_extensions(), &["so"]);
        assert_eq!(
            DesktopTarget::Macos.native_plugin_extensions(),
            &["bundle", "dylib"]
        );

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn build_desktop_enforces_strict_unbound_package_gate() {
        let base =
            std::env::temp_dir().join(format!("unbound-ds04-pkg-gate-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        let tpl_dir = base.join("Templates/windows-x86_64");
        let out_dir = base.join("Out");

        write_cross_os_project_fixture(&proj_dir, "Gated App", "Unbound", "1.0.0", false);
        // Add an unresolved non-module com.unity.* runtime package and enable strict unbound provider.
        fs::write(
            proj_dir.join("Packages/manifest.json"),
            r#"{"dependencies":{"com.unity.nonexistent.runtime":"1.2.3"}}"#,
        )
        .unwrap();
        let cached_unity_pkg =
            proj_dir.join("Library/PackageCache/com.unity.nonexistent.runtime@1.2.3");
        fs::create_dir_all(cached_unity_pkg.join("Runtime")).unwrap();
        fs::write(
            cached_unity_pkg.join("package.json"),
            r#"{"name":"com.unity.nonexistent.runtime","version":"1.2.3"}"#,
        )
        .unwrap();
        fs::write(
            cached_unity_pkg.join("Runtime/Stub.cs"),
            "public class Stub {}\n",
        )
        .unwrap();

        let unbound_dir = unbound_project::unbound_dir_at(&proj_dir, None);
        fs::create_dir_all(&unbound_dir).unwrap();
        fs::write(
            unbound_dir.join(unbound_project::packages::PROJECT_PROVIDER_CONFIG),
            "provider = \"unbound\"\n",
        )
        .unwrap();

        let minimal_pe = crate::desktop_pe::tests::build_minimal_pe32_plus(
            PeSubsystem::WindowsCui,
            false,
            false,
        );
        write_synthetic_playback_engine(&tpl_dir, PlaybackPlatform::WindowsX86_64, &minimal_pe);

        let err = build_desktop(&DesktopBuildArgs {
            target: DesktopTarget::Windows,
            project: proj_dir,
            out: out_dir,
            release: true,
            development: false,
            bundle_id: None,
            product_name: None,
            min_macos_version: None,
            playback_engine_dir: Some(tpl_dir),
            scenes: Vec::new(),
            skip_scripts: true,
            extra_scripting_defines: Vec::new(),
            no_build_player_handler: true,
            run_build_callbacks: false,
            no_build_callbacks: true,
        })
        .unwrap_err()
        .to_string();

        assert!(
            err.contains("strict --package-provider=unbound publication gate failed"),
            "unexpected error: {err}"
        );
        assert!(
            err.contains("com.unity.nonexistent.runtime"),
            "error should name offending package: {err}"
        );

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn windows_pe_patching_tolerates_unsupported_icon_format_and_keeps_version_info() {
        let base =
            std::env::temp_dir().join(format!("unbound-ds04-win-psd-icon-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        let tpl_dir = base.join("Templates/windows-x86_64");
        let out_dir = base.join("Out");

        write_cross_os_project_fixture(&proj_dir, "Psd Icon App", "Unbound", "1.5.0", false);
        let guid_psd = "44444444444444444444444444444444";
        fs::create_dir_all(proj_dir.join("Assets/Icons")).unwrap();
        fs::write(proj_dir.join("Assets/Icons/AppIcon.psd"), b"8BPS_FAKE_PSD").unwrap();
        fs::write(
            proj_dir.join("Assets/Icons/AppIcon.psd.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_psd}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("ProjectSettings/ProjectSettings.asset"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  companyName: Unbound\n  productName: Psd Icon App\n  bundleVersion: 1.5.0\n  m_BuildTargetIcons:\n  - m_BuildTarget: \n    m_Icons:\n    - m_Icon: {{fileID: 2800000, guid: {guid_psd}, type: 3}}\n      m_Width: 0\n      m_Height: 0\n      m_Kind: 0\n"
            ),
        )
        .unwrap();

        let minimal_pe =
            crate::desktop_pe::tests::build_minimal_pe32_plus(PeSubsystem::WindowsCui, true, false);
        write_synthetic_playback_engine(&tpl_dir, PlaybackPlatform::WindowsX86_64, &minimal_pe);

        let report = build_desktop(&DesktopBuildArgs {
            target: DesktopTarget::Windows,
            project: proj_dir,
            out: out_dir,
            release: true,
            development: false,
            bundle_id: None,
            product_name: None,
            min_macos_version: None,
            playback_engine_dir: Some(tpl_dir),
            scenes: Vec::new(),
            skip_scripts: true,
            extra_scripting_defines: Vec::new(),
            no_build_player_handler: true,
            run_build_callbacks: false,
            no_build_callbacks: true,
        })
        .unwrap();

        let patched = fs::read(&report.executable_path).unwrap();
        crate::desktop_pe::validate_pe_invariants(&patched).unwrap();
        assert_eq!(
            crate::desktop_pe::inspect_pe(&patched).unwrap().subsystem,
            PeSubsystem::WindowsGui
        );
        let tree = crate::desktop_pe::parse_pe_resources(&patched).unwrap();
        assert!(tree.contains_key(&crate::desktop_pe::ResourceKey::Id(
            crate::desktop_pe::RT_VERSION
        )));
        assert!(!tree.contains_key(&crate::desktop_pe::ResourceKey::Id(
            crate::desktop_pe::RT_GROUP_ICON
        )));

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn desktop_native_plugin_cpu_filter_rejects_foreign_arch() {
        let make_plugin = |path: &str, platform: &str, cpu: &str| {
            let meta_yaml = format!(
                "fileFormatVersion: 2\nguid: 1234567890abcdef1234567890abcdef\nPluginImporter:\n  platformData:\n    Any:\n      enabled: 0\n      settings: {{}}\n    {platform}:\n      enabled: 1\n      settings:\n        CPU: {cpu}\n"
            );
            let meta = unbound_yaml::parse_meta_value(&meta_yaml).unwrap();
            unbound_project::plugins::native_plugin_from_meta(Path::new(path), path, &meta)
        };

        let win_x64 = make_plugin("Assets/Plugins/x86_64/foo.dll", "Win64", "x86_64");
        let win_arm64 = make_plugin("Assets/Plugins/ARM64/foo.dll", "Win64", "ARM64");
        let win_any = make_plugin("Assets/Plugins/foo.dll", "Win64", "AnyCPU");
        assert!(plugin_matches_desktop_cpu(&win_x64, DesktopTarget::Windows));
        assert!(!plugin_matches_desktop_cpu(
            &win_arm64,
            DesktopTarget::Windows
        ));
        assert!(plugin_matches_desktop_cpu(&win_any, DesktopTarget::Windows));

        let mac_arm64 = make_plugin("Assets/Plugins/ARM64/libfoo.dylib", "OSXUniversal", "ARM64");
        let mac_x64 = make_plugin(
            "Assets/Plugins/x86_64/libfoo.dylib",
            "OSXUniversal",
            "x86_64",
        );
        assert!(plugin_matches_desktop_cpu(&mac_arm64, DesktopTarget::Macos));
        assert!(!plugin_matches_desktop_cpu(&mac_x64, DesktopTarget::Macos));

        let linux_x64 = make_plugin("Assets/Plugins/x86_64/libfoo.so", "Linux64", "x86_64");
        let linux_arm64 = make_plugin("Assets/Plugins/ARM64/libfoo.so", "Linux64", "ARM64");
        assert!(plugin_matches_desktop_cpu(&linux_x64, DesktopTarget::Linux));
        assert!(!plugin_matches_desktop_cpu(
            &linux_arm64,
            DesktopTarget::Linux
        ));
    }

    #[test]
    fn validate_managed_payload_ready_fails_fast_when_legacy_template_lacks_target_physx() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ds04-legacy-physx-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        fs::write(dir.join("Unbound.Host.dll"), b"HOST").unwrap();
        fs::write(dir.join("Unbound.Host.runtimeconfig.json"), b"{}").unwrap();
        fs::write(dir.join("UnityEngine.CoreModule.dll"), b"CORE").unwrap();

        let err = validate_managed_payload_ready(&dir, DesktopTarget::Windows)
            .unwrap_err()
            .to_string();
        assert!(
            err.contains("unbound_physx.dll") || err.contains("Unbound.PlayerHost.dll"),
            "unexpected error: {err}"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn should_strip_staged_binary_only_runs_for_local_host_release_builds() {
        let all_targets = [
            DesktopTarget::Macos,
            DesktopTarget::Linux,
            DesktopTarget::Windows,
        ];
        let host_target = all_targets
            .into_iter()
            .find(|t| t.is_current_host())
            .expect("current host OS must map to a supported DesktopTarget");

        // Local host release build: strip runs.
        assert!(should_strip_staged_binary(host_target, false, false));

        // Development builds never strip.
        assert!(!should_strip_staged_binary(host_target, true, false));
        assert!(!should_strip_staged_binary(host_target, true, true));

        // Pre-packaged PlaybackEngine templates never re-strip (preserves macOS ad-hoc signature).
        assert!(!should_strip_staged_binary(host_target, false, true));

        // Cross-OS targets never run host `strip`.
        for other in all_targets.into_iter().filter(|t| *t != host_target) {
            assert!(!should_strip_staged_binary(other, false, false));
            assert!(!should_strip_staged_binary(other, false, true));
            assert!(!should_strip_staged_binary(other, true, false));
            assert!(!should_strip_staged_binary(other, true, true));
        }
    }

    #[test]
    fn stage_player_binary_preserves_template_bytes_verbatim_in_release_builds() {
        let host_target = [
            DesktopTarget::Macos,
            DesktopTarget::Linux,
            DesktopTarget::Windows,
        ]
        .into_iter()
        .find(|t| t.is_current_host())
        .expect("current host OS must map to a supported DesktopTarget");

        let base =
            std::env::temp_dir().join(format!("unbound-ds07-stage-player-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        fs::create_dir_all(&base).unwrap();

        let current_exe = std::env::current_exe().unwrap();
        let src_bytes = fs::read(&current_exe).unwrap();

        // 1. Pre-packaged PlaybackEngine template: release staging must preserve bytes verbatim
        //    without running `strip`.
        let tpl_out = base.join("from-template");
        let tpl_paths = resolve_desktop_output_paths(host_target, &tpl_out, "TemplateApp").unwrap();
        stage_player_binary(&tpl_paths, host_target, &current_exe, false, true).unwrap();
        assert_eq!(
            fs::read(&tpl_paths.executable_path).unwrap(),
            src_bytes,
            "staging a pre-packaged PlaybackEngine template binary must not modify its bytes"
        );

        // 2. Local host release build control (`from_template = false`): stripping runs and on
        //    macOS the stripped executable is immediately ad-hoc re-signed.
        let local_out = base.join("from-local");
        let local_paths =
            resolve_desktop_output_paths(host_target, &local_out, "LocalApp").unwrap();
        stage_player_binary(&local_paths, host_target, &current_exe, false, false).unwrap();
        assert!(local_paths.executable_path.is_file());
        #[cfg(target_os = "macos")]
        {
            let verify = Command::new("codesign")
                .args(["--verify", "--strict"])
                .arg(&local_paths.executable_path)
                .output()
                .unwrap();
            assert!(
                verify.status.success(),
                "locally stripped macOS player binary must retain a valid ad-hoc signature: {}",
                String::from_utf8_lossy(&verify.stderr)
            );
        }

        let _ = fs::remove_dir_all(&base);
    }
}
