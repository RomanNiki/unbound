//! `unbound build <macos|linux|windows>` / `unbound build --target <macos|linux|windows>`:
//! standalone desktop player bundler.
//!
//! Produces a self-contained native desktop player bundle:
//! - macOS: `<OutDir>/<ProductName>.app` (`Contents/Info.plist`, `Contents/PkgInfo`,
//!   `Contents/MacOS/<Executable>`, `Contents/MacOS/unbound-player`,
//!   `Contents/Resources/{managed,Assemblies,Game,Data}` + optional `AppIcon.icns`/`.png`)
//! - Linux: `<OutDir>/<ProductName>/` (`<Executable>`, `unbound-player`,
//!   `{managed,Assemblies,Game,Data}`)
//! - Windows: `<OutDir>/<ProductName>/` (`<Executable>.cmd`, `unbound-player.exe`,
//!   `{managed,Assemblies,Game,Data}`)

use crate::asset_discovery::{
    AssetDiscoveryOptions, discover_mobile_assets_with_scenes, has_editor_segment, has_test_segment,
};
use crate::build_android_gradle::{resize_icon_to_png, resolve_icon_path_by_guid, xml_escape};
use crate::build_ios::sanitize_bundle_id;
use crate::targets::current_host_os;
use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Component, Path, PathBuf};
use std::process::Command;
use std::time::Instant;
use unbound_compat::CompileMode;
use unbound_project::{
    CodeOptimization, PackageSource, Project, assetdb::read_meta_guid, compile::CompileResponse,
};
use walkdir::WalkDir;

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

    pub fn validate_host(self, host_os: &str) -> Result<()> {
        let normalized = match host_os.trim() {
            "darwin" | "osx" => "macos",
            other => other,
        };
        if normalized != self.host_os() {
            bail!(
                "standalone '{}' build requires a '{}' host (current host: '{}'); \
                 cross-building desktop standalone players is not supported",
                self.as_str(),
                self.host_os(),
                normalized
            );
        }
        Ok(())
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

/// Computed output paths for a desktop standalone bundle.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DesktopOutputPaths {
    pub bundle_root: PathBuf,
    pub contents_dir: Option<PathBuf>,
    pub executable_path: PathBuf,
    pub runtime_binary_path: PathBuf,
    pub resources_dir: PathBuf,
    pub managed_dir: PathBuf,
    pub assemblies_dir: PathBuf,
    pub game_dir: PathBuf,
    pub data_dir: PathBuf,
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

/// Resolves all internal paths for a desktop standalone bundle from `--out` and product metadata.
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
            Ok(DesktopOutputPaths {
                executable_path: macos_dir.join(&safe_exec),
                runtime_binary_path: macos_dir.join("unbound-player"),
                managed_dir: resources_dir.join("managed"),
                assemblies_dir: resources_dir.join("Assemblies"),
                game_dir: resources_dir.join("Game"),
                data_dir: resources_dir.join("Data"),
                resources_dir,
                contents_dir: Some(contents_dir),
                bundle_root,
                executable_name: safe_exec,
            })
        }
        DesktopTarget::Linux => {
            let bundle_root = out.join(&safe_bundle);
            let resources_dir = bundle_root.clone();
            Ok(DesktopOutputPaths {
                executable_path: bundle_root.join(&safe_exec),
                runtime_binary_path: bundle_root.join("unbound-player"),
                managed_dir: bundle_root.join("managed"),
                assemblies_dir: bundle_root.join("Assemblies"),
                game_dir: bundle_root.join("Game"),
                data_dir: bundle_root.join("Data"),
                resources_dir,
                contents_dir: None,
                bundle_root,
                executable_name: safe_exec,
            })
        }
        DesktopTarget::Windows => {
            let bundle_root = out.join(&safe_bundle);
            let resources_dir = bundle_root.clone();
            Ok(DesktopOutputPaths {
                executable_path: bundle_root.join(format!("{safe_exec}.cmd")),
                runtime_binary_path: bundle_root.join("unbound-player.exe"),
                managed_dir: bundle_root.join("managed"),
                assemblies_dir: bundle_root.join("Assemblies"),
                game_dir: bundle_root.join("Game"),
                data_dir: bundle_root.join("Data"),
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

    // Walk components left-to-right, canonicalizing symlinks on existing segments before popping
    // `..`, then normalize any remaining `.`/`..` segments and re-canonicalize the longest
    // existing prefix so symlinked roots (e.g. `/tmp` -> `/private/tmp`) always match canonical paths.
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

    // Peel trailing non-existent components via `components().next_back()` and canonicalize
    // the longest existing ancestor.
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

/// Generates the POSIX launcher script for macOS `.app` or Linux standalone bundles.
pub fn generate_unix_launcher_script(
    target: DesktopTarget,
    bundle_id: &str,
    development: bool,
) -> String {
    let safe_id = sanitize_executable_name(bundle_id);
    let opt_mode = if development { "debug" } else { "release" };
    match target {
        DesktopTarget::Macos => format!(
            r#"#!/bin/sh
set -eu

SCRIPT_DIR="$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)"
RESOURCES_DIR="$SCRIPT_DIR/../Resources"

export UNBOUND_MANAGED_DIR="$RESOURCES_DIR/managed"
export UNBOUND_NO_HOT_RELOAD=1
export UNBOUND_CODE_OPTIMIZATION="{opt_mode}"

if [ -z "${{UNBOUND_PROJECT_DATA:-}}" ]; then
    if [ -n "${{HOME:-}}" ]; then
        PROJECT_DATA="$HOME/Library/Caches/{safe_id}/UnboundData"
    else
        PROJECT_DATA="${{TMPDIR:-/tmp}}/unbound-player-{safe_id}"
    fi
else
    PROJECT_DATA="$UNBOUND_PROJECT_DATA"
fi
mkdir -p "$PROJECT_DATA"

# Strip macOS LaunchServices process serial number argument (`-psn_*`) when opened via Finder/`open`.
if [ "$#" -gt 0 ]; then
    case "$1" in
        -psn_*)
            shift
            ;;
    esac
fi

exec "$SCRIPT_DIR/unbound-player" \
    --project-data "$PROJECT_DATA" \
    run \
    --project "$RESOURCES_DIR/Game" \
    --target Standalone \
    --player \
    --no-watch \
    "$@"
"#
        ),
        DesktopTarget::Linux => format!(
            r#"#!/bin/sh
set -eu

SCRIPT_DIR="$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)"

export UNBOUND_MANAGED_DIR="$SCRIPT_DIR/managed"
export UNBOUND_NO_HOT_RELOAD=1
export UNBOUND_CODE_OPTIMIZATION="{opt_mode}"

if [ -z "${{UNBOUND_PROJECT_DATA:-}}" ]; then
    CACHE_BASE="${{XDG_CACHE_HOME:-${{HOME:-/tmp}}/.cache}}"
    PROJECT_DATA="$CACHE_BASE/unbound-player/{safe_id}"
else
    PROJECT_DATA="$UNBOUND_PROJECT_DATA"
fi
mkdir -p "$PROJECT_DATA"

exec "$SCRIPT_DIR/unbound-player" \
    --project-data "$PROJECT_DATA" \
    run \
    --project "$SCRIPT_DIR/Game" \
    --target Standalone \
    --player \
    --no-watch \
    "$@"
"#
        ),
        DesktopTarget::Windows => String::new(),
    }
}

/// Generates the Windows `.cmd` launcher script for Windows standalone bundles.
pub fn generate_windows_launcher_script(bundle_id: &str, development: bool) -> String {
    let safe_id = sanitize_executable_name(bundle_id);
    let opt_mode = if development { "debug" } else { "release" };
    format!(
        "@echo off\r\n\
setlocal\r\n\
set \"SCRIPT_DIR=%~dp0\"\r\n\
set \"UNBOUND_MANAGED_DIR=%SCRIPT_DIR%managed\"\r\n\
set \"UNBOUND_NO_HOT_RELOAD=1\"\r\n\
set \"UNBOUND_CODE_OPTIMIZATION={opt_mode}\"\r\n\
if \"%UNBOUND_PROJECT_DATA%\"==\"\" (\r\n\
  if not \"%LOCALAPPDATA%\"==\"\" (\r\n\
    set \"PROJECT_DATA=%LOCALAPPDATA%\\UnboundPlayer\\{safe_id}\"\r\n\
  ) else (\r\n\
    set \"PROJECT_DATA=%TEMP%\\unbound-player-{safe_id}\"\r\n\
  )\r\n\
) else (\r\n\
  set \"PROJECT_DATA=%UNBOUND_PROJECT_DATA%\"\r\n\
)\r\n\
if not exist \"%PROJECT_DATA%\" mkdir \"%PROJECT_DATA%\"\r\n\
\"%SCRIPT_DIR%unbound-player.exe\" --project-data \"%PROJECT_DATA%\" run --project \"%SCRIPT_DIR%Game\" --target Standalone --player --no-watch %*\r\n"
    )
}

/// Builds a standalone desktop player package for the native host OS.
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
    args.target.validate_host(current_host_os())?;

    let is_dev = args.development || !args.release;
    let config_label = if is_dev { "Development" } else { "Release" };

    let project_root = fs::canonicalize(&args.project)
        .with_context(|| format!("opening Unity project at {}", args.project.display()))?;
    let project = Project::open(&project_root)?;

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
            skip_scripts: args.skip_scripts,
            run_build_callbacks: args.run_build_callbacks,
            no_build_callbacks: args.no_build_callbacks,
            ..Default::default()
        };
        match crate::execute_method::try_run_build_player_handler(
            &project,
            "Standalone",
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

    // Prepare and invoke Editor preprocess build callbacks (BuildPlayerProcessor +
    // IPreprocessBuildWithReport / IPreprocessBuild) before asset discovery so any assets or
    // StreamingAssets generated by callbacks are included in the standalone player.
    let callback_platform = match args.target {
        DesktopTarget::Macos => "StandaloneOSX",
        DesktopTarget::Linux => "StandaloneLinux64",
        DesktopTarget::Windows => "StandaloneWindows64",
    };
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
                crate::build_callbacks::prepare_editor_build_callbacks(
                    &project,
                    callback_platform,
                    None,
                    &[],
                    args.run_build_callbacks,
                    args.no_build_callbacks,
                    args.skip_scripts,
                    owned_slot,
                )?
            }
        }
    };
    let mut additional_streaming_assets = Vec::new();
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
    }

    println!(
        "Building standalone {} player ({config_label}) for '{}' ({bundle_id}) -> {}",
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
    fs::create_dir_all(&paths.managed_dir)?;
    fs::create_dir_all(&paths.assemblies_dir)?;
    fs::create_dir_all(&paths.game_dir)?;
    fs::create_dir_all(&paths.data_dir)?;

    // 1. Resolve explicit --scene overrides BEFORE asset discovery so transitive GUID reachability
    //    follows the exact scenes being built (not excluded EditorBuildSettings scenes).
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
            exclude_builtin_packages: true,
            exclude_samples: true,
            seed_shaders: true,
            seed_streaming_assets: true,
            seed_project_settings: true,
        },
        override_discovery_scenes.as_deref(),
    );

    let (resolved_scenes, rewrite_build_settings) = match explicit_resolved {
        Some(scenes) => (scenes, true),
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

    // 2. Stage standalone Game/ directory (ProjectSettings, reachable assets, shaders,
    //    StreamingAssets, runtime scripts, non-builtin packages).
    let mut packed_assets = stage_desktop_game_project(
        &project_root,
        &project,
        &discovered.all_reachable_files,
        &resolved_scenes,
        rewrite_build_settings,
        &paths.game_dir,
    )?;

    // 2b. Stage additional StreamingAssets registered by BuildPlayerProcessor callbacks (e.g.
    //     Addressables) or prebuilt in Unbound's Library/com.unity.addressables/aa/<Target>.
    let streaming_dst = paths.game_dir.join("Assets/StreamingAssets");
    let extra_staged = crate::build_callbacks::stage_additional_streaming_assets(
        &additional_streaming_assets,
        &streaming_dst,
    )?;
    if extra_staged > 0 {
        packed_assets += extra_staged;
        println!("Staged {extra_staged} additional StreamingAssets file(s) from build processors");
    }
    if !streaming_dst.join("aa/settings.json").is_file() {
        let aa_sub = match args.target {
            DesktopTarget::Macos => "OSX",
            DesktopTarget::Linux => "Linux",
            DesktopTarget::Windows => "Windows",
        };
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
            let aa_copied = crate::build_callbacks::stage_additional_streaming_assets(
                &[crate::build_callbacks::AdditionalStreamingAsset {
                    source_path: src,
                    target_relative_path: "aa".to_string(),
                }],
                &streaming_dst,
            )?;
            packed_assets += aa_copied;
        }
    }

    // 3. Compile managed scripts for the staged standalone player (CompileMode::Player, Standalone)
    //    and stage compiled .dll (+ .pdb in development builds) into Assemblies/.
    let compiled_assemblies = if args.skip_scripts {
        Vec::new()
    } else {
        compile_and_stage_desktop_scripts(
            &paths.game_dir,
            &paths.assemblies_dir,
            is_dev,
            &args.extra_scripting_defines,
            &mut managed_runtime,
        )?
    };

    // 4. Copy host `unbound` runtime binary and `managed/` engine runtime files into the bundle.
    stage_runtime_binary_and_managed(&paths)?;

    // 5. Stage macOS app icon (if configured in PlayerSettings) and write bundle metadata & launcher.
    let icon_file = if args.target == DesktopTarget::Macos {
        stage_macos_app_icon(&project_root, &project, &paths.resources_dir)
    } else {
        None
    };

    write_bundle_metadata_and_launcher(
        args.target,
        &paths,
        &MacosPlistMetadata {
            product_name: product_name.clone(),
            executable_name: paths.executable_name.clone(),
            bundle_id: bundle_id.clone(),
            version: version.clone(),
            min_macos_version,
            icon_file,
        },
        is_dev,
    )?;

    let artifact_path =
        fs::canonicalize(&paths.bundle_root).unwrap_or_else(|_| paths.bundle_root.clone());
    let executable_path =
        fs::canonicalize(&paths.executable_path).unwrap_or_else(|_| paths.executable_path.clone());
    let scene_paths: Vec<String> = resolved_scenes.iter().map(|(p, _)| p.clone()).collect();
    let duration_ms = started.elapsed().as_millis() as u64;

    let manifest = json!({
        "format": "unbound-desktop-standalone-v1",
        "target": args.target.as_str(),
        "productName": product_name,
        "bundleId": bundle_id,
        "version": version,
        "configuration": config_label,
        "development": is_dev,
        "scenes": scene_paths,
        "compiledAssemblies": compiled_assemblies,
        "packedAssets": packed_assets,
        "executable": paths.executable_name,
    });
    fs::write(
        paths.data_dir.join("manifest.json"),
        serde_json::to_string_pretty(&manifest)?,
    )?;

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
        "Built standalone {} player in {:.2}s ({} scene(s), {} assembly(ies), {} asset file(s))",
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
) -> (Vec<(String, String)>, bool) {
    let enabled_from_settings: Vec<(String, String)> = project
        .settings
        .build_scenes
        .iter()
        .filter(|s| s.enabled && !s.path.is_empty() && project_root.join(&s.path).is_file())
        .map(|s| (s.path.replace('\\', "/"), s.guid.to_string()))
        .collect();
    if !enabled_from_settings.is_empty() {
        return (enabled_from_settings, false);
    }

    let fallback: Vec<(String, String)> = discovered_scenes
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
        .collect();
    (fallback, true)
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

fn format_editor_build_settings_yaml(scenes: &[(String, String)]) -> String {
    let mut out = String::from(
        "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!1045 &1\n\
EditorBuildSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
  m_Scenes:\n",
    );
    for (path, guid) in scenes {
        let escaped = path.replace('\\', "\\\\").replace('"', "\\\"");
        out.push_str(&format!(
            "  - enabled: 1\n    path: \"{escaped}\"\n    guid: {guid}\n"
        ));
    }
    out.push_str("  m_configObjects: {}\n");
    out
}

fn stage_desktop_game_project(
    project_root: &Path,
    project: &Project,
    reachable_files: &[PathBuf],
    resolved_scenes: &[(String, String)],
    rewrite_build_settings: bool,
    game_dir: &Path,
) -> Result<usize> {
    let project_root =
        fs::canonicalize(project_root).unwrap_or_else(|_| project_root.to_path_buf());
    let project_root = project_root.as_path();
    let mut copied_files: BTreeSet<PathBuf> = BTreeSet::new();

    // 1. Copy ProjectSettings/ (always needed by Project::open and runtime settings).
    let ps_src = project_root.join("ProjectSettings");
    let ps_dst = game_dir.join("ProjectSettings");
    if ps_src.is_dir() {
        copy_tree_filtered(project_root, &ps_src, &ps_dst, false, &mut copied_files)?;
    } else {
        bail!(
            "ProjectSettings directory is missing at {}",
            ps_src.display()
        );
    }
    if rewrite_build_settings {
        fs::write(
            ps_dst.join("EditorBuildSettings.asset"),
            format_editor_build_settings_yaml(resolved_scenes),
        )?;
    }

    // 2. Copy all resolved scenes and reachable runtime assets (plus their .meta files).
    for (scene_rel, _) in resolved_scenes {
        let src = project_root.join(scene_rel);
        if src.is_file() {
            copy_project_file_with_meta(project_root, &src, game_dir, &mut copied_files)?;
        }
    }
    for file in reachable_files {
        if let Ok(rel) = file.strip_prefix(project_root) {
            if is_inside_excluded_desktop_dir(rel) {
                continue;
            }
            copy_project_file_with_meta(project_root, file, game_dir, &mut copied_files)?;
        }
    }

    // 3. Copy runtime C# scripts, asmdefs, response files, shaders/includes, and desktop plugins
    //    (including macOS `.bundle` / `.framework` / `.plugin` directory bundles) under Assets/
    //    (skipping Editor/, Tests/, Test/, Samples~/, mobile-only Plugins/).
    let assets_dir = project_root.join("Assets");
    if assets_dir.is_dir() {
        let mut walk = WalkDir::new(&assets_dir).follow_links(false).into_iter();
        while let Some(Ok(entry)) = walk.next() {
            let path = entry.path();
            let Ok(rel) = path.strip_prefix(project_root) else {
                continue;
            };
            let rel_str = rel.to_string_lossy().replace('\\', "/");
            if has_editor_segment(&rel_str)
                || has_test_segment(&rel_str, true)
                || is_mobile_only_plugin_path(&rel_str)
            {
                if entry.file_type().is_dir() {
                    walk.skip_current_dir();
                }
                continue;
            }
            let ext = path
                .extension()
                .and_then(|e| e.to_str())
                .map(|s| s.to_ascii_lowercase())
                .unwrap_or_default();

            if entry.file_type().is_dir() {
                if matches!(ext.as_str(), "bundle" | "framework" | "plugin") {
                    ensure_safe_relative_path(rel)?;
                    copy_tree_filtered(
                        project_root,
                        path,
                        &game_dir.join(rel),
                        false,
                        &mut copied_files,
                    )?;
                    copy_companion_and_ancestor_metas(
                        project_root,
                        path,
                        rel,
                        game_dir,
                        &mut copied_files,
                    )?;
                    walk.skip_current_dir();
                }
                continue;
            }

            if !entry.file_type().is_file() {
                continue;
            }
            if matches!(
                ext.as_str(),
                "cs" | "asmdef"
                    | "asmref"
                    | "rsp"
                    | "shader"
                    | "shadergraph"
                    | "shadersubgraph"
                    | "cginc"
                    | "hlsl"
                    | "glslinc"
                    | "compute"
                    | "raytrace"
                    | "dll"
                    | "dylib"
                    | "so"
                    | "bundle"
            ) {
                copy_project_file_with_meta(project_root, path, game_dir, &mut copied_files)?;
            }
        }
    }

    // 4. Copy StreamingAssets verbatim if present.
    let streaming_src = project_root.join("Assets/StreamingAssets");
    if streaming_src.is_dir() {
        copy_tree_filtered(
            project_root,
            &streaming_src,
            &game_dir.join("Assets/StreamingAssets"),
            false,
            &mut copied_files,
        )?;
    }

    // 5. Stage Packages/ manifest, lockfile, and non-builtin resolved packages so the staged
    //    Game/ project opens completely offline without referencing the source checkout.
    stage_desktop_packages(project_root, project, game_dir, &mut copied_files)?;

    // Ensure Assets/ exists even in an empty/minimal project.
    fs::create_dir_all(game_dir.join("Assets"))?;

    Ok(copied_files.len())
}

fn is_inside_excluded_desktop_dir(rel: &Path) -> bool {
    let s = rel.to_string_lossy().replace('\\', "/");
    has_editor_segment(&s)
        || has_test_segment(&s, true)
        || is_mobile_only_plugin_path(&s)
        || s.starts_with("Library/")
}

fn is_mobile_only_plugin_path(unity_path: &str) -> bool {
    let lower = unity_path.to_ascii_lowercase();
    lower.contains("/plugins/android/")
        || lower.contains("/plugins/ios/")
        || lower.starts_with("assets/plugins/android/")
        || lower.starts_with("assets/plugins/ios/")
}

fn copy_project_file_with_meta(
    project_root: &Path,
    src: &Path,
    game_dir: &Path,
    copied: &mut BTreeSet<PathBuf>,
) -> Result<()> {
    let rel = src
        .strip_prefix(project_root)
        .with_context(|| format!("{} is outside {}", src.display(), project_root.display()))?;
    ensure_safe_relative_path(rel)?;
    let canon_root = fs::canonicalize(project_root).unwrap_or_else(|_| project_root.to_path_buf());
    if let Ok(canon_src) = fs::canonicalize(src)
        && !canon_src.starts_with(&canon_root)
    {
        return Ok(());
    }
    let dst = game_dir.join(rel);
    copy_single_file_if_new(src, &dst, copied)?;
    copy_companion_and_ancestor_metas(project_root, src, rel, game_dir, copied)?;
    Ok(())
}

fn copy_companion_and_ancestor_metas(
    project_root: &Path,
    src: &Path,
    rel: &Path,
    game_dir: &Path,
    copied: &mut BTreeSet<PathBuf>,
) -> Result<()> {
    let canon_root = fs::canonicalize(project_root).unwrap_or_else(|_| project_root.to_path_buf());
    let meta_src = PathBuf::from(format!("{}.meta", src.display()));
    if meta_src.is_file() && fs::canonicalize(&meta_src).is_ok_and(|c| c.starts_with(&canon_root)) {
        let meta_dst = PathBuf::from(format!("{}.meta", game_dir.join(rel).display()));
        copy_single_file_if_new(&meta_src, &meta_dst, copied)?;
    }

    // Copy ancestor folder `.meta` files inside Assets/ so Unity folder GUIDs stay intact.
    let mut cur = rel.parent();
    while let Some(dir_rel) = cur {
        if dir_rel.as_os_str().is_empty() || dir_rel == Path::new("Assets") {
            break;
        }
        let dir_meta_src = PathBuf::from(format!("{}.meta", project_root.join(dir_rel).display()));
        if dir_meta_src.is_file()
            && fs::canonicalize(&dir_meta_src).is_ok_and(|c| c.starts_with(&canon_root))
        {
            let dir_meta_dst = PathBuf::from(format!("{}.meta", game_dir.join(dir_rel).display()));
            copy_single_file_if_new(&dir_meta_src, &dir_meta_dst, copied)?;
        }
        cur = dir_rel.parent();
    }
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

fn stage_desktop_packages(
    project_root: &Path,
    project: &Project,
    game_dir: &Path,
    copied: &mut BTreeSet<PathBuf>,
) -> Result<()> {
    let packages_src = project_root.join("Packages");
    let packages_dst = game_dir.join("Packages");
    fs::create_dir_all(&packages_dst)?;

    let mut embedded_overrides: BTreeSet<String> = BTreeSet::new();

    for pkg in &project.packages {
        if pkg.source == PackageSource::BuiltIn || !pkg.root.is_dir() {
            continue;
        }
        if let Ok(rel) = pkg.root.strip_prefix(project_root) {
            ensure_safe_relative_path(rel)?;
            let dst = game_dir.join(rel);
            copy_tree_filtered(project_root, &pkg.root, &dst, true, copied)?;
        } else {
            // External local/cache package: embed directly into Game/Packages/<name> so the
            // standalone bundle never depends on external directories on the host machine.
            let safe_pkg = sanitize_bundle_name(&pkg.name);
            let dst = packages_dst.join(&safe_pkg);
            copy_tree_filtered(&pkg.root, &pkg.root, &dst, true, copied)?;
            embedded_overrides.insert(pkg.name.clone());
        }
    }

    let manifest_src = packages_src.join("manifest.json");
    if manifest_src.is_file() {
        if embedded_overrides.is_empty() {
            copy_single_file_if_new(&manifest_src, &packages_dst.join("manifest.json"), copied)?;
        } else if let Ok(text) = fs::read_to_string(&manifest_src)
            && let Ok(mut parsed) = serde_json::from_str::<serde_json::Value>(&text)
        {
            if let Some(deps) = parsed
                .get_mut("dependencies")
                .and_then(serde_json::Value::as_object_mut)
            {
                for name in &embedded_overrides {
                    deps.remove(name);
                }
            }
            let dst = packages_dst.join("manifest.json");
            fs::write(&dst, serde_json::to_string_pretty(&parsed)?)?;
            copied.insert(dst);
        } else {
            copy_single_file_if_new(&manifest_src, &packages_dst.join("manifest.json"), copied)?;
        }
    }

    let lock_src = packages_src.join("packages-lock.json");
    if lock_src.is_file() && embedded_overrides.is_empty() {
        copy_single_file_if_new(&lock_src, &packages_dst.join("packages-lock.json"), copied)?;
    }

    Ok(())
}

fn compile_and_stage_desktop_scripts(
    staged_game_dir: &Path,
    assemblies_dir: &Path,
    development: bool,
    extra_scripting_defines: &[String],
    managed_runtime: &mut crate::execute_method::RuntimeHandle<'_>,
) -> Result<Vec<String>> {
    let staged_project = Project::open(staged_game_dir).with_context(|| {
        format!(
            "opening staged standalone project at {}",
            staged_game_dir.display()
        )
    })?;
    let plugins = unbound_runtime::prepare_plugins(&staged_project);
    let graph =
        staged_project.script_graph_with_plugins(CompileMode::Player, "Standalone", &plugins)?;

    let mut request = staged_project.compile_request(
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
        if development {
            if !asm.defines.iter().any(|d| d == "DEVELOPMENT_BUILD") {
                asm.defines.push("DEVELOPMENT_BUILD".into());
            }
            if !asm.defines.iter().any(|d| d == "DEBUG") {
                asm.defines.push("DEBUG".into());
            }
        } else {
            asm.defines
                .retain(|d| d != "DEVELOPMENT_BUILD" && d != "DEBUG");
        }
        for define in extra_scripting_defines {
            let trimmed = define.trim();
            if !trimmed.is_empty() && !asm.defines.iter().any(|d| d == trimmed) {
                asm.defines.push(trimmed.to_string());
            }
        }
    }

    if request.assemblies.is_empty() {
        cleanup_staged_unbound_dir(staged_game_dir, &staged_project);
        return Ok(Vec::new());
    }

    let temp_cache = std::env::temp_dir().join(format!(
        "unbound-desktop-compile-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0)
    ));
    fs::create_dir_all(&temp_cache)?;
    request.cache_dir = temp_cache.clone();

    println!(
        "Compiling {} managed player assembly(ies) for Standalone...",
        request.assemblies.len()
    );
    let compile_result = (|| -> Result<Vec<String>> {
        let runtime = managed_runtime
            .get_or_init()
            .context("starting CoreCLR to compile standalone player scripts")?;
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

        let mut names = Vec::new();
        for asm in &compiled.assemblies {
            let safe_asm = sanitize_bundle_name(&asm.name);
            if let Some(dll) = &asm.dll
                && dll.is_file()
            {
                fs::copy(dll, assemblies_dir.join(format!("{safe_asm}.dll")))?;
                names.push(asm.name.clone());
            }
            if development
                && let Some(pdb) = &asm.pdb
                && pdb.is_file()
            {
                let _ = fs::copy(pdb, assemblies_dir.join(format!("{safe_asm}.pdb")));
            }
        }
        Ok(names)
    })();

    let _ = fs::remove_dir_all(&temp_cache);
    cleanup_staged_unbound_dir(staged_game_dir, &staged_project);
    compile_result
}

/// Removes any per-project Unbound data directory created when opening the staged `Game/` project,
/// and removes its parent directory if it is now empty (leaving any `PackageCache` untouched).
fn cleanup_staged_unbound_dir(staged_game_dir: &Path, staged_project: &Project) {
    let default_dir = unbound_project::unbound_dir_at(staged_game_dir, None);
    let project_dir = staged_project.unbound_dir();
    if project_dir.starts_with(staged_game_dir) {
        let _ = fs::remove_dir_all(&project_dir);
    }
    if default_dir.starts_with(staged_game_dir) {
        let _ = fs::remove_dir_all(&default_dir);
        if let Some(parent) = default_dir.parent()
            && parent != staged_game_dir
        {
            // `remove_dir` only removes an empty directory, so `PackageCache` stays intact.
            let _ = fs::remove_dir(parent);
        }
    }
}

fn stage_runtime_binary_and_managed(paths: &DesktopOutputPaths) -> Result<()> {
    let host_exe = std::env::current_exe().context("locating unbound executable")?;
    let host_exe = fs::canonicalize(&host_exe).unwrap_or(host_exe);
    fs::copy(&host_exe, &paths.runtime_binary_path).with_context(|| {
        format!(
            "copying unbound player runtime {} -> {}",
            host_exe.display(),
            paths.runtime_binary_path.display()
        )
    })?;
    set_executable(&paths.runtime_binary_path)?;

    let managed_src = unbound_host::managed_dir()
        .context("locating Unbound managed runtime directory (Unbound.Host.dll)")?;
    let mut copied = BTreeSet::new();
    copy_tree_filtered(
        &managed_src,
        &managed_src,
        &paths.managed_dir,
        false,
        &mut copied,
    )?;
    Ok(())
}

fn stage_macos_app_icon(
    project_root: &Path,
    project: &Project,
    resources_dir: &Path,
) -> Option<String> {
    let guid = project.settings.default_icon_guid.as_deref()?;
    let src_icon = resolve_icon_path_by_guid(project_root, guid)?;
    let png_512 = resources_dir.join("AppIcon.png");
    if resize_icon_to_png(&src_icon, &png_512, 512, false).is_err() {
        return None;
    }

    // Prefer a proper Apple `.icns` archive when `iconutil` is available on macOS.
    let iconset_dir = resources_dir.join(".AppIcon.iconset");
    let icns_path = resources_dir.join("AppIcon.icns");
    let build_icns = (|| -> Result<()> {
        fs::create_dir_all(&iconset_dir)?;
        let sizes = [
            ("icon_16x16.png", 16),
            ("icon_16x16@2x.png", 32),
            ("icon_32x32.png", 32),
            ("icon_32x32@2x.png", 64),
            ("icon_128x128.png", 128),
            ("icon_128x128@2x.png", 256),
            ("icon_256x256.png", 256),
            ("icon_256x256@2x.png", 512),
            ("icon_512x512.png", 512),
            ("icon_512x512@2x.png", 1024),
        ];
        for (name, px) in sizes {
            resize_icon_to_png(&src_icon, &iconset_dir.join(name), px, false)?;
        }
        let status = Command::new("iconutil")
            .args(["-c", "icns"])
            .arg(&iconset_dir)
            .arg("-o")
            .arg(&icns_path)
            .status()?;
        if !status.success() || !icns_path.is_file() {
            bail!("iconutil failed with status {status}");
        }
        Ok(())
    })();
    let _ = fs::remove_dir_all(&iconset_dir);
    if build_icns.is_ok() {
        let _ = fs::remove_file(&png_512);
        Some("AppIcon".to_string())
    } else {
        Some("AppIcon.png".to_string())
    }
}

/// Writes bundle metadata (`Info.plist`, `PkgInfo` on macOS) and the platform launcher script.
pub fn write_bundle_metadata_and_launcher(
    target: DesktopTarget,
    paths: &DesktopOutputPaths,
    plist_meta: &MacosPlistMetadata,
    development: bool,
) -> Result<()> {
    match target {
        DesktopTarget::Macos => {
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
            if let Some(parent) = paths.executable_path.parent() {
                fs::create_dir_all(parent)?;
            }
            fs::write(
                &paths.executable_path,
                generate_unix_launcher_script(target, &plist_meta.bundle_id, development),
            )?;
            set_executable(&paths.executable_path)?;
        }
        DesktopTarget::Linux => {
            fs::create_dir_all(&paths.bundle_root)?;
            fs::write(
                &paths.executable_path,
                generate_unix_launcher_script(target, &plist_meta.bundle_id, development),
            )?;
            set_executable(&paths.executable_path)?;
        }
        DesktopTarget::Windows => {
            fs::create_dir_all(&paths.bundle_root)?;
            fs::write(
                &paths.executable_path,
                generate_windows_launcher_script(&plist_meta.bundle_id, development),
            )?;
        }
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

/// Helper used by tests or tooling to inspect a staged bundle's `Data/manifest.json`.
pub fn read_bundle_manifest(
    bundle_root: &Path,
    target: DesktopTarget,
) -> Result<BTreeMap<String, serde_json::Value>> {
    let manifest_path = match target {
        DesktopTarget::Macos => bundle_root.join("Contents/Resources/Data/manifest.json"),
        DesktopTarget::Linux | DesktopTarget::Windows => bundle_root.join("Data/manifest.json"),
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
    fn host_validation_rejects_unsupported_cross_target_desktop_builds() {
        assert!(DesktopTarget::Macos.validate_host("macos").is_ok());
        assert!(DesktopTarget::Macos.validate_host("darwin").is_ok());
        assert!(DesktopTarget::Linux.validate_host("linux").is_ok());
        assert!(DesktopTarget::Windows.validate_host("windows").is_ok());

        let err = DesktopTarget::Linux.validate_host("macos").unwrap_err();
        assert!(err.to_string().contains("requires a 'linux' host"));
        let err = DesktopTarget::Windows.validate_host("macos").unwrap_err();
        assert!(err.to_string().contains("requires a 'windows' host"));
        let err = DesktopTarget::Macos.validate_host("linux").unwrap_err();
        assert!(err.to_string().contains("requires a 'macos' host"));
        let err = DesktopTarget::Macos.validate_host("windows").unwrap_err();
        assert!(err.to_string().contains("requires a 'macos' host"));
    }

    #[test]
    fn resolve_output_paths_matches_macos_linux_and_windows_layouts() {
        let mac_dir =
            resolve_desktop_output_paths(DesktopTarget::Macos, Path::new("/tmp/out"), "My Game")
                .unwrap();
        assert_eq!(mac_dir.bundle_root, PathBuf::from("/tmp/out/My Game.app"));
        assert_eq!(
            mac_dir.executable_path,
            PathBuf::from("/tmp/out/My Game.app/Contents/MacOS/My-Game")
        );
        assert_eq!(
            mac_dir.runtime_binary_path,
            PathBuf::from("/tmp/out/My Game.app/Contents/MacOS/unbound-player")
        );
        assert_eq!(
            mac_dir.managed_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/managed")
        );
        assert_eq!(
            mac_dir.assemblies_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/Assemblies")
        );
        assert_eq!(
            mac_dir.game_dir,
            PathBuf::from("/tmp/out/My Game.app/Contents/Resources/Game")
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
            linux.runtime_binary_path,
            PathBuf::from("/tmp/out/My Game/unbound-player")
        );
        assert_eq!(linux.managed_dir, PathBuf::from("/tmp/out/My Game/managed"));

        let win =
            resolve_desktop_output_paths(DesktopTarget::Windows, Path::new("/tmp/out"), "My Game")
                .unwrap();
        assert_eq!(win.bundle_root, PathBuf::from("/tmp/out/My Game"));
        assert_eq!(
            win.executable_path,
            PathBuf::from("/tmp/out/My Game/My-Game.cmd")
        );
        assert_eq!(
            win.runtime_binary_path,
            PathBuf::from("/tmp/out/My Game/unbound-player.exe")
        );
    }

    #[test]
    fn write_bundle_metadata_and_launcher_creates_complete_layouts() {
        let base = std::env::temp_dir().join(format!(
            "unbound-desktop-layout-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);
        fs::create_dir_all(&base).unwrap();

        for target in [
            DesktopTarget::Macos,
            DesktopTarget::Linux,
            DesktopTarget::Windows,
        ] {
            let out_dir = base.join(target.as_str());
            let paths = resolve_desktop_output_paths(target, &out_dir, "Test Game").unwrap();
            let meta = MacosPlistMetadata {
                product_name: "Test Game".into(),
                executable_name: paths.executable_name.clone(),
                bundle_id: "com.unbound.testgame".into(),
                version: "1.2.0".into(),
                min_macos_version: "13.0".into(),
                icon_file: None,
            };
            write_bundle_metadata_and_launcher(target, &paths, &meta, false).unwrap();

            assert!(paths.executable_path.is_file());
            let launcher = fs::read_to_string(&paths.executable_path).unwrap();
            assert!(launcher.contains("--player"));
            assert!(launcher.contains("--no-watch"));
            assert!(launcher.contains("--target Standalone"));

            if target == DesktopTarget::Macos {
                let plist =
                    fs::read_to_string(paths.contents_dir.as_ref().unwrap().join("Info.plist"))
                        .unwrap();
                assert!(plist.contains("com.unbound.testgame"));
                assert!(plist.contains("Test-Game"));
                assert_eq!(
                    fs::read(paths.contents_dir.as_ref().unwrap().join("PkgInfo")).unwrap(),
                    b"APPL????"
                );
            }
        }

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
    fn scene_override_discovery_and_bundle_plugin_staging_work() {
        let base = std::env::temp_dir().join(format!(
            "unbound-desktop-scene-override-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);
        let proj_dir = base.join("Proj");
        fs::create_dir_all(proj_dir.join("Assets/Scenes")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Materials")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Plugins/macOS/Native.bundle/Contents/MacOS"))
            .unwrap();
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

        let guid_scene_a = "11111111111111111111111111111111";
        let guid_scene_b = "22222222222222222222222222222222";
        let guid_mat_a = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let guid_mat_b = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        fs::write(
            proj_dir.join("ProjectSettings/EditorBuildSettings.asset"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/SceneA.unity\n    guid: {guid_scene_a}\n"
            ),
        )
        .unwrap();

        fs::write(
            proj_dir.join("Assets/Scenes/SceneA.unity"),
            format!("m_Material: {{fileID: 2100000, guid: {guid_mat_a}, type: 2}}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/SceneA.unity.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_scene_a}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/SceneB.unity"),
            format!("m_Material: {{fileID: 2100000, guid: {guid_mat_b}, type: 2}}\n"),
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Scenes/SceneB.unity.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_scene_b}\n"),
        )
        .unwrap();
        fs::write(proj_dir.join("Assets/Materials/MatA.mat"), "Material: A\n").unwrap();
        fs::write(
            proj_dir.join("Assets/Materials/MatA.mat.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_mat_a}\n"),
        )
        .unwrap();
        fs::write(proj_dir.join("Assets/Materials/MatB.mat"), "Material: B\n").unwrap();
        fs::write(
            proj_dir.join("Assets/Materials/MatB.mat.meta"),
            format!("fileFormatVersion: 2\nguid: {guid_mat_b}\n"),
        )
        .unwrap();

        // Synthetic macOS `.bundle` directory plugin + companion `.meta`.
        fs::write(
            proj_dir.join("Assets/Plugins/macOS/Native.bundle/Contents/MacOS/Native"),
            b"fake-macho",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/Plugins/macOS/Native.bundle.meta"),
            "fileFormatVersion: 2\nguid: cccccccccccccccccccccccccccccccc\n",
        )
        .unwrap();

        let project = Project::open(&proj_dir).unwrap();
        let asset_db = project.asset_db();
        let explicit =
            resolve_explicit_scenes(&proj_dir, &asset_db, &["Assets/Scenes/SceneB.unity".into()])
                .unwrap();
        let override_paths: Vec<(String, PathBuf)> = explicit
            .iter()
            .map(|(rel, _)| (rel.clone(), proj_dir.join(rel)))
            .collect();
        let discovered = discover_mobile_assets_with_scenes(
            &project,
            &asset_db,
            AssetDiscoveryOptions {
                exclude_builtin_packages: true,
                exclude_samples: true,
                seed_shaders: true,
                seed_streaming_assets: true,
                seed_project_settings: true,
            },
            Some(&override_paths),
        );

        let game_dir = base.join("StagedGame");
        fs::create_dir_all(&game_dir).unwrap();
        stage_desktop_game_project(
            &proj_dir,
            &project,
            &discovered.all_reachable_files,
            &explicit,
            true,
            &game_dir,
        )
        .unwrap();

        // Control: SceneB and its transitive MatB MUST be staged; SceneA's MatA MUST NOT be staged.
        assert!(game_dir.join("Assets/Scenes/SceneB.unity").is_file());
        assert!(game_dir.join("Assets/Materials/MatB.mat").is_file());
        assert!(
            !game_dir.join("Assets/Materials/MatA.mat").exists(),
            "excluded EditorBuildSettings scene asset MatA should not be staged when --scene overrides it"
        );
        // Directory `.bundle` plugin and its `.meta` MUST be staged intact.
        assert!(
            game_dir
                .join("Assets/Plugins/macOS/Native.bundle/Contents/MacOS/Native")
                .is_file()
        );
        assert!(
            game_dir
                .join("Assets/Plugins/macOS/Native.bundle.meta")
                .is_file()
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
}
