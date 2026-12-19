//! `unbound build ios`: standalone iOS Xcode project, `.app`, and `.ipa` builder.
//!
//! Generates a self-contained `Unity-iPhone.xcodeproj`, `UnityAppController.h/.mm`, `main.mm`,
//! `Info.plist` (with project overrides merged), `LaunchScreen.storyboard`, `Podfile` (from EDM4U
//! `*Dependencies.xml` `<iosPods>`), integrates `Assets/Plugins/iOS/` (`__Internal` static
//! linking, `.a`, `.framework`, `.xcframework`, `.m`, `.mm`, `.c`, `.cpp`, `.swift`, `.h`,
//! `.bundle`, `.dylib`) and `GoogleService-Info.plist`, cross-compiles `crates/unbound-ios` into
//! `libunbound_ios.a`, runs Unity Editor iOS build callbacks, and invokes `xcodebuild`.
use crate::build_android_gradle::{
    compare_version_strings, extract_xml_attr, extract_xml_elements, inner_xml_text,
    opening_tag_slice, resize_icon_to_png, resolve_icon_path_by_guid, strip_xml_comments,
    xml_escape,
};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Instant;
use unbound_compat::CompileMode;
use unbound_project::{Project, plugins::Plugin};
use walkdir::WalkDir;

/// CLI arguments for `unbound build ios`.
#[derive(Debug, Clone)]
pub struct IosBuildArgs {
    pub project: PathBuf,
    pub out: PathBuf,
    pub simulator: bool,
    pub device: bool,
    pub ipa: bool,
    pub release: bool,
    pub bundle_id: Option<String>,
    pub deployment_target: Option<String>,
    pub team_id: Option<String>,
    pub skip_scripts: bool,
    /// Export a portable, ready-to-build Xcode project on any host OS (Linux, Windows, or macOS)
    /// without invoking `xcodebuild` or requiring Apple iOS SDKs locally.
    pub export_xcode: bool,
    pub no_xcodebuild: bool,
    pub pod_install: bool,
    pub no_pod_install: bool,
    pub run_build_callbacks: bool,
    pub no_build_callbacks: bool,
    /// Optional explicit build scene paths (`Assets/.../*.unity`; defaults to enabled
    /// `EditorBuildSettings.scenes`).
    pub scenes: Vec<String>,
    /// Extra C# preprocessor defines forwarded from `BuildPlayerOptions.extraScriptingDefines`.
    pub extra_scripting_defines: Vec<String>,
    /// Skip invoking registered `BuildPlayerWindow` handlers (set automatically during re-entrant
    /// `BuildPipeline.BuildPlayer` execution).
    pub no_build_player_handler: bool,
}

/// CLI arguments for `unbound build ios --build-exported-libs <XCODE_DIR>` on macOS.
#[derive(Debug, Clone)]
pub struct IosExportedLibsArgs {
    pub xcode_dir: PathBuf,
    pub simulator: bool,
    pub device: bool,
    pub release: Option<bool>,
}

/// Selected execution mode for `unbound build ios`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum IosBuildMode {
    /// Portable Xcode project export that runs on Linux, Windows, and macOS without requiring
    /// Xcode or Apple iOS SDKs locally.
    ExportXcodeProject,
    /// Full macOS build that cross-compiles native iOS static libraries and invokes `xcodebuild`
    /// (unless `args.no_xcodebuild` is set).
    FullMacOsBuild,
}

/// Validates host-OS requirements for an iOS build invocation and selects export vs full build mode.
pub(crate) fn validate_ios_build_host(host_os: &str, args: &IosBuildArgs) -> Result<IosBuildMode> {
    let normalized = match host_os.trim() {
        "darwin" | "osx" => "macos",
        other => other,
    };
    let is_macos = normalized == "macos";
    let out_is_ipa = args
        .out
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("ipa"));
    let wants_ipa = args.ipa || out_is_ipa;
    let export_mode = args.export_xcode || (!is_macos && args.no_xcodebuild);

    if export_mode {
        if wants_ipa {
            bail!(
                "Cannot package an iOS `.ipa` archive in Xcode export mode (`--export-xcode`). \
                 Pass a directory to `--out` to export a ready-to-build Xcode project, then \
                 compile and archive the `.ipa` on macOS with Xcode."
            );
        }
        if args.pod_install && !is_macos {
            bail!(
                "`--pod-install` requires CocoaPods on macOS (current host: {normalized}). \
                 Omit `--pod-install` to export the Xcode project and `Podfile`, then run \
                 `pod install` on macOS."
            );
        }
        return Ok(IosBuildMode::ExportXcodeProject);
    }

    if !is_macos {
        bail!(
            "Compiling and signing iOS .app/.ipa bundles via `xcodebuild` requires a macOS host \
             with Xcode installed (current host: {normalized}).\n\
             To export a ready-to-build Xcode project from {normalized} and build it on macOS, \
             pass `--export-xcode` (`unbound build ios --export-xcode -p <project> -o <out_dir>`) \
             or use `--target ios-xcode`."
        );
    }

    Ok(IosBuildMode::FullMacOsBuild)
}

/// Portable metadata written to `UnboundManaged/export-manifest.json` inside exported Xcode
/// projects so macOS builds (via Xcode Run Script or `unbound build ios --build-exported-libs`)
/// materialize the exact matching native & NativeAOT static libraries.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct IosExportManifest {
    pub schema_version: u32,
    pub export_host_os: String,
    pub product_name: String,
    pub bundle_identifier: String,
    pub sdk: String,
    pub configuration: String,
    pub deployment_target: String,
    pub has_managed_aot: bool,
    pub has_physx: bool,
    pub precompiled_native_libs: bool,
    pub required_libraries: Vec<String>,
    pub managed_assemblies: Vec<String>,
}

/// Target iOS SDK (`iphonesimulator` vs `iphoneos`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IosSdk {
    Simulator,
    Device,
}

impl IosSdk {
    pub fn xcode_sdk_name(self) -> &'static str {
        match self {
            Self::Simulator => "iphonesimulator",
            Self::Device => "iphoneos",
        }
    }

    pub fn unity_sdk_version(self) -> &'static str {
        match self {
            Self::Simulator => "SimulatorSDK",
            Self::Device => "DeviceSDK",
        }
    }

    pub fn rust_target(self) -> &'static str {
        match self {
            Self::Simulator => "aarch64-apple-ios-sim",
            Self::Device => "aarch64-apple-ios",
        }
    }

    pub fn dotnet_rid(self) -> &'static str {
        match self {
            Self::Simulator => "iossimulator-arm64",
            Self::Device => "ios-arm64",
        }
    }

    pub fn build_products_subdir(self, config: &str) -> String {
        format!("{config}-{}", self.xcode_sdk_name())
    }
}

/// Discovered macOS / Xcode iOS build toolchain.
#[derive(Debug, Clone)]
pub struct IosToolchain {
    pub xcode_version: String,
    pub sdk_path: PathBuf,
    pub pod_bin: Option<PathBuf>,
    pub cargo_bin: PathBuf,
    pub dotnet_bin: Option<PathBuf>,
}

impl IosToolchain {
    pub fn discover(sdk: IosSdk) -> Result<Self> {
        let xcode_out = Command::new("xcodebuild")
            .arg("-version")
            .output()
            .context("running `xcodebuild -version` (Xcode is required for iOS builds)")?;
        if !xcode_out.status.success() {
            bail!(
                "`xcodebuild -version` failed: {}",
                String::from_utf8_lossy(&xcode_out.stderr).trim()
            );
        }
        let xcode_version = String::from_utf8_lossy(&xcode_out.stdout)
            .lines()
            .next()
            .unwrap_or("Xcode")
            .trim()
            .to_string();

        let sdk_out = Command::new("xcrun")
            .args(["--sdk", sdk.xcode_sdk_name(), "--show-sdk-path"])
            .output()
            .with_context(|| format!("resolving {} SDK via xcrun", sdk.xcode_sdk_name()))?;
        if !sdk_out.status.success() {
            bail!(
                "iOS SDK '{}' not found via xcrun: {}",
                sdk.xcode_sdk_name(),
                String::from_utf8_lossy(&sdk_out.stderr).trim()
            );
        }
        let sdk_path = PathBuf::from(String::from_utf8_lossy(&sdk_out.stdout).trim());
        let pod_bin = crate::build_ios_assets::find_pod_executable();
        let cargo_bin = find_cargo()?;
        let dotnet_bin = find_dotnet();

        Ok(Self {
            xcode_version,
            sdk_path,
            pod_bin,
            cargo_bin,
            dotnet_bin,
        })
    }
}

// =============================================================================
// EDM4U `<iosPods>` Parser & `Podfile` Generator
// =============================================================================

/// A single `<iosPod>` dependency parsed from an EDM4U `*Dependencies.xml` file.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct IosPodSpec {
    pub name: String,
    pub version: Option<String>,
    pub bitcode_enabled: bool,
    pub min_target_sdk: Option<String>,
    pub add_to_all_targets: bool,
    pub path: Option<String>,
    pub modular_headers: bool,
    pub subspecs: BTreeSet<String>,
    pub sources: BTreeSet<String>,
}

/// Aggregated EDM4U iOS CocoaPods dependencies across all `*Dependencies.xml` files in a project.
#[derive(Debug, Clone, Default)]
pub struct EdmIosResolution {
    pub sources: BTreeSet<String>,
    pub pods: BTreeMap<String, IosPodSpec>,
    pub source_files: Vec<PathBuf>,
}

impl EdmIosResolution {
    pub fn is_empty(&self) -> bool {
        self.pods.is_empty()
    }

    /// Computes the highest `minTargetSdk` across all pods, compared against `base_target`.
    pub fn effective_deployment_target(&self, base_target: &str) -> String {
        let mut best = base_target.to_string();
        for pod in self.pods.values() {
            if let Some(min_sdk) = &pod.min_target_sdk
                && compare_version_strings(min_sdk, &best) == std::cmp::Ordering::Greater
            {
                best = min_sdk.clone();
            }
        }
        best
    }
}

/// Scans `Assets/` and `Packages/` (including `Editor/` folders) for EDM4U `*Dependencies.xml`
/// files containing `<iosPods>` declarations.
#[cfg_attr(not(test), allow(dead_code))]
pub fn scan_edm4u_ios_pods(project_root: &Path) -> Result<EdmIosResolution> {
    scan_edm4u_ios_pods_with_packages(project_root, &[])
}

/// Scans `Assets/`, `Packages/`, and resolved UPM packages (including `Library/PackageCache`
/// packages via `Project::packages`) for EDM4U `*Dependencies.xml` files containing `<iosPods>`.
pub fn scan_edm4u_ios_pods_with_packages(
    project_root: &Path,
    packages: &[unbound_project::packages::Package],
) -> Result<EdmIosResolution> {
    let mut resolution = EdmIosResolution::default();
    let mut roots: Vec<PathBuf> = Vec::new();
    let mut seen_roots: BTreeSet<PathBuf> = BTreeSet::new();
    for root_name in ["Assets", "Packages"] {
        let dir = project_root.join(root_name);
        if dir.is_dir() {
            let canon = fs::canonicalize(&dir).unwrap_or_else(|_| dir.clone());
            if seen_roots.insert(canon) {
                roots.push(dir);
            }
        }
    }
    for pkg in packages {
        if pkg.root.is_dir() {
            let canon = fs::canonicalize(&pkg.root).unwrap_or_else(|_| pkg.root.clone());
            // Skip packages already located inside `Packages/` (embedded packages).
            let already_covered = seen_roots.iter().any(|r| canon.starts_with(r));
            if !already_covered && seen_roots.insert(canon) {
                roots.push(pkg.root.clone());
            }
        }
    }

    let mut xml_files = Vec::new();
    for dir in roots {
        let mut iter = WalkDir::new(&dir).into_iter();
        while let Some(Ok(entry)) = iter.next() {
            if entry.file_type().is_dir()
                && entry.path() != dir
                && entry
                    .file_name()
                    .to_str()
                    .is_some_and(|n| n.ends_with('~') || n.starts_with('.'))
            {
                iter.skip_current_dir();
                continue;
            }
            if !entry.file_type().is_file() {
                continue;
            }
            let Some(name) = entry.file_name().to_str() else {
                continue;
            };
            if name.to_ascii_lowercase().ends_with("dependencies.xml") {
                xml_files.push(entry.path().to_path_buf());
            }
        }
    }
    xml_files.sort();
    xml_files.dedup();
    for path in xml_files {
        let Ok(xml) = fs::read_to_string(&path) else {
            continue;
        };
        if !xml.contains("<iosPods") && !xml.contains("<iosPod") {
            continue;
        }
        parse_edm4u_ios_xml_into(&xml, &mut resolution)?;
        resolution.source_files.push(path);
    }
    Ok(resolution)
}

/// Parses a single EDM4U `*Dependencies.xml` document's `<iosPods>` section into `out`.
pub fn parse_edm4u_ios_xml_into(xml: &str, out: &mut EdmIosResolution) -> Result<()> {
    let clean = strip_xml_comments(xml);
    let blocks = extract_xml_elements(&clean, "iosPods");
    let targets: Vec<&str> = if blocks.is_empty() {
        vec![clean.as_str()]
    } else {
        blocks.iter().map(String::as_str).collect()
    };

    for block in targets {
        let pod_elements = extract_xml_elements(block, "iosPod");
        let mut top_level = block.to_string();
        for pod_el in &pod_elements {
            top_level = top_level.replacen(pod_el, "", 1);
        }
        for src in extract_pod_sources(&top_level) {
            out.sources.insert(src);
        }

        for pod_el in pod_elements {
            let header = opening_tag_slice(&pod_el);
            let Some(name) = extract_xml_attr(header, "name")
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty())
            else {
                continue;
            };
            let version = extract_xml_attr(header, "version")
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());
            let bitcode_enabled = extract_xml_attr(header, "bitcodeEnabled")
                .map(|s| s.eq_ignore_ascii_case("true") || s == "1")
                .unwrap_or(false);
            let min_target_sdk = extract_xml_attr(header, "minTargetSdk")
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());
            let add_to_all_targets = extract_xml_attr(header, "addToAllTargets")
                .map(|s| s.eq_ignore_ascii_case("true") || s == "1")
                .unwrap_or(false);
            let path = extract_xml_attr(header, "path")
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());
            let modular_headers = extract_xml_attr(header, "modular_headers")
                .map(|s| s.eq_ignore_ascii_case("true") || s == "1")
                .unwrap_or(false);

            let mut pod_sources = BTreeSet::new();
            for src in extract_pod_sources(&pod_el) {
                out.sources.insert(src.clone());
                pod_sources.insert(src);
            }

            let mut subspecs = BTreeSet::new();
            for sub_el in extract_xml_elements(&pod_el, "subspec") {
                let text = inner_xml_text(&sub_el).trim().to_string();
                if !text.is_empty() {
                    subspecs.insert(text);
                }
            }

            match out.pods.get_mut(&name) {
                Some(existing) => {
                    if let Some(new_ver) = version {
                        let replace = match &existing.version {
                            Some(old_ver) => {
                                compare_version_strings(&new_ver, old_ver)
                                    == std::cmp::Ordering::Greater
                            }
                            None => true,
                        };
                        if replace {
                            existing.version = Some(new_ver);
                        }
                    }
                    if let Some(new_min) = min_target_sdk {
                        let replace = match &existing.min_target_sdk {
                            Some(old_min) => {
                                compare_version_strings(&new_min, old_min)
                                    == std::cmp::Ordering::Greater
                            }
                            None => true,
                        };
                        if replace {
                            existing.min_target_sdk = Some(new_min);
                        }
                    }
                    existing.bitcode_enabled |= bitcode_enabled;
                    existing.add_to_all_targets |= add_to_all_targets;
                    existing.modular_headers |= modular_headers;
                    if existing.path.is_none() {
                        existing.path = path;
                    }
                    existing.subspecs.extend(subspecs);
                    existing.sources.extend(pod_sources);
                }
                None => {
                    out.pods.insert(
                        name.clone(),
                        IosPodSpec {
                            name,
                            version,
                            bitcode_enabled,
                            min_target_sdk,
                            add_to_all_targets,
                            path,
                            modular_headers,
                            subspecs,
                            sources: pod_sources,
                        },
                    );
                }
            }
        }
    }
    Ok(())
}

fn extract_pod_sources(xml: &str) -> Vec<String> {
    let mut urls = Vec::new();
    for src_el in extract_xml_elements(xml, "source") {
        let text = inner_xml_text(&src_el).trim().to_string();
        if !text.is_empty() {
            urls.push(text);
        }
    }
    urls
}

/// Generates a CocoaPods `Podfile` from parsed EDM4U `<iosPods>` declarations.
#[cfg_attr(not(test), allow(dead_code))]
pub fn generate_podfile(edm: &EdmIosResolution, base_deployment_target: &str) -> String {
    generate_podfile_for_project(edm, base_deployment_target, None)
}

/// Generates a CocoaPods `Podfile`, optionally resolving relative `:path` pods against
/// `project_root` so local podspecs resolve from the generated `XcodeProject/` directory.
pub fn generate_podfile_for_project(
    edm: &EdmIosResolution,
    base_deployment_target: &str,
    project_root: Option<&Path>,
) -> String {
    generate_podfile_with_local_overrides(edm, base_deployment_target, project_root, None)
}

/// Generates a CocoaPods `Podfile`, substituting any staged relative `:path` overrides (used by
/// portable Xcode project exports so `Podfile` never contains host-specific absolute paths).
pub fn generate_podfile_with_local_overrides(
    edm: &EdmIosResolution,
    base_deployment_target: &str,
    project_root: Option<&Path>,
    local_pod_overrides: Option<&BTreeMap<String, String>>,
) -> String {
    let effective_target = edm.effective_deployment_target(base_deployment_target);
    let mut out = String::new();
    out.push_str("# Auto-generated by Unbound from EDM4U *Dependencies.xml (<iosPods>)\n");

    let local_only = crate::build_ios_assets::all_pods_are_local(&edm.pods);
    let mut sources: BTreeSet<String> = edm.sources.clone();
    if !local_only {
        sources.insert("https://cdn.cocoapods.org/".to_string());
    }
    for src in &sources {
        out.push_str(&format!("source '{}'\n", ruby_escape(src)));
    }
    out.push('\n');
    out.push_str(&format!(
        "platform :ios, '{}'\n",
        ruby_escape(&effective_target)
    ));
    out.push_str("use_frameworks! :linkage => :static\n\n");
    out.push_str("target 'Unity-iPhone' do\n");
    for pod in edm.pods.values() {
        let mut line = format!("  pod '{}'", ruby_escape(&pod.name));
        if let Some(ver) = &pod.version {
            line.push_str(&format!(", '{}'", ruby_escape(ver)));
        }
        if let Some(path) = &pod.path {
            let resolved = if let Some(rel_override) =
                local_pod_overrides.and_then(|map| map.get(&pod.name))
            {
                rel_override.clone()
            } else if let Some(root) = project_root {
                let p = Path::new(path);
                if p.is_relative() && root.join(p).exists() {
                    fs::canonicalize(root.join(p))
                        .unwrap_or_else(|_| root.join(p))
                        .to_string_lossy()
                        .into_owned()
                } else {
                    path.clone()
                }
            } else {
                path.clone()
            };
            line.push_str(&format!(", :path => '{}'", ruby_escape(&resolved)));
        }
        if !pod.subspecs.is_empty() {
            let joined = pod
                .subspecs
                .iter()
                .map(|s| format!("'{}'", ruby_escape(s)))
                .collect::<Vec<_>>()
                .join(", ");
            line.push_str(&format!(", :subspecs => [{joined}]"));
        }
        if pod.modular_headers {
            line.push_str(", :modular_headers => true");
        }
        if pod.add_to_all_targets {
            line.push_str(" # addToAllTargets=true");
        }
        out.push_str(&line);
        out.push('\n');
    }
    out.push_str("end\n\n");
    append_default_post_install(&mut out, &effective_target);
    out
}

fn append_default_post_install(out: &mut String, effective_target: &str) {
    out.push_str("post_install do |installer|\n");
    out.push_str("  installer.pods_project.targets.each do |target|\n");
    out.push_str("    target.build_configurations.each do |config|\n");
    out.push_str("      config.build_settings['ENABLE_BITCODE'] = 'NO'\n");
    out.push_str(&format!(
        "      config.build_settings['IPHONEOS_DEPLOYMENT_TARGET'] = '{}'\n",
        ruby_escape(effective_target)
    ));
    out.push_str("    end\n");
    out.push_str("  end\n");
    out.push_str("end\n");
}

/// Checks whether a `project.pbxproj` file defines a `PBXNativeTarget` with the given `name`.
pub(crate) fn pbxproj_has_native_target(pbxproj: &str, target_name: &str) -> bool {
    #[derive(Default)]
    struct PbxBlock {
        is_native_target: bool,
        matched_name: bool,
    }

    let check_stmt = |stmt: &str, stack: &mut [PbxBlock]| {
        let Some(top) = stack.last_mut() else {
            return;
        };
        let Some((key, val)) = stmt.trim().split_once('=') else {
            return;
        };
        match key.trim() {
            "isa" if val.trim() == "PBXNativeTarget" => {
                top.is_native_target = true;
            }
            "name" => {
                let trimmed = val.trim();
                let unquoted = trimmed
                    .strip_prefix('"')
                    .and_then(|v| v.strip_suffix('"'))
                    .unwrap_or(trimmed);
                if unquoted == target_name {
                    top.matched_name = true;
                }
            }
            _ => {}
        }
    };

    let mut stack: Vec<PbxBlock> = Vec::new();
    let mut in_block_comment = false;

    for raw_line in pbxproj.lines() {
        let mut clean = String::with_capacity(raw_line.len());
        let mut chars = raw_line.chars().peekable();
        let mut in_quote = false;
        let mut escaped = false;
        while let Some(ch) = chars.next() {
            if in_block_comment {
                if ch == '*' && chars.peek() == Some(&'/') {
                    chars.next();
                    in_block_comment = false;
                }
                continue;
            }
            if in_quote {
                clean.push(ch);
                if escaped {
                    escaped = false;
                } else if ch == '\\' {
                    escaped = true;
                } else if ch == '"' {
                    in_quote = false;
                }
                continue;
            }
            if ch == '/' && chars.peek() == Some(&'*') {
                chars.next();
                in_block_comment = true;
                continue;
            }
            if ch == '/' && chars.peek() == Some(&'/') {
                break;
            }
            if ch == '"' {
                in_quote = true;
            }
            clean.push(ch);
        }

        let mut token = String::new();
        let mut in_q = false;
        let mut esc = false;
        for ch in clean.chars() {
            if in_q {
                token.push(ch);
                if esc {
                    esc = false;
                } else if ch == '\\' {
                    esc = true;
                } else if ch == '"' {
                    in_q = false;
                }
                continue;
            }
            match ch {
                '"' => {
                    in_q = true;
                    token.push(ch);
                }
                '{' => {
                    token.clear();
                    stack.push(PbxBlock::default());
                }
                ';' => {
                    check_stmt(&token, &mut stack);
                    token.clear();
                }
                '}' => {
                    check_stmt(&token, &mut stack);
                    token.clear();
                    if let Some(popped) = stack.pop()
                        && popped.is_native_target
                        && popped.matched_name
                    {
                        return true;
                    }
                }
                _ => token.push(ch),
            }
        }
    }
    false
}

fn strip_ruby_comment(line: &str) -> &str {
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;
    for (idx, ch) in line.char_indices() {
        if escaped {
            escaped = false;
            continue;
        }
        match ch {
            '\\' if in_single || in_double => escaped = true,
            '\'' if !in_double => in_single = !in_single,
            '"' if !in_single => in_double = !in_double,
            '#' if !in_single && !in_double => return &line[..idx],
            _ => {}
        }
    }
    line
}

fn parse_ruby_quoted_prefix(s: &str) -> Option<(&str, &str)> {
    let s = s.trim_start();
    let quote = s.chars().next()?;
    if quote != '\'' && quote != '"' {
        return None;
    }
    let rest = &s[quote.len_utf8()..];
    let mut escaped = false;
    for (idx, ch) in rest.char_indices() {
        if escaped {
            escaped = false;
            continue;
        }
        if ch == '\\' {
            escaped = true;
            continue;
        }
        if ch == quote {
            return Some((&rest[..idx], &rest[idx + quote.len_utf8()..]));
        }
    }
    None
}

/// Parses `target 'Name' do` / `target "Name" do` / `target('Name') do`, returning
/// `(target_name, inline_body)` where `inline_body` is `Some(body)` for one-line
/// `target '...' do [body] end` and `None` for multi-line blocks.
fn parse_podfile_target_header(code: &str) -> Option<(&str, Option<&str>)> {
    let trimmed = code.trim();
    let after_kw = trimmed
        .strip_prefix("target")
        .filter(|r| r.starts_with(char::is_whitespace) || r.starts_with('('))?;
    let after_open = after_kw.trim_start();
    let (name, mut tail) = if let Some(inner) = after_open.strip_prefix('(') {
        let (n, after_quote) = parse_ruby_quoted_prefix(inner)?;
        let after_paren = after_quote.trim_start().strip_prefix(')')?;
        (n, after_paren.trim())
    } else {
        let (n, after_quote) = parse_ruby_quoted_prefix(after_open)?;
        (n, after_quote.trim())
    };
    if tail == "do"
        || tail.starts_with("do ")
        || tail.starts_with("do\t")
        || tail.starts_with("do|")
    {
        tail = tail[2..].trim();
        let inline_body = if tail == "end" {
            Some("")
        } else if let Some(body) = tail.strip_suffix(" end") {
            Some(body.trim())
        } else if let Some(body) = tail.strip_suffix(";end") {
            Some(body.trim())
        } else {
            None
        };
        return Some((name, inline_body));
    }
    None
}

fn parse_pod_declaration_name(code: &str) -> Option<&str> {
    let trimmed = code.trim();
    let after_kw = trimmed
        .strip_prefix("pod")
        .filter(|r| r.starts_with(char::is_whitespace) || r.starts_with('('))?;
    let after_open = after_kw.trim_start();
    let (name, _) = if let Some(inner) = after_open.strip_prefix('(') {
        parse_ruby_quoted_prefix(inner)?
    } else {
        parse_ruby_quoted_prefix(after_open)?
    };
    Some(name)
}

fn parse_platform_ios_version(code: &str) -> Option<&str> {
    let trimmed = code.trim();
    let rest = trimmed
        .strip_prefix("platform")
        .filter(|r| r.starts_with(char::is_whitespace))?
        .trim_start();
    let rest = rest.strip_prefix(":ios")?.trim_start();
    let rest = rest.strip_prefix(',')?.trim_start();
    let (ver, _) = parse_ruby_quoted_prefix(rest)?;
    Some(ver)
}

fn ruby_block_depth_delta(code: &str) -> i32 {
    let trimmed = code.trim();
    if trimmed.is_empty() {
        return 0;
    }
    if trimmed == "end"
        || trimmed.starts_with("end ")
        || trimmed.starts_with("end;")
        || trimmed.starts_with("end.")
    {
        return -1;
    }
    let opens_do = trimmed == "do"
        || trimmed.ends_with(" do")
        || trimmed.ends_with("\tdo")
        || trimmed
            .rfind(" do |")
            .is_some_and(|pos| trimmed[pos + 5..].contains('|'))
        || trimmed
            .rfind(" do|")
            .is_some_and(|pos| trimmed[pos + 4..].contains('|'));
    let opens_kw = [
        "if ", "unless ", "case ", "while ", "until ", "for ", "def ", "class ", "module ",
    ]
    .iter()
    .any(|kw| trimmed.starts_with(kw))
        || trimmed == "begin"
        || trimmed.starts_with("begin ")
        || trimmed.starts_with("begin\t")
        || trimmed.starts_with("begin;");
    let closes_inline = trimmed.ends_with(" end") || trimmed.ends_with(";end");
    if (opens_do || opens_kw) && !closes_inline {
        1
    } else {
        0
    }
}

fn rewrite_pod_local_path(line: &str, new_path: &str) -> Option<String> {
    let code = strip_ruby_comment(line);
    let comment = &line[code.len()..];
    for needle in [":path =>", "path:"] {
        if let Some(key_pos) = code.find(needle) {
            let after_key = &code[key_pos + needle.len()..];
            let ws_len = after_key.len() - after_key.trim_start().len();
            let val_start = key_pos + needle.len() + ws_len;
            let (old_val, tail) = parse_ruby_quoted_prefix(&code[val_start..])?;
            if old_val == new_path {
                return None;
            }
            let quote = code[val_start..].chars().next()?;
            let mut out = String::with_capacity(line.len() + new_path.len());
            out.push_str(&code[..val_start]);
            out.push(quote);
            out.push_str(&ruby_escape(new_path));
            out.push(quote);
            out.push_str(tail);
            out.push_str(comment);
            return Some(out);
        }
    }
    None
}

fn rewrite_platform_ios_version(line: &str, new_version: &str) -> Option<String> {
    let code = strip_ruby_comment(line);
    let trimmed = code.trim();
    let old_ver = parse_platform_ios_version(trimmed)?;
    if compare_version_strings(new_version, old_ver) != std::cmp::Ordering::Greater {
        return None;
    }
    let indent_len = code.len() - code.trim_start().len();
    let indent = &code[..indent_len];
    let comment = &line[code.len()..];
    Some(format!(
        "{indent}platform :ios, '{}'{}",
        ruby_escape(new_version),
        comment
    ))
}

/// Reconciles a postprocess-modified `Podfile` against `Unity-iPhone.xcodeproj/project.pbxproj`.
///
/// Third-party iOS build postprocessors (such as EDM4U's iOS resolver) target `UnityFramework`
/// by default for Unity 2019.3+ two-target projects. When `project.pbxproj` is a single-target
/// `Unity-iPhone` project without a `UnityFramework` native target, this merges `UnityFramework`
/// and `Unity-iPhone` target blocks into one deduplicated `target 'Unity-iPhone' do ... end`
/// block while preserving other targets (such as notification extensions), sources, linkage
/// directives, and custom `post_install` hooks. Returns `None` when no rewrite is needed.
pub(crate) fn reconcile_postprocess_podfile(
    podfile: &str,
    pbxproj: &str,
    deployment_target: &str,
    local_pod_overrides: Option<&BTreeMap<String, String>>,
) -> Option<String> {
    let has_unity_framework_target = pbxproj_has_native_target(pbxproj, "UnityFramework");

    let mut has_unity_framework_directive = false;
    let mut has_post_install = false;
    let mut podfile_platform: Option<String> = None;
    for raw_line in podfile.lines() {
        let code = strip_ruby_comment(raw_line).trim();
        if let Some((name, _)) = parse_podfile_target_header(code)
            && name == "UnityFramework"
        {
            has_unity_framework_directive = true;
        }
        if code.starts_with("post_install")
            && code
                .as_bytes()
                .get("post_install".len())
                .is_some_and(|b| b.is_ascii_whitespace() || *b == b'(')
        {
            has_post_install = true;
        }
        if let Some(ver) = parse_platform_ios_version(code) {
            podfile_platform = Some(ver.to_string());
        }
    }

    let need_target_merge = !has_unity_framework_target && has_unity_framework_directive;
    let need_platform_bump = podfile_platform.as_deref().is_some_and(|p| {
        compare_version_strings(deployment_target, p) == std::cmp::Ordering::Greater
    });
    if !need_target_merge {
        // Even without a target rewrite, restore staged relative `:path` overrides for portable
        // Xcode exports and enforce the EDM4U minimum deployment target if a postprocess callback
        // downgraded `platform :ios` below a pod's `minTargetSdk`.
        let overrides = local_pod_overrides.filter(|m| !m.is_empty());
        if overrides.is_none() && !need_platform_bump {
            return None;
        }
        let mut changed = false;
        let mut out_lines = Vec::new();
        for raw_line in podfile.lines() {
            if need_platform_bump
                && let Some(rewritten) = rewrite_platform_ios_version(raw_line, deployment_target)
            {
                out_lines.push(rewritten);
                changed = true;
                continue;
            }
            let code = strip_ruby_comment(raw_line);
            if let Some(overrides) = overrides
                && let Some(pod_name) = parse_pod_declaration_name(code)
                && let Some(rel) = overrides.get(pod_name)
                && let Some(rewritten) = rewrite_pod_local_path(raw_line, rel)
            {
                out_lines.push(rewritten);
                changed = true;
                continue;
            }
            out_lines.push(raw_line.to_string());
        }
        if !changed {
            return None;
        }
        let mut out = out_lines.join("\n");
        if podfile.ends_with('\n') {
            out.push('\n');
        }
        return Some(out);
    }

    enum TopItem {
        Line(String),
        MergedTarget,
    }

    let mut top_items: Vec<TopItem> = Vec::new();
    let mut inserted_merged_placeholder = false;
    let mut merged_body: Vec<String> = Vec::new();

    // State while scanning top-level blocks.
    let mut in_merged_target = false;
    let mut merged_target_depth: i32 = 0;
    let mut in_nested_unwrapped_target = false;
    let mut nested_unwrapped_depth: i32 = 0;
    let mut other_top_depth: i32 = 0;

    for raw_line in podfile.lines() {
        let code = strip_ruby_comment(raw_line);
        let trimmed = code.trim();

        if !in_merged_target {
            if other_top_depth == 0
                && let Some((name, inline_body)) = parse_podfile_target_header(trimmed)
                && (name == "UnityFramework" || name == "Unity-iPhone")
            {
                if !inserted_merged_placeholder {
                    top_items.push(TopItem::MergedTarget);
                    inserted_merged_placeholder = true;
                }
                if let Some(body) = inline_body {
                    for stmt in body.split(';').map(str::trim).filter(|s| !s.is_empty()) {
                        merged_body.push(format!("  {stmt}"));
                    }
                } else {
                    in_merged_target = true;
                    merged_target_depth = 1;
                }
                continue;
            }
            other_top_depth = (other_top_depth + ruby_block_depth_delta(trimmed)).max(0);
            top_items.push(TopItem::Line(raw_line.to_string()));
            continue;
        }

        // Inside a top-level `target 'UnityFramework'` or `target 'Unity-iPhone'` block.
        if in_nested_unwrapped_target {
            let delta = ruby_block_depth_delta(trimmed);
            nested_unwrapped_depth += delta;
            if nested_unwrapped_depth <= 0 {
                in_nested_unwrapped_target = false;
                nested_unwrapped_depth = 0;
                continue;
            }
            if nested_unwrapped_depth == 1 && trimmed.starts_with("inherit!") {
                continue;
            }
            merged_body.push(raw_line.to_string());
            continue;
        }

        if merged_target_depth == 1
            && let Some((name, inline_body)) = parse_podfile_target_header(trimmed)
            && (name == "UnityFramework" || name == "Unity-iPhone")
        {
            if let Some(body) = inline_body {
                for stmt in body.split(';').map(str::trim).filter(|s| !s.is_empty()) {
                    if !stmt.starts_with("inherit!") {
                        merged_body.push(format!("  {stmt}"));
                    }
                }
            } else {
                in_nested_unwrapped_target = true;
                nested_unwrapped_depth = 1;
            }
            continue;
        }

        let delta = ruby_block_depth_delta(trimmed);
        merged_target_depth += delta;
        if merged_target_depth <= 0 {
            in_merged_target = false;
            merged_target_depth = 0;
            continue;
        }
        merged_body.push(raw_line.to_string());
    }

    // Deduplicate pod declarations at the top level of the merged `Unity-iPhone` target while
    // preserving order and leaving nested blocks (such as test sub-targets) untouched.
    let mut deduped_body: Vec<String> = Vec::new();
    let mut seen_pods: std::collections::HashMap<String, usize> = std::collections::HashMap::new();
    let mut body_depth: i32 = 0;
    for raw_line in merged_body {
        let mut line = raw_line;
        let code = strip_ruby_comment(&line);
        let trimmed = code.trim();
        let next_depth = (body_depth + ruby_block_depth_delta(trimmed)).max(0);
        if body_depth == 0
            && next_depth == 0
            && let Some(pod_name) = parse_pod_declaration_name(code)
        {
            let pod_name_owned = pod_name.to_string();
            if let Some(overrides) = local_pod_overrides
                && let Some(rel) = overrides.get(&pod_name_owned)
                && let Some(rewritten) = rewrite_pod_local_path(&line, rel)
            {
                line = rewritten;
            }
            // Normalize nested indentation to 2 spaces for top-level pod lines.
            let normalized = format!("  {}", line.trim_start());
            if let Some(&prev_idx) = seen_pods.get(&pod_name_owned) {
                // Keep the richer declaration if the later entry has extra options (version/path)
                // and the earlier entry was a bare `pod 'Name'`.
                let prev_has_args = strip_ruby_comment(&deduped_body[prev_idx]).contains(',');
                let curr_has_args = strip_ruby_comment(&normalized).contains(',');
                if !prev_has_args && curr_has_args {
                    deduped_body[prev_idx] = normalized;
                }
                continue;
            }
            seen_pods.insert(pod_name_owned, deduped_body.len());
            deduped_body.push(normalized);
        } else {
            // Avoid leading/duplicate blank lines from dropped empty blocks.
            if line.trim().is_empty()
                && (deduped_body.is_empty()
                    || deduped_body.last().is_some_and(|l| l.trim().is_empty()))
            {
                continue;
            }
            deduped_body.push(line);
        }
        body_depth = next_depth;
    }
    while deduped_body.last().is_some_and(|l| l.trim().is_empty()) {
        deduped_body.pop();
    }

    let mut out = String::with_capacity(podfile.len() + 256);
    for item in top_items {
        match item {
            TopItem::Line(l) => {
                if need_platform_bump
                    && let Some(rewritten) = rewrite_platform_ios_version(&l, deployment_target)
                {
                    out.push_str(&rewritten);
                } else {
                    out.push_str(&l);
                }
                out.push('\n');
            }
            TopItem::MergedTarget => {
                out.push_str("target 'Unity-iPhone' do\n");
                for b in &deduped_body {
                    out.push_str(b);
                    out.push('\n');
                }
                out.push_str("end\n");
            }
        }
    }

    if !has_post_install {
        let effective_target = match podfile_platform {
            Some(ref p)
                if compare_version_strings(p, deployment_target) == std::cmp::Ordering::Greater =>
            {
                p.as_str()
            }
            _ => deployment_target,
        };
        if !out.ends_with("\n\n") {
            out.push('\n');
        }
        append_default_post_install(&mut out, effective_target);
    }

    Some(out)
}

/// Stages local `:path` CocoaPods into `<xcode_dir>/LocalPods/<pod>` so exported Xcode projects
/// stay 100% self-contained and portable across operating systems with relative `Podfile` paths.
fn stage_local_pods_for_export(
    edm: &EdmIosResolution,
    project_root: &Path,
    xcode_dir: &Path,
) -> Result<BTreeMap<String, String>> {
    let local_pods_root = xcode_dir.join("LocalPods");
    if local_pods_root.exists() {
        fs::remove_dir_all(&local_pods_root)?;
    }
    let mut overrides = BTreeMap::new();
    let mut used_dirs: BTreeSet<String> = BTreeSet::new();
    let canon_project =
        fs::canonicalize(project_root).unwrap_or_else(|_| project_root.to_path_buf());
    let forbidden_pod_parents = [
        canon_project.clone(),
        canon_project.join("Assets"),
        canon_project.join("Packages"),
    ];

    for pod in edm.pods.values() {
        let Some(raw_path) = &pod.path else {
            continue;
        };
        let normalized_path = raw_path.replace('\\', "/");
        let p = Path::new(&normalized_path);
        let src = if p.is_relative() {
            project_root.join(p)
        } else {
            p.to_path_buf()
        };
        if !src.exists() {
            continue;
        }
        let base_name = sanitize_filename(&pod.name);
        let mut dir_name = base_name.clone();
        let mut suffix = 2u32;
        while !used_dirs.insert(dir_name.clone()) {
            dir_name = format!("{base_name}-{suffix}");
            suffix += 1;
        }
        let dst = local_pods_root.join(&dir_name);
        if src.is_dir() {
            copy_dir_skip_meta(&src, &dst)?;
        } else if src.is_file() {
            // When `:path` points directly at a `.podspec` (or `.podspec.json`) inside a dedicated
            // pod folder, stage its entire parent directory so sibling sources/headers/frameworks
            // referenced relative to the podspec are preserved.
            let is_podspec = src.file_name().and_then(|n| n.to_str()).is_some_and(|n| {
                let lower = n.to_ascii_lowercase();
                lower.ends_with(".podspec") || lower.ends_with(".podspec.json")
            });
            let stage_parent = is_podspec.then(|| src.parent()).flatten().filter(|parent| {
                let canon_parent =
                    fs::canonicalize(parent).unwrap_or_else(|_| parent.to_path_buf());
                !forbidden_pod_parents.iter().any(|f| f == &canon_parent)
            });
            if let Some(pod_dir) = stage_parent {
                copy_dir_skip_meta(pod_dir, &dst)?;
            } else {
                fs::create_dir_all(&dst)?;
                let fname = src
                    .file_name()
                    .unwrap_or_else(|| std::ffi::OsStr::new("Pod.podspec"));
                fs::copy(&src, dst.join(fname))?;
            }
        }
        overrides.insert(pod.name.clone(), format!("LocalPods/{dir_name}"));
    }
    Ok(overrides)
}

fn ruby_escape(s: &str) -> String {
    s.replace('\\', "\\\\").replace('\'', "\\'")
}

// =============================================================================
// `Assets/Plugins/iOS/` Native Plugin Scanner
// =============================================================================

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IosPluginKind {
    ObjCSource,   // .m
    ObjCppSource, // .mm
    CSource,      // .c
    CppSource,    // .cpp / .cc
    SwiftSource,  // .swift
    Header,       // .h / .hpp
    StaticLib,    // .a
    DynamicLib,   // .dylib
    Framework,    // .framework directory
    XcFramework,  // .xcframework directory
    Bundle,       // .bundle resource directory
}

impl IosPluginKind {
    pub fn is_compiled_source(self) -> bool {
        matches!(
            self,
            Self::ObjCSource
                | Self::ObjCppSource
                | Self::CSource
                | Self::CppSource
                | Self::SwiftSource
        )
    }

    pub fn is_linked_binary(self) -> bool {
        matches!(
            self,
            Self::StaticLib | Self::DynamicLib | Self::Framework | Self::XcFramework
        )
    }

    pub fn is_bundle_dir(self) -> bool {
        matches!(self, Self::Framework | Self::XcFramework | Self::Bundle)
    }

    pub fn pbx_file_type(self) -> &'static str {
        match self {
            Self::ObjCSource => "sourcecode.c.objc",
            Self::ObjCppSource => "sourcecode.cpp.objcpp",
            Self::CSource => "sourcecode.c.c",
            Self::CppSource => "sourcecode.cpp.cpp",
            Self::SwiftSource => "sourcecode.swift",
            Self::Header => "sourcecode.c.h",
            Self::StaticLib => "archive.ar",
            Self::DynamicLib => "compiled.mach-o.dylib",
            Self::Framework => "wrapper.framework",
            Self::XcFramework => "wrapper.xcframework",
            Self::Bundle => "wrapper.plug-in",
        }
    }
}

#[derive(Debug, Clone)]
pub struct IosPluginEntry {
    pub source_path: PathBuf,
    pub rel_path: String,
    pub kind: IosPluginKind,
    pub embed: bool,
    pub compile_flags: Option<String>,
    pub framework_dependencies: Vec<String>,
    /// When `true` (Apple Silicon Simulator fallback to a sibling `iphoneos` `arm64` static
    /// archive), `stage_ios_plugins` copies the `arm64` slice and retags its `LC_BUILD_VERSION`
    /// platform from `PLATFORM_IOS` (2) to `PLATFORM_IOSSIMULATOR` (7) in the staged copy.
    pub retag_arm64_for_sim: bool,
}

/// Scans `Assets/` and `Packages/` for iOS native plugins respecting `.meta` `PluginImporter`
/// settings (`iOS` enabled, `SDK` DeviceSDK/SimulatorSDK, `AddToEmbeddedBinaries`, `CompileFlags`,
/// `FrameworkDependencies`).
#[cfg_attr(not(test), allow(dead_code))]
pub fn scan_ios_plugins(project_root: &Path, sdk: IosSdk) -> Result<Vec<IosPluginEntry>> {
    scan_ios_plugins_with_packages(project_root, &[], sdk)
}

/// Scans `Assets/`, `Packages/`, and resolved UPM packages for iOS native plugins.
#[cfg_attr(not(test), allow(dead_code))]
pub fn scan_ios_plugins_with_packages(
    project_root: &Path,
    packages: &[unbound_project::packages::Package],
    sdk: IosSdk,
) -> Result<Vec<IosPluginEntry>> {
    Ok(scan_ios_plugins_with_skipped(project_root, packages, sdk, true, false, &[])?.0)
}

/// Scans `Assets/`, `Packages/`, and resolved UPM packages for iOS native plugins, optionally
/// pruning device-only `.a`/`.dylib`/`.framework`/`.xcframework` binaries when targeting
/// `iphonesimulator` (`arm64`). Mach-O / `ar` inspection is pure Rust so portable Xcode exports
/// (`allow_bitcode_recompile == false`) produce host-identical results across Linux, macOS, and Windows.
fn scan_ios_plugins_with_skipped(
    project_root: &Path,
    packages: &[unbound_project::packages::Package],
    sdk: IosSdk,
    prune_sim_binaries: bool,
    allow_bitcode_recompile: bool,
    excluded_paths: &[String],
) -> Result<(Vec<IosPluginEntry>, Vec<PathBuf>)> {
    let excluded_set: BTreeSet<String> = excluded_paths
        .iter()
        .map(|p| p.replace('\\', "/").to_ascii_lowercase())
        .collect();
    let mut entries = Vec::new();
    let mut skipped_sim_archives = Vec::new();
    let mut scan_roots: Vec<(PathBuf, Option<String>)> = Vec::new();
    let mut seen_roots: BTreeSet<PathBuf> = BTreeSet::new();
    for root_name in ["Assets", "Packages"] {
        let dir = project_root.join(root_name);
        if dir.is_dir() {
            let canon = fs::canonicalize(&dir).unwrap_or_else(|_| dir.clone());
            if seen_roots.insert(canon) {
                scan_roots.push((dir, None));
            }
        }
    }
    for pkg in packages {
        if pkg.root.is_dir() {
            let canon = fs::canonicalize(&pkg.root).unwrap_or_else(|_| pkg.root.clone());
            let already_covered = seen_roots.iter().any(|r| canon.starts_with(r));
            if !already_covered && seen_roots.insert(canon) {
                scan_roots.push((pkg.root.clone(), Some(pkg.name.clone())));
            }
        }
    }

    for (dir, pkg_name) in scan_roots {
        let mut iter = WalkDir::new(&dir).into_iter();
        while let Some(Ok(entry)) = iter.next() {
            let path = entry.path();
            if path == dir {
                continue;
            }
            if entry.file_type().is_dir()
                && entry
                    .file_name()
                    .to_str()
                    .is_some_and(|n| n.ends_with('~') || n.starts_with('.'))
            {
                iter.skip_current_dir();
                continue;
            }
            let Some(ext) = path
                .extension()
                .and_then(|e| e.to_str())
                .map(|s| s.to_ascii_lowercase())
            else {
                continue;
            };
            let kind = match (entry.file_type().is_dir(), ext.as_str()) {
                (true, "framework") => IosPluginKind::Framework,
                (true, "xcframework") => IosPluginKind::XcFramework,
                (true, "bundle") => IosPluginKind::Bundle,
                (false, "m") => IosPluginKind::ObjCSource,
                (false, "mm") => IosPluginKind::ObjCppSource,
                (false, "c") => IosPluginKind::CSource,
                (false, "cpp" | "cc") => IosPluginKind::CppSource,
                (false, "swift") => IosPluginKind::SwiftSource,
                (false, "h" | "hpp") => IosPluginKind::Header,
                (false, "a") => IosPluginKind::StaticLib,
                (false, "dylib") => IosPluginKind::DynamicLib,
                _ => continue,
            };

            if kind.is_bundle_dir() {
                // Do not recurse inside .framework / .xcframework / .bundle directories.
                iter.skip_current_dir();
            }

            let asset_path = if let Some(pkg) = &pkg_name {
                let Ok(rel) = path.strip_prefix(&dir) else {
                    continue;
                };
                format!(
                    "Packages/{pkg}/{}",
                    rel.to_string_lossy().replace('\\', "/")
                )
            } else {
                let Ok(rel) = path.strip_prefix(project_root) else {
                    continue;
                };
                rel.to_string_lossy().replace('\\', "/")
            };
            // Always skip Tests folders. For Editor folders, only include native plugins that have
            // an explicit PluginImporter `.meta` enabling iOS (some packages ship iOS `.framework`s
            // under an `Editor/` subfolder with `iPhone: enabled: 1` in `.meta`).
            if asset_path
                .split('/')
                .any(|seg| seg.eq_ignore_ascii_case("Tests"))
            {
                continue;
            }
            if !excluded_set.is_empty() && excluded_set.contains(&asset_path.to_ascii_lowercase()) {
                continue;
            }
            let in_editor_dir = asset_path
                .split('/')
                .any(|seg| seg.eq_ignore_ascii_case("Editor"));

            let plugin_meta: Option<Plugin> =
                unbound_project::plugins::native_plugin(path, &asset_path).or_else(|| {
                    if in_editor_dir {
                        return None;
                    }
                    // Files placed under `Plugins/iOS/` without a `.meta` still apply Unity's
                    // folder defaults so synthetic/clean projects work seamlessly.
                    let in_ios_folder = asset_path
                        .split('/')
                        .any(|seg| seg.eq_ignore_ascii_case("iOS"));
                    in_ios_folder.then(|| {
                        unbound_project::plugins::native_plugin_from_meta(
                            path,
                            &asset_path,
                            &unbound_yaml::Value::default(),
                        )
                    })
                });

            let Some(plugin) = plugin_meta else {
                continue;
            };
            if !plugin.compatible_with("iOS") {
                continue;
            }

            // Respect DeviceSDK vs SimulatorSDK plugin setting.
            if let Some(sdk_setting) = plugin.ios_setting("SDK") {
                let s = sdk_setting.trim();
                let compatible_sdk = match sdk {
                    IosSdk::Device => !s.eq_ignore_ascii_case("SimulatorSDK"),
                    IosSdk::Simulator => !s.eq_ignore_ascii_case("DeviceSDK"),
                };
                if !compatible_sdk {
                    continue;
                }
            }

            // For Apple Silicon iOS Simulator builds, static archives that lack a complete `arm64`
            // Simulator slice can still link and run natively when either a sibling `iphoneos`
            // `arm64` archive (e.g. `iphonesimulator/` paired with `iphoneos/`) or the archive
            // itself carries a complete `arm64` `iphoneos` slice (`LC_BUILD_VERSION` or
            // `LC_VERSION_MIN_IPHONEOS`) that can be retagged in place to `IOSSIMULATOR` on the
            // staged copy. Otherwise skip cleanly.
            let mut staged_source_path = path.to_path_buf();
            let mut retag_arm64_for_sim = false;
            if prune_sim_binaries
                && sdk == IosSdk::Simulator
                && matches!(
                    kind,
                    IosPluginKind::StaticLib
                        | IosPluginKind::DynamicLib
                        | IosPluginKind::Framework
                        | IosPluginKind::XcFramework
                )
                && !binary_supports_ios_simulator_arm64(path, kind)
            {
                if kind == IosPluginKind::StaticLib
                    && let Some(sibling_dev) =
                        find_sibling_iphoneos_arm64_archive(path, allow_bitcode_recompile)
                {
                    println!(
                        "Retagging sibling iphoneos arm64 archive for iOS plugin '{}' on iphonesimulator (arm64)",
                        asset_path
                    );
                    staged_source_path = sibling_dev;
                    retag_arm64_for_sim = true;
                } else if kind == IosPluginKind::StaticLib
                    && archive_has_retaggable_iphoneos_arm64(path, allow_bitcode_recompile)
                {
                    println!(
                        "Retagging device-only iphoneos arm64 archive for iOS plugin '{}' on iphonesimulator (arm64)",
                        asset_path
                    );
                    retag_arm64_for_sim = true;
                } else {
                    println!(
                        "Skipping iOS binary plugin '{}' for iphonesimulator (arm64): no iOS Simulator arm64 slice",
                        asset_path
                    );
                    push_skipped_sim_binary_paths(path, kind, &mut skipped_sim_archives);
                    continue;
                }
            }

            let embed = plugin
                .ios_setting("AddToEmbeddedBinaries")
                .map(|v| v.eq_ignore_ascii_case("true") || v == "1")
                .unwrap_or_else(|| match kind {
                    IosPluginKind::Framework | IosPluginKind::DynamicLib => true,
                    IosPluginKind::XcFramework => xcframework_is_dynamic(path),
                    _ => false,
                });

            let compile_flags = plugin
                .ios_setting("CompileFlags")
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());

            let framework_dependencies = plugin
                .ios_setting("FrameworkDependencies")
                .map(|raw| {
                    raw.split([';', ','])
                        .map(|s| s.trim().trim_end_matches(".framework").to_string())
                        .filter(|s| !s.is_empty())
                        .collect::<Vec<_>>()
                })
                .unwrap_or_default();

            entries.push(IosPluginEntry {
                source_path: staged_source_path,
                rel_path: asset_path,
                kind,
                embed,
                compile_flags,
                framework_dependencies,
                retag_arm64_for_sim,
            });
        }
    }
    entries.sort_by(|a, b| a.rel_path.cmp(&b.rel_path));
    Ok((entries, skipped_sim_archives))
}

/// Removes native iOS plugins excluded by `PluginImporter.SetIncludeInBuildDelegate` callbacks
/// (invoked during `BuildPlayerProcessor.PrepareForBuild` / `IPreprocessBuildWithReport`).
fn filter_excluded_ios_plugins(
    plugins: &mut Vec<IosPluginEntry>,
    excluded_paths: &[String],
) -> usize {
    if excluded_paths.is_empty() {
        return 0;
    }
    let excluded: BTreeSet<String> = excluded_paths
        .iter()
        .map(|p| p.replace('\\', "/").to_ascii_lowercase())
        .collect();
    let before = plugins.len();
    plugins.retain(|entry| {
        let rel = entry.rel_path.replace('\\', "/").to_ascii_lowercase();
        !excluded.contains(&rel)
    });
    before - plugins.len()
}

const SIM_SKIPPED_STUBS_REL_PATH: &str = "Libraries/Plugins/UnboundSimSkippedStubs.c";
const SIM_SKIPPED_EXPORTS_REL_PATH: &str = "UnboundManaged/sim-skipped-exports.txt";

const SIM_POSTPROCESS_STUBS_REL_PATH: &str = "Libraries/Plugins/UnboundSimPostprocessStubs.mm";

fn push_skipped_sim_binary_paths(path: &Path, kind: IosPluginKind, out: &mut Vec<PathBuf>) {
    match kind {
        IosPluginKind::StaticLib | IosPluginKind::DynamicLib => {
            if path.is_file() {
                out.push(path.to_path_buf());
            }
        }
        IosPluginKind::Framework => {
            if let Some(stem) = path.file_stem().and_then(|s| s.to_str()) {
                let inner = path.join(stem);
                if inner.is_file() {
                    out.push(inner);
                }
            }
        }
        IosPluginKind::XcFramework => {
            for entry in WalkDir::new(path).into_iter().filter_map(|e| e.ok()) {
                let p = entry.path();
                if entry.file_type().is_dir()
                    && p.extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("framework"))
                    && let Some(stem) = p.file_stem().and_then(|s| s.to_str())
                {
                    let inner = p.join(stem);
                    if inner.is_file() {
                        out.push(inner);
                    }
                } else if entry.file_type().is_file()
                    && p.extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("a"))
                {
                    out.push(p.to_path_buf());
                }
            }
        }
        _ => {}
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SimExportKind {
    CFunc,
    CData,
    ObjcClass,
}

fn is_valid_c_ident(name: &str) -> bool {
    let mut bytes = name.bytes();
    let Some(first) = bytes.next() else {
        return false;
    };
    (first.is_ascii_alphabetic() || first == b'_')
        && bytes.all(|b| b.is_ascii_alphanumeric() || b == b'_')
}

fn write_sim_postprocess_stubs_mm(
    xcode_dir: &Path,
    syms: &BTreeMap<String, SimExportKind>,
) -> Result<StagedPlugin> {
    let plugins_dir = xcode_dir.join("Libraries/Plugins");
    fs::create_dir_all(&plugins_dir)?;
    let stub_path = xcode_dir.join(SIM_POSTPROCESS_STUBS_REL_PATH);
    let mut src = String::from(
        "// Auto-generated weak Simulator stubs for postprocessor-added device-only binaries.\n\
         #import <Foundation/Foundation.h>\n\
         #include <stdint.h>\n\
         #include <string.h>\n\n",
    );
    let mut objc_classes: BTreeSet<&str> = BTreeSet::new();
    let mut c_funcs: Vec<&str> = Vec::new();
    let mut c_data: Vec<&str> = Vec::new();
    for (raw_sym, kind) in syms {
        match kind {
            SimExportKind::ObjcClass => {
                if let Some(cls) = raw_sym
                    .strip_prefix("_OBJC_CLASS_$_")
                    .or_else(|| raw_sym.strip_prefix("_OBJC_METACLASS_$_"))
                    && is_valid_c_ident(cls)
                {
                    objc_classes.insert(cls);
                }
            }
            SimExportKind::CFunc => {
                if let Some(c_name) = raw_sym.strip_prefix('_')
                    && is_valid_c_ident(c_name)
                {
                    c_funcs.push(c_name);
                }
            }
            SimExportKind::CData => {
                if let Some(c_name) = raw_sym.strip_prefix('_')
                    && is_valid_c_ident(c_name)
                {
                    c_data.push(c_name);
                }
            }
        }
    }

    if objc_classes.is_empty() && c_funcs.is_empty() && c_data.is_empty() {
        src.push_str("extern \"C\" int unbound_sim_postprocess_stubs_anchor(void) { return 0; }\n");
    } else {
        if !objc_classes.is_empty() {
            src.push_str(
                "static NSMethodSignature* unbound_sim_stub_signature(SEL sel) {\n\
                 \x20   const char* name = sel_getName(sel);\n\
                 \x20   size_t colons = 0;\n\
                 \x20   if (name != NULL) {\n\
                 \x20       for (const char* p = name; *p != '\\0'; ++p) {\n\
                 \x20           if (*p == ':') ++colons;\n\
                 \x20       }\n\
                 \x20   }\n\
                 \x20   if (colons > 16) colons = 16;\n\
                 \x20   char sig[32];\n\
                 \x20   sig[0] = '@'; sig[1] = '@'; sig[2] = ':';\n\
                 \x20   for (size_t i = 0; i < colons; ++i) sig[3 + i] = '@';\n\
                 \x20   sig[3 + colons] = '\\0';\n\
                 \x20   return [NSMethodSignature signatureWithObjCTypes:sig];\n\
                 }\n\
                 @interface UnboundSimStubObject : NSObject\n\
                 @end\n\
                 @implementation UnboundSimStubObject\n\
                 + (NSMethodSignature *)methodSignatureForSelector:(SEL)sel {\n\
                 \x20   return [super methodSignatureForSelector:sel] ?: unbound_sim_stub_signature(sel);\n\
                 }\n\
                 + (void)forwardInvocation:(NSInvocation *)inv {\n\
                 \x20   unsigned char zero[64] = {0};\n\
                 \x20   NSUInteger len = inv.methodSignature.methodReturnLength;\n\
                 \x20   if (len > 0 && len <= sizeof(zero)) [inv setReturnValue:zero];\n\
                 }\n\
                 - (NSMethodSignature *)methodSignatureForSelector:(SEL)sel {\n\
                 \x20   return [super methodSignatureForSelector:sel] ?: unbound_sim_stub_signature(sel);\n\
                 }\n\
                 - (void)forwardInvocation:(NSInvocation *)inv {\n\
                 \x20   unsigned char zero[64] = {0};\n\
                 \x20   NSUInteger len = inv.methodSignature.methodReturnLength;\n\
                 \x20   if (len > 0 && len <= sizeof(zero)) [inv setReturnValue:zero];\n\
                 }\n\
                 @end\n\n",
            );
            for cls in &objc_classes {
                src.push_str(&format!(
                    "@interface {cls} : UnboundSimStubObject\n@end\n@implementation {cls}\n@end\n"
                ));
            }
            src.push('\n');
        }
        if !c_data.is_empty() {
            src.push_str("extern \"C\" {\n");
            for sym in &c_data {
                src.push_str(&format!("__attribute__((weak)) void* {sym} = NULL;\n"));
            }
            src.push_str("}\n\n");
        }
        if !c_funcs.is_empty() {
            src.push_str("extern \"C\" {\n");
            for sym in &c_funcs {
                src.push_str(&format!(
                    "__attribute__((weak)) intptr_t {sym}(void) {{ return 0; }}\n"
                ));
            }
            src.push_str("}\n");
        }
    }

    fs::write(&stub_path, src)?;
    Ok(StagedPlugin {
        xcode_rel_path: SIM_POSTPROCESS_STUBS_REL_PATH.to_string(),
        name: "UnboundSimPostprocessStubs.mm".to_string(),
        kind: IosPluginKind::ObjCppSource,
        embed: false,
        compile_flags: None,
        framework_dependencies: Vec::new(),
    })
}

/// Parses unresolved Mach-O linker identifiers from Apple `ld` diagnostics.
fn parse_ld_undefined_symbols(output: &str) -> BTreeSet<String> {
    let mut undefs = BTreeSet::new();
    let mut in_section = false;
    for line in output.lines() {
        let trimmed = line.trim();
        if trimmed.starts_with("Undefined ") && trimmed.contains(" for architecture ") {
            in_section = true;
            continue;
        }
        if !in_section {
            continue;
        }
        if trimmed.starts_with("ld: ") && trimmed.contains(" not found") {
            in_section = false;
            continue;
        }
        if let Some(rest) = trimmed.strip_prefix('"')
            && let Some((sym, after)) = rest.split_once("\", referenced from:")
            && after.is_empty()
            && !sym.is_empty()
        {
            undefs.insert(sym.to_string());
        }
    }
    undefs
}

fn unescape_pbx_string(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    let mut chars = raw.chars();
    while let Some(ch) = chars.next() {
        if ch == '\\'
            && let Some(next) = chars.next()
        {
            match next {
                'n' => out.push('\n'),
                'r' => out.push('\r'),
                't' => out.push('\t'),
                '"' => out.push('"'),
                '\\' => out.push('\\'),
                other => {
                    out.push('\\');
                    out.push(other);
                }
            }
        } else {
            out.push(ch);
        }
    }
    out
}

fn unquote_pbx_token(raw: &str) -> &str {
    let s = raw
        .trim()
        .trim_end_matches(',')
        .trim_end_matches(';')
        .trim();
    s.strip_prefix('"')
        .and_then(|v| v.strip_suffix('"'))
        .unwrap_or(s)
}

fn extract_pbx_prop<'a>(line: &'a str, key: &str) -> Option<&'a str> {
    let needle = format!("{key} = ");
    let idx = line.find(&needle)?;
    let rest = &line[idx + needle.len()..];
    if let Some(after_quote) = rest.strip_prefix('"') {
        let end = after_quote.find('"')?;
        Some(&after_quote[..end])
    } else {
        let end = rest.find(';').unwrap_or(rest.len());
        Some(rest[..end].trim())
    }
}

fn expand_xcode_path(xcode_dir: &Path, raw: &str) -> PathBuf {
    let dir_str = xcode_dir.to_string_lossy();
    let expanded = raw
        .replace("$(PROJECT_DIR)", &dir_str)
        .replace("${PROJECT_DIR}", &dir_str)
        .replace("$(SRCROOT)", &dir_str)
        .replace("${SRCROOT}", &dir_str);
    let p = PathBuf::from(&expanded);
    if p.is_absolute() {
        p
    } else {
        xcode_dir.join(p)
    }
}

fn plugin_kind_for_binary_path(path: &Path) -> Option<IosPluginKind> {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())?;
    match ext.as_str() {
        "a" => Some(IosPluginKind::StaticLib),
        "dylib" => Some(IosPluginKind::DynamicLib),
        "framework" => Some(IosPluginKind::Framework),
        "xcframework" => Some(IosPluginKind::XcFramework),
        _ => None,
    }
}

enum ForceLoadAction {
    Keep,
    Rewrite(String),
    PruneMissing,
    PruneDeviceOnly(PathBuf, IosPluginKind),
}

fn remap_force_load_to_plugins_path(
    xcode_dir: &Path,
    raw_trimmed: &str,
    resolved: &Path,
) -> Option<(String, PathBuf)> {
    let rel = resolved.strip_prefix(xcode_dir).ok()?;
    let after_libs = rel.strip_prefix("Libraries").ok()?;
    if after_libs.starts_with("Plugins") {
        return None;
    }
    let candidate = xcode_dir.join("Libraries/Plugins").join(after_libs);
    if !candidate.exists() {
        return None;
    }
    let xcode_dir_prefix = format!(
        "{}/Libraries/",
        xcode_dir.to_string_lossy().trim_end_matches('/')
    );
    let known_prefixes = [
        "Libraries/",
        "$(PROJECT_DIR)/Libraries/",
        "${PROJECT_DIR}/Libraries/",
        "$(SRCROOT)/Libraries/",
        "${SRCROOT}/Libraries/",
        xcode_dir_prefix.as_str(),
    ];
    let rewritten = known_prefixes.iter().find_map(|prefix| {
        raw_trimmed
            .strip_prefix(prefix)
            .map(|rest| format!("{prefix}Plugins/{rest}"))
    })?;
    Some((rewritten, candidate))
}

fn format_force_load_path_arg(rewritten: &str, was_inner_quoted: bool) -> String {
    if was_inner_quoted || rewritten.chars().any(char::is_whitespace) {
        format!("\"{rewritten}\"")
    } else {
        rewritten.to_string()
    }
}

fn evaluate_force_load_entry(xcode_dir: &Path, raw_path: &str, sdk: IosSdk) -> ForceLoadAction {
    let unescaped = unescape_pbx_string(raw_path.trim());
    let raw_inner = unescaped.trim();
    let was_inner_quoted =
        raw_inner.len() >= 2 && raw_inner.starts_with('"') && raw_inner.ends_with('"');
    let trimmed = if was_inner_quoted {
        &raw_inner[1..raw_inner.len() - 1]
    } else {
        raw_inner
    };
    if trimmed.is_empty() {
        return ForceLoadAction::Keep;
    }
    // Never prune Unbound's own managed bootstrap or core static libraries.
    if trimmed.contains("libunbound_") {
        return ForceLoadAction::Keep;
    }
    let dir_str = xcode_dir.to_string_lossy();
    let expanded = trimmed
        .replace("$(PROJECT_DIR)", &dir_str)
        .replace("${PROJECT_DIR}", &dir_str)
        .replace("$(SRCROOT)", &dir_str)
        .replace("${SRCROOT}", &dir_str);
    // Preserve flags using unexpanded Xcode build settings such as $(PODS_ROOT),
    // $(BUILT_PRODUCTS_DIR), $(CONFIGURATION_BUILD_DIR), $(SDKROOT), etc.
    if expanded.contains("$(") || expanded.contains("${") {
        return ForceLoadAction::Keep;
    }
    let resolved = {
        let p = PathBuf::from(&expanded);
        if p.is_absolute() {
            p
        } else {
            xcode_dir.join(p)
        }
    };
    // CocoaPods has not populated Pods/ yet when sanitize_postprocess_pbxproj runs.
    if resolved
        .strip_prefix(xcode_dir)
        .ok()
        .and_then(|rel| rel.components().next())
        .is_some_and(|c| c.as_os_str() == "Pods")
    {
        return ForceLoadAction::Keep;
    }
    let (effective_path, rewritten_token) = if resolved.exists() {
        (resolved, None)
    } else if let Some((rewritten, candidate)) =
        remap_force_load_to_plugins_path(xcode_dir, trimmed, &resolved)
    {
        (
            candidate,
            Some(format_force_load_path_arg(&rewritten, was_inner_quoted)),
        )
    } else {
        return ForceLoadAction::PruneMissing;
    };
    if sdk == IosSdk::Simulator
        && let Some(kind) = plugin_kind_for_binary_path(&effective_path)
        && !binary_supports_ios_simulator_arm64(&effective_path, kind)
    {
        return ForceLoadAction::PruneDeviceOnly(effective_path, kind);
    }
    if let Some(rewritten) = rewritten_token {
        return ForceLoadAction::Rewrite(rewritten);
    }
    ForceLoadAction::Keep
}

/// Iterates top-level `<GUID> [/* comment */] = { ... };` object blocks in a `project.pbxproj`,
/// yielding `(guid, full_block_text)` regardless of whether the object is formatted on one line
/// (Xcode / CocoaPods) or across multiple lines (`PBXProject.WriteToFile`).
fn for_each_pbx_object(raw: &str, mut f: impl FnMut(&str, &str)) {
    let mut current_guid: Option<String> = None;
    let mut current_block = String::new();
    let mut depth: i32 = 0;

    for line in raw.lines() {
        let trimmed = line.trim();
        if current_guid.is_none() {
            if let Some(eq_pos) = trimmed.find(" = {") {
                let lhs = trimmed[..eq_pos].trim();
                let guid = lhs.split_whitespace().next().unwrap_or("");
                if guid.len() == 24 && guid.bytes().all(|b| b.is_ascii_hexdigit()) {
                    let rest = &trimmed[eq_pos + 3..];
                    if rest.ends_with("};") {
                        f(guid, rest);
                        continue;
                    }
                    current_guid = Some(guid.to_string());
                    current_block.clear();
                    current_block.push_str(rest);
                    current_block.push('\n');
                    depth = 1;
                }
            }
            continue;
        }

        current_block.push_str(trimmed);
        current_block.push('\n');
        for ch in trimmed.chars() {
            match ch {
                '{' => depth += 1,
                '}' => depth -= 1,
                _ => {}
            }
        }
        if depth <= 0
            && let Some(guid) = current_guid.take()
        {
            f(&guid, &current_block);
            current_block.clear();
            depth = 0;
        }
    }
}

/// Relocates any `.modulemap` files placed by iOS postprocess scripts under Unity's
/// `Libraries/<subpath>/` layout into Unbound's staged `Libraries/Plugins/<subpath>/`
/// directory whenever that sibling directory exists, returning `(old_rel_dir, new_rel_dir)` pairs
/// so `project.pbxproj` (`SWIFT_INCLUDE_PATHS` and `PBXFileReference` paths) stay aligned.
fn relocate_postprocess_modulemaps(xcode_dir: &Path) -> Result<Vec<(String, String)>> {
    let libs_dir = xcode_dir.join("Libraries");
    if !libs_dir.is_dir() {
        return Ok(Vec::new());
    }
    let mut remaps: Vec<(String, String)> = Vec::new();
    let mut stack = vec![libs_dir.clone()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                if path == libs_dir.join("Plugins") {
                    continue;
                }
                stack.push(path);
                continue;
            }
            let is_modulemap = path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("modulemap"));
            if !is_modulemap {
                continue;
            }
            let Some(parent) = path.parent() else {
                continue;
            };
            let Ok(rel_dir) = parent.strip_prefix(&libs_dir) else {
                continue;
            };
            if rel_dir.as_os_str().is_empty() {
                continue;
            }
            let target_dir = libs_dir.join("Plugins").join(rel_dir);
            if !target_dir.is_dir() {
                continue;
            }
            let Some(file_name) = path.file_name() else {
                continue;
            };
            let target_file = target_dir.join(file_name);
            fs::copy(&path, &target_file)?;
            let _ = fs::remove_file(&path);
            let rel_posix = rel_dir.to_string_lossy().replace('\\', "/");
            let old_rel = format!("Libraries/{rel_posix}");
            let new_rel = format!("Libraries/Plugins/{rel_posix}");
            println!("Relocated postprocess module map: {old_rel} -> {new_rel}");
            if !remaps.iter().any(|(o, _)| o == &old_rel) {
                remaps.push((old_rel, new_rel));
            }
        }
    }
    Ok(remaps)
}

/// Scans `Libraries/**/*.modulemap` for `header "<name>"` declarations whose headers exist
/// alongside the module map and adds guarded `#import` fallbacks to
/// `Classes/UnityFramework/UnityFramework-Swift.h` when `!__has_feature(objc_modules)` (ObjC++),
/// since Swift's generated Objective-C interface header emits `@import <Module>;` only under
/// `objc_modules`.
fn forward_plugin_modulemap_headers_to_swift_bridge(xcode_dir: &Path) -> Result<()> {
    let libs_dir = xcode_dir.join("Libraries");
    let swift_bridge = xcode_dir.join("Classes/UnityFramework/UnityFramework-Swift.h");
    if !libs_dir.is_dir() || !swift_bridge.is_file() {
        return Ok(());
    }
    let mut headers: BTreeSet<String> = BTreeSet::new();
    let mut stack = vec![libs_dir];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                stack.push(path);
                continue;
            }
            let is_modulemap = path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("modulemap"));
            if !is_modulemap {
                continue;
            }
            let Ok(content) = fs::read_to_string(&path) else {
                continue;
            };
            let parent = path.parent().unwrap_or(xcode_dir);
            for line in content.lines() {
                let trimmed = line.trim();
                let Some(rest) = trimmed.strip_prefix("header ") else {
                    continue;
                };
                let rest = rest.trim();
                let Some(inner) = rest.strip_prefix('"').and_then(|s| s.strip_suffix('"')) else {
                    continue;
                };
                if inner.is_empty()
                    || inner.starts_with('/')
                    || inner.contains("..")
                    || inner.contains('"')
                {
                    continue;
                }
                if parent.join(inner).is_file() {
                    headers.insert(inner.to_string());
                }
            }
        }
    }
    if headers.is_empty() {
        return Ok(());
    }
    let existing = fs::read_to_string(&swift_bridge)?;
    const MARKER: &str = "// Unbound: ObjC++ plugin modulemap header fallbacks";
    if existing.contains(MARKER) {
        return Ok(());
    }
    let anchor = "#if __has_include(<UnityFramework-Swift.h>)";
    if !existing.contains(anchor) {
        return Ok(());
    }
    let mut block = String::from(MARKER);
    block.push_str("\n#if !__has_feature(objc_modules)\n");
    for hdr in &headers {
        block.push_str(&format!(
            "#if __has_include(\"{hdr}\")\n#import \"{hdr}\"\n#endif\n"
        ));
    }
    block.push_str("#endif\n");
    block.push_str(anchor);
    let updated = existing.replacen(anchor, &block, 1);
    fs::write(&swift_bridge, updated)?;
    Ok(())
}

/// Sanitizes a postprocessed `Unity-iPhone.xcodeproj/project.pbxproj`:
/// 1. Relocates postprocessor `.modulemap` files from `Libraries/<subpath>` into Unbound's
///    staged `Libraries/Plugins/<subpath>` directory when present, updates `project.pbxproj`
///    references, and forwards module-map headers into `UnityFramework-Swift.h` for ObjC++.
/// 2. Prunes bogus `System/Library/Frameworks/UnityFramework.framework` references in
///    single-target `Unity-iPhone` projects (where no separate `UnityFramework` target exists)
///    and prunes `.modulemap` entries from `PBXResourcesBuildPhase`.
/// 3. Remaps postprocessor `-force_load` entries pointing at Unity's `Libraries/<subpath>` layout
///    to Unbound's staged `Libraries/Plugins/<subpath>` layout when present, and prunes missing
///    (or on Simulator, device-only) `-force_load` entries in `OTHER_LDFLAGS`.
/// 4. On Apple Silicon iOS Simulator (`iphonesimulator`, `arm64`), unlinks postprocessor-added
///    device-only `.framework`/`.a`/`.dylib`/`.xcframework` entries from `PBXFrameworksBuildPhase`
///    and `PBXCopyFilesBuildPhase` while preserving `PBXFileReference` and `FRAMEWORK_SEARCH_PATHS`
///    so plugin `.m`/`.mm` headers still compile.
///
/// Returns the resolved binary file paths of all unlinked device-only postprocess items (empty on
/// `IosSdk::Device`) so weak Simulator stubs can be generated for their exported entries if needed.
/// Replaces occurrences of `old_rel` with `new_rel` in a `project.pbxproj` string only at
/// path/token boundaries so a prefix like `Libraries/Foo` never corrupts `Libraries/FooBar/...`.
fn replace_pbx_path_prefix(raw: &mut String, old_rel: &str, new_rel: &str) -> bool {
    if old_rel.is_empty() || old_rel == new_rel || !raw.contains(old_rel) {
        return false;
    }
    let is_path_ident = |b: u8| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'.' | b'-' | b'/');
    let is_end_boundary = |b: u8| {
        matches!(
            b,
            b'/' | b'"' | b'\'' | b';' | b',' | b')' | b'}' | b' ' | b'\t' | b'\r' | b'\n'
        )
    };
    let bytes = raw.as_bytes();
    let needle = old_rel.as_bytes();
    let mut out = String::with_capacity(raw.len());
    let mut cursor = 0usize;
    let mut replaced = false;
    while let Some(rel_idx) = raw[cursor..].find(old_rel) {
        let start = cursor + rel_idx;
        let end = start + needle.len();
        let ok_before = start == 0 || !is_path_ident(bytes[start - 1]);
        let ok_after = end == bytes.len() || is_end_boundary(bytes[end]);
        if ok_before && ok_after {
            out.push_str(&raw[cursor..start]);
            out.push_str(new_rel);
            cursor = end;
            replaced = true;
        } else {
            out.push_str(&raw[cursor..end]);
            cursor = end;
        }
    }
    if replaced {
        out.push_str(&raw[cursor..]);
        *raw = out;
    }
    replaced
}

fn sanitize_postprocess_pbxproj(xcode_dir: &Path, sdk: IosSdk) -> Result<Vec<PathBuf>> {
    let pbxproj_path = xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj");
    let Ok(mut raw) = fs::read_to_string(&pbxproj_path) else {
        return Ok(Vec::new());
    };
    let mut changed = false;

    let mut modulemap_remaps = relocate_postprocess_modulemaps(xcode_dir)?;
    modulemap_remaps.sort_by(|a, b| b.0.len().cmp(&a.0.len()).then_with(|| a.0.cmp(&b.0)));
    for (old_rel, new_rel) in &modulemap_remaps {
        if replace_pbx_path_prefix(&mut raw, old_rel, new_rel) {
            changed = true;
        }
    }
    forward_plugin_modulemap_headers_to_swift_bridge(xcode_dir)?;

    let mut has_unity_framework_target = false;
    for_each_pbx_object(&raw, |_guid, block| {
        if block.contains("isa = PBXNativeTarget;")
            && extract_pbx_prop(block, "name") == Some("UnityFramework")
        {
            has_unity_framework_target = true;
        }
    });

    // 1. Identify PBXFileReference GUIDs to prune:
    //    - On single-target Unity-iPhone projects, bogus SDKROOT UnityFramework.framework refs
    //    - Any .modulemap file refs accidentally added to PBXResourcesBuildPhase
    //    - On Simulator, local device-only binaries inside xcode_dir.
    let mut pruned_fw_file_refs: BTreeSet<String> = BTreeSet::new();
    let mut modulemap_file_refs: BTreeSet<String> = BTreeSet::new();
    let mut skipped_binaries: Vec<PathBuf> = Vec::new();
    let mut pruned_fw_build_files: BTreeSet<String> = BTreeSet::new();
    let mut modulemap_res_build_files: BTreeSet<String> = BTreeSet::new();

    for_each_pbx_object(&raw, |guid, block| {
        if !block.contains("isa = PBXFileReference;") {
            return;
        }
        let Some(rel_path) = extract_pbx_prop(block, "path") else {
            return;
        };
        let source_tree = extract_pbx_prop(block, "sourceTree").unwrap_or("<group>");
        if !has_unity_framework_target
            && source_tree == "SDKROOT"
            && (rel_path == "System/Library/Frameworks/UnityFramework.framework"
                || extract_pbx_prop(block, "name") == Some("UnityFramework.framework"))
        {
            println!(
                "Pruning bogus SDKROOT UnityFramework.framework link entry in single-target Unity-iPhone project"
            );
            pruned_fw_file_refs.insert(guid.to_string());
            return;
        }
        if rel_path.to_ascii_lowercase().ends_with(".modulemap") {
            modulemap_file_refs.insert(guid.to_string());
        }
        if sdk != IosSdk::Simulator {
            return;
        }
        if matches!(
            source_tree,
            "SDKROOT" | "BUILT_PRODUCTS_DIR" | "DEVELOPER_DIR"
        ) {
            return;
        }
        if rel_path.starts_with("Pods/")
            || rel_path.starts_with("System/")
            || rel_path.starts_with("usr/")
            || rel_path.contains("libunbound_")
        {
            return;
        }
        let full_path = expand_xcode_path(xcode_dir, rel_path);
        let Some(kind) = plugin_kind_for_binary_path(&full_path) else {
            return;
        };
        if !full_path.exists() {
            return;
        }
        if !binary_supports_ios_simulator_arm64(&full_path, kind) {
            println!(
                "Skipping postprocess device-only iOS binary '{}' for iphonesimulator (arm64): no iOS Simulator arm64 slice",
                rel_path
            );
            pruned_fw_file_refs.insert(guid.to_string());
            push_skipped_sim_binary_paths(&full_path, kind, &mut skipped_binaries);
        }
    });

    // 2. Map those PBXFileReference GUIDs to PBXBuildFile GUIDs.
    if !pruned_fw_file_refs.is_empty() || !modulemap_file_refs.is_empty() {
        for_each_pbx_object(&raw, |bf_guid, block| {
            if !block.contains("isa = PBXBuildFile;") {
                return;
            }
            if let Some(fref_raw) = extract_pbx_prop(block, "fileRef") {
                let fref_guid = fref_raw.split_whitespace().next().unwrap_or(fref_raw);
                if pruned_fw_file_refs.contains(fref_guid) {
                    pruned_fw_build_files.insert(bf_guid.to_string());
                }
                if modulemap_file_refs.contains(fref_guid) {
                    modulemap_res_build_files.insert(bf_guid.to_string());
                }
            }
        });
    }

    // 3. Rewrite project.pbxproj: prune device-only / bogus UnityFramework PBXBuildFile entries
    //    from Frameworks and CopyFiles phases, prune .modulemap from Resources phase, and
    //    remap/prune `-force_load` flags from OTHER_LDFLAGS.
    let lines: Vec<&str> = raw.lines().collect();
    let mut out_lines: Vec<String> = Vec::with_capacity(lines.len());
    let mut in_other_ldflags = false;
    let mut in_prunable_phase = false;
    let mut in_resources_phase = false;
    let mut in_phase_files = false;
    let mut i = 0usize;
    while i < lines.len() {
        let line = lines[i];
        let trimmed = line.trim();

        if trimmed.contains("isa = PBXFrameworksBuildPhase;")
            || trimmed.contains("isa = PBXCopyFilesBuildPhase;")
        {
            in_prunable_phase = true;
            in_resources_phase = false;
            in_phase_files = false;
        } else if trimmed.contains("isa = PBXResourcesBuildPhase;") {
            in_prunable_phase = false;
            in_resources_phase = true;
            in_phase_files = false;
        } else if in_prunable_phase || in_resources_phase {
            if trimmed == "files = (" {
                in_phase_files = true;
            } else if in_phase_files && trimmed == ");" {
                in_phase_files = false;
            } else if trimmed == "};" {
                in_prunable_phase = false;
                in_resources_phase = false;
                in_phase_files = false;
            } else if in_phase_files {
                if let Some(entry_tok) = trimmed.split_whitespace().next() {
                    let entry_guid = entry_tok.trim_end_matches(',');
                    if (in_prunable_phase && pruned_fw_build_files.contains(entry_guid))
                        || (in_resources_phase && modulemap_res_build_files.contains(entry_guid))
                    {
                        changed = true;
                        i += 1;
                        continue;
                    }
                }
            }
        }

        if trimmed == "OTHER_LDFLAGS = (" {
            in_other_ldflags = true;
            out_lines.push(line.to_string());
            i += 1;
            continue;
        }
        if in_other_ldflags {
            if trimmed == ");" {
                in_other_ldflags = false;
                out_lines.push(line.to_string());
                i += 1;
                continue;
            }
            let indent = &line[..line.len() - line.trim_start().len()];
            let trailing_comma = if trimmed.ends_with(',') { "," } else { "" };
            let tok = unquote_pbx_token(trimmed);
            if let Some(rest) = tok.strip_prefix("-force_load ") {
                match evaluate_force_load_entry(xcode_dir, rest, sdk) {
                    ForceLoadAction::Keep => {}
                    ForceLoadAction::Rewrite(rewritten) => {
                        println!(
                            "Remapped postprocess linker flag: -force_load {} -> {}",
                            rest.trim(),
                            rewritten
                        );
                        out_lines.push(format!(
                            "{indent}{}{trailing_comma}",
                            pbx_quote(&format!("-force_load {rewritten}"))
                        ));
                        changed = true;
                        i += 1;
                        continue;
                    }
                    ForceLoadAction::PruneMissing => {
                        println!(
                            "Removed missing postprocess linker flag: -force_load {}",
                            rest.trim()
                        );
                        changed = true;
                        i += 1;
                        continue;
                    }
                    ForceLoadAction::PruneDeviceOnly(resolved, kind) => {
                        println!(
                            "Removed device-only Simulator linker flag: -force_load {}",
                            rest.trim()
                        );
                        push_skipped_sim_binary_paths(&resolved, kind, &mut skipped_binaries);
                        changed = true;
                        i += 1;
                        continue;
                    }
                }
            }
            if let Some(rest) = tok.strip_prefix("-Wl,-force_load,") {
                match evaluate_force_load_entry(xcode_dir, rest, sdk) {
                    ForceLoadAction::Keep => {}
                    ForceLoadAction::Rewrite(rewritten) => {
                        println!(
                            "Remapped postprocess linker flag: -Wl,-force_load,{} -> {}",
                            rest.trim(),
                            rewritten
                        );
                        out_lines.push(format!(
                            "{indent}{}{trailing_comma}",
                            pbx_quote(&format!("-Wl,-force_load,{rewritten}"))
                        ));
                        changed = true;
                        i += 1;
                        continue;
                    }
                    ForceLoadAction::PruneMissing => {
                        println!(
                            "Removed missing postprocess linker flag: -Wl,-force_load,{}",
                            rest.trim()
                        );
                        changed = true;
                        i += 1;
                        continue;
                    }
                    ForceLoadAction::PruneDeviceOnly(resolved, kind) => {
                        println!(
                            "Removed device-only Simulator linker flag: -Wl,-force_load,{}",
                            rest.trim()
                        );
                        push_skipped_sim_binary_paths(&resolved, kind, &mut skipped_binaries);
                        changed = true;
                        i += 1;
                        continue;
                    }
                }
            }
            if tok == "-force_load" && i + 1 < lines.len() {
                let next_line = lines[i + 1];
                let next_trimmed = next_line.trim();
                if next_trimmed != ");" {
                    let next_indent = &next_line[..next_line.len() - next_line.trim_start().len()];
                    let next_comma = if next_trimmed.ends_with(',') { "," } else { "" };
                    let next_tok = unquote_pbx_token(next_trimmed);
                    match evaluate_force_load_entry(xcode_dir, next_tok, sdk) {
                        ForceLoadAction::Keep => {}
                        ForceLoadAction::Rewrite(rewritten) => {
                            println!(
                                "Remapped postprocess linker flag: -force_load {} -> {}",
                                next_tok.trim(),
                                rewritten
                            );
                            out_lines.push(line.to_string());
                            out_lines.push(format!(
                                "{next_indent}{}{next_comma}",
                                pbx_quote(&rewritten)
                            ));
                            changed = true;
                            i += 2;
                            continue;
                        }
                        ForceLoadAction::PruneMissing => {
                            println!(
                                "Removed missing postprocess linker flag: -force_load {}",
                                next_tok.trim()
                            );
                            changed = true;
                            i += 2;
                            continue;
                        }
                        ForceLoadAction::PruneDeviceOnly(resolved, kind) => {
                            println!(
                                "Removed device-only Simulator linker flag: -force_load {}",
                                next_tok.trim()
                            );
                            push_skipped_sim_binary_paths(&resolved, kind, &mut skipped_binaries);
                            changed = true;
                            i += 2;
                            continue;
                        }
                    }
                }
            }
        }

        out_lines.push(line.to_string());
        i += 1;
    }

    if changed {
        let mut updated = out_lines.join("\n");
        if raw.ends_with('\n') {
            updated.push('\n');
        }
        fs::write(&pbxproj_path, updated)?;
    }

    Ok(skipped_binaries)
}

#[cfg(test)]
fn sanitize_pbxproj_for_ios_simulator(xcode_dir: &Path) -> Result<Vec<PathBuf>> {
    sanitize_postprocess_pbxproj(xcode_dir, IosSdk::Simulator)
}

/// Returns `true` when any `OTHER_LDFLAGS` entry in `project.pbxproj` enables `-all_load`.
fn pbxproj_has_all_load(raw: &str) -> bool {
    let mut in_other_ldflags = false;
    for line in raw.lines() {
        let trimmed = line.trim();
        if trimmed == "OTHER_LDFLAGS = (" {
            in_other_ldflags = true;
            continue;
        }
        if in_other_ldflags {
            if trimmed == ");" {
                in_other_ldflags = false;
                continue;
            }
            let tok = unquote_pbx_token(trimmed);
            if tok
                .split_whitespace()
                .any(|t| t == "-all_load" || t == "-Wl,-all_load")
            {
                return true;
            }
        } else if let Some(rest) = trimmed.strip_prefix("OTHER_LDFLAGS = ") {
            let val = unquote_pbx_token(rest.trim_end_matches(';'));
            if val
                .split_whitespace()
                .any(|t| t == "-all_load" || t == "-Wl,-all_load")
            {
                return true;
            }
        }
    }
    false
}

/// Deduplicates overlapping object members inside staged plugin static archives (`Libraries/Plugins/**/*.a`)
/// when a postprocessor adds `-all_load` to `OTHER_LDFLAGS` (single-target Xcode projects apply
/// `-all_load` to every linked static archive, which otherwise fails on upstream archives containing
/// duplicate `.o` members).
fn deduplicate_staged_plugin_archives_for_all_load(xcode_dir: &Path) -> Result<usize> {
    let plugins_dir = xcode_dir.join("Libraries/Plugins");
    if !plugins_dir.is_dir() {
        return Ok(0);
    }
    let mut total_removed = 0usize;
    for entry in WalkDir::new(&plugins_dir)
        .follow_links(false)
        .into_iter()
        .filter_map(|e| e.ok())
    {
        let path = entry.path();
        if !path.is_file() {
            continue;
        }
        let is_static_lib = path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("a"));
        if !is_static_lib {
            continue;
        }
        let removed = deduplicate_archive_members(path)?;
        if removed > 0 {
            println!(
                "Deduplicated {removed} overlapping object member(s) in {} (-all_load safe)",
                path.strip_prefix(xcode_dir).unwrap_or(path).display()
            );
            total_removed += removed;
        }
    }
    Ok(total_removed)
}

fn filter_stubbable_c_export(raw_name: &str) -> Option<&str> {
    let c_name = raw_name.trim().strip_prefix('_')?;
    if !c_name.is_empty()
        && !c_name.starts_with("_Z")
        && !c_name.starts_with("OBJC_")
        && c_name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_')
    {
        Some(c_name)
    } else {
        None
    }
}

fn undefined_c_exports_in_managed_lib(managed_lib: &Path) -> Result<BTreeSet<String>> {
    let mut needed = BTreeSet::new();
    if !managed_lib.is_file() {
        return Ok(needed);
    }
    let undef_out = Command::new("nm").args(["-u"]).arg(managed_lib).output()?;
    if !undef_out.status.success() {
        return Ok(needed);
    }
    for line in String::from_utf8_lossy(&undef_out.stdout).lines() {
        if let Some(c_name) = filter_stubbable_c_export(line) {
            needed.insert(c_name.to_string());
        }
    }
    Ok(needed)
}

fn write_sim_skipped_stubs_c(
    xcode_dir: &Path,
    stub_syms: &BTreeSet<String>,
) -> Result<StagedPlugin> {
    let plugins_dir = xcode_dir.join("Libraries/Plugins");
    fs::create_dir_all(&plugins_dir)?;
    let stub_path = xcode_dir.join(SIM_SKIPPED_STUBS_REL_PATH);
    let mut src = String::from(
        "// Auto-generated weak Simulator stubs for device-only .a plugins without arm64-simulator slices.\n\
         #include <stdint.h>\n\
         #include <string.h>\n\n",
    );
    if stub_syms.is_empty() {
        src.push_str(
            "// Populated when building for iphonesimulator if managed code references skipped archives.\n\
             int unbound_sim_skipped_stubs_anchor(void) { return 0; }\n",
        );
    } else {
        src.push_str("static uintptr_t s_unbound_sim_stub_sentinel[16] = {0};\n\n");
        for sym in stub_syms {
            // SWIG / C P/Invoke string getters are marshaled as heap-allocated C strings (freed by
            // the .NET marshaler via CoTaskMemFree/free), so returning `strdup(...)` avoids both
            // ArgumentNullException on dictionary keys and invalid free() on string literals.
            let body = if sym.ends_with("_DefaultName_get") || sym.ends_with("_NameInternal_get") {
                "return (intptr_t)strdup(\"[DEFAULT]\");"
            } else if sym.ends_with("_error_message")
                || sym.ends_with("_version_string")
                || sym.ends_with("_kEventPurchase_get")
            {
                "return (intptr_t)strdup(\"\");"
            } else if sym.contains("_CreateInternal")
                || sym.contains("_GetInstanceInternal")
                || sym.contains("_GetInstallationsInternal")
            {
                "return (intptr_t)&s_unbound_sim_stub_sentinel;"
            } else {
                "return 0;"
            };
            src.push_str(&format!(
                "__attribute__((weak)) intptr_t {sym}(void) {{ {body} }}\n"
            ));
        }
    }
    fs::write(&stub_path, src)?;
    Ok(StagedPlugin {
        xcode_rel_path: SIM_SKIPPED_STUBS_REL_PATH.to_string(),
        name: "UnboundSimSkippedStubs.c".to_string(),
        kind: IosPluginKind::CSource,
        embed: false,
        compile_flags: None,
        framework_dependencies: Vec::new(),
    })
}

/// On Apple Silicon Simulator (`iphonesimulator`, `arm64`), generates weak C no-op stubs solely
/// for `[DllImport("__Internal")]` extern C entry points referenced by `libunbound_managed.a`
/// that were defined in legacy device-only `.a` archives skipped during scanning. Never called
/// for `--device` builds.
fn generate_sim_skipped_archive_stubs(
    xcode_dir: &Path,
    managed_lib: &Path,
    skipped_archives: &[PathBuf],
) -> Result<Option<StagedPlugin>> {
    if skipped_archives.is_empty() || !managed_lib.is_file() {
        return Ok(None);
    }
    let needed = undefined_c_exports_in_managed_lib(managed_lib)?;
    if needed.is_empty() {
        return Ok(None);
    }

    let mut defined_in_skipped = BTreeSet::new();
    for archive in skipped_archives {
        extract_defined_c_exports_from_archive(archive, &mut defined_in_skipped);
    }
    let stub_syms: BTreeSet<String> = defined_in_skipped.intersection(&needed).cloned().collect();
    if stub_syms.is_empty() {
        return Ok(None);
    }

    let staged = write_sim_skipped_stubs_c(xcode_dir, &stub_syms)?;
    println!(
        "Generated {} weak Simulator stub(s) for {} skipped device-only .a plugin(s)",
        stub_syms.len(),
        skipped_archives.len()
    );
    Ok(Some(staged))
}

/// For portable `--export-xcode --simulator` exports, extracts the defined C entry points from all
/// pruned device-only `.a` archives into `UnboundManaged/sim-skipped-exports.txt` and registers
/// `Libraries/Plugins/UnboundSimSkippedStubs.c` in the Xcode project so `--build-exported-libs`
/// can populate the exact weak stubs once `libunbound_managed.a` is built on macOS.
fn stage_sim_skipped_stubs_for_export(
    xcode_dir: &Path,
    skipped_archives: &[PathBuf],
) -> Result<Option<StagedPlugin>> {
    if skipped_archives.is_empty() {
        return Ok(None);
    }
    let mut candidate_exports = BTreeSet::new();
    for archive in skipped_archives {
        extract_defined_c_exports_from_archive(archive, &mut candidate_exports);
    }
    if candidate_exports.is_empty() {
        return Ok(None);
    }
    let exports_path = xcode_dir.join(SIM_SKIPPED_EXPORTS_REL_PATH);
    if let Some(parent) = exports_path.parent() {
        fs::create_dir_all(parent)?;
    }
    let mut text = String::new();
    for name in &candidate_exports {
        text.push_str(name);
        text.push('\n');
    }
    fs::write(&exports_path, text)?;
    let staged = write_sim_skipped_stubs_c(xcode_dir, &BTreeSet::new())?;
    println!(
        "Recorded {} candidate export(s) from {} skipped device-only .a plugin(s) for Simulator weak stubs",
        candidate_exports.len(),
        skipped_archives.len()
    );
    Ok(Some(staged))
}

fn materialize_sim_skipped_stubs_from_needed(
    xcode_dir: &Path,
    needed: &BTreeSet<String>,
) -> Result<usize> {
    let exports_path = xcode_dir.join(SIM_SKIPPED_EXPORTS_REL_PATH);
    if !exports_path.is_file() {
        return Ok(0);
    }
    let text = fs::read_to_string(&exports_path)?;
    let stub_syms: BTreeSet<String> = text
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty() && needed.contains(*s))
        .map(str::to_string)
        .collect();
    write_sim_skipped_stubs_c(xcode_dir, &stub_syms)?;
    Ok(stub_syms.len())
}

fn materialize_sim_skipped_stubs_for_export(xcode_dir: &Path, managed_lib: &Path) -> Result<()> {
    let exports_path = xcode_dir.join(SIM_SKIPPED_EXPORTS_REL_PATH);
    if !exports_path.is_file() {
        return Ok(());
    }
    let needed = undefined_c_exports_in_managed_lib(managed_lib)?;
    let count = materialize_sim_skipped_stubs_from_needed(xcode_dir, &needed)?;
    if count > 0 {
        println!(
            "Generated {count} weak Simulator stub(s) in {SIM_SKIPPED_STUBS_REL_PATH} for exported Xcode project"
        );
    }
    Ok(())
}

/// Pure-Rust Mach-O header inspection for `MH_DYLIB` (`filetype == 6`) across thin 32/64-bit and
/// universal (fat) Mach-O binaries, working identically on Linux, Windows, and macOS without `file`.
fn is_macho_dylib(path: &Path) -> bool {
    use std::io::{Read, Seek, SeekFrom};

    const MH_DYLIB: u32 = 6;

    fn check_thin(file: &mut fs::File, offset: u64) -> bool {
        if file.seek(SeekFrom::Start(offset)).is_err() {
            return false;
        }
        let mut hdr = [0u8; 16];
        if file.read_exact(&mut hdr).is_err() {
            return false;
        }
        let magic_be = u32::from_be_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]);
        let filetype = match magic_be {
            MACHO_MH_MAGIC | MACHO_MH_MAGIC_64 => {
                u32::from_be_bytes([hdr[12], hdr[13], hdr[14], hdr[15]])
            }
            MACHO_MH_CIGAM | MACHO_MH_CIGAM_64 => {
                u32::from_le_bytes([hdr[12], hdr[13], hdr[14], hdr[15]])
            }
            _ => return false,
        };
        filetype == MH_DYLIB
    }

    let Ok(mut file) = fs::File::open(path) else {
        return false;
    };
    let mut head = [0u8; 8];
    if file.read_exact(&mut head).is_err() {
        return false;
    }
    let magic_be = u32::from_be_bytes([head[0], head[1], head[2], head[3]]);
    match magic_be {
        MACHO_MH_MAGIC | MACHO_MH_MAGIC_64 | MACHO_MH_CIGAM | MACHO_MH_CIGAM_64 => {
            check_thin(&mut file, 0)
        }
        MACHO_FAT_MAGIC => {
            let nfat = u32::from_be_bytes([head[4], head[5], head[6], head[7]]).min(32);
            for i in 0..nfat {
                let entry_off = 8u64 + u64::from(i) * 20;
                if file.seek(SeekFrom::Start(entry_off)).is_err() {
                    break;
                }
                let mut arch = [0u8; 20];
                if file.read_exact(&mut arch).is_err() {
                    break;
                }
                let slice_off = u32::from_be_bytes([arch[8], arch[9], arch[10], arch[11]]) as u64;
                if check_thin(&mut file, slice_off) {
                    return true;
                }
            }
            false
        }
        MACHO_FAT_MAGIC_64 => {
            let nfat = u32::from_be_bytes([head[4], head[5], head[6], head[7]]).min(32);
            for i in 0..nfat {
                let entry_off = 8u64 + u64::from(i) * 32;
                if file.seek(SeekFrom::Start(entry_off)).is_err() {
                    break;
                }
                let mut arch = [0u8; 32];
                if file.read_exact(&mut arch).is_err() {
                    break;
                }
                let slice_off = u64::from_be_bytes([
                    arch[8], arch[9], arch[10], arch[11], arch[12], arch[13], arch[14], arch[15],
                ]);
                if check_thin(&mut file, slice_off) {
                    return true;
                }
            }
            false
        }
        _ => false,
    }
}

/// Returns `true` if an `.xcframework` contains a dynamically linked `.framework` binary
/// (which iOS requires to be copied into `App.app/Frameworks/` at runtime).
fn xcframework_is_dynamic(xcframework_dir: &Path) -> bool {
    for entry in WalkDir::new(xcframework_dir)
        .max_depth(3)
        .into_iter()
        .filter_map(|e| e.ok())
    {
        if entry.file_type().is_dir()
            && entry
                .path()
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("framework"))
            && let Some(stem) = entry.path().file_stem().and_then(|s| s.to_str())
        {
            let bin = entry.path().join(stem);
            if bin.is_file() && is_macho_dylib(&bin) {
                return true;
            }
        }
    }
    false
}

const MACHO_MH_MAGIC: u32 = 0xfeed_face;
const MACHO_MH_CIGAM: u32 = 0xcefa_edfe;
const MACHO_MH_MAGIC_64: u32 = 0xfeed_facf;
const MACHO_MH_CIGAM_64: u32 = 0xcffa_edfe;
const MACHO_FAT_MAGIC: u32 = 0xcafe_babe;
const MACHO_FAT_MAGIC_64: u32 = 0xcafe_babf;
const MACHO_CPU_TYPE_ARM64: u32 = 0x0100_000c;
const MACHO_LC_SEGMENT: u32 = 0x0000_0001;
const MACHO_LC_SYMTAB: u32 = 0x0000_0002;
const MACHO_LC_SEGMENT_64: u32 = 0x0000_0019;
const MACHO_LC_VERSION_MIN_IPHONEOS: u32 = 0x0000_0025;
const MACHO_LC_SOURCE_VERSION: u32 = 0x0000_002a;
const MACHO_LC_BUILD_VERSION: u32 = 0x0000_0032;
const MACHO_PLATFORM_IOS: u32 = 2;
const MACHO_PLATFORM_IOSSIMULATOR: u32 = 7;
const MACHO_N_STAB: u8 = 0xe0;
const MACHO_N_TYPE: u8 = 0x0e;
const MACHO_N_EXT: u8 = 0x01;
const MACHO_N_UNDF: u8 = 0x00;
const MACHO_N_WEAK_REF: u16 = 0x0040;
const MACHO_N_WEAK_DEF: u16 = 0x0080;

fn read_u16_endian(bytes: &[u8], little_endian: bool) -> u16 {
    let arr = [bytes[0], bytes[1]];
    if little_endian {
        u16::from_le_bytes(arr)
    } else {
        u16::from_be_bytes(arr)
    }
}

fn read_u32_endian(bytes: &[u8], little_endian: bool) -> u32 {
    let arr = [bytes[0], bytes[1], bytes[2], bytes[3]];
    if little_endian {
        u32::from_le_bytes(arr)
    } else {
        u32::from_be_bytes(arr)
    }
}

fn read_fat_slices(file: &mut fs::File, file_len: u64) -> Option<Vec<(u32, u64, u64)>> {
    use std::io::{Read, Seek, SeekFrom};

    if file.seek(SeekFrom::Start(0)).is_err() {
        return None;
    }
    let mut head = [0u8; 8];
    if file.read_exact(&mut head).is_err() {
        return None;
    }
    let magic_be = u32::from_be_bytes([head[0], head[1], head[2], head[3]]);
    match magic_be {
        MACHO_FAT_MAGIC => {
            let nfat = u32::from_be_bytes([head[4], head[5], head[6], head[7]]).min(64);
            let mut slices = Vec::with_capacity(nfat as usize);
            for i in 0..nfat {
                let entry_off = 8u64 + u64::from(i) * 20;
                if file.seek(SeekFrom::Start(entry_off)).is_err() {
                    break;
                }
                let mut arch = [0u8; 20];
                if file.read_exact(&mut arch).is_err() {
                    break;
                }
                let cputype = u32::from_be_bytes([arch[0], arch[1], arch[2], arch[3]]);
                let offset = u32::from_be_bytes([arch[8], arch[9], arch[10], arch[11]]) as u64;
                let size = u32::from_be_bytes([arch[12], arch[13], arch[14], arch[15]]) as u64;
                if offset <= file_len {
                    slices.push((cputype, offset, size.min(file_len - offset)));
                }
            }
            Some(slices)
        }
        MACHO_FAT_MAGIC_64 => {
            let nfat = u32::from_be_bytes([head[4], head[5], head[6], head[7]]).min(64);
            let mut slices = Vec::with_capacity(nfat as usize);
            for i in 0..nfat {
                let entry_off = 8u64 + u64::from(i) * 32;
                if file.seek(SeekFrom::Start(entry_off)).is_err() {
                    break;
                }
                let mut arch = [0u8; 32];
                if file.read_exact(&mut arch).is_err() {
                    break;
                }
                let cputype = u32::from_be_bytes([arch[0], arch[1], arch[2], arch[3]]);
                let offset = u64::from_be_bytes([
                    arch[8], arch[9], arch[10], arch[11], arch[12], arch[13], arch[14], arch[15],
                ]);
                let size = u64::from_be_bytes([
                    arch[16], arch[17], arch[18], arch[19], arch[20], arch[21], arch[22], arch[23],
                ]);
                if offset <= file_len {
                    slices.push((cputype, offset, size.min(file_len - offset)));
                }
            }
            Some(slices)
        }
        _ => None,
    }
}

fn for_each_ar_member(
    file: &mut fs::File,
    ar_offset: u64,
    ar_size: u64,
    mut f: impl FnMut(&mut fs::File, u64, u64) -> bool,
) -> bool {
    use std::io::{Read, Seek, SeekFrom};

    if ar_size < 8 || file.seek(SeekFrom::Start(ar_offset)).is_err() {
        return false;
    }
    let mut magic = [0u8; 8];
    if file.read_exact(&mut magic).is_err() || &magic != b"!<arch>\n" {
        return false;
    }
    let ar_end = ar_offset.saturating_add(ar_size);
    let mut pos = ar_offset + 8;
    while pos.saturating_add(60) <= ar_end {
        if file.seek(SeekFrom::Start(pos)).is_err() {
            break;
        }
        let mut hdr = [0u8; 60];
        if file.read_exact(&mut hdr).is_err() {
            break;
        }
        if hdr[58] != b'`' || hdr[59] != b'\n' {
            break;
        }
        let Ok(size_str) = std::str::from_utf8(&hdr[48..58]) else {
            break;
        };
        let Ok(member_size) = size_str.trim().parse::<u64>() else {
            break;
        };
        let Some(payload_start) = pos.checked_add(60) else {
            break;
        };
        let Some(payload_end) = payload_start.checked_add(member_size) else {
            break;
        };
        if payload_end > ar_end {
            break;
        }

        let raw_name = std::str::from_utf8(&hdr[0..16]).unwrap_or_default().trim();
        let (name_owned, data_start, data_size) = if let Some(ext_str) =
            raw_name.strip_prefix("#1/")
            && let Ok(ext_len) = ext_str.parse::<u64>()
            && ext_len <= member_size
            && ext_len <= 4096
        {
            let mut name_buf = vec![0u8; ext_len as usize];
            let name = if file.read_exact(&mut name_buf).is_ok() {
                let nul = name_buf
                    .iter()
                    .position(|&b| b == 0)
                    .unwrap_or(name_buf.len());
                String::from_utf8_lossy(&name_buf[..nul]).into_owned()
            } else {
                String::new()
            };
            (name, payload_start + ext_len, member_size - ext_len)
        } else {
            (raw_name.to_string(), payload_start, member_size)
        };

        let is_symtab =
            name_owned.starts_with("__.SYMDEF") || name_owned == "/" || name_owned == "//";
        if !is_symtab && data_size >= 28 && !f(file, data_start, data_size) {
            break;
        }

        let aligned_size = member_size.saturating_add(member_size & 1);
        let Some(next_pos) = payload_start.checked_add(aligned_size) else {
            break;
        };
        pos = next_pos;
    }
    true
}

/// Returns `true` when `bytes` begins with an LLVM bitcode wrapper (`0x0B17C0DE` little-endian)
/// or raw LLVM bitcode (`"BC\xC0\xDE"`) header.
fn is_llvm_bitcode_magic(bytes: &[u8]) -> bool {
    bytes.len() >= 4
        && (bytes[0..4] == [0xDE, 0xC0, 0x17, 0x0B] || bytes[0..4] == [b'B', b'C', 0xC0, 0xDE])
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum MachoArm64Check {
    NotMacho,
    OtherArch,
    LlvmBitcode,
    Arm64 { has_sim: bool, has_device: bool },
}

fn inspect_macho_arm64_sim_support(file: &mut fs::File, offset: u64, size: u64) -> MachoArm64Check {
    use std::io::{Read, Seek, SeekFrom};

    if size < 4 || file.seek(SeekFrom::Start(offset)).is_err() {
        return MachoArm64Check::NotMacho;
    }
    let mut hdr = [0u8; 32];
    let to_read = size.min(32) as usize;
    if file.read_exact(&mut hdr[..to_read]).is_err() {
        return MachoArm64Check::NotMacho;
    }
    if is_llvm_bitcode_magic(&hdr[..to_read]) {
        return MachoArm64Check::LlvmBitcode;
    }
    if to_read < 28 {
        return MachoArm64Check::NotMacho;
    }
    let magic_be = u32::from_be_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]);
    let (little_endian, hdr_len) = match magic_be {
        MACHO_MH_MAGIC => (false, 28usize),
        MACHO_MH_CIGAM => (true, 28usize),
        MACHO_MH_MAGIC_64 if to_read >= 32 => (false, 32usize),
        MACHO_MH_CIGAM_64 if to_read >= 32 => (true, 32usize),
        _ => return MachoArm64Check::NotMacho,
    };
    let cputype = read_u32_endian(&hdr[4..8], little_endian);
    if cputype != MACHO_CPU_TYPE_ARM64 {
        return MachoArm64Check::OtherArch;
    }
    let ncmds = read_u32_endian(&hdr[16..20], little_endian);
    let sizeofcmds = read_u32_endian(&hdr[20..24], little_endian) as usize;
    let avail = usize::try_from(size.saturating_sub(hdr_len as u64)).unwrap_or(usize::MAX);
    let cmd_bytes_len = sizeofcmds.min(avail).min(16 * 1024 * 1024);
    if file.seek(SeekFrom::Start(offset + hdr_len as u64)).is_err() {
        return MachoArm64Check::Arm64 {
            has_sim: false,
            has_device: false,
        };
    }
    let mut cmds = vec![0u8; cmd_bytes_len];
    if file.read_exact(&mut cmds).is_err() {
        return MachoArm64Check::Arm64 {
            has_sim: false,
            has_device: false,
        };
    }
    let mut has_sim = false;
    let mut has_device = false;
    let mut pos = 0usize;
    for _ in 0..ncmds {
        if pos.checked_add(8).is_none_or(|end| end > cmds.len()) {
            break;
        }
        let cmd = read_u32_endian(&cmds[pos..pos + 4], little_endian);
        let cmdsize = read_u32_endian(&cmds[pos + 4..pos + 8], little_endian) as usize;
        let Some(next_pos) = pos.checked_add(cmdsize) else {
            break;
        };
        if cmdsize < 8 || next_pos > cmds.len() {
            break;
        }
        if cmd == MACHO_LC_BUILD_VERSION && cmdsize >= 12 {
            let platform = read_u32_endian(&cmds[pos + 8..pos + 12], little_endian);
            if platform == MACHO_PLATFORM_IOSSIMULATOR {
                has_sim = true;
            } else if platform == MACHO_PLATFORM_IOS {
                has_device = true;
            }
        } else if cmd == MACHO_LC_VERSION_MIN_IPHONEOS {
            has_device = true;
        }
        pos = next_pos;
    }
    MachoArm64Check::Arm64 {
        has_sim,
        has_device,
    }
}

fn slice_supports_ios_simulator_arm64(file: &mut fs::File, offset: u64, size: u64) -> bool {
    let mut found_macho = false;
    let mut found_arm64 = false;
    let mut has_device_only = false;

    let is_ar = for_each_ar_member(file, offset, size, |f, m_off, m_size| {
        match inspect_macho_arm64_sim_support(f, m_off, m_size) {
            MachoArm64Check::NotMacho => {}
            MachoArm64Check::OtherArch => {
                found_macho = true;
            }
            MachoArm64Check::LlvmBitcode => {
                found_macho = true;
                has_device_only = true;
                return false;
            }
            MachoArm64Check::Arm64 {
                has_sim: s,
                has_device: d,
            } => {
                found_macho = true;
                found_arm64 = true;
                // Stop scanning as soon as a device-only arm64 object is found.
                if d && !s {
                    has_device_only = true;
                    return false;
                }
            }
        }
        true
    });
    if is_ar {
        if !found_macho {
            return true;
        }
        if !found_arm64 {
            return false;
        }
        return !has_device_only;
    }

    match inspect_macho_arm64_sim_support(file, offset, size) {
        MachoArm64Check::NotMacho => true,
        MachoArm64Check::OtherArch | MachoArm64Check::LlvmBitcode => false,
        MachoArm64Check::Arm64 {
            has_sim,
            has_device,
        } => has_sim || !has_device,
    }
}

struct MachoExtSym<'a> {
    name: &'a str,
    is_defined: bool,
    is_text: bool,
    is_weak_ref: bool,
    is_weak_def: bool,
}

/// Shared pure-Rust Mach-O external entry visitor.
/// Invokes `visitor` for every non-STAB external entry in `LC_SYMTAB` without external tools.
fn visit_macho_ext_symbols(
    file: &mut fs::File,
    offset: u64,
    size: u64,
    visitor: &mut impl FnMut(MachoExtSym<'_>),
) {
    use std::io::{Read, Seek, SeekFrom};

    if size < 28 || file.seek(SeekFrom::Start(offset)).is_err() {
        return;
    }
    let mut hdr = [0u8; 32];
    let to_read = (size as usize).min(32);
    if file.read_exact(&mut hdr[..to_read]).is_err() {
        return;
    }
    let magic_be = u32::from_be_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]);
    let (little_endian, is_64, hdr_len) = match magic_be {
        MACHO_MH_MAGIC => (false, false, 28usize),
        MACHO_MH_CIGAM => (true, false, 28usize),
        MACHO_MH_MAGIC_64 if to_read >= 32 => (false, true, 32usize),
        MACHO_MH_CIGAM_64 if to_read >= 32 => (true, true, 32usize),
        _ => return,
    };
    let ncmds = read_u32_endian(&hdr[16..20], little_endian);
    let sizeofcmds = read_u32_endian(&hdr[20..24], little_endian) as usize;
    let avail = usize::try_from(size.saturating_sub(hdr_len as u64)).unwrap_or(usize::MAX);
    let cmd_bytes_len = sizeofcmds.min(avail).min(16 * 1024 * 1024);
    if file.seek(SeekFrom::Start(offset + hdr_len as u64)).is_err() {
        return;
    }
    let mut cmds = vec![0u8; cmd_bytes_len];
    if file.read_exact(&mut cmds).is_err() {
        return;
    }

    let mut symtab_info: Option<(u64, u32, u64, usize)> = None;
    let mut section_is_text: Vec<bool> = Vec::new();
    let mut pos = 0usize;
    for _ in 0..ncmds {
        if pos.checked_add(8).is_none_or(|end| end > cmds.len()) {
            break;
        }
        let cmd = read_u32_endian(&cmds[pos..pos + 4], little_endian);
        let cmdsize = read_u32_endian(&cmds[pos + 4..pos + 8], little_endian) as usize;
        let Some(next_pos) = pos.checked_add(cmdsize) else {
            break;
        };
        if cmdsize < 8 || next_pos > cmds.len() {
            break;
        }
        if cmd == MACHO_LC_SEGMENT && cmdsize >= 56 {
            let nsects = read_u32_endian(&cmds[pos + 48..pos + 52], little_endian) as usize;
            let mut s_pos = pos + 56;
            for _ in 0..nsects {
                if s_pos + 68 > next_pos {
                    break;
                }
                let seg = &cmds[s_pos + 16..s_pos + 32];
                section_is_text.push(seg.starts_with(b"__TEXT\0"));
                s_pos += 68;
            }
        } else if cmd == MACHO_LC_SEGMENT_64 && cmdsize >= 72 {
            let nsects = read_u32_endian(&cmds[pos + 64..pos + 68], little_endian) as usize;
            let mut s_pos = pos + 72;
            for _ in 0..nsects {
                if s_pos + 80 > next_pos {
                    break;
                }
                let seg = &cmds[s_pos + 16..s_pos + 32];
                section_is_text.push(seg.starts_with(b"__TEXT\0"));
                s_pos += 80;
            }
        } else if cmd == MACHO_LC_SYMTAB && cmdsize >= 24 {
            let symoff = read_u32_endian(&cmds[pos + 8..pos + 12], little_endian) as u64;
            let nsyms = read_u32_endian(&cmds[pos + 12..pos + 16], little_endian);
            let stroff = read_u32_endian(&cmds[pos + 16..pos + 20], little_endian) as u64;
            let strsize = read_u32_endian(&cmds[pos + 20..pos + 24], little_endian) as usize;
            symtab_info = Some((symoff, nsyms, stroff, strsize));
        }
        pos = next_pos;
    }
    let Some((symoff, nsyms, stroff, strsize)) = symtab_info else {
        return;
    };
    let entry_size = if is_64 { 16usize } else { 12usize };
    let Some(syms_bytes_len) = (nsyms as usize).checked_mul(entry_size) else {
        return;
    };
    if symoff.saturating_add(syms_bytes_len as u64) > size
        || stroff.saturating_add(strsize as u64) > size
        || syms_bytes_len > 64 * 1024 * 1024
        || strsize > 64 * 1024 * 1024
    {
        return;
    }
    let mut sym_buf = vec![0u8; syms_bytes_len];
    let mut str_buf = vec![0u8; strsize];
    if file.seek(SeekFrom::Start(offset + symoff)).is_err()
        || file.read_exact(&mut sym_buf).is_err()
        || file.seek(SeekFrom::Start(offset + stroff)).is_err()
        || file.read_exact(&mut str_buf).is_err()
    {
        return;
    }

    for chunk in sym_buf.chunks_exact(entry_size) {
        let n_type = chunk[4];
        if (n_type & MACHO_N_STAB) != 0 || (n_type & MACHO_N_EXT) == 0 {
            continue;
        }
        let is_undef_type = (n_type & MACHO_N_TYPE) == MACHO_N_UNDF;
        let has_nonzero_value = chunk[8..entry_size].iter().any(|&b| b != 0);
        // Tentative/common definitions encode N_UNDF with non-zero size in n_value.
        let is_defined = !is_undef_type || has_nonzero_value;
        let n_sect = chunk[5] as usize;
        let n_desc = read_u16_endian(&chunk[6..8], little_endian);
        let n_strx = read_u32_endian(&chunk[0..4], little_endian) as usize;
        if n_strx >= str_buf.len() {
            continue;
        }
        let tail = &str_buf[n_strx..];
        let end = tail.iter().position(|&b| b == 0).unwrap_or(tail.len());
        let Ok(sym_str) = std::str::from_utf8(&tail[..end]) else {
            continue;
        };
        let is_text =
            !(n_sect > 0 && n_sect <= section_is_text.len() && !section_is_text[n_sect - 1]);
        visitor(MachoExtSym {
            name: sym_str,
            is_defined,
            is_text,
            is_weak_ref: (n_desc & MACHO_N_WEAK_REF) != 0,
            is_weak_def: (n_desc & MACHO_N_WEAK_DEF) != 0,
        });
    }
}

/// Shared pure-Rust Mach-O defined external export visitor.
/// Invokes `visitor(name, is_text_section)` for every non-STAB, defined external entry in
/// `LC_SYMTAB` without external tools (`nm`/`otool`).
fn visit_defined_macho_exports(
    file: &mut fs::File,
    offset: u64,
    size: u64,
    visitor: &mut impl FnMut(&str, bool),
) {
    visit_macho_ext_symbols(file, offset, size, &mut |sym| {
        if sym.is_defined {
            visitor(sym.name, sym.is_text);
        }
    });
}

/// Visits defined external Mach-O exports across thin, fat/universal (visiting arm64 first and
/// then peer slices so incomplete arm64 slices still expose exports from peer slices), and `ar`
/// static-archive binaries.
fn visit_defined_binary_exports(path: &Path, visitor: &mut impl FnMut(&str, bool)) {
    let Ok(mut file) = fs::File::open(path) else {
        return;
    };
    let Ok(file_len) = file.metadata().map(|m| m.len()) else {
        return;
    };
    let mut ranges: Vec<(u64, u64)> = if let Some(slices) = read_fat_slices(&mut file, file_len) {
        let mut ordered: Vec<(u64, u64)> = slices
            .iter()
            .copied()
            .filter(|(cpu, _, _)| *cpu == MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        ordered.extend(
            slices
                .into_iter()
                .filter(|(cpu, _, _)| *cpu != MACHO_CPU_TYPE_ARM64)
                .map(|(_, off, sz)| (off, sz)),
        );
        ordered
    } else {
        vec![(0, file_len)]
    };

    for (slice_off, slice_size) in ranges.drain(..) {
        let is_ar = for_each_ar_member(&mut file, slice_off, slice_size, |f, m_off, m_size| {
            visit_defined_macho_exports(f, m_off, m_size, visitor);
            true
        });
        if !is_ar {
            visit_defined_macho_exports(&mut file, slice_off, slice_size, visitor);
        }
    }
}

/// Checks whether an `arm64` static archive slice inside a universal binary is complete relative to
/// peer architecture slices (e.g. `x86_64`).
///
/// Some universal simulator static libraries ship a truncated `arm64` slice containing only thin
/// wrapper objects while omitting the core engine objects present in `x86_64`. When any unresolved
/// external reference in the `arm64` slice is strongly defined in a peer slice of the same archive,
/// the `arm64` slice cannot link cleanly and must be treated as unsupported for arm64 Simulator.
fn arm64_ar_slice_is_complete_against_peers(
    file: &mut fs::File,
    arm64_offset: u64,
    arm64_size: u64,
    peer_slices: &[(u64, u64)],
) -> bool {
    if peer_slices.is_empty() {
        return true;
    }
    let mut arm64_defined = HashSet::<String>::new();
    let mut arm64_undef = HashSet::<String>::new();
    let is_ar = for_each_ar_member(file, arm64_offset, arm64_size, |f, m_off, m_size| {
        visit_macho_ext_symbols(f, m_off, m_size, &mut |sym| {
            if sym.is_defined {
                arm64_defined.insert(sym.name.to_string());
            } else if !sym.is_weak_ref {
                arm64_undef.insert(sym.name.to_string());
            }
        });
        true
    });
    if !is_ar {
        return true;
    }
    arm64_undef.retain(|name| !arm64_defined.contains(name));
    if arm64_undef.is_empty() {
        return true;
    }

    for &(peer_off, peer_sz) in peer_slices {
        let mut missing_from_arm64 = false;
        let _ = for_each_ar_member(file, peer_off, peer_sz, |f, m_off, m_size| {
            visit_macho_ext_symbols(f, m_off, m_size, &mut |sym| {
                if !missing_from_arm64
                    && sym.is_defined
                    && !sym.is_weak_def
                    && arm64_undef.contains(sym.name)
                {
                    missing_from_arm64 = true;
                }
            });
            !missing_from_arm64
        });
        if missing_from_arm64 {
            return false;
        }
    }
    true
}

fn extract_defined_sim_exports_from_binary(path: &Path, out: &mut BTreeMap<String, SimExportKind>) {
    visit_defined_binary_exports(path, &mut |sym_str, is_text| {
        if let Some(cls) = sym_str
            .strip_prefix("_OBJC_CLASS_$_")
            .or_else(|| sym_str.strip_prefix("_OBJC_METACLASS_$_"))
            && is_valid_c_ident(cls)
        {
            // `@implementation <cls>` defines both class and metaclass linker entries; register
            // both so subclassing a skipped Objective-C class also resolves cleanly.
            out.entry(format!("_OBJC_CLASS_$_{cls}"))
                .or_insert(SimExportKind::ObjcClass);
            out.entry(format!("_OBJC_METACLASS_$_{cls}"))
                .or_insert(SimExportKind::ObjcClass);
        } else if filter_stubbable_c_export(sym_str).is_some() {
            let kind = if is_text {
                SimExportKind::CFunc
            } else {
                SimExportKind::CData
            };
            out.entry(sym_str.to_string()).or_insert(kind);
        }
    });
}

/// Pure-Rust Mach-O / `ar` export extractor for skipped iOS static archives, working identically
/// on Linux, macOS, and Windows without invoking `nm`.
fn extract_defined_c_exports_from_archive(path: &Path, out: &mut BTreeSet<String>) {
    visit_defined_binary_exports(path, &mut |sym_str, _| {
        if let Some(c_name) = filter_stubbable_c_export(sym_str) {
            out.insert(c_name.to_string());
        }
    });
}

fn xcframework_plist_supports_ios_simulator_arm64(plist: &str) -> bool {
    // Check each library <dict> entry independently so an xcframework containing device `arm64`
    // plus simulator `x86_64`, or tvos/watchos simulator `arm64`, does not false-positive.
    let mut found_dict = false;
    for segment in plist.split("<dict>").skip(1) {
        let block = segment.split("</dict>").next().unwrap_or(segment);
        if block.contains("<key>SupportedPlatform</key>") {
            found_dict = true;
            if block.contains("<string>ios</string>")
                && block.contains("<string>simulator</string>")
                && block.contains("<string>arm64</string>")
            {
                return true;
            }
        }
    }
    if found_dict {
        return false;
    }
    plist.contains("<string>ios</string>")
        && plist.contains("<string>simulator</string>")
        && plist.contains("<string>arm64</string>")
}

/// Checks whether a prebuilt native iOS binary plugin (`.a`, `.dylib`, `.framework`,
/// `.xcframework`) contains an `arm64` slice built for `iOS-simulator` (`PLATFORM_IOSSIMULATOR`).
/// Pure-Rust Mach-O and `ar` inspection works identically on Linux, macOS, and Windows.
fn binary_supports_ios_simulator_arm64(path: &Path, kind: IosPluginKind) -> bool {
    if kind == IosPluginKind::XcFramework {
        let info = path.join("Info.plist");
        if let Ok(text) = fs::read_to_string(&info) {
            return xcframework_plist_supports_ios_simulator_arm64(&text);
        }
        return true;
    }
    let bin_path = if kind == IosPluginKind::Framework {
        let stem = path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or_default();
        let inner = path.join(stem);
        if inner.is_file() {
            inner
        } else {
            return true;
        }
    } else {
        path.to_path_buf()
    };

    let Ok(mut file) = fs::File::open(&bin_path) else {
        return true;
    };
    let Ok(file_len) = file.metadata().map(|m| m.len()) else {
        return true;
    };
    if let Some(slices) = read_fat_slices(&mut file, file_len) {
        let arm64_slices: Vec<(u64, u64)> = slices
            .iter()
            .copied()
            .filter(|(cpu, _, _)| *cpu == MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        if arm64_slices.is_empty() {
            return false;
        }
        let peer_slices: Vec<(u64, u64)> = slices
            .into_iter()
            .filter(|(cpu, _, _)| *cpu != MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        return arm64_slices.into_iter().any(|(off, sz)| {
            slice_supports_ios_simulator_arm64(&mut file, off, sz)
                && arm64_ar_slice_is_complete_against_peers(&mut file, off, sz, &peer_slices)
        });
    }
    slice_supports_ios_simulator_arm64(&mut file, 0, file_len)
}

/// Checks whether a Mach-O member slice in a static archive is a 64-bit `arm64` object whose
/// platform tag can be safely retagged in-place for Apple Silicon iOS Simulator
/// (`LC_BUILD_VERSION` with `PLATFORM_IOS`/`PLATFORM_IOSSIMULATOR`, or legacy 16-byte
/// `LC_VERSION_MIN_IPHONEOS`), or an LLVM bitcode member when `allow_bitcode_recompile` is enabled.
fn inspect_macho_arm64_retaggable(
    file: &mut fs::File,
    offset: u64,
    size: u64,
    allow_bitcode_recompile: bool,
) -> Option<bool> {
    use std::io::{Read, Seek, SeekFrom};

    if size < 4 || file.seek(SeekFrom::Start(offset)).is_err() {
        return None;
    }
    let mut hdr = [0u8; 32];
    let to_read = size.min(32) as usize;
    if file.read_exact(&mut hdr[..to_read]).is_err() {
        return None;
    }
    if is_llvm_bitcode_magic(&hdr[..to_read]) {
        // Legacy iOS static plugins compiled with `-fembed-bitcode` / `-flto` store LLVM bitcode
        // members; during full macOS builds (`allow_bitcode_recompile`), Xcode's `clang -x ir`
        // recompiles them to native `arm64` iOS Simulator Mach-O objects. Portable Xcode exports
        // keep `allow_bitcode_recompile == false` so they stay pure Rust and host-identical.
        return Some(allow_bitcode_recompile);
    }
    if to_read < 32 {
        return None;
    }
    let magic_be = u32::from_be_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]);
    let little_endian = match magic_be {
        MACHO_MH_MAGIC_64 => false,
        MACHO_MH_CIGAM_64 => true,
        MACHO_MH_MAGIC | MACHO_MH_CIGAM => return Some(false),
        _ => return None,
    };
    let cputype = read_u32_endian(&hdr[4..8], little_endian);
    if cputype != MACHO_CPU_TYPE_ARM64 {
        return Some(false);
    }
    let ncmds = read_u32_endian(&hdr[16..20], little_endian);
    let sizeofcmds = read_u32_endian(&hdr[20..24], little_endian) as usize;
    let avail = usize::try_from(size.saturating_sub(32)).unwrap_or(usize::MAX);
    let cmd_bytes_len = sizeofcmds.min(avail).min(16 * 1024 * 1024);
    let mut cmds = vec![0u8; cmd_bytes_len];
    if file.read_exact(&mut cmds).is_err() {
        return Some(false);
    }
    let mut has_retaggable_tag = false;
    let mut pos = 0usize;
    for _ in 0..ncmds {
        if pos.checked_add(8).is_none_or(|end| end > cmds.len()) {
            break;
        }
        let cmd = read_u32_endian(&cmds[pos..pos + 4], little_endian);
        let cmdsize = read_u32_endian(&cmds[pos + 4..pos + 8], little_endian) as usize;
        let Some(next_pos) = pos.checked_add(cmdsize) else {
            break;
        };
        if cmdsize < 8 || next_pos > cmds.len() {
            break;
        }
        if cmd == MACHO_LC_BUILD_VERSION && cmdsize >= 12 {
            let platform = read_u32_endian(&cmds[pos + 8..pos + 12], little_endian);
            if platform == MACHO_PLATFORM_IOS || platform == MACHO_PLATFORM_IOSSIMULATOR {
                has_retaggable_tag = true;
            }
        } else if cmd == MACHO_LC_VERSION_MIN_IPHONEOS && cmdsize == 16 {
            has_retaggable_tag = true;
        }
        pos = next_pos;
    }
    Some(has_retaggable_tag)
}

fn ar_slice_is_retaggable_arm64(
    file: &mut fs::File,
    offset: u64,
    size: u64,
    allow_bitcode_recompile: bool,
) -> bool {
    let mut found_member = false;
    let mut all_retaggable = true;
    let is_ar = for_each_ar_member(file, offset, size, |f, m_off, m_size| {
        if let Some(ok) = inspect_macho_arm64_retaggable(f, m_off, m_size, allow_bitcode_recompile)
        {
            found_member = true;
            if !ok {
                all_retaggable = false;
                return false;
            }
        }
        true
    });
    is_ar && found_member && all_retaggable
}

/// Checks whether a static archive (`.a`, thin or universal) contains a complete `arm64` archive
/// slice whose Mach-O members can be safely retagged (or bitcode-recompiled when
/// `allow_bitcode_recompile` is true) for Apple Silicon iOS Simulator (`PLATFORM_IOSSIMULATOR`).
fn archive_has_retaggable_iphoneos_arm64(path: &Path, allow_bitcode_recompile: bool) -> bool {
    let Ok(mut file) = fs::File::open(path) else {
        return false;
    };
    let Ok(file_len) = file.metadata().map(|m| m.len()) else {
        return false;
    };
    if let Some(slices) = read_fat_slices(&mut file, file_len) {
        let arm64_slices: Vec<(u64, u64)> = slices
            .iter()
            .copied()
            .filter(|(cpu, _, _)| *cpu == MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        if arm64_slices.is_empty() {
            return false;
        }
        let peer_slices: Vec<(u64, u64)> = slices
            .into_iter()
            .filter(|(cpu, _, _)| *cpu != MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        return arm64_slices.into_iter().any(|(off, sz)| {
            ar_slice_is_retaggable_arm64(&mut file, off, sz, allow_bitcode_recompile)
                && arm64_ar_slice_is_complete_against_peers(&mut file, off, sz, &peer_slices)
        });
    }
    ar_slice_is_retaggable_arm64(&mut file, 0, file_len, allow_bitcode_recompile)
}

/// When an `iphonesimulator` static archive lacks a complete `arm64` Simulator slice, looks for a
/// sibling `iphoneos` static archive at the matching relative subpath (e.g.
/// `.../iphonesimulator/Profile/libFoo.a` -> `.../iphoneos/Profile/libFoo.a`) with a complete,
/// retaggable `arm64` slice.
fn find_sibling_iphoneos_arm64_archive(
    path: &Path,
    allow_bitcode_recompile: bool,
) -> Option<PathBuf> {
    let components: Vec<std::ffi::OsString> = path
        .components()
        .map(|c| c.as_os_str().to_os_string())
        .collect();
    let sim_idx = components.iter().rposition(|c| {
        c.to_str()
            .is_some_and(|s| s.eq_ignore_ascii_case("iphonesimulator"))
    })?;
    for replacement in ["iphoneos", "iPhoneOS"] {
        let mut candidate = PathBuf::new();
        for (i, comp) in components.iter().enumerate() {
            if i == sim_idx {
                candidate.push(replacement);
            } else {
                candidate.push(comp);
            }
        }
        if candidate.is_file()
            && archive_has_retaggable_iphoneos_arm64(&candidate, allow_bitcode_recompile)
        {
            return Some(candidate);
        }
    }
    None
}

fn write_u32_endian(bytes: &mut [u8], value: u32, little_endian: bool) {
    let encoded = if little_endian {
        value.to_le_bytes()
    } else {
        value.to_be_bytes()
    };
    bytes[0..4].copy_from_slice(&encoded);
}

fn retag_macho64_arm64_member_in_place(buf: &mut [u8]) -> usize {
    if buf.len() < 32 {
        return 0;
    }
    let magic_be = u32::from_be_bytes([buf[0], buf[1], buf[2], buf[3]]);
    let little_endian = match magic_be {
        MACHO_MH_MAGIC_64 => false,
        MACHO_MH_CIGAM_64 => true,
        _ => return 0,
    };
    if read_u32_endian(&buf[4..8], little_endian) != MACHO_CPU_TYPE_ARM64 {
        return 0;
    }
    let ncmds = read_u32_endian(&buf[16..20], little_endian);
    let sizeofcmds = read_u32_endian(&buf[20..24], little_endian) as usize;
    let cmd_end = 32usize.saturating_add(sizeofcmds).min(buf.len());
    let mut pos = 32usize;
    let mut changed = 0usize;
    for _ in 0..ncmds {
        if pos.checked_add(8).is_none_or(|end| end > cmd_end) {
            break;
        }
        let cmd = read_u32_endian(&buf[pos..pos + 4], little_endian);
        let cmdsize = read_u32_endian(&buf[pos + 4..pos + 8], little_endian) as usize;
        let Some(next_pos) = pos.checked_add(cmdsize) else {
            break;
        };
        if cmdsize < 8 || next_pos > cmd_end {
            break;
        }
        if cmd == MACHO_LC_BUILD_VERSION && cmdsize >= 12 {
            let platform = read_u32_endian(&buf[pos + 8..pos + 12], little_endian);
            if platform == MACHO_PLATFORM_IOS {
                write_u32_endian(
                    &mut buf[pos + 8..pos + 12],
                    MACHO_PLATFORM_IOSSIMULATOR,
                    little_endian,
                );
                changed += 1;
            }
        } else if cmd == MACHO_LC_VERSION_MIN_IPHONEOS && cmdsize == 16 {
            // Mach-O has no 16-byte simulator counterpart for legacy `LC_VERSION_MIN_IPHONEOS`
            // (unlike `LC_BUILD_VERSION`). Replacing it in-place with a canonical 16-byte
            // `LC_SOURCE_VERSION` (version=0) strips the device-only tag on relocatable `.o`
            // archive members so Apple's linker links them cleanly for `iOS-simulator`.
            write_u32_endian(
                &mut buf[pos..pos + 4],
                MACHO_LC_SOURCE_VERSION,
                little_endian,
            );
            buf[pos + 8..pos + 16].fill(0);
            changed += 1;
        }
        pos = next_pos;
    }
    changed
}

fn is_macho64_arm64_member(buf: &[u8]) -> bool {
    if buf.len() < 32 {
        return false;
    }
    let magic_be = u32::from_be_bytes([buf[0], buf[1], buf[2], buf[3]]);
    let little_endian = match magic_be {
        MACHO_MH_MAGIC_64 => false,
        MACHO_MH_CIGAM_64 => true,
        _ => return false,
    };
    read_u32_endian(&buf[4..8], little_endian) == MACHO_CPU_TYPE_ARM64
}

fn archive_contains_llvm_bitcode(path: &Path) -> bool {
    let Ok(mut file) = fs::File::open(path) else {
        return false;
    };
    let Ok(file_len) = file.metadata().map(|m| m.len()) else {
        return false;
    };
    let ranges: Vec<(u64, u64)> = if let Some(slices) = read_fat_slices(&mut file, file_len) {
        slices
            .into_iter()
            .filter(|(cpu, _, _)| *cpu == MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect()
    } else {
        vec![(0, file_len)]
    };
    for (off, sz) in ranges {
        let mut found_bc = false;
        let _ = for_each_ar_member(&mut file, off, sz, |f, m_off, m_size| {
            use std::io::{Read, Seek, SeekFrom};
            if m_size >= 4 && f.seek(SeekFrom::Start(m_off)).is_ok() {
                let mut hdr = [0u8; 4];
                if f.read_exact(&mut hdr).is_ok() && is_llvm_bitcode_magic(&hdr) {
                    found_bc = true;
                    return false;
                }
            }
            true
        });
        if found_bc {
            return true;
        }
    }
    false
}

/// Copies a static archive (`.a`, thinning to `arm64` if universal) to `dest` and retags every
/// `arm64` Mach-O member's `LC_BUILD_VERSION` platform from `PLATFORM_IOS` (2) to
/// `PLATFORM_IOSSIMULATOR` (7) in place without modifying the source archive (or recompiles LLVM
/// bitcode members for `iphonesimulator` using `deployment_target` on full macOS builds).
fn copy_and_retag_archive_for_ios_simulator(
    src: &Path,
    dest: &Path,
    deployment_target: &str,
    allow_bitcode_recompile: bool,
) -> Result<usize> {
    let mut file =
        fs::File::open(src).with_context(|| format!("opening archive {}", src.display()))?;
    let file_len = file
        .metadata()
        .with_context(|| format!("stat archive {}", src.display()))?
        .len();
    let slice_range = if let Some(slices) = read_fat_slices(&mut file, file_len) {
        let arm64_slices: Vec<(u64, u64)> = slices
            .iter()
            .copied()
            .filter(|(cpu, _, _)| *cpu == MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        let peer_slices: Vec<(u64, u64)> = slices
            .into_iter()
            .filter(|(cpu, _, _)| *cpu != MACHO_CPU_TYPE_ARM64)
            .map(|(_, off, sz)| (off, sz))
            .collect();
        arm64_slices
            .into_iter()
            .find(|&(off, sz)| {
                ar_slice_is_retaggable_arm64(&mut file, off, sz, allow_bitcode_recompile)
                    && arm64_ar_slice_is_complete_against_peers(&mut file, off, sz, &peer_slices)
            })
            .with_context(|| {
                format!(
                    "no complete retaggable arm64 slice in universal archive {}",
                    src.display()
                )
            })?
    } else {
        (0, file_len)
    };

    use std::io::{Read, Seek, SeekFrom};
    file.seek(SeekFrom::Start(slice_range.0))?;
    let slice_len = usize::try_from(slice_range.1).context("archive slice size overflow")?;
    let mut data = vec![0u8; slice_len];
    file.read_exact(&mut data)
        .with_context(|| format!("reading arm64 slice of {}", src.display()))?;

    if !data.starts_with(b"!<arch>\n") {
        bail!("expected ar archive header in {}", src.display());
    }

    let mut pos = 8usize;
    let mut member_spans: Vec<(usize, usize)> = Vec::new();
    let mut has_bitcode = false;
    while pos.checked_add(60).is_some_and(|end| end <= data.len()) {
        let hdr = &data[pos..pos + 60];
        if hdr[58] != b'`' || hdr[59] != b'\n' {
            break;
        }
        let raw_name = std::str::from_utf8(&hdr[0..16]).unwrap_or("").trim();
        let Ok(member_size) = std::str::from_utf8(&hdr[48..58])
            .unwrap_or("")
            .trim()
            .parse::<usize>()
        else {
            break;
        };
        let payload_start = pos + 60;
        let Some(payload_end) = payload_start.checked_add(member_size) else {
            break;
        };
        if payload_end > data.len() {
            break;
        }
        let (data_start, is_symtab) = if let Some(ext) = raw_name.strip_prefix("#1/") {
            let ext_len = ext.trim().parse::<usize>().unwrap_or(0).min(member_size);
            let name_bytes = &data[payload_start..payload_start + ext_len];
            let nul = name_bytes
                .iter()
                .position(|&b| b == 0)
                .unwrap_or(name_bytes.len());
            let name = std::str::from_utf8(&name_bytes[..nul]).unwrap_or("");
            (
                payload_start + ext_len,
                name.starts_with("__.SYMDEF") || name == "/" || name == "//",
            )
        } else {
            (
                payload_start,
                raw_name.starts_with("__.SYMDEF") || raw_name == "/" || raw_name == "//",
            )
        };
        if !is_symtab && data_start < payload_end {
            if is_llvm_bitcode_magic(&data[data_start..payload_end]) {
                has_bitcode = true;
            }
            member_spans.push((data_start, payload_end));
        }
        let aligned = member_size.saturating_add(member_size & 1);
        let Some(next_pos) = payload_start.checked_add(aligned) else {
            break;
        };
        pos = next_pos;
    }

    if has_bitcode {
        if !allow_bitcode_recompile {
            bail!(
                "LLVM bitcode archive {} cannot be recompiled outside full macOS Simulator builds",
                src.display()
            );
        }
        return recompile_bitcode_arm64_archive_for_ios_simulator(
            src,
            dest,
            &data,
            &member_spans,
            deployment_target,
        );
    }

    let mut retagged_members = 0usize;
    for (start, end) in member_spans {
        retagged_members += retag_macho64_arm64_member_in_place(&mut data[start..end]);
    }

    fs::write(dest, &data)
        .with_context(|| format!("writing retagged simulator archive {}", dest.display()))?;
    Ok(retagged_members)
}

/// Recompiles LLVM bitcode members (and retags any `arm64` Mach-O members) from an `arm64` static
/// archive into native `arm64-apple-ios<deployment_target>-simulator` Mach-O objects and repacks
/// them with `libtool`.
fn recompile_bitcode_arm64_archive_for_ios_simulator(
    src: &Path,
    dest: &Path,
    ar_data: &[u8],
    member_spans: &[(usize, usize)],
    deployment_target: &str,
) -> Result<usize> {
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicU64, Ordering};

    static BITCODE_RETAG_TMP_COUNTER: AtomicU64 = AtomicU64::new(0);

    if member_spans.is_empty() {
        bail!(
            "no archive members found while recompiling LLVM bitcode archive {}",
            src.display()
        );
    }
    let seq = BITCODE_RETAG_TMP_COUNTER.fetch_add(1, Ordering::Relaxed);
    let tmp_dir = std::env::temp_dir().join(format!(
        "unbound_ios_bc_retag_{}_{}",
        std::process::id(),
        seq
    ));
    let _ = fs::remove_dir_all(&tmp_dir);
    fs::create_dir_all(&tmp_dir)?;

    let target_triple = ios_clang_target_triple(IosSdk::Simulator, deployment_target);

    let result = (|| -> Result<usize> {
        let mut work_items: Vec<(usize, PathBuf, PathBuf, bool)> =
            Vec::with_capacity(member_spans.len());
        for (idx, &(start, end)) in member_spans.iter().enumerate() {
            let member = &ar_data[start..end];
            let is_bc = is_llvm_bitcode_magic(member);
            if !is_bc && !is_macho64_arm64_member(member) {
                // Skip non-object archive metadata members so `libtool -static` only sees object files.
                continue;
            }
            let in_path = tmp_dir.join(format!("m_{idx:04}.in"));
            let out_path = tmp_dir.join(format!("m_{idx:04}.o"));
            if is_bc {
                fs::write(&in_path, member)?;
            } else {
                let mut buf = member.to_vec();
                retag_macho64_arm64_member_in_place(&mut buf);
                fs::write(&out_path, &buf)?;
            }
            work_items.push((idx, in_path, out_path, is_bc));
        }
        if work_items.is_empty() {
            bail!(
                "no bitcode or arm64 Mach-O members found while recompiling {}",
                src.display()
            );
        }

        let bc_errors: Vec<String> = work_items
            .par_iter()
            .filter(|(_, _, _, is_bc)| *is_bc)
            .filter_map(|(idx, in_path, out_path, _)| {
                let mut cmd = Command::new("xcrun");
                clear_xcode_phase_env(&mut cmd);
                let status = cmd
                    .args([
                        "--sdk",
                        "iphonesimulator",
                        "clang",
                        "-x",
                        "ir",
                        "-target",
                        &target_triple,
                        "-O2",
                        "-Wno-override-module",
                        "-c",
                    ])
                    .arg(in_path)
                    .arg("-o")
                    .arg(out_path)
                    .output();
                match status {
                    Ok(out) if out.status.success() => None,
                    Ok(out) => Some(format!(
                        "member #{idx}: {}",
                        String::from_utf8_lossy(&out.stderr).trim()
                    )),
                    Err(e) => Some(format!("member #{idx}: failed to spawn xcrun clang: {e}")),
                }
            })
            .collect();
        if !bc_errors.is_empty() {
            bail!(
                "failed to recompile LLVM bitcode archive {} for iOS Simulator: {}",
                src.display(),
                bc_errors.join("; ")
            );
        }

        let mut cmd = Command::new("xcrun");
        clear_xcode_phase_env(&mut cmd);
        cmd.args(["libtool", "-static", "-o"]).arg(dest);
        for (_, _, out_path, _) in &work_items {
            cmd.arg(out_path);
        }
        let out = cmd
            .output()
            .with_context(|| format!("running xcrun libtool for {}", dest.display()))?;
        if !out.status.success() {
            bail!(
                "xcrun libtool failed for {}: {}",
                dest.display(),
                String::from_utf8_lossy(&out.stderr).trim()
            );
        }
        Ok(work_items.len())
    })();

    let _ = fs::remove_dir_all(&tmp_dir);
    result
}

// =============================================================================
// `GoogleService-Info.plist` Detection & `Info.plist` Merging
// =============================================================================

/// Searches `Assets/` for Firebase's `GoogleService-Info.plist`.
pub fn find_google_service_info_plist(project_root: &Path) -> Option<PathBuf> {
    let preferred = [
        project_root.join("Assets/GoogleService-Info.plist"),
        project_root.join("Assets/StreamingAssets/GoogleService-Info.plist"),
        project_root.join("Assets/Plugins/iOS/GoogleService-Info.plist"),
    ];
    for p in preferred {
        if p.is_file() {
            return Some(p);
        }
    }
    let assets_dir = project_root.join("Assets");
    if !assets_dir.is_dir() {
        return None;
    }
    let mut found = Vec::new();
    for entry in WalkDir::new(&assets_dir).into_iter().filter_map(|e| e.ok()) {
        if entry.file_type().is_file()
            && entry
                .file_name()
                .to_str()
                .is_some_and(|n| n == "GoogleService-Info.plist")
        {
            found.push(entry.path().to_path_buf());
        }
    }
    found.sort();
    found.into_iter().next()
}

/// Searches `Assets/` for standard AdMob / AppLovin MAX iOS settings assets defining
/// `adMobIosAppId` or `googleMobileAdsIOSAppId` (e.g. `ca-app-pub-...~...`).
fn find_admob_ios_app_id(project_root: &Path) -> Option<String> {
    let assets_dir = project_root.join("Assets");
    if !assets_dir.is_dir() {
        return None;
    }
    let mut candidates = Vec::new();
    for entry in WalkDir::new(&assets_dir).into_iter().filter_map(|e| e.ok()) {
        if !entry.file_type().is_file() {
            continue;
        }
        let Some(name) = entry.file_name().to_str() else {
            continue;
        };
        if name.eq_ignore_ascii_case("AppLovinSettings.asset")
            || name.eq_ignore_ascii_case("GoogleMobileAdsSettings.asset")
        {
            candidates.push(entry.path().to_path_buf());
        }
    }
    candidates.sort();
    for path in candidates {
        let Ok(text) = fs::read_to_string(&path) else {
            continue;
        };
        for line in text.lines() {
            let trimmed = line.trim();
            for key in ["adMobIosAppId:", "googleMobileAdsIOSAppId:"] {
                if let Some(rest) = trimmed.strip_prefix(key) {
                    let val = rest.trim().trim_matches('"').trim_matches('\'').trim();
                    if !val.is_empty() {
                        return Some(val.to_string());
                    }
                }
            }
        }
    }
    None
}

/// Generates the app's `Info.plist`, merging any overrides from `Assets/Plugins/iOS/Info.plist`.
#[allow(clippy::too_many_arguments)]
pub fn generate_merged_info_plist(
    project_root: &Path,
    product_name: &str,
    bundle_id: &str,
    version_name: &str,
    build_number: &str,
    deployment_target: &str,
    orientations: &[&str],
    use_launch_storyboard: bool,
    use_fallback_bundle_icons: bool,
) -> String {
    let mut entries: BTreeMap<String, String> = BTreeMap::new();
    entries.insert(
        "CFBundleDevelopmentRegion".into(),
        "<string>en</string>".into(),
    );
    entries.insert(
        "CFBundleDisplayName".into(),
        format!("<string>{}</string>", xml_escape(product_name)),
    );
    entries.insert(
        "CFBundleExecutable".into(),
        "<string>$(EXECUTABLE_NAME)</string>".into(),
    );
    entries.insert(
        "CFBundleIdentifier".into(),
        format!("<string>{}</string>", xml_escape(bundle_id)),
    );
    entries.insert(
        "CFBundleInfoDictionaryVersion".into(),
        "<string>6.0</string>".into(),
    );
    entries.insert(
        "CFBundleName".into(),
        format!("<string>{}</string>", xml_escape(product_name)),
    );
    entries.insert("CFBundlePackageType".into(), "<string>APPL</string>".into());
    entries.insert(
        "CFBundleShortVersionString".into(),
        format!("<string>{}</string>", xml_escape(version_name)),
    );
    entries.insert(
        "CFBundleVersion".into(),
        format!("<string>{}</string>", xml_escape(build_number)),
    );
    entries.insert("LSRequiresIPhoneOS".into(), "<true/>".into());
    entries.insert(
        "MinimumOSVersion".into(),
        format!("<string>{}</string>", xml_escape(deployment_target)),
    );
    if use_launch_storyboard {
        entries.insert(
            "UILaunchStoryboardName".into(),
            "<string>LaunchScreen</string>".into(),
        );
    } else {
        entries.insert("UILaunchScreen".into(), "<dict/>".into());
    }
    if use_fallback_bundle_icons {
        entries.insert(
            "CFBundleIcons".into(),
            "<dict>\n\t\t<key>CFBundlePrimaryIcon</key>\n\t\t<dict>\n\t\t\t<key>CFBundleIconFiles</key>\n\t\t\t<array>\n\t\t\t\t<string>AppIcon60x60</string>\n\t\t\t</array>\n\t\t</dict>\n\t</dict>".into(),
        );
        entries.insert(
            "CFBundleIcons~ipad".into(),
            "<dict>\n\t\t<key>CFBundlePrimaryIcon</key>\n\t\t<dict>\n\t\t\t<key>CFBundleIconFiles</key>\n\t\t\t<array>\n\t\t\t\t<string>AppIcon76x76</string>\n\t\t\t\t<string>AppIcon83.5x83.5</string>\n\t\t\t</array>\n\t\t</dict>\n\t</dict>".into(),
        );
    }
    entries.insert(
        "UIRequiredDeviceCapabilities".into(),
        "<array>\n\t\t<string>arm64</string>\n\t\t<string>metal</string>\n\t</array>".into(),
    );
    entries.insert("UIRequiresFullScreen".into(), "<true/>".into());

    if let Some(initial_orientation) = orientations.first() {
        entries.insert(
            "UIInterfaceOrientation".into(),
            format!("<string>{initial_orientation}</string>"),
        );
    }
    let orient_items = orientations
        .iter()
        .map(|o| format!("\t\t<string>{o}</string>"))
        .collect::<Vec<_>>()
        .join("\n");
    let orient_array = format!("<array>\n{orient_items}\n\t</array>");
    entries.insert(
        "UISupportedInterfaceOrientations".into(),
        orient_array.clone(),
    );
    entries.insert("UISupportedInterfaceOrientations~ipad".into(), orient_array);

    // Merge user/SDK overrides from `Assets/Plugins/iOS/Info.plist` if present.
    let override_path = project_root.join("Assets/Plugins/iOS/Info.plist");
    if let Ok(override_xml) = fs::read_to_string(&override_path) {
        for (k, v) in parse_plist_top_level_dict(&override_xml) {
            entries.insert(k, v);
        }
    }

    // If Google Mobile Ads / AppLovin MAX settings declare an iOS AdMob App ID and Info.plist
    // does not already set `GADApplicationIdentifier`, merge it automatically so the Google Mobile
    // Ads SDK does not abort launch with `GADInvalidInitializationException`.
    if !entries.contains_key("GADApplicationIdentifier")
        && let Some(app_id) = find_admob_ios_app_id(project_root)
    {
        entries.insert(
            "GADApplicationIdentifier".into(),
            format!("<string>{}</string>", xml_escape(&app_id)),
        );
    }

    let mut out = String::new();
    out.push_str("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
    out.push_str(
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n",
    );
    out.push_str("<plist version=\"1.0\">\n<dict>\n");
    for (key, value_xml) in &entries {
        out.push_str(&format!("\t<key>{}</key>\n", xml_escape(key)));
        out.push_str(&format!("\t{value_xml}\n"));
    }
    out.push_str("</dict>\n</plist>\n");
    out
}

/// Parses top-level `<key>...</key><value>...</value>` pairs from an XML `.plist` `<dict>`.
pub fn parse_plist_top_level_dict(plist_xml: &str) -> Vec<(String, String)> {
    let clean = strip_xml_comments(plist_xml);
    let Some(dict_start_rel) = clean.find("<dict>") else {
        return Vec::new();
    };
    let body_start = dict_start_rel + "<dict>".len();
    let Some(dict_end_rel) = clean.rfind("</dict>") else {
        return Vec::new();
    };
    if dict_end_rel <= body_start {
        return Vec::new();
    }
    let body = &clean[body_start..dict_end_rel];
    let mut pairs = Vec::new();
    let mut pos = 0;

    while pos < body.len() {
        let Some(k_rel) = body[pos..].find("<key>") else {
            break;
        };
        let k_start = pos + k_rel + "<key>".len();
        let Some(k_end_rel) = body[k_start..].find("</key>") else {
            break;
        };
        let key = body[k_start..k_start + k_end_rel].trim().to_string();
        let after_key = k_start + k_end_rel + "</key>".len();

        let Some(val_rel) = body[after_key..].find('<') else {
            break;
        };
        let val_start = after_key + val_rel;
        let Some((val_xml, next_pos)) = consume_xml_node(&body[val_start..]) else {
            break;
        };
        if !key.is_empty() {
            pairs.push((key, val_xml.trim().to_string()));
        }
        pos = val_start + next_pos;
    }
    pairs
}

fn consume_xml_node(s: &str) -> Option<(&str, usize)> {
    if !s.starts_with('<') {
        return None;
    }
    let open_end = s.find('>')?;
    let open_tag = &s[..=open_end];
    if open_tag.ends_with("/>") {
        return Some((open_tag, open_end + 1));
    }
    let tag_name = open_tag[1..open_end]
        .split_whitespace()
        .next()
        .unwrap_or("");
    if tag_name.is_empty() {
        return None;
    }
    let open_pat = format!("<{tag_name}");
    let close_pat = format!("</{tag_name}>");
    let mut depth = 1usize;
    let mut scan = open_end + 1;
    while depth > 0 && scan < s.len() {
        let next_open = s[scan..].find(&open_pat).and_then(|o| {
            let abs = scan + o;
            let ch = s[abs + open_pat.len()..].chars().next();
            matches!(ch, Some(' ' | '\t' | '\r' | '\n' | '/' | '>')).then_some(abs)
        });
        let next_close = s[scan..].find(&close_pat).map(|c| scan + c);
        match (next_open, next_close) {
            (Some(o), Some(c)) if o < c => {
                let end = s[o..].find('>')?;
                if !s[o..o + end].trim_end().ends_with('/') {
                    depth += 1;
                }
                scan = o + end + 1;
            }
            (_, Some(c)) => {
                depth -= 1;
                scan = c + close_pat.len();
            }
            _ => return None,
        }
    }
    if depth == 0 {
        Some((&s[..scan], scan))
    } else {
        None
    }
}

// =============================================================================
// Main `unbound build ios` Orchestrator
// =============================================================================

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct IosScriptEntry {
    pub assembly: String,
    pub namespace: String,
    pub class_name: String,
    pub execution_order: i32,
}

#[derive(Debug, Serialize)]
struct IosRuntimeManifest {
    product_name: String,
    bundle_identifier: String,
    version_name: String,
    build_number: String,
    unity_version: String,
    deployment_target: String,
    clear_color: [f32; 4],
    orientation: String,
    scenes: Vec<String>,
    managed_assemblies: Vec<String>,
    root_assemblies: Vec<String>,
    script_map: BTreeMap<String, IosScriptEntry>,
    plugin_dll_guids: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    assembly_references: BTreeMap<String, Vec<String>>,
    native_plugins: Vec<String>,
    asset_index: String,
    resources_index: String,
}

pub fn build_ios(args: &IosBuildArgs) -> Result<()> {
    build_ios_with_runtime(
        args,
        crate::execute_method::RuntimeHandle::Owned(None),
        false,
    )
}

/// Deferred CocoaPods + `xcodebuild` + `.app`/`.ipa` finalization state returned by
/// [`generate_ios_xcode_project`] so `BuildPipeline.BuildPlayer(BuildTarget.iOS)` callers can
/// complete custom post-build Xcode/Info.plist/Podfile mutations before `pod install` and
/// `xcodebuild` compile the `.app`.
pub(crate) struct IosXcodeFinalizePlan {
    pub(crate) xcode_dir: PathBuf,
    pub(crate) out_dir: PathBuf,
    pub(crate) ipa_out_path: Option<PathBuf>,
    pub(crate) sdk: IosSdk,
    pub(crate) mode: IosBuildMode,
    pub(crate) config_name: &'static str,
    pub(crate) product_name: String,
    pub(crate) deployment_target: String,
    pub(crate) team_id: Option<String>,
    pub(crate) team_id_explicit: bool,
    pub(crate) staged_local_pods: Option<BTreeMap<String, String>>,
    pub(crate) wants_pod_install: bool,
    pub(crate) pod_install_explicit: bool,
    pub(crate) no_pod_install: bool,
    pub(crate) no_xcodebuild: bool,
    pub(crate) pod_bin: Option<PathBuf>,
    pub(crate) start: Instant,
}

pub(crate) fn build_ios_with_runtime(
    args: &IosBuildArgs,
    managed_runtime: crate::execute_method::RuntimeHandle<'_>,
    from_build_pipeline: bool,
) -> Result<()> {
    if let Some(plan) = generate_ios_xcode_project(args, managed_runtime, from_build_pipeline)? {
        finalize_ios_xcode_project(&plan)?;
    }
    Ok(())
}

pub(crate) fn generate_ios_xcode_project(
    args: &IosBuildArgs,
    mut managed_runtime: crate::execute_method::RuntimeHandle<'_>,
    from_build_pipeline: bool,
) -> Result<Option<IosXcodeFinalizePlan>> {
    let start = Instant::now();
    let host_os = crate::targets::current_host_os();
    let mode = validate_ios_build_host(host_os, args)?;
    let sdk = resolve_sdk(args, mode);
    let config_name = if args.release { "Release" } else { "Debug" };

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

    let mut _preloaded_native_api: Option<Box<unbound_runtime::native_api::NativeApi>> = None;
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
            bundle_id: args.bundle_id.clone(),
            skip_scripts: args.skip_scripts,
            no_build_callbacks: args.no_build_callbacks,
            run_build_callbacks: args.run_build_callbacks,
            simulator: args.simulator,
            device: args.device,
            ipa: args.ipa,
            deployment_target: args.deployment_target.clone(),
            team_id: args.team_id.clone(),
            export_xcode: args.export_xcode,
            no_xcodebuild: args.no_xcodebuild,
            pod_install: args.pod_install,
            no_pod_install: args.no_pod_install,
            ..Default::default()
        };
        match crate::execute_method::try_run_build_player_handler(
            &project,
            "iOS",
            crate::execute_method::BUILD_TARGET_IOS,
            crate::execute_method::BUILD_TARGET_GROUP_IOS,
            &args.out,
            &args.scenes,
            !args.release,
            &args.extra_scripting_defines,
            overrides,
            owned_slot,
        )? {
            crate::execute_method::BuildHandlerCheck::Handled(_) => return Ok(None),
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

    let product_name = if project.settings.product_name.trim().is_empty() {
        project_root
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("UnboundApp")
            .to_string()
    } else {
        project.settings.product_name.trim().to_string()
    };
    let bundle_id = args
        .bundle_id
        .clone()
        .or_else(|| project.settings.identifier_for("iOS").map(str::to_string))
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| sanitize_bundle_id(&project.settings.company_name, &product_name));
    let version_name = if project.settings.bundle_version.trim().is_empty() {
        "1.0.0".to_string()
    } else {
        project.settings.bundle_version.trim().to_string()
    };
    let build_number = if project.settings.ios_build_number.trim().is_empty() {
        "1".to_string()
    } else {
        project.settings.ios_build_number.trim().to_string()
    };
    let base_deployment_target = args.deployment_target.clone().unwrap_or_else(|| {
        if project.settings.ios_target_os_version.trim().is_empty() {
            "15.0".to_string()
        } else {
            project.settings.ios_target_os_version.trim().to_string()
        }
    });
    let explicit_team_id = args
        .team_id
        .as_deref()
        .map(str::trim)
        .filter(|t| !t.is_empty())
        .map(ToString::to_string);
    let team_id_explicit = explicit_team_id.is_some();
    let team_id = explicit_team_id.or_else(|| {
        let t = project.settings.apple_developer_team_id.trim();
        (!t.is_empty()).then(|| t.to_string())
    });

    let (out_dir, ipa_out_path) = resolve_output_paths(&args.out, args.ipa, &product_name);
    crate::build_desktop::validate_output_not_inside_project_sources(&project_root, &out_dir)?;
    let xcode_dir = match mode {
        IosBuildMode::ExportXcodeProject => out_dir.clone(),
        IosBuildMode::FullMacOsBuild => out_dir.join("XcodeProject"),
    };
    fs::create_dir_all(&xcode_dir)?;

    let toolchain = match mode {
        IosBuildMode::FullMacOsBuild => {
            let tc = IosToolchain::discover(sdk)?;
            println!(
                "Building iOS ({}, {config_name}) for '{}' ({bundle_id}) using {} ({})",
                sdk.xcode_sdk_name(),
                product_name,
                tc.xcode_version,
                tc.sdk_path.display()
            );
            Some(tc)
        }
        IosBuildMode::ExportXcodeProject => {
            println!(
                "Exporting portable iOS Xcode project ({}, {config_name}) for '{}' ({bundle_id}) on {host_os}...",
                sdk.xcode_sdk_name(),
                product_name,
            );
            None
        }
    };

    // 1. Discover & invoke Editor Preprocess build callbacks (BuildTarget.iOS), running
    //    [InitializeOnLoad] / [InitializeOnLoadMethod] before preprocess hooks so SDKs that
    //    dynamically activate iOS native libraries via PluginImporter update .meta files prior to
    //    plugin scanning.
    let callbacks = if let Some(preloaded) = preloaded_callbacks {
        preloaded
    } else {
        prepare_ios_build_callbacks(&project, args, sdk, &mut managed_runtime)?
    };
    let mut additional_streaming_assets = Vec::new();
    let mut excluded_plugins = callbacks.excluded_plugins.clone();
    if callbacks.has_preprocess() {
        let rt = managed_runtime.get_or_init()?;
        let pre = crate::build_callbacks::invoke_build_callbacks_detailed(
            rt,
            "preprocess",
            "iOS",
            Some(sdk.unity_sdk_version()),
            &xcode_dir,
            None,
            args.release,
            false,
            0,
            start.elapsed().as_secs_f64() * 1000.0,
            true,
        )?;
        println!("Ran {} iOS preprocess callback(s)", pre.invoked.len());
        additional_streaming_assets = pre.additional_streaming_assets;
        excluded_plugins = pre.excluded_plugins;
    }

    // 2. Scan EDM4U `<iosPods>`, `Assets/Plugins/iOS/` + UPM native plugins, and `GoogleService-Info.plist`.
    let edm_ios = scan_edm4u_ios_pods_with_packages(&project_root, &project.packages)?;
    let deployment_target = edm_ios.effective_deployment_target(&base_deployment_target);
    let allow_bitcode_recompile = cfg!(target_os = "macos") && mode == IosBuildMode::FullMacOsBuild;
    let (mut ios_plugins, mut skipped_sim_archives) = scan_ios_plugins_with_skipped(
        &project_root,
        &project.packages,
        sdk,
        true,
        allow_bitcode_recompile,
        &excluded_plugins,
    )?;
    let excluded_plugin_count = filter_excluded_ios_plugins(&mut ios_plugins, &excluded_plugins);
    let ios_plugin_sources: Vec<PathBuf> =
        ios_plugins.iter().map(|p| p.source_path.clone()).collect();
    crate::package_gate::verify_player_outputs(&project, &ios_plugin_sources)?;
    if !excluded_plugins.is_empty() {
        println!(
            "Applied {} PluginImporter.SetIncludeInBuildDelegate exclusion(s) ({} post-filtered)",
            excluded_plugins.len(),
            excluded_plugin_count
        );
    }
    let google_service_plist = find_google_service_info_plist(&project_root);

    if !edm_ios.is_empty() {
        println!(
            "EDM4U iOS: {} pod(s) from {} *Dependencies.xml file(s)",
            edm_ios.pods.len(),
            edm_ios.source_files.len()
        );
    }
    if !ios_plugins.is_empty() {
        println!("iOS native plugins: {} item(s)", ios_plugins.len());
    }
    if let Some(gs) = &google_service_plist {
        println!("Firebase config: {}", gs.display());
    }

    // 3. Pack Data/unbound/ (scenes, assets, shaders, manifest). Compiled managed `.dll`s are
    //    staged outside `Data/` (`out_dir/ManagedBuild` on full macOS builds, or
    //    `xcode_dir/UnboundManaged/Assemblies` on portable Xcode exports) because NativeAOT
    //    compiles them into `libunbound_managed.a` and iOS never loads IL assemblies from disk.
    let data_dir = xcode_dir.join("Data");
    let unbound_data_dir = data_dir.join("unbound");
    let scenes_out_dir = unbound_data_dir.join("scenes");
    let managed_out_dir = match mode {
        IosBuildMode::ExportXcodeProject => {
            let export_managed_root = xcode_dir.join("UnboundManaged");
            if export_managed_root.exists() {
                fs::remove_dir_all(&export_managed_root)?;
            }
            export_managed_root.join("Assemblies")
        }
        IosBuildMode::FullMacOsBuild => {
            let dir = out_dir.join("ManagedBuild");
            if dir.exists() {
                fs::remove_dir_all(&dir)?;
            }
            dir
        }
    };
    if data_dir.exists() {
        fs::remove_dir_all(&data_dir)?;
    }
    fs::create_dir_all(&scenes_out_dir)?;

    let (mut packed_scenes, clear_color) =
        pack_ios_scenes(&project, &scenes_out_dir, &args.scenes)?;
    let streaming_src = project_root.join("Assets/StreamingAssets");
    let raw_dst = data_dir.join("Raw");
    if streaming_src.is_dir() {
        copy_dir_skip_meta(&streaming_src, &raw_dst)?;
        let streaming_aa_ios = streaming_src.join("aa/iOS");
        if streaming_aa_ios.is_dir() {
            println!(
                "Packed Addressables iOS payload from {}",
                streaming_aa_ios.display()
            );
        }
    }
    let extra_ios_streaming = crate::build_callbacks::stage_additional_streaming_assets(
        &additional_streaming_assets,
        &raw_dst,
    )?;
    if extra_ios_streaming > 0 {
        println!(
            "Packed {extra_ios_streaming} additional iOS StreamingAssets file(s) from build processors"
        );
    }
    // Pack Addressables iOS catalog/bundles if built under Unbound's Library or project Library.
    let aa_lib_candidates = [
        project
            .unbound_dir()
            .join("Library/com.unity.addressables/aa/iOS"),
        project_root.join("Library/com.unity.addressables/aa/iOS"),
    ];
    for aa_lib_root in aa_lib_candidates {
        if aa_lib_root.is_dir() {
            if aa_lib_root.join("settings.json").is_file() {
                let aa_dst = raw_dst.join("aa");
                if !aa_dst.join("settings.json").is_file() {
                    copy_dir_skip_meta(&aa_lib_root, &aa_dst)?;
                    println!(
                        "Packed Addressables iOS payload from {}",
                        aa_lib_root.display()
                    );
                }
                break;
            } else {
                let aa_dst = raw_dst.join("aa/iOS");
                if !aa_dst.exists() {
                    copy_dir_skip_meta(&aa_lib_root, &aa_dst)?;
                    println!(
                        "Packed Addressables iOS payload from {}",
                        aa_lib_root.display()
                    );
                }
                break;
            }
        }
    }
    let asset_summary = if let Some(runtime) = managed_runtime.as_ref() {
        let mut import_scripted = |reqs: &[crate::build_ios_assets::ScriptedIosAssetRequest]| -> Result<BTreeMap<String, (i64, String)>> {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct ImportedItem {
                guid: String,
                main_file_id: i64,
                yaml: String,
            }
            #[derive(Deserialize)]
            struct Resp {
                #[serde(default)]
                assets: Vec<ImportedItem>,
            }
            let resp: Resp = runtime.call("import-scripted-assets", &json!({ "assets": reqs }))?;
            let mut out = BTreeMap::new();
            for item in resp.assets {
                out.insert(item.guid.to_ascii_lowercase(), (item.main_file_id, item.yaml));
            }
            if !out.is_empty() {
                println!("Imported {} ScriptedImporter asset(s) for iOS", out.len());
            }
            Ok(out)
        };
        crate::build_ios_assets::pack_ios_assets_with_scenes(
            &project,
            &unbound_data_dir,
            &args.scenes,
            Some(&mut import_scripted),
        )?
    } else {
        crate::build_ios_assets::pack_ios_assets_with_scenes(
            &project,
            &unbound_data_dir,
            &args.scenes,
            None,
        )?
    };
    println!(
        "Packed iOS assets: textures={} (ASTC={}, cache_hits={}, {:.1} KiB -> {:.1} KiB), models={} (cache_hits={}), materials={}, sprites={}, resources={}, docs={}",
        asset_summary.texture_count,
        asset_summary.astc_texture_count,
        asset_summary.texture_cache_hits,
        asset_summary.texture_raw_bytes as f64 / 1024.0,
        asset_summary.texture_packed_bytes as f64 / 1024.0,
        asset_summary.model_count,
        asset_summary.model_cache_hits,
        asset_summary.material_count,
        asset_summary.sprite_count,
        asset_summary.resource_count,
        asset_summary.packed_doc_count,
    );
    let compiled_managed = if args.skip_scripts {
        IosCompiledManaged::default()
    } else {
        compile_ios_scripts(
            &project,
            &managed_out_dir,
            &scenes_out_dir,
            &asset_summary.reachable_guids,
            &asset_summary.serialize_reference_types,
            args.release,
            &args.extra_scripting_defines,
            &mut managed_runtime,
        )?
    };
    dedup_baked_ios_scenes(&unbound_data_dir, &mut packed_scenes);

    let manifest = IosRuntimeManifest {
        product_name: product_name.clone(),
        bundle_identifier: bundle_id.clone(),
        version_name: version_name.clone(),
        build_number: build_number.clone(),
        unity_version: project.version.to_string(),
        deployment_target: deployment_target.clone(),
        clear_color,
        orientation: orientation_label(project.settings.default_orientation).to_string(),
        scenes: packed_scenes,
        managed_assemblies: compiled_managed.packed_paths.clone(),
        root_assemblies: if compiled_managed.initializer_assemblies.is_empty() {
            compiled_managed.root_assembly_names.clone()
        } else {
            compiled_managed.initializer_assemblies.clone()
        },
        script_map: compiled_managed.script_map.clone(),
        plugin_dll_guids: compiled_managed.plugin_dll_guids.clone(),
        assembly_references: compiled_managed.assembly_references.clone(),
        native_plugins: ios_plugins.iter().map(|p| p.rel_path.clone()).collect(),
        asset_index: "assets/index.json".to_string(),
        resources_index: "resources.json".to_string(),
    };
    fs::write(
        unbound_data_dir.join("manifest.json"),
        serde_json::to_string_pretty(&manifest)?,
    )?;

    let shader_bundle_path = unbound_data_dir.join("shaders.ushader");
    let shader_summary = crate::shader_precompile::precompile_project_shaders(
        &project,
        &crate::shader_precompile::PrecompileTarget {
            target_name: "ios",
            device: unbound_graphics::GraphicsDevice::Metal,
            extra_shader_files: Vec::new(),
        },
        &shader_bundle_path,
    )?;
    println!(
        "Precompiled iOS shaders: shaders={}, variants={}, size={:.1} KiB{}",
        shader_summary.shader_count,
        shader_summary.variant_count,
        shader_summary.bundle_bytes as f64 / 1024.0,
        if shader_summary.from_cache {
            " (cached)"
        } else {
            ""
        }
    );

    // 4. Native iOS static libraries (`Libraries/libunbound_ios.a`, NativeAOT managed static
    //    libraries, and static PhysX 4.1) on macOS, OR portable staging of NativeAOT inputs +
    //    Xcode Run Script materialization on cross-OS Xcode project exports.
    let libs_dir = xcode_dir.join("Libraries");
    fs::create_dir_all(&libs_dir)?;
    let (lib_size, has_managed_aot, has_physx) = match toolchain.as_ref() {
        Some(tc) => {
            let staticlib = build_unbound_ios_staticlib(tc, sdk, args.release)?;
            let dest_lib = libs_dir.join("libunbound_ios.a");
            fs::copy(&staticlib, &dest_lib).with_context(|| {
                format!("copying {} to {}", staticlib.display(), dest_lib.display())
            })?;
            let lib_size = fs::metadata(&dest_lib)?.len();
            println!(
                "Built libunbound_ios.a ({}, {:.2} MiB)",
                sdk.rust_target(),
                lib_size as f64 / (1024.0 * 1024.0)
            );

            let has_managed_aot = if args.skip_scripts {
                false
            } else {
                let managed_aot = build_managed_ios_aot(
                    tc,
                    sdk,
                    args.release,
                    &out_dir,
                    &libs_dir,
                    &compiled_managed,
                )?;
                println!(
                    "Built NativeAOT managed runtime ({}, libunbound_managed.a={:.2} MiB, bootstrap={:.1} KiB)",
                    sdk.dotnet_rid(),
                    managed_aot.managed_lib_bytes as f64 / (1024.0 * 1024.0),
                    managed_aot.bootstrap_lib_bytes as f64 / 1024.0,
                );
                true
            };
            let has_physx = if has_managed_aot {
                let repo_root = find_unbound_repo_root()?;
                stage_ios_physx(&repo_root, tc, sdk, &deployment_target, &libs_dir)?;
                true
            } else {
                false
            };
            (lib_size, has_managed_aot, has_physx)
        }
        None => {
            clear_stale_exported_ios_libs(&libs_dir)?;
            let has_managed_aot = !args.skip_scripts;
            let has_physx = has_managed_aot;
            let mut required_libraries = vec!["Libraries/libunbound_ios.a".to_string()];
            if has_managed_aot {
                required_libraries.push("Libraries/libunbound_managed.a".to_string());
                required_libraries.push("Libraries/libunbound_managed_bootstrap.a".to_string());
            }
            if has_physx {
                required_libraries.push("Libraries/libunbound_physx.a".to_string());
            }
            let export_manifest = IosExportManifest {
                schema_version: 1,
                export_host_os: host_os.to_string(),
                product_name: product_name.clone(),
                bundle_identifier: bundle_id.clone(),
                sdk: sdk.xcode_sdk_name().to_string(),
                configuration: config_name.to_string(),
                deployment_target: deployment_target.clone(),
                has_managed_aot,
                has_physx,
                precompiled_native_libs: false,
                required_libraries,
                managed_assemblies: compiled_managed.packed_paths.clone(),
            };
            stage_portable_managed_aot_inputs(&xcode_dir, &compiled_managed, &export_manifest)?;
            write_export_build_scripts_and_readme(
                &xcode_dir,
                &export_manifest,
                !edm_ios.is_empty(),
            )?;
            (0u64, has_managed_aot, has_physx)
        }
    };

    // 5. Generate Xcode project (`Unity-iPhone.xcodeproj`, `Classes/`, `Info.plist`, `Podfile`).
    let orientations = supported_orientations(
        project.settings.default_orientation,
        project.settings.autorotate,
    );
    let launch_storyboard_path = xcode_dir.join("LaunchScreen.storyboard");
    fs::write(&launch_storyboard_path, LAUNCH_SCREEN_STORYBOARD)?;
    generate_ios_app_icon_catalog(&project_root, &xcode_dir)?;
    let (compile_launch_storyboard, compile_asset_catalog) = if host_os == "macos" {
        let storyboard_ok =
            can_compile_launch_storyboard(&launch_storyboard_path, &deployment_target);
        if !storyboard_ok {
            tracing::warn!(
                "ibtool cannot compile LaunchScreen.storyboard with the installed Xcode SDK runtime; \
                 falling back to UILaunchScreen dictionary in Info.plist"
            );
        }
        let catalog_ok =
            can_compile_asset_catalog(&xcode_dir.join("Images.xcassets"), &deployment_target);
        (storyboard_ok, catalog_ok)
    } else {
        (true, true)
    };
    let fallback_bundle_icons = if compile_asset_catalog {
        Vec::new()
    } else {
        tracing::warn!(
            "actool cannot compile Images.xcassets with the installed Xcode SDK runtime; \
             bundling pre-sized AppIcon PNGs with CFBundleIcons in Info.plist"
        );
        generate_fallback_bundle_app_icons(&xcode_dir)?
    };
    let info_plist = generate_merged_info_plist(
        &project_root,
        &product_name,
        &bundle_id,
        &version_name,
        &build_number,
        &deployment_target,
        &orientations,
        compile_launch_storyboard,
        !fallback_bundle_icons.is_empty(),
    );
    fs::write(xcode_dir.join("Info.plist"), &info_plist)?;

    if let Some(gs_src) = &google_service_plist {
        fs::copy(gs_src, xcode_dir.join("GoogleService-Info.plist"))?;
    }

    let podfile_path = xcode_dir.join("Podfile");
    let mut staged_local_pods: Option<BTreeMap<String, String>> = None;
    if !edm_ios.is_empty() {
        let podfile_contents = match mode {
            IosBuildMode::ExportXcodeProject => {
                let staged_pods = stage_local_pods_for_export(&edm_ios, &project_root, &xcode_dir)?;
                let contents = generate_podfile_with_local_overrides(
                    &edm_ios,
                    &deployment_target,
                    None,
                    Some(&staged_pods),
                );
                staged_local_pods = Some(staged_pods);
                contents
            }
            IosBuildMode::FullMacOsBuild => {
                generate_podfile_for_project(&edm_ios, &deployment_target, Some(&project_root))
            }
        };
        fs::write(&podfile_path, podfile_contents)?;
    }

    let mut staged_plugins = stage_ios_plugins(
        &xcode_dir,
        &ios_plugins,
        &deployment_target,
        allow_bitcode_recompile,
        &mut skipped_sim_archives,
    )?;
    if sdk == IosSdk::Simulator && has_managed_aot && !skipped_sim_archives.is_empty() {
        let sim_stub = match mode {
            IosBuildMode::FullMacOsBuild => generate_sim_skipped_archive_stubs(
                &xcode_dir,
                &libs_dir.join("libunbound_managed.a"),
                &skipped_sim_archives,
            )?,
            IosBuildMode::ExportXcodeProject => {
                stage_sim_skipped_stubs_for_export(&xcode_dir, &skipped_sim_archives)?
            }
        };
        if let Some(sim_stub) = sim_stub {
            staged_plugins.push(sim_stub);
        }
    }
    if sdk == IosSdk::Simulator && mode == IosBuildMode::FullMacOsBuild {
        staged_plugins.push(write_sim_postprocess_stubs_mm(
            &xcode_dir,
            &BTreeMap::new(),
        )?);
    }
    write_unity_ios_runtime_sources(&xcode_dir)?;
    generate_xcode_project(
        &xcode_dir,
        &XcodeProjectSpec {
            product_name: &product_name,
            bundle_id: &bundle_id,
            version_name: &version_name,
            build_number: &build_number,
            deployment_target: &deployment_target,
            team_id: team_id.as_deref(),
            has_google_service_plist: google_service_plist.is_some(),
            has_managed_aot,
            has_physx,
            compile_launch_storyboard,
            compile_asset_catalog,
            fallback_bundle_icons: &fallback_bundle_icons,
            staged_plugins: &staged_plugins,
            needs_native_lib_build_phase: mode == IosBuildMode::ExportXcodeProject,
        },
    )?;

    // 6. Invoke Editor Postprocess build callbacks (allows PBXProject / PlistDocument patching
    //    before `pod install` and `xcodebuild` run). Remove any stale `Pods/` left from a prior
    //    build into the same output directory when CocoaPods is about to regenerate it, so
    //    postprocessors see a clean pre-CocoaPods project just like a fresh export.
    let pod_bin = match toolchain.as_ref() {
        Some(tc) => tc.pod_bin.clone(),
        None if args.pod_install => crate::build_ios_assets::find_pod_executable(),
        None => None,
    };
    let wants_pod_install = !args.no_pod_install
        && match mode {
            IosBuildMode::ExportXcodeProject => args.pod_install,
            IosBuildMode::FullMacOsBuild => {
                args.pod_install || (pod_bin.is_some() && !args.no_xcodebuild)
            }
        };
    if wants_pod_install && podfile_path.is_file() {
        let stale_pods = xcode_dir.join("Pods");
        if stale_pods.is_dir() {
            let _ = fs::remove_dir_all(&stale_pods);
        }
    }
    if callbacks.has_postprocess() {
        let rt = managed_runtime.get_or_init()?;
        let invoked = invoke_ios_build_callbacks(
            rt,
            "postprocess",
            sdk,
            &xcode_dir,
            args.release,
            lib_size,
            start.elapsed().as_secs_f64() * 1000.0,
            true,
        )?;
        println!("Ran {} iOS postprocess callback(s)", invoked.len());
    }
    Ok(Some(IosXcodeFinalizePlan {
        xcode_dir,
        out_dir,
        ipa_out_path,
        sdk,
        mode,
        config_name,
        product_name,
        deployment_target,
        team_id,
        team_id_explicit,
        staged_local_pods,
        wants_pod_install,
        pod_install_explicit: args.pod_install,
        no_pod_install: args.no_pod_install,
        no_xcodebuild: args.no_xcodebuild,
        pod_bin,
        start,
    }))
}

/// Returns `true` when `xcodebuild` output indicates an iOS code-signing or provisioning-profile
/// failure (for example, a project's committed `appleDeveloperTeamID` has no matching profile or
/// signing certificate installed on the current macOS host).
fn is_xcode_code_signing_error(log: &str) -> bool {
    const SIGNING_ERROR_MARKERS: &[&str] = &[
        "error: No profiles for '",
        "error: No signing certificate ",
        "error: Automatic signing is disabled",
        "error: Signing for \"",
        "requires a provisioning profile",
        "doesn't include signing certificate",
        "Code Signing Error:",
    ];
    SIGNING_ERROR_MARKERS.iter().any(|m| log.contains(m))
        || (log.contains("Provisioning profile \"")
            && (log.contains("doesn't match")
                || log.contains("doesn't support")
                || log.contains("cannot be used")
                || log.contains("has expired")))
}

fn should_retry_unsigned_device_build(
    sdk: IosSdk,
    team_id: Option<&str>,
    team_id_explicit: bool,
    log: &str,
) -> bool {
    sdk == IosSdk::Device
        && team_id.is_some()
        && !team_id_explicit
        && is_xcode_code_signing_error(log)
}

pub(crate) fn finalize_ios_xcode_project(plan: &IosXcodeFinalizePlan) -> Result<()> {
    let xcode_dir = &plan.xcode_dir;
    let out_dir = &plan.out_dir;
    let sdk = plan.sdk;
    let mode = plan.mode;
    let config_name = plan.config_name;
    let product_name = &plan.product_name;
    let deployment_target = &plan.deployment_target;
    let podfile_path = xcode_dir.join("Podfile");

    if podfile_path.is_file() {
        let pbxproj_path = xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj");
        let pbxproj = fs::read_to_string(&pbxproj_path).unwrap_or_default();
        let podfile_raw = fs::read_to_string(&podfile_path)?;
        if let Some(reconciled) = reconcile_postprocess_podfile(
            &podfile_raw,
            &pbxproj,
            deployment_target,
            plan.staged_local_pods.as_ref(),
        ) {
            let merged_target = !pbxproj_has_native_target(&pbxproj, "UnityFramework")
                && podfile_raw.contains("UnityFramework")
                && !reconciled.contains("UnityFramework");
            fs::write(&podfile_path, reconciled)?;
            if merged_target {
                println!(
                    "Reconciled postprocess Podfile target 'UnityFramework' -> 'Unity-iPhone' (single-target Xcode project)"
                );
            } else {
                println!("Restored staged LocalPods paths in postprocess Podfile");
            }
        }
    }

    let mut postprocess_exports: BTreeMap<String, SimExportKind> = BTreeMap::new();
    let mut postprocess_stubbed: BTreeMap<String, SimExportKind> = BTreeMap::new();
    let mut skipped_postprocess_count = 0usize;
    if mode == IosBuildMode::FullMacOsBuild {
        let skipped_postprocess = sanitize_postprocess_pbxproj(xcode_dir, sdk)?;
        if sdk == IosSdk::Simulator {
            skipped_postprocess_count = skipped_postprocess.len();
            if !skipped_postprocess.is_empty() {
                for bin in &skipped_postprocess {
                    extract_defined_sim_exports_from_binary(bin, &mut postprocess_exports);
                }
                let managed_lib = xcode_dir.join("Libraries/libunbound_managed.a");
                if let Ok(needed) = undefined_c_exports_in_managed_lib(&managed_lib) {
                    for c_name in needed {
                        let raw = format!("_{c_name}");
                        if let Some(&kind) = postprocess_exports.get(&raw) {
                            postprocess_stubbed.insert(raw, kind);
                        }
                    }
                }
                if !postprocess_stubbed.is_empty() {
                    let _ = write_sim_postprocess_stubs_mm(xcode_dir, &postprocess_stubbed)?;
                    println!(
                        "Pre-generated {} weak Simulator stub(s) for {} postprocess device-only binary(ies)",
                        postprocess_stubbed.len(),
                        skipped_postprocess_count
                    );
                }
            }
        }
        let pbxproj_path = xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj");
        if let Ok(pbx_after_sanitize) = fs::read_to_string(&pbxproj_path)
            && pbxproj_has_all_load(&pbx_after_sanitize)
        {
            let _ = deduplicate_staged_plugin_archives_for_all_load(xcode_dir)?;
        }
    }

    // 7. CocoaPods install (`--pod-install`, or auto-detected on macOS when `Podfile` + `pod` CLI exist).
    let should_run_pods = podfile_path.is_file() && plan.wants_pod_install;
    let mut use_workspace = false;
    if should_run_pods {
        if let Some(pod_bin) = &plan.pod_bin {
            println!(
                "Running `pod install` ({}) in {}...",
                pod_bin.display(),
                xcode_dir.display()
            );
            let mut last_output = None;
            let max_attempts = 5u32;
            static POD_CURL_HOME_COUNTER: std::sync::atomic::AtomicU64 =
                std::sync::atomic::AtomicU64::new(0);
            struct TempDirGuard(Option<PathBuf>);
            impl Drop for TempDirGuard {
                fn drop(&mut self) {
                    if let Some(dir) = self.0.take() {
                        let _ = fs::remove_dir_all(dir);
                    }
                }
            }
            let curl_home_seq =
                POD_CURL_HOME_COUNTER.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            let http1_curl_home = std::env::temp_dir().join(format!(
                "unbound-pod-curl-{}-{curl_home_seq}",
                std::process::id()
            ));
            let mut curl_home_guard = TempDirGuard(None);
            let mut created_curl_home = false;
            let caller_set_curl_home = std::env::var_os("CURL_HOME").is_some();
            for attempt in 1..=max_attempts {
                let mut pod_cmd = Command::new(pod_bin);
                pod_cmd
                    .arg("install")
                    .current_dir(xcode_dir)
                    .env("LANG", "en_US.UTF-8")
                    .env("LC_ALL", "en_US.UTF-8");
                // After an HTTP/2 mid-transfer drop, fall back to HTTP/1.1 via a temporary
                // `.curlrc` when the caller did not specify a custom `CURL_HOME`.
                if attempt >= 2 && !caller_set_curl_home {
                    if !created_curl_home && fs::create_dir_all(&http1_curl_home).is_ok() {
                        curl_home_guard.0 = Some(http1_curl_home.clone());
                        if fs::write(http1_curl_home.join(".curlrc"), "http1.1\n").is_ok() {
                            created_curl_home = true;
                        }
                    }
                    if created_curl_home {
                        pod_cmd.env("CURL_HOME", &http1_curl_home);
                    }
                }
                if let Some(pod_dir) = pod_bin.parent() {
                    let current_path = std::env::var_os("PATH").unwrap_or_default();
                    let mut paths: Vec<PathBuf> = std::env::split_paths(&current_path).collect();
                    if !paths.iter().any(|p| p == pod_dir) {
                        paths.insert(0, pod_dir.to_path_buf());
                        if let Ok(joined) = std::env::join_paths(&paths) {
                            pod_cmd.env("PATH", joined);
                        }
                    }
                }
                let output = pod_cmd.output().context("running `pod install`")?;
                if output.status.success() {
                    last_output = Some(output);
                    break;
                }
                let combined = format!(
                    "{}\n{}",
                    String::from_utf8_lossy(&output.stdout),
                    String::from_utf8_lossy(&output.stderr)
                );
                let transient_net = is_transient_pod_network_error(&combined);
                last_output = Some(output);
                if !transient_net || attempt == max_attempts {
                    break;
                }
                if caller_set_curl_home {
                    println!(
                        "`pod install` hit transient network transfer drop (attempt {attempt}/{max_attempts}); retrying..."
                    );
                } else {
                    println!(
                        "`pod install` hit transient network transfer drop (attempt {attempt}/{max_attempts}); retrying with HTTP/1.1..."
                    );
                }
                std::thread::sleep(std::time::Duration::from_secs(u64::from(attempt) * 2));
            }
            drop(curl_home_guard);
            let output = last_output.expect("pod install ran at least once");
            if !output.status.success() {
                let stdout = String::from_utf8_lossy(&output.stdout);
                let stderr = String::from_utf8_lossy(&output.stderr);
                bail!(
                    "`pod install` exited with status {}:\n{}\n{}",
                    output.status,
                    tail_lines(&stdout, 40),
                    tail_lines(&stderr, 40),
                );
            }
            if xcode_dir.join("Unity-iPhone.xcworkspace").is_dir() {
                use_workspace = true;
                println!("Generated Unity-iPhone.xcworkspace via CocoaPods");
            }
        } else if plan.pod_install_explicit {
            bail!("--pod-install requested, but `pod` (CocoaPods) was not found");
        }
    } else if xcode_dir.join("Unity-iPhone.xcworkspace").is_dir() && !plan.no_pod_install {
        use_workspace = true;
    }

    if mode == IosBuildMode::ExportXcodeProject {
        println!(
            "Exported portable iOS Xcode project at {} in {:.1}s",
            xcode_dir.display(),
            plan.start.elapsed().as_secs_f64()
        );
        if podfile_path.is_file() && !use_workspace {
            println!(
                "Next steps on macOS: run `pod install` in {} then open Unity-iPhone.xcworkspace in Xcode (or build with xcodebuild).",
                xcode_dir.display()
            );
        } else {
            println!(
                "Next steps on macOS: open {}/Unity-iPhone.xcodeproj in Xcode (or run xcodebuild).",
                xcode_dir.display()
            );
        }
        return Ok(());
    }

    if plan.no_xcodebuild {
        println!(
            "Generated iOS Xcode project at {} (skipped xcodebuild)",
            xcode_dir.display()
        );
        return Ok(());
    }

    // 8. Compile & link the iOS `.app` bundle via `xcodebuild`.
    let build_products_root = out_dir.join("BuildProducts");
    let obj_root = out_dir.join("BuildIntermediates");

    let run_target_build = |proj_rel: &str,
                            target_name: &str,
                            force_unsigned: bool|
     -> std::result::Result<(), (anyhow::Error, String)> {
        let mut cmd = Command::new("xcodebuild");
        cmd.args([
            "-project",
            proj_rel,
            "-target",
            target_name,
            "-sdk",
            sdk.xcode_sdk_name(),
            "-configuration",
            config_name,
        ])
        .arg(format!("SYMROOT={}", build_products_root.display()))
        .arg(format!("OBJROOT={}", obj_root.display()))
        .args(["ARCHS=arm64", "ONLY_ACTIVE_ARCH=NO"]);
        if force_unsigned || sdk == IosSdk::Simulator || plan.team_id.is_none() {
            cmd.args([
                "CODE_SIGNING_ALLOWED=NO",
                "CODE_SIGNING_REQUIRED=NO",
                "CODE_SIGN_IDENTITY=",
            ]);
        }
        cmd.arg("build").current_dir(xcode_dir);
        let output = cmd
            .output()
            .context("running xcodebuild")
            .map_err(|e| (e, String::new()))?;
        if !output.status.success() {
            let stderr = String::from_utf8_lossy(&output.stderr);
            let stdout = String::from_utf8_lossy(&output.stdout);
            let full_log = format!("{stdout}\n{stderr}");
            let err = anyhow::anyhow!(
                "xcodebuild ({proj_rel} / {target_name}) failed ({}):\n{}\n{}",
                output.status,
                tail_lines(&stdout, 60),
                tail_lines(&stderr, 60)
            );
            return Err((err, full_log));
        }
        Ok(())
    };

    let mut pods_built = false;
    let mut workspace_missing_dest = false;
    let mut run_unity_app_build =
        |force_unsigned: bool| -> std::result::Result<PathBuf, (anyhow::Error, String)> {
            let mut resolved_products =
                build_products_root.join(sdk.build_products_subdir(config_name));
            if use_workspace && !workspace_missing_dest {
                let destination = match sdk {
                    IosSdk::Simulator => "generic/platform=iOS Simulator",
                    IosSdk::Device => "generic/platform=iOS",
                };
                let mut cmd = Command::new("xcodebuild");
                cmd.args([
                    "-workspace",
                    "Unity-iPhone.xcworkspace",
                    "-scheme",
                    "Unity-iPhone",
                    "-destination",
                    destination,
                    "-sdk",
                    sdk.xcode_sdk_name(),
                    "-configuration",
                    config_name,
                    "-derivedDataPath",
                ])
                .arg(out_dir.join("DerivedData"))
                .args(["ARCHS=arm64", "ONLY_ACTIVE_ARCH=NO"]);
                if force_unsigned || sdk == IosSdk::Simulator || plan.team_id.is_none() {
                    cmd.args([
                        "CODE_SIGNING_ALLOWED=NO",
                        "CODE_SIGNING_REQUIRED=NO",
                        "CODE_SIGN_IDENTITY=",
                    ]);
                }
                cmd.arg("build").current_dir(xcode_dir);

                println!(
                    "Invoking xcodebuild -workspace Unity-iPhone.xcworkspace ({}, {config_name})...",
                    sdk.xcode_sdk_name()
                );
                let output = cmd
                    .output()
                    .context("running xcodebuild -workspace")
                    .map_err(|e| (e, String::new()))?;
                if output.status.success() {
                    resolved_products = out_dir
                        .join("DerivedData/Build/Products")
                        .join(sdk.build_products_subdir(config_name));
                } else {
                    let stderr = String::from_utf8_lossy(&output.stderr);
                    let stdout = String::from_utf8_lossy(&output.stdout);
                    let missing_dest = output.status.code() == Some(70)
                        && (stderr.contains("Unable to find a destination")
                            || stderr.contains("Found no destinations"));
                    if missing_dest && xcode_dir.join("Pods/Pods.xcodeproj").is_dir() {
                        workspace_missing_dest = true;
                        if !pods_built {
                            println!(
                                "Xcode scheme destination unavailable for this SDK runtime; building Pods-Unity-iPhone + Unity-iPhone targets directly..."
                            );
                            run_target_build(
                                "Pods/Pods.xcodeproj",
                                "Pods-Unity-iPhone",
                                force_unsigned,
                            )?;
                            pods_built = true;
                        }
                        run_target_build("Unity-iPhone.xcodeproj", "Unity-iPhone", force_unsigned)?;
                    } else {
                        let full_log = format!("{stdout}\n{stderr}");
                        let err = anyhow::anyhow!(
                            "xcodebuild failed ({}):\n{}\n{}",
                            output.status,
                            tail_lines(&stdout, 60),
                            tail_lines(&stderr, 60)
                        );
                        return Err((err, full_log));
                    }
                }
            } else if use_workspace && workspace_missing_dest {
                if !pods_built && xcode_dir.join("Pods/Pods.xcodeproj").is_dir() {
                    run_target_build("Pods/Pods.xcodeproj", "Pods-Unity-iPhone", force_unsigned)?;
                    pods_built = true;
                }
                run_target_build("Unity-iPhone.xcodeproj", "Unity-iPhone", force_unsigned)?;
            } else {
                println!(
                    "Invoking xcodebuild ({}, {config_name})...",
                    sdk.xcode_sdk_name()
                );
                run_target_build("Unity-iPhone.xcodeproj", "Unity-iPhone", force_unsigned)?;
            }
            Ok(resolved_products)
        };

    let products_dir = match run_unity_app_build(false) {
        Ok(dir) => dir,
        Err((err, full_log)) => {
            if should_retry_unsigned_device_build(
                sdk,
                plan.team_id.as_deref(),
                plan.team_id_explicit,
                &full_log,
            ) {
                eprintln!(
                    "Warning: iOS code signing failed for project team '{}' (no matching signing certificate/provisioning profile on this host); retrying unsigned device build (CODE_SIGNING_ALLOWED=NO). Pass --team-id <TEAM> to require signed device builds.",
                    plan.team_id.as_deref().unwrap_or("<project>")
                );
                run_unity_app_build(true).map_err(|(retry_err, _)| retry_err)?
            } else {
                let undefs = if sdk == IosSdk::Simulator && !postprocess_exports.is_empty() {
                    parse_ld_undefined_symbols(&full_log)
                } else {
                    BTreeSet::new()
                };
                if !undefs.is_empty() && undefs.iter().all(|s| postprocess_exports.contains_key(s))
                {
                    let mut newly_added = 0usize;
                    for sym in &undefs {
                        if let Some(&kind) = postprocess_exports.get(sym)
                            && postprocess_stubbed.insert(sym.clone(), kind).is_none()
                        {
                            newly_added += 1;
                        }
                    }
                    if newly_added > 0 {
                        let _ = write_sim_postprocess_stubs_mm(xcode_dir, &postprocess_stubbed)?;
                        println!(
                            "Generated {} weak Simulator stub(s) for {} postprocess device-only binary(ies); relinking...",
                            postprocess_stubbed.len(),
                            skipped_postprocess_count
                        );
                        run_unity_app_build(false).map_err(|(retry_err, _)| retry_err)?
                    } else {
                        return Err(err);
                    }
                } else {
                    return Err(err);
                }
            }
        }
    };
    let built_app = products_dir.join(format!("{product_name}.app"));
    let built_app = if built_app.is_dir() {
        built_app
    } else {
        let fallback = products_dir.join("Unity-iPhone.app");
        if fallback.is_dir() {
            fallback
        } else {
            bail!(
                "xcodebuild succeeded, but expected .app bundle was not found at {}",
                built_app.display()
            );
        }
    };

    let final_app = out_dir.join(
        built_app
            .file_name()
            .unwrap_or_else(|| std::ffi::OsStr::new("Unity-iPhone.app")),
    );
    if final_app.exists() {
        fs::remove_dir_all(&final_app)?;
    }
    copy_dir_recursive(&built_app, &final_app)?;
    let app_size = dir_size(&final_app)?;
    println!(
        "Built iOS app bundle: {} ({:.2} MiB) in {:.1}s",
        final_app.display(),
        app_size as f64 / (1024.0 * 1024.0),
        plan.start.elapsed().as_secs_f64()
    );

    // 9. Optional `.ipa` archive (`Payload/<App>.app`).
    if let Some(ipa_path) = &plan.ipa_out_path {
        package_ipa(&final_app, ipa_path)?;
        let ipa_size = fs::metadata(ipa_path)?.len();
        println!(
            "Packaged iOS .ipa: {} ({:.2} MiB)",
            ipa_path.display(),
            ipa_size as f64 / (1024.0 * 1024.0)
        );
    }

    Ok(())
}

/// Materializes native iOS static libraries (`libunbound_ios.a`, NativeAOT managed static
/// libraries, and static PhysX 4.1) inside a previously exported Xcode project directory on macOS.
/// Invoked automatically by `Scripts/build_unbound_ios_libs.sh` during Xcode builds or directly via
/// `unbound build ios --build-exported-libs <xcode_dir>`.
pub fn build_exported_ios_libs(args: &IosExportedLibsArgs) -> Result<()> {
    let host_os = crate::targets::current_host_os();
    if host_os != "macos" {
        bail!(
            "`unbound build ios --build-exported-libs` requires a macOS host with Xcode installed \
             (current host: {host_os})."
        );
    }
    let xcode_dir = fs::canonicalize(&args.xcode_dir).with_context(|| {
        format!(
            "opening exported Xcode project directory at {}",
            args.xcode_dir.display()
        )
    })?;
    let manifest_path = xcode_dir.join("UnboundManaged/export-manifest.json");
    if !manifest_path.is_file() {
        bail!(
            "Missing {} — '{}' does not appear to be an Unbound exported iOS Xcode project.",
            manifest_path.display(),
            xcode_dir.display()
        );
    }
    let manifest_text = fs::read_to_string(&manifest_path)
        .with_context(|| format!("reading {}", manifest_path.display()))?;
    let manifest: IosExportManifest = serde_json::from_str(&manifest_text)
        .with_context(|| format!("parsing {}", manifest_path.display()))?;

    let sdk = if args.device {
        IosSdk::Device
    } else if args.simulator {
        IosSdk::Simulator
    } else if manifest.sdk.eq_ignore_ascii_case("iphonesimulator") {
        IosSdk::Simulator
    } else {
        IosSdk::Device
    };
    let release = args
        .release
        .unwrap_or_else(|| !manifest.configuration.eq_ignore_ascii_case("Debug"));
    let config_name = if release { "Release" } else { "Debug" };

    let toolchain = IosToolchain::discover(sdk)?;
    println!(
        "Materializing Unbound iOS static libraries ({}, {config_name}) for '{}' in {}...",
        sdk.xcode_sdk_name(),
        manifest.product_name,
        xcode_dir.display()
    );

    let libs_dir = xcode_dir.join("Libraries");
    fs::create_dir_all(&libs_dir)?;

    let staticlib = build_unbound_ios_staticlib(&toolchain, sdk, release)?;
    let dest_lib = libs_dir.join("libunbound_ios.a");
    fs::copy(&staticlib, &dest_lib)
        .with_context(|| format!("copying {} to {}", staticlib.display(), dest_lib.display()))?;
    let lib_size = fs::metadata(&dest_lib)?.len();
    println!(
        "Built libunbound_ios.a ({}, {:.2} MiB)",
        sdk.rust_target(),
        lib_size as f64 / (1024.0 * 1024.0)
    );

    if manifest.has_managed_aot {
        let props_path = xcode_dir.join("UnboundManaged/ios_game.props");
        if !props_path.is_file() {
            bail!(
                "Missing {} required to build NativeAOT managed static libraries.",
                props_path.display()
            );
        }
        let managed_aot =
            publish_unbound_ios_host_from_props(&toolchain, sdk, release, &props_path, &libs_dir)?;
        println!(
            "Built NativeAOT managed runtime ({}, libunbound_managed.a={:.2} MiB, bootstrap={:.1} KiB)",
            sdk.dotnet_rid(),
            managed_aot.managed_lib_bytes as f64 / (1024.0 * 1024.0),
            managed_aot.bootstrap_lib_bytes as f64 / 1024.0,
        );
        if sdk == IosSdk::Simulator {
            materialize_sim_skipped_stubs_for_export(
                &xcode_dir,
                &libs_dir.join("libunbound_managed.a"),
            )?;
        } else if xcode_dir.join(SIM_SKIPPED_STUBS_REL_PATH).is_file() {
            // Never keep Simulator weak stubs populated when rebuilding for a physical device.
            write_sim_skipped_stubs_c(&xcode_dir, &BTreeSet::new())?;
        }
    }

    if manifest.has_physx {
        let repo_root = find_unbound_repo_root()?;
        stage_ios_physx(
            &repo_root,
            &toolchain,
            sdk,
            &manifest.deployment_target,
            &libs_dir,
        )?;
    }

    fs::write(
        libs_dir.join(".unbound_sdk_stamp"),
        format!("{}|{config_name}\n", sdk.xcode_sdk_name()),
    )?;
    Ok(())
}

fn resolve_sdk(args: &IosBuildArgs, mode: IosBuildMode) -> IosSdk {
    if args.device {
        IosSdk::Device
    } else if args.simulator {
        IosSdk::Simulator
    } else if mode == IosBuildMode::ExportXcodeProject
        || args.ipa
        || args
            .out
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("ipa"))
    {
        IosSdk::Device
    } else {
        IosSdk::Simulator
    }
}

fn resolve_output_paths(
    out: &Path,
    ipa_flag: bool,
    product_name: &str,
) -> (PathBuf, Option<PathBuf>) {
    if out
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("ipa"))
    {
        let dir = out
            .parent()
            .filter(|p| !p.as_os_str().is_empty())
            .unwrap_or_else(|| Path::new("."))
            .join(format!("{}_build", sanitize_filename(product_name)));
        (dir, Some(out.to_path_buf()))
    } else if ipa_flag {
        let ipa = out.join(format!("{}.ipa", sanitize_filename(product_name)));
        (out.to_path_buf(), Some(ipa))
    } else {
        (out.to_path_buf(), None)
    }
}

/// Strips Xcode Run Script build phase SDK/toolchain/MSBuild-colliding variables from host-invoked
/// `cargo` / `dotnet` subprocesses. Xcode's `PhaseScriptExecution` exports hundreds of build
/// settings into the environment (including `SDKROOT` and `TARGETNAME`, which MSBuild imports
/// case-insensitively as `$(TargetName)`), so when running inside an Xcode build phase we rebuild
/// a clean host environment from an allow-list of system, Rust, .NET, proxy, and Unbound variables.
const XCODE_PHASE_ENV_VARS_TO_CLEAR: &[&str] = &[
    "SDKROOT",
    "IPHONEOS_DEPLOYMENT_TARGET",
    "MACOSX_DEPLOYMENT_TARGET",
    "PLATFORM_NAME",
    "TARGETNAME",
    "TARGET_NAME",
    "ARCHS",
    "VALID_ARCHS",
    "CC",
    "CXX",
    "CFLAGS",
    "CXXFLAGS",
    "LDFLAGS",
];

fn is_preserved_host_env_var(key: &str) -> bool {
    matches!(
        key,
        "PATH"
            | "HOME"
            | "USER"
            | "LOGNAME"
            | "SHELL"
            | "TMPDIR"
            | "TERM"
            | "TZ"
            | "LANG"
            | "DEVELOPER_DIR"
            | "SSH_AUTH_SOCK"
            | "RUSTFLAGS"
            | "RUST_LOG"
            | "RUST_BACKTRACE"
            | "HTTP_PROXY"
            | "HTTPS_PROXY"
            | "ALL_PROXY"
            | "NO_PROXY"
            | "http_proxy"
            | "https_proxy"
            | "all_proxy"
            | "no_proxy"
            | "SSL_CERT_FILE"
            | "SSL_CERT_DIR"
            | "REQUESTS_CA_BUNDLE"
            | "CURL_CA_BUNDLE"
            | "MSBuildEnableWorkloadResolver"
    ) || key.starts_with("LC_")
        || key.starts_with("XDG_")
        || key.starts_with("CARGO_")
        || key.starts_with("RUSTUP_")
        || key.starts_with("RUSTC")
        || key.starts_with("DOTNET_")
        || key.starts_with("NUGET_")
        || key.starts_with("MSBUILDSDKRESOLVER_")
        || key.starts_with("UNBOUND_")
        || key.starts_with("FORGE_")
        || key.starts_with("KACHE_")
        || key.starts_with("SCCACHE_")
}

fn clear_xcode_phase_env(cmd: &mut Command) {
    clear_xcode_phase_env_from(cmd, std::env::vars_os());
}

fn clear_xcode_phase_env_from<I>(cmd: &mut Command, parent_env: I)
where
    I: IntoIterator<Item = (std::ffi::OsString, std::ffi::OsString)>,
{
    let vars: Vec<(std::ffi::OsString, std::ffi::OsString)> = parent_env.into_iter().collect();
    let in_xcode_phase = vars.iter().any(|(k, _)| {
        let k = k.to_string_lossy();
        k == "XCODE_VERSION_ACTUAL" || k == "TARGETNAME" || k == "XCODE_PRODUCT_BUILD_VERSION"
    });
    if in_xcode_phase {
        cmd.env_clear();
        for (k, v) in vars {
            if is_preserved_host_env_var(&k.to_string_lossy()) {
                cmd.env(k, v);
            }
        }
    } else {
        for key in XCODE_PHASE_ENV_VARS_TO_CLEAR {
            cmd.env_remove(key);
        }
    }
}

fn build_unbound_ios_staticlib(
    toolchain: &IosToolchain,
    sdk: IosSdk,
    release: bool,
) -> Result<PathBuf> {
    let repo_root = find_unbound_repo_root()?;
    let target = sdk.rust_target();
    let profile = if release { "ios-release" } else { "dev" };
    let profile_dir = if release { "ios-release" } else { "debug" };

    println!("Cross-compiling crates/unbound-ios for {target} (profile={profile})...");
    let mut cmd = Command::new(&toolchain.cargo_bin);
    cmd.current_dir(&repo_root)
        .arg("build")
        .arg("--manifest-path")
        .arg(repo_root.join("Cargo.toml"))
        .args(["-p", "unbound-ios", "--target", target, "--locked"]);
    clear_xcode_phase_env(&mut cmd);
    if release {
        cmd.args(["--profile", "ios-release"]);
    }

    let status = cmd
        .status()
        .with_context(|| format!("running cargo build for {target}"))?;
    if !status.success() {
        bail!("cargo build -p unbound-ios --target {target} failed with {status}");
    }

    let target_root = std::env::var_os("CARGO_TARGET_DIR")
        .filter(|v| !v.is_empty())
        .map(PathBuf::from)
        .map(|td| {
            if td.is_absolute() {
                td
            } else {
                repo_root.join(td)
            }
        })
        .unwrap_or_else(|| repo_root.join("target"));
    let lib = target_root
        .join(target)
        .join(profile_dir)
        .join("libunbound_ios.a");
    if !lib.is_file() {
        bail!(
            "cargo build succeeded, but {} was not produced",
            lib.display()
        );
    }
    Ok(lib)
}

fn find_unbound_repo_root() -> Result<PathBuf> {
    let env_override = std::env::var_os("UNBOUND_REPO_ROOT")
        .filter(|v| !v.is_empty())
        .map(PathBuf::from);
    find_unbound_repo_root_with_override(env_override)
}

fn find_unbound_repo_root_with_override(env_override: Option<PathBuf>) -> Result<PathBuf> {
    if let Some(root) = env_override
        && root.join("crates/unbound-ios/Cargo.toml").is_file()
    {
        return Ok(root);
    }
    let manifest_dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    if let Some(root) = manifest_dir.parent().and_then(Path::parent)
        && root.join("crates/unbound-ios/Cargo.toml").is_file()
    {
        return Ok(root.to_path_buf());
    }
    let cwd = std::env::current_dir()?;
    if cwd.join("crates/unbound-ios/Cargo.toml").is_file() {
        return Ok(cwd);
    }
    bail!(
        "could not locate Unbound workspace containing crates/unbound-ios/Cargo.toml \
         (set UNBOUND_REPO_ROOT=/path/to/unbound)"
    );
}

/// Removes stale Unbound-generated static archives and SDK stamps from `Libraries/` during
/// `--export-xcode` re-exports so Xcode never silently links outdated C# AOT libraries.
fn clear_stale_exported_ios_libs(libs_dir: &Path) -> Result<()> {
    for file_name in [
        "libunbound_ios.a",
        "libunbound_managed.a",
        "libunbound_managed_bootstrap.a",
        "libunbound_physx.a",
        ".unbound_sdk_stamp",
    ] {
        let path = libs_dir.join(file_name);
        if path.is_file() {
            fs::remove_file(&path)
                .with_context(|| format!("removing stale exported library {}", path.display()))?;
        }
    }
    Ok(())
}

// =============================================================================
// Scene Packing, Script Compilation, and Build Callbacks
// =============================================================================

/// Parsed `<assembly>` rule from one or more Unity `link.xml` files.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct UnityLinkAssemblyRule {
    pub preserve_all: bool,
    /// `type_fullname` -> preserve mode (`"all"`, `"fields"`, `"methods"`, `"nothing"`).
    pub types: BTreeMap<String, String>,
}

/// Aggregated Unity `link.xml` preservation rules scanned from `Assets/` and `Packages/`.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct UnityLinkRules {
    /// Keyed by lowercase simple assembly name (version/culture/token stripped).
    pub assemblies: BTreeMap<String, UnityLinkAssemblyRule>,
    pub source_files: Vec<PathBuf>,
}

fn normalize_link_assembly_name(raw: &str) -> String {
    let simple = raw.split(',').next().unwrap_or(raw).trim();
    simple
        .strip_suffix(".dll")
        .or_else(|| simple.strip_suffix(".DLL"))
        .unwrap_or(simple)
        .trim()
        .to_string()
}

fn normalize_link_preserve_mode(raw: Option<&str>) -> &'static str {
    match raw.map(|s| s.trim().to_ascii_lowercase()).as_deref() {
        Some("nothing") => "nothing",
        Some("fields") => "fields",
        Some("methods") => "methods",
        _ => "all",
    }
}

fn merge_preserve_mode(existing: Option<&str>, incoming: &str) -> String {
    match (existing, incoming) {
        (Some("all"), _) | (_, "all") => "all".to_string(),
        (Some("fields"), "methods") | (Some("methods"), "fields") => "all".to_string(),
        (Some("nothing"), other) => other.to_string(),
        (Some(cur), "nothing") => cur.to_string(),
        (Some(cur), _) => cur.to_string(),
        (None, inc) => inc.to_string(),
    }
}

/// Parses one Unity `link.xml` document into `out`.
pub fn parse_unity_link_xml_into(xml: &str, out: &mut UnityLinkRules) {
    let clean = strip_xml_comments(xml);
    for asm_el in extract_xml_elements(&clean, "assembly") {
        let header = opening_tag_slice(&asm_el);
        let Some(raw_name) = extract_xml_attr(header, "fullname") else {
            continue;
        };
        let simple_name = normalize_link_assembly_name(&raw_name);
        if simple_name.is_empty() {
            continue;
        }
        let key = simple_name.to_ascii_lowercase();
        let asm_preserve_attr = extract_xml_attr(header, "preserve");
        let type_els = extract_xml_elements(&asm_el, "type");
        let ns_els = extract_xml_elements(&asm_el, "namespace");

        let rule = out.assemblies.entry(key).or_default();
        if let Some(ref p) = asm_preserve_attr {
            let mode = normalize_link_preserve_mode(Some(p));
            if mode == "all" {
                rule.preserve_all = true;
            }
        } else if type_els.is_empty() && ns_els.is_empty() {
            // Self-closing `<assembly fullname="Foo" />` without children preserves the assembly.
            rule.preserve_all = true;
        }

        for type_el in type_els {
            let th = opening_tag_slice(&type_el);
            let Some(ty_name) = extract_xml_attr(th, "fullname")
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty())
            else {
                continue;
            };
            let mode = normalize_link_preserve_mode(extract_xml_attr(th, "preserve").as_deref());
            let merged = merge_preserve_mode(rule.types.get(&ty_name).map(String::as_str), mode);
            rule.types.insert(ty_name, merged);
        }

        for ns_el in ns_els {
            let nh = opening_tag_slice(&ns_el);
            let Some(ns_name) = extract_xml_attr(nh, "fullname")
                .map(|s| s.trim().trim_end_matches('.').to_string())
                .filter(|s| !s.is_empty())
            else {
                continue;
            };
            let mode = normalize_link_preserve_mode(extract_xml_attr(nh, "preserve").as_deref());
            if mode == "nothing" {
                continue;
            }
            let wildcard = format!("{ns_name}.*");
            let merged = merge_preserve_mode(rule.types.get(&wildcard).map(String::as_str), mode);
            rule.types.insert(wildcard, merged);
        }
    }
}

/// Returns true if a Unity `link.xml` `<type fullname="...">` pattern should be expanded to
/// exact defined type names before NativeAOT trimming. Excludes whole-assembly `*` and leading
/// nested wildcards (`*/Foo*`, `*+Foo*`) which trigger unbounded generic expansion in ILC.
fn is_expandable_link_xml_wildcard(pat: &str) -> bool {
    pat != "*" && pat.contains('*') && !pat.starts_with("*/") && !pat.starts_with("*+")
}

/// Scans `Assets/` and resolved UPM packages for Unity `link.xml` files (excluding `Editor/`,
/// `Tests/`, and hidden directories).
pub fn scan_unity_link_xml(
    project_root: &Path,
    packages: &[unbound_project::packages::Package],
) -> Result<UnityLinkRules> {
    let mut rules = UnityLinkRules::default();
    let mut candidates: Vec<PathBuf> = Vec::new();

    let mut scan_root = |root: &Path| {
        if !root.is_dir() {
            return;
        }
        for entry in WalkDir::new(root)
            .into_iter()
            .filter_entry(|e| {
                if e.depth() == 0 {
                    return true;
                }
                let name = e.file_name().to_string_lossy();
                if e.file_type().is_dir()
                    && (name.starts_with('.')
                        || name.ends_with('~')
                        || name.eq_ignore_ascii_case("Editor")
                        || name.eq_ignore_ascii_case("Tests")
                        || name.eq_ignore_ascii_case("Test"))
                {
                    return false;
                }
                true
            })
            .filter_map(|e| e.ok())
        {
            if entry.file_type().is_file()
                && entry
                    .file_name()
                    .to_str()
                    .is_some_and(|n| n.eq_ignore_ascii_case("link.xml"))
            {
                candidates.push(entry.into_path());
            }
        }
    };

    scan_root(&project_root.join("Assets"));
    let mut visited_roots: BTreeSet<PathBuf> = BTreeSet::new();
    for pkg in packages {
        if visited_roots.insert(pkg.root.clone()) {
            scan_root(&pkg.root);
        }
    }
    let packages_dir = project_root.join("Packages");
    if packages_dir.is_dir() {
        for entry in fs::read_dir(&packages_dir).into_iter().flatten().flatten() {
            let p = entry.path();
            if p.is_dir() && visited_roots.insert(p.clone()) {
                scan_root(&p);
            }
        }
    }

    candidates.sort();
    candidates.dedup();
    for path in candidates {
        if let Ok(xml) = fs::read_to_string(&path) {
            parse_unity_link_xml_into(&xml, &mut rules);
            rules.source_files.push(path);
        }
    }
    Ok(rules)
}

/// Converts aggregated Unity `link.xml` rules into a .NET NativeAOT `<TrimmerRootDescriptor>`
/// XML document, filtering to assemblies present in `available_assemblies` (lowercase -> canonical
/// simple assembly name) so platform-excluded or legacy BCL assemblies never break ILC.
pub fn generate_nativeaot_trim_descriptor(
    rules: &UnityLinkRules,
    available_assemblies: &BTreeMap<String, String>,
) -> Option<String> {
    let mut xml = String::from("<linker>\n");
    let mut emitted_assemblies = 0usize;

    for (lower_asm, rule) in &rules.assemblies {
        let Some(canonical_asm) = available_assemblies.get(lower_asm) else {
            continue;
        };
        if !rule.preserve_all && rule.types.is_empty() {
            continue;
        }
        xml.push_str(&format!(
            "  <assembly fullname=\"{}\">\n",
            xml_escape(canonical_asm)
        ));
        if rule.preserve_all {
            xml.push_str("    <type fullname=\"*\" preserve=\"all\" />\n");
        } else {
            for (ty, mode) in &rule.types {
                // Unity link.xml uses `/` for nested types (e.g. `Outer/Inner`), whereas .NET
                // ILLink/NativeAOT trimmer descriptors use `+` (`Outer+Inner`). Skip leading
                // wildcard nested patterns (`*/Foo*` -> `*+Foo*`) which trigger unbounded generic
                // expansion in NativeAOT ILC.
                let il_ty = ty.replace('/', "+");
                if il_ty.starts_with("*+") {
                    continue;
                }
                xml.push_str(&format!(
                    "    <type fullname=\"{}\" preserve=\"{}\" />\n",
                    xml_escape(&il_ty),
                    xml_escape(mode)
                ));
            }
        }
        xml.push_str("  </assembly>\n");
        emitted_assemblies += 1;
    }

    if emitted_assemblies == 0 {
        None
    } else {
        xml.push_str("</linker>\n");
        Some(xml)
    }
}

fn extract_preserve_derived_attribute_names(source: &str) -> Vec<String> {
    let mut names = Vec::new();
    for line in source.lines() {
        let trimmed = line.trim();
        if !trimmed.contains("PreserveAttribute") || !trimmed.contains("class ") {
            continue;
        }
        let Some(after_class) = trimmed.split("class ").nth(1) else {
            continue;
        };
        let Some((cls_part, base_part)) = after_class.split_once(':') else {
            continue;
        };
        if !base_part
            .split([',', '{', ' ', '\t'])
            .any(|tok| tok == "PreserveAttribute" || tok.ends_with(".PreserveAttribute"))
        {
            continue;
        }
        let cls_name = cls_part.split(['<', ' ', '\t']).next().unwrap_or("").trim();
        if cls_name.is_empty() {
            continue;
        }
        names.push(cls_name.to_string());
        if let Some(short) = cls_name.strip_suffix("Attribute")
            && !short.is_empty()
        {
            names.push(short.to_string());
        }
    }
    names
}

/// Replaces C# comments (`//...`, `/*...*/`), string literals (`"..."`, `@"..."`, `@$"..."`,
/// `$@"..."`), and char literals (`'...'`) with spaces while preserving line breaks so
/// brace-depth tracking and keyword scanning are not fooled by unbalanced braces or `"class "`
/// inside comments or literals.
fn strip_csharp_comments_and_literals(source: &str) -> String {
    let mut out = String::with_capacity(source.len());
    let mut rest = source;
    while !rest.is_empty() {
        if let Some(after) = rest.strip_prefix("//") {
            out.push_str("  ");
            rest = after;
            if let Some(nl) = rest.find('\n') {
                for _ in rest[..nl].chars() {
                    out.push(' ');
                }
                out.push('\n');
                rest = &rest[nl + 1..];
            } else {
                for _ in rest.chars() {
                    out.push(' ');
                }
                rest = "";
            }
        } else if let Some(after) = rest.strip_prefix("/*") {
            out.push_str("  ");
            rest = after;
            let (body, tail) = match rest.find("*/") {
                Some(end) => (&rest[..end], &rest[end + 2..]),
                None => (rest, ""),
            };
            for c in body.chars() {
                out.push(if c == '\n' { '\n' } else { ' ' });
            }
            if !tail.is_empty() || rest.ends_with("*/") {
                out.push_str("  ");
            }
            rest = tail;
        } else if let Some((prefix_len, after)) = rest
            .strip_prefix("@$\"")
            .or_else(|| rest.strip_prefix("$@\""))
            .map(|a| (3, a))
            .or_else(|| rest.strip_prefix("@\"").map(|a| (2, a)))
        {
            for _ in 0..prefix_len {
                out.push(' ');
            }
            rest = after;
            while let Some(c) = rest.chars().next() {
                rest = &rest[c.len_utf8()..];
                if c == '"' {
                    out.push(' ');
                    if let Some(after_esc) = rest.strip_prefix('"') {
                        out.push(' ');
                        rest = after_esc;
                        continue;
                    }
                    break;
                }
                out.push(if c == '\n' { '\n' } else { ' ' });
            }
        } else if let Some(after) = rest.strip_prefix('"') {
            out.push(' ');
            rest = after;
            while let Some(c) = rest.chars().next() {
                rest = &rest[c.len_utf8()..];
                if c == '\\' {
                    out.push(' ');
                    if let Some(esc) = rest.chars().next() {
                        rest = &rest[esc.len_utf8()..];
                        out.push(if esc == '\n' { '\n' } else { ' ' });
                    }
                    continue;
                }
                if c == '"' {
                    out.push(' ');
                    break;
                }
                if c == '\n' {
                    out.push('\n');
                    break;
                }
                out.push(' ');
            }
        } else if let Some(after) = rest.strip_prefix('\'') {
            out.push(' ');
            rest = after;
            while let Some(c) = rest.chars().next() {
                rest = &rest[c.len_utf8()..];
                if c == '\\' {
                    out.push(' ');
                    if let Some(esc) = rest.chars().next() {
                        rest = &rest[esc.len_utf8()..];
                        out.push(if esc == '\n' { '\n' } else { ' ' });
                    }
                    continue;
                }
                if c == '\'' {
                    out.push(' ');
                    break;
                }
                if c == '\n' {
                    out.push('\n');
                    break;
                }
                out.push(' ');
            }
        } else if let Some(c) = rest.chars().next() {
            out.push(c);
            rest = &rest[c.len_utf8()..];
        }
    }
    out
}

fn strip_attribute_brackets(prefix: &str) -> String {
    let mut out = String::with_capacity(prefix.len());
    let mut depth: usize = 0;
    for ch in prefix.chars() {
        match ch {
            '[' => depth += 1,
            ']' => depth = depth.saturating_sub(1),
            _ if depth == 0 => out.push(ch),
            _ => {}
        }
    }
    out
}

/// Extracts `(full_name, simple_name, is_instantiable, bases)` for every `class` declared in a
/// C# source file (both primary file-stem classes and secondary or nested helper classes in
/// multi-type files, such as pooled `MonoBehaviour` components declared alongside their pooler).
fn extract_all_class_bases(
    source: &str,
    namespace: &str,
) -> Vec<(String, String, bool, Vec<String>)> {
    let cleaned = strip_csharp_comments_and_literals(source);
    let mut out = Vec::new();
    let mut brace_depth: usize = 0;
    let mut type_stack: Vec<(String, usize)> = Vec::new();
    let mut pending_push_type: Option<String> = None;

    for line in cleaned.lines() {
        let trimmed = line.trim();
        if !trimmed.is_empty()
            && let Some((prefix, after)) = trimmed.split_once("class ")
            && prefix
                .as_bytes()
                .last()
                .is_none_or(|b| !b.is_ascii_alphanumeric() && *b != b'_' && *b != b'@')
        {
            let prefix_no_attrs = strip_attribute_brackets(prefix);
            if !prefix_no_attrs.contains("where ")
                && !prefix_no_attrs.contains(['=', '(', ';', '?', ':'])
            {
                let header = after.trim_start();
                let raw_ident = header
                    .split(['<', ':', '{', ';', ' ', '\t', '('])
                    .next()
                    .unwrap_or("")
                    .trim();
                if !raw_ident.is_empty()
                    && raw_ident
                        .bytes()
                        .all(|b| b.is_ascii_alphanumeric() || b == b'_')
                {
                    let rest = &header[raw_ident.len()..];
                    let is_generic = rest.trim_start().starts_with('<');
                    let is_abstract = prefix_no_attrs
                        .split_whitespace()
                        .any(|tok| tok == "abstract" || tok == "static");
                    let is_instantiable = !is_generic && !is_abstract;
                    let qual_type = if let Some((parent, _)) = type_stack.last() {
                        format!("{parent}/{raw_ident}")
                    } else if namespace.is_empty() {
                        raw_ident.to_string()
                    } else {
                        format!("{namespace}.{raw_ident}")
                    };
                    if let Some((_, base_part)) = rest.split_once(':') {
                        let base_list = base_part.split(['{', ';']).next().unwrap_or(base_part);
                        let base_list = base_list.split(" where ").next().unwrap_or(base_list);
                        let mut bases = Vec::new();
                        for raw in base_list.split(',') {
                            let tok = raw.split('<').next().unwrap_or(raw).trim();
                            let simple = tok.rsplit('.').next().unwrap_or(tok).trim();
                            if !simple.is_empty()
                                && simple
                                    .bytes()
                                    .all(|b| b.is_ascii_alphanumeric() || b == b'_')
                            {
                                bases.push(simple.to_string());
                            }
                        }
                        if !bases.is_empty() {
                            out.push((
                                qual_type.clone(),
                                raw_ident.to_string(),
                                is_instantiable,
                                bases,
                            ));
                        }
                    }
                    if !trimmed.ends_with(';') {
                        pending_push_type = Some(qual_type);
                    }
                }
            }
        }

        for ch in line.chars() {
            if ch == '{' {
                brace_depth += 1;
                if let Some(ty) = pending_push_type.take() {
                    type_stack.push((ty, brace_depth));
                }
            } else if ch == '}' {
                while type_stack.last().is_some_and(|(_, d)| *d == brace_depth) {
                    type_stack.pop();
                }
                brace_depth = brace_depth.saturating_sub(1);
            }
        }
    }
    out
}

fn extract_first_namespace(source: &str) -> Option<String> {
    for line in source.lines() {
        let code = line.split("//").next().unwrap_or(line).trim();
        let Some(rest) = code.strip_prefix("namespace ") else {
            continue;
        };
        let ns = rest
            .split(['{', ';', ' ', '\t'])
            .next()
            .unwrap_or("")
            .trim();
        if !ns.is_empty()
            && ns
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'.')
        {
            return Some(ns.to_string());
        }
    }
    None
}

/// Extracts all non-static `[Serializable]` / `[System.Serializable]` class/struct full names
/// declared in a C# source file (including generic arity suffixes like ``Foo`2``, abstract bases,
/// nested types such as `Outer+Inner`, and helper data types declared alongside a primary
/// `MonoBehaviour`/`ScriptableObject`).
fn extract_serializable_type_names(source: &str, namespace: &str) -> Vec<String> {
    extract_declared_type_names(source, namespace, true)
}

/// Shared C# type declaration scanner used for `[Serializable]` types and JSON/DataContract
/// DTO files. When `require_serializable_attr` is `true`, only types annotated with
/// `[Serializable]` / `[System.Serializable]` are returned; when `false`, every non-static
/// `class` / `struct` declared in the file (including multi-DTO siblings and nested types) is
/// returned.
fn extract_declared_type_names(
    source: &str,
    namespace: &str,
    require_serializable_attr: bool,
) -> Vec<String> {
    let mut out = Vec::new();
    let mut pending_serializable = false;
    let mut brace_depth: usize = 0;
    // Stack of `(enclosing_type_name, depth_at_which_body_closes)` for nested type qualification.
    let mut type_stack: Vec<(String, usize)> = Vec::new();
    let mut pending_push_type: Option<String> = None;

    for line in source.lines() {
        let code = line.split("//").next().unwrap_or(line);
        let trimmed = code.trim();
        if trimmed.is_empty() {
            continue;
        }
        if require_serializable_attr
            && trimmed.starts_with('[')
            && (trimmed.contains("[Serializable")
                || trimmed.contains("[System.Serializable")
                || trimmed.contains("Serializable]")
                || trimmed
                    .split(|c: char| !c.is_ascii_alphanumeric() && c != '_' && c != '.')
                    .any(|tok| {
                        matches!(
                            tok,
                            "Serializable"
                                | "SerializableAttribute"
                                | "System.Serializable"
                                | "System.SerializableAttribute"
                        )
                    }))
        {
            pending_serializable = true;
        }

        let kw = if trimmed.contains("class ") {
            Some("class ")
        } else if trimmed.contains("struct ") {
            Some("struct ")
        } else {
            None
        };

        if let Some(kw) = kw
            && let Some((prefix, after)) = trimmed.split_once(kw)
            && (prefix.is_empty() || prefix.ends_with(|c: char| c.is_whitespace() || c == ']'))
            && !prefix.contains('"')
            && !prefix.contains("where ")
        {
            let is_static = prefix.split_whitespace().any(|tok| tok == "static");
            let header = after.trim_start();
            let raw_ident = header
                .split(['<', ':', '{', ';', ' ', '\t'])
                .next()
                .unwrap_or("")
                .trim();
            let generic_arity = if let Some(rest) = header.strip_prefix(raw_ident) {
                let rest_trimmed = rest.trim_start();
                if let Some(after_lt) = rest_trimmed.strip_prefix('<') {
                    after_lt.find('>').map(|end| {
                        let params = &after_lt[..end];
                        params.split(',').filter(|p| !p.trim().is_empty()).count()
                    })
                } else {
                    None
                }
            } else {
                None
            };
            let il_name = match generic_arity {
                Some(arity) if arity > 0 => format!("{raw_ident}`{arity}"),
                _ => raw_ident.to_string(),
            };
            if !raw_ident.is_empty()
                && raw_ident
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'_')
            {
                let qual_type = if let Some((parent, _)) = type_stack.last() {
                    format!("{parent}+{il_name}")
                } else if namespace.is_empty() {
                    il_name
                } else {
                    format!("{namespace}.{il_name}")
                };
                if (!require_serializable_attr || pending_serializable) && !is_static {
                    out.push(qual_type.clone());
                }
                pending_serializable = false;
                if !trimmed.ends_with(';') {
                    pending_push_type = Some(qual_type);
                }
            } else {
                pending_serializable = false;
            }
        } else if pending_serializable
            && !trimmed.starts_with('[')
            && !trimmed.contains("[Serializable")
        {
            pending_serializable = false;
        }

        for ch in code.chars() {
            if ch == '{' {
                brace_depth += 1;
                if let Some(ty) = pending_push_type.take() {
                    type_stack.push((ty, brace_depth));
                }
            } else if ch == '}' {
                while type_stack.last().is_some_and(|(_, d)| *d == brace_depth) {
                    type_stack.pop();
                }
                brace_depth = brace_depth.saturating_sub(1);
            }
        }
    }
    out
}

/// Classifies serialization/DTO types in a C# source file into either `preserved_types`
/// (`preserve="all"`, for JSON/DataContract DTOs whose properties/getters/setters are bound via
/// reflection) or `serializable_types` (`preserve="fields"` + `.ctor`, for plain `[Serializable]`
/// types).
fn classify_source_serialization_trim_roots(
    asm_name: &str,
    full_name: &str,
    namespace: &str,
    text: &str,
    preserved_types: &mut BTreeMap<String, BTreeSet<String>>,
    serializable_types: &mut BTreeMap<String, BTreeSet<String>>,
) {
    if text.contains("JsonProperty")
        || text.contains("JsonConstructor")
        || text.contains("JsonObject")
        || text.contains("DataContract")
        || text.contains("DataMember")
    {
        // JSON/DataContract DTOs frequently bind properties (getters/setters) via reflection,
        // and multi-DTO files often omit `[Serializable]`, so preserve all non-static types
        // declared in the file with `preserve="all"`.
        let entry = preserved_types.entry(asm_name.to_string()).or_default();
        entry.insert(full_name.to_string());
        for dto_ty in extract_declared_type_names(text, namespace, false) {
            entry.insert(dto_ty.replace('+', "/"));
        }
    } else if text.contains("Serializable") {
        // Include the primary class so nested `[Serializable]` structs/classes
        // declared inside it (e.g. `Outer/Settings`) are preserved.
        let entry = serializable_types.entry(asm_name.to_string()).or_default();
        entry.insert(full_name.to_string());
        for ser_ty in extract_serializable_type_names(text, namespace) {
            entry.insert(ser_ty.replace('+', "/"));
        }
    }
}

/// Resolves DI container bindings and JSON deserialization type references (e.g.
/// `Container.Bind<T>()`, `.To<T>()`, `Register<T>()`, `DeserializeObject<T>()`) into
/// `preserved_types` (`preserve="all"`) so reflection-based instantiation and property-binding
/// attributes (`[Inject]`, `[JsonProperty]`, config binders) work under NativeAOT trimming.
fn resolve_di_bound_trim_roots(
    di_bound_type_refs: &BTreeSet<String>,
    all_player_types_by_simple: &BTreeMap<String, Vec<(String, String)>>,
    preserved_types: &mut BTreeMap<String, BTreeSet<String>>,
) {
    for di_ref in di_bound_type_refs {
        let simple = di_ref.rsplit('.').next().unwrap_or(di_ref);
        let Some(candidates) = all_player_types_by_simple.get(simple) else {
            continue;
        };
        let suffix = if di_ref.contains('.') {
            Some(format!(".{di_ref}"))
        } else {
            None
        };
        let mut matched_qualified = false;
        if let Some(ref suf) = suffix {
            for (asm_name, full_name) in candidates {
                if full_name == di_ref || full_name.ends_with(suf) {
                    preserved_types
                        .entry(asm_name.clone())
                        .or_default()
                        .insert(full_name.clone());
                    matched_qualified = true;
                }
            }
        }
        if !matched_qualified {
            for (asm_name, full_name) in candidates {
                preserved_types
                    .entry(asm_name.clone())
                    .or_default()
                    .insert(full_name.clone());
            }
        }
    }
}

/// Extracts all concrete, non-generic `class` / `struct` simple+full names declared in a C#
/// source file so DI and JSON deserialization references resolve helper classes declared in
/// multi-type files as well as the primary file-stem type.
fn extract_declared_concrete_types(source: &str, namespace: &str) -> Vec<(String, String)> {
    let mut out = Vec::new();
    for line in source.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("//") {
            continue;
        }
        let code = trimmed.split("//").next().unwrap_or(trimmed);
        let kw = if code.contains("class ") {
            "class "
        } else if code.contains("struct ") {
            "struct "
        } else {
            continue;
        };
        let Some((prefix, after)) = code.split_once(kw) else {
            continue;
        };
        if prefix
            .split_whitespace()
            .any(|tok| tok == "abstract" || tok == "static")
        {
            continue;
        }
        let name_tok = after
            .split([':', '{', ';', ' ', '\t', '('])
            .next()
            .unwrap_or("")
            .trim();
        if name_tok.is_empty()
            || name_tok.contains('<')
            || !name_tok
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'_')
        {
            continue;
        }
        let full = if namespace.is_empty() {
            name_tok.to_string()
        } else {
            format!("{namespace}.{name_tok}")
        };
        out.push((name_tok.to_string(), full));
    }
    out
}

/// Extracts type names referenced as DI container binding or JSON deserialization targets
/// (Zenject/Extenject, VContainer, Reflex, MS.Extensions.DI, Newtonsoft.Json, JsonUtility,
/// System.Text.Json) so NativeAOT preserves their constructors and fields even when declared in
/// non-root assemblies.
fn extract_di_bound_type_names(source: &str) -> Vec<String> {
    const GENERIC_DI_METHODS: &[&str] = &[
        ".Bind<",
        ".BindInterfacesAndSelfTo<",
        ".BindInterfacesTo<",
        ".BindFactory<",
        ".BindIFactory<",
        ".BindMemoryPool<",
        ".BindSignal<",
        ".DeclareSignal<",
        ".To<",
        ".FromFactory<",
        ".FromIFactory<",
        ".FromSubContainerResolveAll<",
        ".Install<",
        ".Instantiate<",
        ".Register<",
        ".RegisterEntryPoint<",
        ".RegisterFactory<",
        ".AddSingleton<",
        ".AddTransient<",
        ".AddScoped<",
        ".AddService<",
        ".DeserializeObject<",
        ".Deserialize<",
        ".FromJson<",
        ".FromJsonOverwrite<",
        ".DeserializeAnonymousType<",
    ];

    fn push_type_expr(expr: &str, out: &mut Vec<String>) {
        let mut token = String::new();
        for ch in expr.chars() {
            if ch.is_ascii_alphanumeric() || ch == '_' || ch == '.' {
                token.push(ch);
            } else if !token.is_empty() {
                let trimmed = token.trim_matches('.');
                if !trimmed.is_empty() {
                    out.push(trimmed.to_string());
                }
                token.clear();
            }
        }
        let trimmed = token.trim_matches('.');
        if !trimmed.is_empty() {
            out.push(trimmed.to_string());
        }
    }

    let mut out = Vec::new();
    for line in source.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("//") {
            continue;
        }
        // Strip trailing single-line comments.
        let code = trimmed.split("//").next().unwrap_or(trimmed);
        for pat in GENERIC_DI_METHODS {
            let mut search_from = 0usize;
            while let Some(rel) = code[search_from..].find(pat) {
                let open = search_from + rel + pat.len() - 1;
                let mut depth = 0i32;
                let mut end = None;
                for (i, ch) in code[open..].char_indices() {
                    match ch {
                        '<' => depth += 1,
                        '>' => {
                            depth -= 1;
                            if depth == 0 {
                                end = Some(open + i);
                                break;
                            }
                        }
                        _ => {}
                    }
                }
                if let Some(close) = end {
                    push_type_expr(&code[open + 1..close], &mut out);
                    search_from = close + 1;
                } else {
                    break;
                }
            }
        }
        if code.contains("typeof(")
            && (code.contains("Bind")
                || code.contains(".To(")
                || code.contains("Install")
                || code.contains("Instantiate")
                || code.contains("Register")
                || code.contains("Deserialize")
                || code.contains("FromJson")
                || code.contains("JsonConverter")
                || code.contains("NamingStrategy"))
        {
            let mut search_from = 0usize;
            while let Some(rel) = code[search_from..].find("typeof(") {
                let start = search_from + rel + "typeof(".len();
                if let Some(end_rel) = code[start..].find(')') {
                    push_type_expr(&code[start..start + end_rel], &mut out);
                    search_from = start + end_rel + 1;
                } else {
                    break;
                }
            }
        }
    }
    out
}

fn source_uses_preserve_attribute(source: &str, attr_names: &BTreeSet<String>) -> bool {
    for attr in attr_names {
        let bracketed = format!("[{attr}");
        if let Some(pos) = source.find(&bracketed) {
            let next = source.as_bytes().get(pos + bracketed.len()).copied();
            if matches!(
                next,
                Some(b']' | b'(' | b',' | b' ' | b'\t' | b'\r' | b'\n') | None
            ) {
                return true;
            }
        }
    }
    false
}

#[derive(Debug, Clone, Default)]
struct IosCompiledManaged {
    packed_paths: Vec<String>,
    dll_paths: Vec<PathBuf>,
    root_assembly_names: Vec<String>,
    /// Specific `(assembly, full_type_name)` entries to preserve in `GameTrimRoots.xml`
    /// (scene/Resources `MonoBehaviour`s, `[RuntimeInitializeOnLoadMethod]`, `[Preserve]`,
    /// `[Inject]`, and concrete `MonoBehaviour`/`ScriptableObject` subclasses).
    root_types: BTreeMap<String, BTreeSet<String>>,
    /// Data-only `[Serializable]` `(assembly, full_type_name)` entries preserved with fields and
    /// constructors only (`preserve="fields"` + `.ctor`), keeping unused methods trimmed.
    serializable_types: BTreeMap<String, BTreeSet<String>>,
    /// Closed BCL collection Runtime Directives (`rd.xml` `<Type Name="..." Dynamic="Required All" />`)
    /// needed for `BinaryFormatter` deserialization of `[Serializable]` `List<T>` types in
    /// assemblies that reference `BinaryFormatter`.
    binary_formatter_rd_types: BTreeSet<String>,
    /// Closed `Sirenix.Serialization` (Odin Serializer) formatter/serializer Runtime Directives
    /// (`rd.xml` `<Type Name="..." Dynamic="Required All" />`) needed when Odin instantiates
    /// generic formatters over value/user types via `MakeGenericType` under NativeAOT.
    odin_serializer_rd_types: BTreeSet<String>,
    /// Closed generic `(defining_assembly, clr_type_name)` entries emitted as
    /// `[DynamicDependency(DynamicallyAccessedMemberTypes.All, ...)]` attributes on
    /// `IosScriptRegistry.RegisterGenerated()` (for closed generic ECS systems/filters whose
    /// non-public fields and constructors are accessed via reflection under NativeAOT).
    dynamic_dependency_types: BTreeSet<(String, String)>,
    /// Aggregated Unity `link.xml` rules converted into `LinkXmlTrimRoots.xml`.
    link_rules: UnityLinkRules,
    /// Assemblies to scan for `[RuntimeInitializeOnLoadMethod]` at runtime.
    initializer_assemblies: Vec<String>,
    facade_dir: Option<PathBuf>,
    script_map: BTreeMap<String, IosScriptEntry>,
    /// Precompiled plugin DLL `.meta` GUID -> simple assembly name (for `{fileID: hash, guid}` scripts).
    plugin_dll_guids: BTreeMap<String, String>,
    /// Static ECMA-335 assembly references per simple assembly name (for `Assembly.GetReferencedAssemblies` on NativeAOT).
    assembly_references: BTreeMap<String, Vec<String>>,
}

struct IosManagedAotArtifacts {
    managed_lib_bytes: u64,
    bootstrap_lib_bytes: u64,
}

/// Filters Unity module type-forwarding facade DLLs needed by `Unbound.IosHost` under NativeAOT.
fn collect_ios_facade_dlls(facade_dir: &Path) -> Result<Vec<PathBuf>> {
    if !facade_dir.is_dir() {
        return Ok(Vec::new());
    }
    let mut facade_dlls: Vec<PathBuf> = fs::read_dir(facade_dir)?
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| p.is_file() && p.extension().is_some_and(|e| e.eq_ignore_ascii_case("dll")))
        .collect();
    facade_dlls.sort();
    let mut out = Vec::new();
    for dll in facade_dlls {
        let Some(fname) = dll.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        let lower = fname.to_ascii_lowercase();
        // Skip our own UnityEngine.CoreModule (referenced via ProjectReference), Editor
        // facades, and framework assemblies provided by the NativeAOT runtime pack.
        if lower == "unityengine.coremodule.dll"
            || lower.starts_with("unityeditor")
            || lower.starts_with("unity.android.")
            || lower == "mscorlib.dll"
            || lower == "netstandard.dll"
            || lower.starts_with("system.")
        {
            continue;
        }
        if !lower.starts_with("unityengine") && !lower.starts_with("unity.") {
            continue;
        }
        out.push(dll);
    }
    Ok(out)
}

fn build_game_trim_roots_xml(compiled: &IosCompiledManaged) -> Option<String> {
    if compiled.root_types.is_empty() && compiled.serializable_types.is_empty() {
        return None;
    }
    let mut all_asms: BTreeSet<&String> = BTreeSet::new();
    all_asms.extend(compiled.root_types.keys());
    all_asms.extend(compiled.serializable_types.keys());
    let mut roots_xml = String::from("<linker>\n");
    for asm in all_asms {
        roots_xml.push_str(&format!("  <assembly fullname=\"{}\">\n", xml_escape(asm)));
        let full_set = compiled.root_types.get(asm);
        if let Some(types) = full_set {
            for ty in types {
                let norm = ty.replace('+', "/");
                let esc = xml_escape(&norm);
                roots_xml.push_str(&format!(
                    "    <type fullname=\"{esc}\" preserve=\"all\" />\n"
                ));
            }
        }
        if let Some(ser_types) = compiled.serializable_types.get(asm) {
            for ty in ser_types {
                if full_set.is_some_and(|s| s.contains(ty)) {
                    continue;
                }
                let norm = ty.replace('+', "/");
                let esc = xml_escape(&norm);
                roots_xml.push_str(&format!(
                    "    <type fullname=\"{esc}\" preserve=\"fields\"><method name=\".ctor\" /></type>\n"
                ));
            }
        }
        roots_xml.push_str("  </assembly>\n");
    }
    roots_xml.push_str("</linker>\n");
    Some(roots_xml)
}

fn build_link_trim_roots_xml(compiled: &IosCompiledManaged) -> Option<String> {
    let mut available_assemblies: BTreeMap<String, String> = BTreeMap::new();
    available_assemblies.insert(
        "unityengine.coremodule".to_string(),
        "UnityEngine.CoreModule".to_string(),
    );
    for dll in &compiled.dll_paths {
        if let Some(stem) = dll.file_stem().and_then(|s| s.to_str()) {
            available_assemblies.insert(stem.to_ascii_lowercase(), stem.to_string());
        }
    }
    let mut extra_link_rules = compiled.link_rules.clone();
    if available_assemblies.contains_key("unity.resourcemanager") {
        let rule = extra_link_rules
            .assemblies
            .entry("unity.resourcemanager".to_string())
            .or_default();
        for ty in [
            "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
            "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions",
            "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider",
            "UnityEngine.ResourceManagement.ResourceProviders.IAssetBundleResource",
            "UnityEngine.ResourceManagement.ResourceProviders.InstanceProvider",
            "UnityEngine.ResourceManagement.ResourceProviders.SceneProvider",
            "UnityEngine.ResourceManagement.ResourceProviders.JsonAssetProvider",
            "UnityEngine.ResourceManagement.ResourceProviders.TextDataProvider",
        ] {
            rule.types
                .entry(ty.to_string())
                .or_insert_with(|| "all".to_string());
        }
    }
    if available_assemblies.contains_key("newtonsoft.json") {
        let rule = extra_link_rules
            .assemblies
            .entry("newtonsoft.json".to_string())
            .or_default();
        for ty in [
            "Newtonsoft.Json.Converters.StringEnumConverter",
            "Newtonsoft.Json.Converters.IsoDateTimeConverter",
            "Newtonsoft.Json.Converters.JavaScriptDateTimeConverter",
            "Newtonsoft.Json.Converters.UnixDateTimeConverter",
            "Newtonsoft.Json.Converters.VersionConverter",
            "Newtonsoft.Json.Converters.BinaryConverter",
            "Newtonsoft.Json.Converters.BsonObjectIdConverter",
            "Newtonsoft.Json.Converters.DataSetConverter",
            "Newtonsoft.Json.Converters.DataTableConverter",
            "Newtonsoft.Json.Converters.DiscriminatedUnionConverter",
            "Newtonsoft.Json.Converters.EntityKeyMemberConverter",
            "Newtonsoft.Json.Converters.ExpandoObjectConverter",
            "Newtonsoft.Json.Converters.KeyValuePairConverter",
            "Newtonsoft.Json.Converters.RegexConverter",
            "Newtonsoft.Json.Converters.XmlNodeConverter",
            "Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver",
            "Newtonsoft.Json.Serialization.DefaultContractResolver",
            "Newtonsoft.Json.Serialization.CamelCaseNamingStrategy",
            "Newtonsoft.Json.Serialization.DefaultNamingStrategy",
            "Newtonsoft.Json.Serialization.KebabCaseNamingStrategy",
            "Newtonsoft.Json.Serialization.SnakeCaseNamingStrategy",
        ] {
            rule.types
                .entry(ty.to_string())
                .or_insert_with(|| "all".to_string());
        }
    }
    generate_nativeaot_trim_descriptor(&extra_link_rules, &available_assemblies)
}

fn build_game_binary_formatter_rd_xml(compiled: &IosCompiledManaged) -> Option<String> {
    if compiled.binary_formatter_rd_types.is_empty() {
        return None;
    }
    let mut rd_xml = String::from(
        "<Directives xmlns=\"http://schemas.microsoft.com/netfx/2013/01/metadata\">\n  <Application>\n    <Assembly Name=\"System.Private.CoreLib\">\n",
    );
    for ty in &compiled.binary_formatter_rd_types {
        rd_xml.push_str(&format!(
            "      <Type Name=\"{}\">\n        <Method Name=\".ctor\" Dynamic=\"Required\" />\n      </Type>\n",
            xml_escape(ty)
        ));
    }
    rd_xml.push_str("    </Assembly>\n  </Application>\n</Directives>\n");
    Some(rd_xml)
}

fn is_primary_assets_asmdef_path(assets_root: &Path, asmdef_path: &Path) -> bool {
    asmdef_path
        .strip_prefix(assets_root)
        .ok()
        .is_some_and(|rel| {
            rel.components().count() == 1
                || rel
                    .components()
                    .next()
                    .is_some_and(|c| c.as_os_str().eq_ignore_ascii_case("scripts"))
        })
}

fn build_game_odin_serializer_rd_xml(compiled: &IosCompiledManaged) -> Option<String> {
    if compiled.odin_serializer_rd_types.is_empty() {
        return None;
    }
    let mut sirenix_types = Vec::new();
    let mut corelib_types = Vec::new();
    for ty in &compiled.odin_serializer_rd_types {
        if ty.starts_with("System.") {
            corelib_types.push(ty);
        } else {
            sirenix_types.push(ty);
        }
    }
    let mut rd_xml = String::from(
        "<Directives xmlns=\"http://schemas.microsoft.com/netfx/2013/01/metadata\">\n  <Application>\n",
    );
    if !sirenix_types.is_empty() {
        rd_xml.push_str("    <Assembly Name=\"Sirenix.Serialization\">\n");
        for ty in sirenix_types {
            rd_xml.push_str(&format!(
                "      <Type Name=\"{}\" Dynamic=\"Required All\" />\n",
                xml_escape(ty)
            ));
        }
        rd_xml.push_str("    </Assembly>\n");
    }
    if !corelib_types.is_empty() {
        rd_xml.push_str("    <Assembly Name=\"System.Private.CoreLib\">\n");
        for ty in corelib_types {
            rd_xml.push_str(&format!(
                "      <Type Name=\"{}\" Dynamic=\"Required All\" />\n",
                xml_escape(ty)
            ));
        }
        rd_xml.push_str("    </Assembly>\n");
    }
    rd_xml.push_str("  </Application>\n</Directives>\n");
    Some(rd_xml)
}

fn build_game_dynamic_deps_cs(compiled: &IosCompiledManaged) -> Option<String> {
    if compiled.dynamic_dependency_types.is_empty() {
        return None;
    }
    let mut cs = String::from(
        "// Auto-generated by Unbound iOS build for closed-generic NativeAOT reflection dependencies.\n\
         using System.Diagnostics.CodeAnalysis;\n\n\
         namespace Unbound.IosHost\n\
         {\n\
             internal static partial class IosScriptRegistry\n\
             {\n",
    );
    for (asm, ty) in &compiled.dynamic_dependency_types {
        let esc_ty = ty.replace('\\', "\\\\").replace('"', "\\\"");
        let esc_asm = asm.replace('\\', "\\\\").replace('"', "\\\"");
        cs.push_str(&format!(
            "        [DynamicDependency(DynamicallyAccessedMemberTypes.All, \"{esc_ty}\", \"{esc_asm}\")]\n"
        ));
    }
    cs.push_str(
        "        static partial void RegisterGenerated() { }\n\
             }\n\
         }\n",
    );
    Some(cs)
}

fn render_ios_game_props(
    libs_output_dir_prop: &str,
    ref_paths: &[String],
    root_assemblies: &[String],
    descriptor_paths: &[String],
    rd_xml_paths: &[String],
    compile_paths: &[String],
) -> String {
    let mut props = String::new();
    props.push_str("<Project>\n  <PropertyGroup>\n");
    props.push_str(&format!("    {libs_output_dir_prop}\n"));
    props.push_str("  </PropertyGroup>\n  <ItemGroup>\n");
    for path in ref_paths {
        props.push_str(&format!(
            "    <Reference Include=\"{}\" />\n",
            xml_escape(path)
        ));
    }
    for root_asm in root_assemblies {
        props.push_str(&format!(
            "    <TrimmerRootAssembly Include=\"{}\" />\n",
            xml_escape(root_asm)
        ));
    }
    for desc in descriptor_paths {
        props.push_str(&format!(
            "    <TrimmerRootDescriptor Include=\"{}\" />\n",
            xml_escape(desc)
        ));
    }
    for rd_path in rd_xml_paths {
        props.push_str(&format!(
            "    <RdXmlFile Include=\"{}\" />\n",
            xml_escape(rd_path)
        ));
    }
    for cs_path in compile_paths {
        props.push_str(&format!(
            "    <Compile Include=\"{}\" />\n",
            xml_escape(cs_path)
        ));
    }
    props.push_str("  </ItemGroup>\n</Project>\n");
    props
}

/// Stages portable NativeAOT build inputs inside `<xcode_dir>/UnboundManaged/` using strictly
/// relative `$(MSBuildThisFileDirectory)` MSBuild paths so the exported Xcode project builds
/// cleanly on macOS regardless of where it was exported (Linux, Windows, or macOS).
fn stage_portable_managed_aot_inputs(
    xcode_dir: &Path,
    compiled: &IosCompiledManaged,
    manifest: &IosExportManifest,
) -> Result<()> {
    let managed_root = xcode_dir.join("UnboundManaged");
    let assemblies_dir = managed_root.join("Assemblies");
    let facades_dir = managed_root.join("Facades");
    fs::create_dir_all(&assemblies_dir)?;

    let mut ref_paths: Vec<String> = Vec::new();
    let mut seen_refs: BTreeSet<String> = BTreeSet::new();

    for dll in &compiled.dll_paths {
        let Some(fname) = dll.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        let key = fname.to_ascii_lowercase();
        if key.is_empty() || !seen_refs.insert(key) {
            continue;
        }
        let dest = assemblies_dir.join(fname);
        if dll != &dest && dll.is_file() {
            fs::copy(dll, &dest)?;
        }
        ref_paths.push(format!("$(MSBuildThisFileDirectory)Assemblies/{fname}"));
    }

    if let Some(facade_dir) = &compiled.facade_dir {
        let facade_dlls = collect_ios_facade_dlls(facade_dir)?;
        if !facade_dlls.is_empty() {
            fs::create_dir_all(&facades_dir)?;
        }
        for dll in facade_dlls {
            let Some(fname) = dll.file_name().and_then(|n| n.to_str()) else {
                continue;
            };
            if seen_refs.insert(fname.to_ascii_lowercase()) {
                fs::copy(&dll, facades_dir.join(fname))?;
                ref_paths.push(format!("$(MSBuildThisFileDirectory)Facades/{fname}"));
            }
        }
    }

    let mut descriptor_paths: Vec<String> = Vec::new();
    if let Some(roots_xml) = build_game_trim_roots_xml(compiled) {
        fs::write(managed_root.join("GameTrimRoots.xml"), &roots_xml)?;
        descriptor_paths.push("$(MSBuildThisFileDirectory)GameTrimRoots.xml".to_string());
    }
    if let Some(link_xml) = build_link_trim_roots_xml(compiled) {
        fs::write(managed_root.join("LinkXmlTrimRoots.xml"), &link_xml)?;
        descriptor_paths.push("$(MSBuildThisFileDirectory)LinkXmlTrimRoots.xml".to_string());
    }

    let mut rd_xml_paths: Vec<String> = Vec::new();
    if let Some(bf_rd_xml) = build_game_binary_formatter_rd_xml(compiled) {
        fs::write(managed_root.join("GameBinaryFormatterRd.xml"), &bf_rd_xml)?;
        rd_xml_paths.push("$(MSBuildThisFileDirectory)GameBinaryFormatterRd.xml".to_string());
    }
    if let Some(odin_rd_xml) = build_game_odin_serializer_rd_xml(compiled) {
        fs::write(managed_root.join("GameOdinSerializerRd.xml"), &odin_rd_xml)?;
        rd_xml_paths.push("$(MSBuildThisFileDirectory)GameOdinSerializerRd.xml".to_string());
    }

    let mut compile_paths: Vec<String> = Vec::new();
    if let Some(dyn_cs) = build_game_dynamic_deps_cs(compiled) {
        fs::write(managed_root.join("GameDynamicDeps.g.cs"), &dyn_cs)?;
        compile_paths.push("$(MSBuildThisFileDirectory)GameDynamicDeps.g.cs".to_string());
    }

    if manifest.has_managed_aot {
        let props = render_ios_game_props(
            "<UnboundIosLibsOutputDir Condition=\"'$(UnboundIosLibsOutputDir)' == ''\">$(MSBuildThisFileDirectory)../Libraries</UnboundIosLibsOutputDir>",
            &ref_paths,
            &compiled.root_assembly_names,
            &descriptor_paths,
            &rd_xml_paths,
            &compile_paths,
        );
        fs::write(managed_root.join("ios_game.props"), props)?;
    }

    fs::write(
        managed_root.join("export-manifest.json"),
        serde_json::to_string_pretty(manifest)?,
    )?;
    Ok(())
}

fn write_export_build_scripts_and_readme(
    xcode_dir: &Path,
    manifest: &IosExportManifest,
    has_podfile: bool,
) -> Result<()> {
    let scripts_dir = xcode_dir.join("Scripts");
    fs::create_dir_all(&scripts_dir)?;
    let script_path = scripts_dir.join("build_unbound_ios_libs.sh");
    fs::write(&script_path, EXPORT_BUILD_LIBS_SCRIPT)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mut perms = fs::metadata(&script_path)?.permissions();
        perms.set_mode(0o755);
        fs::set_permissions(&script_path, perms)?;
    }

    let pod_step = if has_podfile {
        "1. Install CocoaPods dependencies:\n   ```sh\n   pod install\n   ```\n2. Open `Unity-iPhone.xcworkspace` in Xcode (or build via `xcodebuild -workspace Unity-iPhone.xcworkspace -scheme Unity-iPhone ...`).\n"
    } else {
        "1. Open `Unity-iPhone.xcodeproj` in Xcode (or build via `xcodebuild -project Unity-iPhone.xcodeproj -scheme Unity-iPhone ...`).\n"
    };
    let req_libs = manifest.required_libraries.join(", ");
    let readme = format!(
        "# {} — Unbound iOS Xcode Project\n\n\
         Exported on `{}` (target SDK: `{}`, configuration: `{}`, iOS deployment target: `{}`).\n\n\
         ## Building on macOS\n\n\
         {pod_step}\n\
         ### Native iOS Libraries (`Libraries/`)\n\n\
         Xcode's **Prepare Unbound iOS Native Libraries** build phase runs `Scripts/build_unbound_ios_libs.sh` automatically before compiling & linking. It ensures `{req_libs}` exist for the active SDK (`iphoneos` or `iphonesimulator`) and configuration (`Debug` or `Release`) using whichever option is available on your Mac:\n\n\
         1. **Already populated `Libraries/`** — skips immediately if the required `.a` archives are already present.\n\
         2. **Prebuilt SDK directory** — set `UNBOUND_IOS_LIBS_DIR=/path/to/libs` (either `<dir>/<sdk>/` or `<dir>/`).\n\
         3. **Installed `unbound` CLI** — ensures `unbound` is on `PATH` (or sets `UNBOUND_BIN=/path/to/unbound`) and invokes:\n\
            ```sh\n\
            unbound build ios --build-exported-libs . --device --release\n\
            ```\n\
         4. **Unbound source checkout** — set `UNBOUND_REPO_ROOT=/path/to/unbound` to build via `cargo run`.\n",
        manifest.product_name,
        manifest.export_host_os,
        manifest.sdk,
        manifest.configuration,
        manifest.deployment_target,
    );
    fs::write(xcode_dir.join("README.md"), readme)?;
    Ok(())
}

const EXPORT_BUILD_LIBS_SCRIPT: &str = r#"#!/bin/sh
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
XCODE_DIR="${SRCROOT:-$(CDPATH= cd -- "$SCRIPT_DIR/.." && pwd)}"
LIBS_DIR="$XCODE_DIR/Libraries"
MANIFEST="$XCODE_DIR/UnboundManaged/export-manifest.json"

MANIFEST_SDK=""
MANIFEST_CONFIG=""
if [ -f "$MANIFEST" ]; then
  MANIFEST_SDK=$(sed -n 's/.*"sdk"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST" | head -n 1 || true)
  MANIFEST_CONFIG=$(sed -n 's/.*"configuration"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST" | head -n 1 || true)
fi

SDK="${PLATFORM_NAME:-${MANIFEST_SDK:-iphoneos}}"
CONFIG="${CONFIGURATION:-${MANIFEST_CONFIG:-Release}}"
for arg in "$@"; do
  case "$arg" in
    --simulator|iphonesimulator) SDK="iphonesimulator" ;;
    --device|iphoneos) SDK="iphoneos" ;;
    --debug|Debug) CONFIG="Debug" ;;
    --release|Release) CONFIG="Release" ;;
  esac
done

HAS_MANAGED_AOT="0"
if [ -f "$MANIFEST" ] && grep -q '"hasManagedAot"[[:space:]]*:[[:space:]]*true' "$MANIFEST"; then
  HAS_MANAGED_AOT="1"
fi
HAS_PHYSX="0"
if [ -f "$MANIFEST" ] && grep -q '"hasPhysx"[[:space:]]*:[[:space:]]*true' "$MANIFEST"; then
  HAS_PHYSX="1"
fi

REQUIRED_LIBS="libunbound_ios.a"
if [ "$HAS_MANAGED_AOT" = "1" ]; then
  REQUIRED_LIBS="$REQUIRED_LIBS libunbound_managed.a libunbound_managed_bootstrap.a"
fi
if [ "$HAS_PHYSX" = "1" ]; then
  REQUIRED_LIBS="$REQUIRED_LIBS libunbound_physx.a"
fi

STAMP_FILE="$LIBS_DIR/.unbound_sdk_stamp"
DESIRED_STAMP="${SDK}|${CONFIG}"

all_libs_present() {
  for lib in $REQUIRED_LIBS; do
    if [ ! -f "$LIBS_DIR/$lib" ]; then
      return 1
    fi
  done
  return 0
}

if all_libs_present; then
  if [ ! -f "$STAMP_FILE" ] || [ "$(cat "$STAMP_FILE" 2>/dev/null || true)" = "$DESIRED_STAMP" ]; then
    exit 0
  fi
fi

mkdir -p "$LIBS_DIR"

if [ -n "${UNBOUND_IOS_LIBS_DIR:-}" ]; then
  SRC_LIBS="$UNBOUND_IOS_LIBS_DIR"
  if [ -d "$UNBOUND_IOS_LIBS_DIR/$SDK" ]; then
    SRC_LIBS="$UNBOUND_IOS_LIBS_DIR/$SDK"
  fi
  SRC_LIBS_CANON=$(CDPATH= cd -- "$SRC_LIBS" 2>/dev/null && pwd || printf '%s' "$SRC_LIBS")
  LIBS_DIR_CANON=$(CDPATH= cd -- "$LIBS_DIR" 2>/dev/null && pwd || printf '%s' "$LIBS_DIR")
  COPIED_ALL="1"
  for lib in $REQUIRED_LIBS; do
    if [ -f "$SRC_LIBS/$lib" ]; then
      if [ "$SRC_LIBS_CANON" != "$LIBS_DIR_CANON" ]; then
        cp -f "$SRC_LIBS/$lib" "$LIBS_DIR/$lib"
      fi
    else
      COPIED_ALL="0"
    fi
  done
  if [ "$COPIED_ALL" = "1" ]; then
    printf '%s\n' "$DESIRED_STAMP" > "$STAMP_FILE"
    exit 0
  fi
fi

if [ -n "${HOME:-}" ]; then
  export PATH="${HOME}/.cargo/bin:${HOME}/.dotnet:/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:${PATH:-/usr/bin:/bin}"
else
  export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:${PATH:-/usr/bin:/bin}"
fi

SDK_FLAG="--device"
if [ "$SDK" = "iphonesimulator" ]; then
  SDK_FLAG="--simulator"
fi
CONFIG_FLAG="--release"
if [ "$CONFIG" = "Debug" ]; then
  CONFIG_FLAG="--debug"
fi

UNBOUND_CMD="${UNBOUND_BIN:-}"
if [ -z "$UNBOUND_CMD" ] && command -v unbound >/dev/null 2>&1; then
  UNBOUND_CMD="$(command -v unbound)"
fi
if [ -n "$UNBOUND_CMD" ] && [ -x "$UNBOUND_CMD" ]; then
  echo "Building Unbound iOS native libraries ($SDK, $CONFIG) via $UNBOUND_CMD..."
  exec "$UNBOUND_CMD" build ios --build-exported-libs "$XCODE_DIR" "$SDK_FLAG" "$CONFIG_FLAG"
fi

if [ -n "${UNBOUND_REPO_ROOT:-}" ] && [ -f "$UNBOUND_REPO_ROOT/Cargo.toml" ]; then
  echo "Building Unbound iOS native libraries ($SDK, $CONFIG) via UNBOUND_REPO_ROOT=$UNBOUND_REPO_ROOT..."
  cd "$UNBOUND_REPO_ROOT"
  unset SDKROOT IPHONEOS_DEPLOYMENT_TARGET MACOSX_DEPLOYMENT_TARGET PLATFORM_NAME ARCHS VALID_ARCHS CC CXX CFLAGS CXXFLAGS LDFLAGS
  exec cargo run --manifest-path "$UNBOUND_REPO_ROOT/Cargo.toml" --release --locked -p unbound -- \
    build ios --build-exported-libs "$XCODE_DIR" "$SDK_FLAG" "$CONFIG_FLAG"
fi

echo "error: Missing required Unbound iOS static libraries in $LIBS_DIR ($REQUIRED_LIBS)." >&2
echo "note: This Xcode project was exported without macOS-compiled iOS static libraries." >&2
echo "note: On macOS, either:" >&2
echo "note:   1) Install 'unbound' on PATH (or set UNBOUND_BIN=/path/to/unbound or UNBOUND_REPO_ROOT=/path/to/unbound-repo) and rebuild, OR" >&2
echo "note:   2) Run: unbound build ios --build-exported-libs \"$XCODE_DIR\" $SDK_FLAG $CONFIG_FLAG" >&2
echo "note:   3) Place prebuilt static libraries ($REQUIRED_LIBS) into \"$LIBS_DIR\" (or set UNBOUND_IOS_LIBS_DIR)." >&2
exit 1
"#;

fn publish_unbound_ios_host_from_props(
    toolchain: &IosToolchain,
    sdk: IosSdk,
    release: bool,
    props_path: &Path,
    libs_dir: &Path,
) -> Result<IosManagedAotArtifacts> {
    let dotnet = toolchain
        .dotnet_bin
        .as_ref()
        .context("dotnet SDK 10 is required to build the iOS NativeAOT managed runtime")?;
    let repo_root = find_unbound_repo_root()?;
    let host_csproj = repo_root.join("managed/Unbound.IosHost/Unbound.IosHost.csproj");
    if !host_csproj.is_file() {
        bail!(
            "Unbound.IosHost project not found at {}",
            host_csproj.display()
        );
    }

    fs::create_dir_all(libs_dir)?;
    let config = if release { "Release" } else { "Debug" };
    let rid = sdk.dotnet_rid();

    let run_publish = |disable_scanner: bool| -> Result<std::process::Output> {
        let mut cmd = Command::new(dotnet);
        cmd.current_dir(&repo_root)
            .arg("publish")
            .arg(&host_csproj)
            .args(["-r", rid, "-c", config, "-v", "minimal"])
            .arg(format!("-p:UnboundIosPropsFile={}", props_path.display()))
            .arg(format!("-p:UnboundIosLibsOutputDir={}", libs_dir.display()));
        clear_xcode_phase_env(&mut cmd);
        if disable_scanner {
            cmd.arg("-p:UnboundIosDisableScanner=true");
        }
        cmd.output()
            .with_context(|| format!("running dotnet publish for {rid}"))
    };

    let mut output = run_publish(false)?;
    if !output.status.success() {
        let stdout = String::from_utf8_lossy(&output.stdout);
        let stderr = String::from_utf8_lossy(&output.stderr);
        let is_scanner_bug = stdout.contains("ScannerFailedException")
            || stderr.contains("ScannerFailedException")
            || stdout.contains("not computed by the IL scanner")
            || stderr.contains("not computed by the IL scanner");
        if is_scanner_bug {
            println!("NativeAOT IL scanner hit generic-vtable limit; retrying with --noscan...");
            output = run_publish(true)?;
        }
    }

    if !output.status.success() {
        let stdout = String::from_utf8_lossy(&output.stdout);
        let stderr = String::from_utf8_lossy(&output.stderr);
        bail!(
            "dotnet publish Unbound.IosHost ({rid}) failed ({}):\n{}\n{}",
            output.status,
            tail_lines(&stdout, 60),
            tail_lines(&stderr, 60),
        );
    }

    let managed_lib = libs_dir.join("libunbound_managed.a");
    let bootstrap_lib = libs_dir.join("libunbound_managed_bootstrap.a");
    if !managed_lib.is_file() || !bootstrap_lib.is_file() {
        bail!(
            "Unbound.IosHost publish succeeded, but static archives were not found in {}",
            libs_dir.display()
        );
    }

    let reanchored = reanchor_nativeaot_archive_relocs(&managed_lib)?;
    if reanchored > 0 {
        println!(
            "Re-anchored {reanchored} ARM64_RELOC_SUBTRACTOR relocations in {}",
            managed_lib.display()
        );
    }
    let deduped = deduplicate_archive_members(&managed_lib)?;
    if deduped > 0 {
        println!(
            "Deduplicated {deduped} overlapping object member(s) in {}",
            managed_lib.display()
        );
    }

    Ok(IosManagedAotArtifacts {
        managed_lib_bytes: fs::metadata(&managed_lib)?.len(),
        bootstrap_lib_bytes: fs::metadata(&bootstrap_lib)?.len(),
    })
}

fn build_managed_ios_aot(
    toolchain: &IosToolchain,
    sdk: IosSdk,
    release: bool,
    out_dir: &Path,
    libs_dir: &Path,
    compiled: &IosCompiledManaged,
) -> Result<IosManagedAotArtifacts> {
    let aot_work_dir = out_dir.join("ManagedAot");
    fs::create_dir_all(&aot_work_dir)?;
    fs::create_dir_all(libs_dir)?;

    let mut ref_paths: Vec<String> = Vec::new();
    let mut seen_refs: BTreeSet<String> = BTreeSet::new();
    for dll in &compiled.dll_paths {
        let key = dll
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        if key.is_empty() || !seen_refs.insert(key) {
            continue;
        }
        ref_paths.push(dll.to_string_lossy().into_owned());
    }

    if let Some(facade_dir) = &compiled.facade_dir {
        for dll in collect_ios_facade_dlls(facade_dir)? {
            let Some(fname) = dll.file_name().and_then(|n| n.to_str()) else {
                continue;
            };
            if seen_refs.insert(fname.to_ascii_lowercase()) {
                ref_paths.push(dll.to_string_lossy().into_owned());
            }
        }
    }

    let mut descriptor_paths: Vec<String> = Vec::new();
    if let Some(roots_xml) = build_game_trim_roots_xml(compiled) {
        let roots_path = aot_work_dir.join("GameTrimRoots.xml");
        fs::write(&roots_path, &roots_xml)?;
        descriptor_paths.push(roots_path.to_string_lossy().into_owned());
    }
    if let Some(link_xml) = build_link_trim_roots_xml(compiled) {
        let link_roots_path = aot_work_dir.join("LinkXmlTrimRoots.xml");
        fs::write(&link_roots_path, &link_xml)?;
        descriptor_paths.push(link_roots_path.to_string_lossy().into_owned());
    }

    let mut rd_xml_paths: Vec<String> = Vec::new();
    if let Some(bf_rd_xml) = build_game_binary_formatter_rd_xml(compiled) {
        let bf_rd_path = aot_work_dir.join("GameBinaryFormatterRd.xml");
        fs::write(&bf_rd_path, &bf_rd_xml)?;
        rd_xml_paths.push(bf_rd_path.to_string_lossy().into_owned());
    }
    if let Some(odin_rd_xml) = build_game_odin_serializer_rd_xml(compiled) {
        let odin_rd_path = aot_work_dir.join("GameOdinSerializerRd.xml");
        fs::write(&odin_rd_path, &odin_rd_xml)?;
        rd_xml_paths.push(odin_rd_path.to_string_lossy().into_owned());
    }

    let mut compile_paths: Vec<String> = Vec::new();
    if let Some(dyn_cs) = build_game_dynamic_deps_cs(compiled) {
        let dyn_cs_path = aot_work_dir.join("GameDynamicDeps.g.cs");
        fs::write(&dyn_cs_path, &dyn_cs)?;
        compile_paths.push(dyn_cs_path.to_string_lossy().into_owned());
    }

    let libs_prop = format!(
        "<UnboundIosLibsOutputDir>{}</UnboundIosLibsOutputDir>",
        xml_escape(&libs_dir.to_string_lossy())
    );
    let props = render_ios_game_props(
        &libs_prop,
        &ref_paths,
        &compiled.root_assembly_names,
        &descriptor_paths,
        &rd_xml_paths,
        &compile_paths,
    );
    let props_path = aot_work_dir.join("ios_game.props");
    fs::write(&props_path, &props)?;

    let config = if release { "Release" } else { "Debug" };
    let rid = sdk.dotnet_rid();
    let rooted_type_count: usize = compiled.root_types.values().map(BTreeSet::len).sum();
    println!(
        "Compiling Zero-JIT .NET NativeAOT managed host ({rid}, {config}, {} rooted assembly/ies, {} rooted type(s))...",
        compiled.root_assembly_names.len(),
        rooted_type_count
    );

    publish_unbound_ios_host_from_props(toolchain, sdk, release, &props_path, libs_dir)
}

/// Re-anchors 32-bit `ARM64_RELOC_SUBTRACTOR` relocations inside a 64-bit Mach-O relocatable
/// object when they subtract a section's base entry at offset `0`. Rewriting each subtrahend to
/// the nearest existing defined entry at or before `r_address` in the same section preserves the
/// exact relative target offset while reducing unique large addends well below Xcode's `ld_prime`
/// 20-bit large-addend index limit.
fn reanchor_macho_arm64_subtractor_relocs(data: &mut [u8]) -> Result<usize> {
    const MH_MAGIC_64: u32 = 0xfeed_facf;
    const LC_SYMTAB: u32 = 0x02;
    const LC_SEGMENT_64: u32 = 0x19;
    const ARM64_RELOC_UNSIGNED: u32 = 0;
    const ARM64_RELOC_SUBTRACTOR: u32 = 1;
    const N_STAB: u8 = 0xe0;
    const N_TYPE: u8 = 0x0e;
    const N_SECT: u8 = 0x0e;
    const N_WEAK_DEF: u16 = 0x0080;

    if data.len() < 32 {
        return Ok(0);
    }
    let read_u16 = |buf: &[u8], o: usize| -> Result<u16> {
        let slice: [u8; 2] = buf
            .get(o..o + 2)
            .ok_or_else(|| anyhow::anyhow!("Mach-O truncated at {o}"))?
            .try_into()?;
        Ok(u16::from_le_bytes(slice))
    };
    let read_u32 = |buf: &[u8], o: usize| -> Result<u32> {
        let slice: [u8; 4] = buf
            .get(o..o + 4)
            .ok_or_else(|| anyhow::anyhow!("Mach-O truncated at {o}"))?
            .try_into()?;
        Ok(u32::from_le_bytes(slice))
    };
    let read_i32 = |buf: &[u8], o: usize| -> Result<i32> {
        let slice: [u8; 4] = buf
            .get(o..o + 4)
            .ok_or_else(|| anyhow::anyhow!("Mach-O truncated at {o}"))?
            .try_into()?;
        Ok(i32::from_le_bytes(slice))
    };
    let read_u64 = |buf: &[u8], o: usize| -> Result<u64> {
        let slice: [u8; 8] = buf
            .get(o..o + 8)
            .ok_or_else(|| anyhow::anyhow!("Mach-O truncated at {o}"))?
            .try_into()?;
        Ok(u64::from_le_bytes(slice))
    };

    if read_u32(data, 0)? != MH_MAGIC_64 {
        return Ok(0);
    }
    let ncmds = read_u32(data, 16)? as usize;

    struct SecInfo {
        addr: u64,
        size: u64,
        fileoff: usize,
        reloff: usize,
        nreloc: usize,
    }

    let mut sections: Vec<SecInfo> = Vec::new();
    let mut symoff: usize = 0;
    let mut nsyms: usize = 0;
    let mut off = 32usize;
    for _ in 0..ncmds {
        if off.checked_add(8).is_none_or(|end| end > data.len()) {
            break;
        }
        let cmd = read_u32(data, off)?;
        let cmdsize = read_u32(data, off + 4)? as usize;
        if cmdsize < 8 || off.checked_add(cmdsize).is_none_or(|end| end > data.len()) {
            break;
        }
        if cmd == LC_SEGMENT_64 && cmdsize >= 72 {
            let nsects = read_u32(data, off + 64)? as usize;
            let mut soff = off + 72;
            for _ in 0..nsects {
                if soff + 80 > off + cmdsize {
                    break;
                }
                let addr = read_u64(data, soff + 32)?;
                let size = read_u64(data, soff + 40)?;
                let fileoff = read_u32(data, soff + 48)? as usize;
                let reloff = read_u32(data, soff + 56)? as usize;
                let nreloc = read_u32(data, soff + 60)? as usize;
                sections.push(SecInfo {
                    addr,
                    size,
                    fileoff,
                    reloff,
                    nreloc,
                });
                soff += 80;
            }
        } else if cmd == LC_SYMTAB && cmdsize >= 24 {
            symoff = read_u32(data, off + 8)? as usize;
            nsyms = read_u32(data, off + 12)? as usize;
        }
        off += cmdsize;
    }

    let Some(symtab_end) = nsyms.checked_mul(16).and_then(|sz| symoff.checked_add(sz)) else {
        return Ok(0);
    };
    if nsyms == 0 || sections.is_empty() || symtab_end > data.len() {
        return Ok(0);
    }

    let mut sec_anchors: Vec<Vec<(u64, u32)>> = vec![Vec::new(); sections.len() + 1];
    let mut nlist_meta: Vec<(u8, u64)> = Vec::with_capacity(nsyms);
    for idx in 0..nsyms {
        let base = symoff + idx * 16;
        let n_type = data[base + 4];
        let n_sect = data[base + 5];
        let n_desc = read_u16(data, base + 6)?;
        let n_value = read_u64(data, base + 8)?;
        nlist_meta.push((n_sect, n_value));
        if (n_type & N_STAB) == 0
            && (n_type & N_TYPE) == N_SECT
            && (n_desc & N_WEAK_DEF) == 0
            && n_sect > 0
            && (n_sect as usize) <= sections.len()
        {
            let sec_addr = sections[n_sect as usize - 1].addr;
            if n_value >= sec_addr {
                sec_anchors[n_sect as usize].push((n_value - sec_addr, idx as u32));
            }
        }
    }
    for anchors in &mut sec_anchors {
        anchors.sort_unstable();
    }

    let mut reanchored = 0usize;
    for (sidx_zero, sec) in sections.iter().enumerate() {
        let sidx = sidx_zero + 1;
        let anchors = &sec_anchors[sidx];
        if anchors.len() < 2 || sec.nreloc < 2 {
            continue;
        }
        let Some(reltab_end) = sec
            .nreloc
            .checked_mul(8)
            .and_then(|sz| sec.reloff.checked_add(sz))
        else {
            continue;
        };
        if reltab_end > data.len() {
            continue;
        }
        for r_i in 0..sec.nreloc {
            let entry_off = sec.reloff + r_i * 8;
            let r_addr = read_i32(data, entry_off)?;
            let r_info = read_u32(data, entry_off + 4)?;
            let r_type = (r_info >> 28) & 0x0f;
            let r_extern = (r_info >> 27) & 0x01;
            let r_len = (r_info >> 25) & 0x03;
            if r_type != ARM64_RELOC_SUBTRACTOR || r_extern != 1 || r_len != 2 || r_addr < 0 {
                continue;
            }
            if r_i + 1 >= sec.nreloc {
                continue;
            }
            let next_off = entry_off + 8;
            let next_addr = read_i32(data, next_off)?;
            let next_info = read_u32(data, next_off + 4)?;
            let next_type = (next_info >> 28) & 0x0f;
            let next_len = (next_info >> 25) & 0x03;
            if next_addr != r_addr || next_type != ARM64_RELOC_UNSIGNED || next_len != 2 {
                continue;
            }
            let r_addr_u = r_addr as u64;
            if r_addr_u.checked_add(4).is_none_or(|end| end > sec.size) {
                continue;
            }
            let old_idx = (r_info & 0x00ff_ffff) as usize;
            let Some(&(old_sect, old_val)) = nlist_meta.get(old_idx) else {
                continue;
            };
            if old_sect as usize != sidx || old_val < sec.addr {
                continue;
            }
            let old_off = old_val - sec.addr;
            // Only rewrite subtractors anchored at the section base (offset 0) so independent
            // subsection atoms at non-zero offsets are never re-anchored across atom boundaries.
            if old_off != 0 {
                continue;
            }
            let pos = anchors.partition_point(|&(off_in_sec, _)| off_in_sec <= r_addr_u);
            if pos == 0 {
                continue;
            }
            let (new_off, new_idx) = anchors[pos - 1];
            if new_idx as usize == old_idx || new_off == 0 {
                continue;
            }
            let Some(patch_off) = sec.fileoff.checked_add(r_addr as usize) else {
                continue;
            };
            if patch_off.checked_add(4).is_none_or(|end| end > data.len()) {
                continue;
            }
            let old_addend = read_i32(data, patch_off)? as i64;
            let delta = new_off as i64;
            let new_addend = old_addend + delta;
            if new_addend < i32::MIN as i64 || new_addend > i32::MAX as i64 {
                continue;
            }
            data[patch_off..patch_off + 4].copy_from_slice(&(new_addend as i32).to_le_bytes());
            let new_info = (r_info & !0x00ff_ffff) | (new_idx & 0x00ff_ffff);
            data[entry_off + 4..entry_off + 8].copy_from_slice(&new_info.to_le_bytes());
            reanchored += 1;
        }
    }
    Ok(reanchored)
}

fn reanchor_nativeaot_archive_relocs(archive_path: &Path) -> Result<usize> {
    #[cfg(not(target_os = "macos"))]
    {
        let _ = archive_path;
        Ok(0)
    }
    #[cfg(target_os = "macos")]
    {
        let member = "Unbound.IosHost.o";
        let list = Command::new("/usr/bin/ar")
            .arg("t")
            .arg(archive_path)
            .output()
            .with_context(|| format!("listing members of {}", archive_path.display()))?;
        if !list.status.success()
            || !String::from_utf8_lossy(&list.stdout)
                .lines()
                .any(|l| l.trim() == member)
        {
            return Ok(0);
        }

        let work_dir = std::env::temp_dir().join(format!(
            "unbound-reanchor-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        fs::create_dir_all(&work_dir)?;
        let res = (|| -> Result<usize> {
            let extract = Command::new("/usr/bin/ar")
                .arg("x")
                .arg(archive_path)
                .arg(member)
                .current_dir(&work_dir)
                .output()
                .context("extracting NativeAOT object from archive")?;
            if !extract.status.success() {
                bail!(
                    "ar x failed: {}",
                    String::from_utf8_lossy(&extract.stderr).trim()
                );
            }
            let obj_path = work_dir.join(member);
            let mut bytes = fs::read(&obj_path)?;
            let count = reanchor_macho_arm64_subtractor_relocs(&mut bytes)?;
            if count > 0 {
                fs::write(&obj_path, &bytes)?;
                let replace = Command::new("/usr/bin/ar")
                    .args(["rs"])
                    .arg(archive_path)
                    .arg(&obj_path)
                    .output()
                    .context("updating NativeAOT archive after relocation re-anchoring")?;
                if !replace.status.success() {
                    bail!(
                        "ar rs failed: {}",
                        String::from_utf8_lossy(&replace.stderr).trim()
                    );
                }
            }
            Ok(count)
        })();
        let _ = fs::remove_dir_all(&work_dir);
        res
    }
}

/// Scans a single BSD `ar` slice (located at `base_offset` inside `file_for_macho`) and drops
/// duplicate object members sharing a basename whose defined external Mach-O exports are all
/// already provided by an earlier member. Returns `(dropped_count, deduplicated_bytes)` — when
/// `dropped_count == 0`, returns `(0, None)` without allocating an output buffer.
fn deduplicate_ar_slice_bytes(
    file_for_macho: &mut fs::File,
    raw: &[u8],
    base_offset: u64,
) -> (usize, Option<Vec<u8>>) {
    const AR_MAGIC: &[u8; 8] = b"!<arch>\n";
    if raw.len() < AR_MAGIC.len() || &raw[..8] != AR_MAGIC {
        return (0, None);
    }

    let mut seen_member_symbols: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    let mut kept_ranges: Vec<(usize, usize)> = Vec::new();
    let mut dropped = 0usize;

    let mut pos = 8usize;
    while pos + 60 <= raw.len() {
        let hdr = &raw[pos..pos + 60];
        if hdr[58] != b'`' || hdr[59] != b'\n' {
            return (0, None);
        }
        let size_str = std::str::from_utf8(&hdr[48..58]).unwrap_or("").trim();
        let Ok(member_size) = size_str.parse::<usize>() else {
            return (0, None);
        };
        let payload_start = pos + 60;
        let Some(payload_end) = payload_start.checked_add(member_size) else {
            return (0, None);
        };
        if payload_end > raw.len() {
            return (0, None);
        }
        let next_pos = payload_end + (payload_end & 1);
        let raw_name = std::str::from_utf8(&hdr[0..16]).unwrap_or("").trim();
        // SysV/GNU extended filename table (`//`) is referenced by `/<offset>` members; bail out
        // cleanly without modifying the archive (iOS static libraries use BSD `ar`).
        if raw_name == "//" {
            return (0, None);
        }
        let is_sysv_symdef = raw_name == "/";
        let (member_name, obj_offset, obj_size) = if let Some(ext_len_str) =
            raw_name.strip_prefix("#1/")
            && let Ok(ext_len) = ext_len_str.parse::<usize>()
            && ext_len <= member_size
        {
            let name_bytes = &raw[payload_start..payload_start + ext_len];
            let trimmed_len = name_bytes
                .iter()
                .position(|&b| b == 0)
                .unwrap_or(name_bytes.len());
            let name = std::str::from_utf8(&name_bytes[..trimmed_len])
                .unwrap_or("")
                .to_string();
            (name, payload_start + ext_len, member_size - ext_len)
        } else {
            (
                raw_name.trim_end_matches('/').to_string(),
                payload_start,
                member_size,
            )
        };

        // Strip BSD 32/64-bit (`__.SYMDEF`, `__.SYMDEF SORTED`, `__.SYMDEF_64`, `__.SYMDEF_64 SORTED`)
        // and SysV (`/`) archive index tables; `ranlib` rebuilds a fresh index after rewriting.
        let is_symdef = is_sysv_symdef || member_name.starts_with("__.SYMDEF");

        let mut drop_this = false;
        if !is_symdef && !member_name.is_empty() && obj_size >= 28 {
            let mut exports: BTreeSet<String> = BTreeSet::new();
            visit_defined_macho_exports(
                file_for_macho,
                base_offset + obj_offset as u64,
                obj_size as u64,
                &mut |sym_str, _| {
                    exports.insert(sym_str.to_string());
                },
            );
            if !exports.is_empty() {
                let entry = seen_member_symbols.entry(member_name.clone()).or_default();
                // Drop a same-basename member only when every defined external export (including
                // C++ `_Z...` mangled exports) is already provided by an earlier member.
                if exports.iter().all(|sym| entry.contains(sym)) {
                    drop_this = true;
                } else {
                    entry.extend(exports);
                }
            }
        }

        if drop_this {
            dropped += 1;
        } else if !is_symdef {
            kept_ranges.push((pos, payload_end));
        }
        pos = next_pos;
    }

    if dropped == 0 {
        return (0, None);
    }

    let mut out = Vec::with_capacity(raw.len());
    out.extend_from_slice(AR_MAGIC);
    for (start, end) in kept_ranges {
        out.extend_from_slice(&raw[start..end]);
        if (end - start) & 1 == 1 {
            out.push(b'\n');
        }
    }
    (dropped, Some(out))
}

/// Removes duplicate object members inside a thin or fat/universal static archive when two members
/// share the same basename and define overlapping external Mach-O exports (e.g. duplicate minipal
/// objects in `libunbound_managed.a` or duplicate proto objects in third-party `.a` archives).
/// This keeps the archive safe when an Xcode postprocessor adds `-all_load` to `OTHER_LDFLAGS`.
fn deduplicate_archive_members(archive_path: &Path) -> Result<usize> {
    const AR_MAGIC: &[u8; 8] = b"!<arch>\n";
    let raw = fs::read(archive_path)
        .with_context(|| format!("reading static archive {}", archive_path.display()))?;
    let mut file_for_macho = fs::File::open(archive_path)?;

    if raw.len() >= AR_MAGIC.len() && &raw[..8] == AR_MAGIC {
        let (dropped, Some(out)) = deduplicate_ar_slice_bytes(&mut file_for_macho, &raw, 0) else {
            return Ok(0);
        };
        let tmp_path = archive_path.with_extension(format!("dedup.{}.tmp", std::process::id()));
        let replace_result = (|| -> Result<()> {
            fs::write(&tmp_path, &out)?;
            #[cfg(target_os = "macos")]
            {
                let ranlib = Command::new("/usr/bin/ranlib")
                    .arg(&tmp_path)
                    .output()
                    .context("running ranlib after archive member deduplication")?;
                if !ranlib.status.success() {
                    bail!(
                        "ranlib failed on {}: {}",
                        archive_path.display(),
                        String::from_utf8_lossy(&ranlib.stderr).trim()
                    );
                }
            }
            fs::rename(&tmp_path, archive_path)?;
            Ok(())
        })();
        if replace_result.is_err() {
            let _ = fs::remove_file(&tmp_path);
        }
        replace_result?;
        return Ok(dropped);
    }

    // Handle Mach-O universal/fat static archives by deduplicating the arm64 `ar` slice in-place.
    if let Some(slices) = read_fat_slices(&mut file_for_macho, raw.len() as u64)
        && let Some(&(_, slice_off, slice_size)) = slices
            .iter()
            .find(|(cputype, _, _)| *cputype == MACHO_CPU_TYPE_ARM64)
        && let (Ok(off), Ok(sz)) = (usize::try_from(slice_off), usize::try_from(slice_size))
        && off.checked_add(sz).is_some_and(|end| end <= raw.len())
    {
        let (dropped, Some(out)) =
            deduplicate_ar_slice_bytes(&mut file_for_macho, &raw[off..off + sz], slice_off)
        else {
            return Ok(0);
        };
        let tmp_slice =
            archive_path.with_extension(format!("arm64.dedup.{}.a", std::process::id()));
        let tmp_fat = archive_path.with_extension(format!("fat.dedup.{}.a", std::process::id()));
        let replace_result = (|| -> Result<()> {
            fs::write(&tmp_slice, &out)?;

            #[cfg(target_os = "macos")]
            {
                let ranlib = Command::new("/usr/bin/ranlib")
                    .arg(&tmp_slice)
                    .output()
                    .context("running ranlib on deduplicated arm64 fat archive slice")?;
                if !ranlib.status.success() {
                    bail!(
                        "ranlib failed on {}: {}",
                        tmp_slice.display(),
                        String::from_utf8_lossy(&ranlib.stderr).trim()
                    );
                }
                let lipo = Command::new("/usr/bin/lipo")
                    .arg(archive_path)
                    .args(["-replace", "arm64"])
                    .arg(&tmp_slice)
                    .arg("-output")
                    .arg(&tmp_fat)
                    .output()
                    .context("running lipo -replace arm64 after archive member deduplication")?;
                if !lipo.status.success() {
                    bail!(
                        "lipo -replace arm64 failed on {}: {}",
                        archive_path.display(),
                        String::from_utf8_lossy(&lipo.stderr).trim()
                    );
                }
                fs::rename(&tmp_fat, archive_path)?;
                Ok(())
            }

            #[cfg(not(target_os = "macos"))]
            {
                fs::rename(&tmp_slice, archive_path)?;
                Ok(())
            }
        })();
        let _ = fs::remove_file(&tmp_slice);
        if replace_result.is_err() {
            let _ = fs::remove_file(&tmp_fat);
        }
        replace_result?;
        return Ok(dropped);
    }

    Ok(0)
}

fn pack_ios_scenes(
    project: &Project,
    scenes_out_dir: &Path,
    override_scenes: &[String],
) -> Result<(Vec<String>, [f32; 4])> {
    let mut packed = Vec::new();
    let mut clear_color = [0.192f32, 0.302, 0.475, 1.0];
    let mut clear_found = false;

    let enabled_scenes: Vec<PathBuf> = if !override_scenes.is_empty() {
        crate::asset_discovery::resolve_override_scenes(project, override_scenes)
            .into_iter()
            .map(|(_, path)| path)
            .filter(|p| p.is_file())
            .collect()
    } else {
        project
            .settings
            .build_scenes
            .iter()
            .filter(|s| s.enabled)
            .map(|s| project.root.join(&s.path))
            .filter(|p| p.is_file())
            .collect()
    };

    let scene_paths = if enabled_scenes.is_empty() {
        find_first_unity_scene(&project.root).into_iter().collect()
    } else {
        enabled_scenes
    };

    for (idx, scene_path) in scene_paths.iter().enumerate() {
        if !clear_found
            && let Ok(text) = fs::read_to_string(scene_path)
            && let Some(c) = extract_camera_clear_color(&text)
        {
            clear_color = c;
            clear_found = true;
        }
        let dest_name = format!("{idx}.unity");
        fs::copy(scene_path, scenes_out_dir.join(&dest_name))?;
        packed.push(format!("scenes/{dest_name}"));
    }
    Ok((packed, clear_color))
}

/// Removes raw `.unity` scene copies under `Data/unbound/scenes/` once their baked `.udoc`
/// counterparts exist (and after script GUID discovery has scanned them), updating `packed_scenes`
/// to point at the `.udoc` files so standalone iOS `.app` bundles do not ship duplicate scene YAML.
fn dedup_baked_ios_scenes(unbound_data_dir: &Path, packed_scenes: &mut [String]) -> usize {
    let mut removed = 0usize;
    for entry in packed_scenes.iter_mut() {
        let Some(stem) = entry.strip_suffix(".unity") else {
            continue;
        };
        let udoc_rel = format!("{stem}.udoc");
        if unbound_data_dir.join(&udoc_rel).is_file() {
            let unity_file = unbound_data_dir.join(&*entry);
            if unity_file.is_file() && fs::remove_file(&unity_file).is_ok() {
                removed += 1;
            }
            *entry = udoc_rel;
        }
    }
    removed
}

fn find_first_unity_scene(project_root: &Path) -> Option<PathBuf> {
    let assets = project_root.join("Assets");
    if !assets.is_dir() {
        return None;
    }
    let mut scenes = Vec::new();
    for entry in WalkDir::new(&assets).into_iter().filter_map(|e| e.ok()) {
        if entry.file_type().is_file()
            && entry
                .path()
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("unity"))
        {
            scenes.push(entry.path().to_path_buf());
        }
    }
    scenes.sort();
    scenes.into_iter().next()
}

fn extract_camera_clear_color(scene_yaml: &str) -> Option<[f32; 4]> {
    let idx = scene_yaml.find("m_BackGroundColor:")?;
    let line = scene_yaml[idx..].lines().next()?;
    let brace_start = line.find('{')?;
    let brace_end = line.find('}')?;
    let inner = &line[brace_start + 1..brace_end];
    let mut r = 0.192f32;
    let mut g = 0.302f32;
    let mut b = 0.475f32;
    let mut a = 1.0f32;
    for part in inner.split(',') {
        let mut kv = part.split(':');
        let key = kv.next()?.trim();
        let val: f32 = kv.next()?.trim().parse().ok()?;
        match key {
            "r" => r = val,
            "g" => g = val,
            "b" => b = val,
            "a" => a = val,
            _ => {}
        }
    }
    Some([r, g, b, a])
}

fn prepare_ios_build_callbacks(
    project: &Project,
    args: &IosBuildArgs,
    sdk: IosSdk,
    runtime_slot: &mut crate::execute_method::RuntimeHandle<'_>,
) -> Result<crate::build_callbacks::PreparedBuildCallbacks> {
    if args.no_build_callbacks || (args.skip_scripts && !args.run_build_callbacks) {
        return Ok(crate::build_callbacks::PreparedBuildCallbacks::default());
    }
    match runtime_slot {
        crate::execute_method::RuntimeHandle::Shared(_) => {
            Ok(crate::build_callbacks::PreparedBuildCallbacks {
                preprocess_count: 1,
                post_generate_gradle_count: 0,
                postprocess_count: 1,
                excluded_plugins: Vec::new(),
            })
        }
        crate::execute_method::RuntimeHandle::Owned(owned_slot) => {
            crate::build_callbacks::prepare_editor_build_callbacks(
                project,
                "iOS",
                Some(sdk.unity_sdk_version()),
                &[],
                args.run_build_callbacks,
                args.no_build_callbacks,
                args.skip_scripts,
                owned_slot,
            )
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn invoke_ios_build_callbacks(
    runtime: &unbound_host::ManagedRuntime,
    phase: &str,
    sdk: IosSdk,
    output_path: &Path,
    release: bool,
    total_size: u64,
    elapsed_ms: f64,
    succeeded: bool,
) -> Result<Vec<String>> {
    crate::build_callbacks::invoke_build_callbacks(
        runtime,
        phase,
        "iOS",
        Some(sdk.unity_sdk_version()),
        output_path,
        None,
        release,
        false,
        total_size,
        elapsed_ms,
        succeeded,
    )
}

fn is_test_or_editor_assembly(name: &str) -> bool {
    let lower = name.trim_end_matches(".dll").to_ascii_lowercase();
    lower == "unityengine.testrunner"
        || lower == "nunit.framework"
        || lower == "unity.performancetesting"
        || lower.starts_with("unityeditor")
        || lower.ends_with(".editor")
        || lower.ends_with(".tests")
        || lower.ends_with(".test")
        || lower.ends_with(".testframework")
}

fn collect_referenced_script_guids(project_root: &Path, scenes_out_dir: &Path) -> BTreeSet<String> {
    let mut guids = BTreeSet::new();
    let mut scan_yaml = |text: &str| {
        let bytes = text.as_bytes();
        let needle = b"guid:";
        let mut i = 0;
        while i + needle.len() < bytes.len() {
            if &bytes[i..i + needle.len()] == needle {
                let mut j = i + needle.len();
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
                let start = j;
                while j < bytes.len() && bytes[j].is_ascii_hexdigit() {
                    j += 1;
                }
                if j - start == 32
                    && let Ok(s) = std::str::from_utf8(&bytes[start..j])
                {
                    guids.insert(s.to_ascii_lowercase());
                }
                i = j;
            } else {
                i += 1;
            }
        }
    };

    // 1. Scan packed build scenes (`.unity` copied into `scenes_out_dir`).
    if scenes_out_dir.is_dir() {
        for entry in WalkDir::new(scenes_out_dir)
            .into_iter()
            .filter_map(|e| e.ok())
        {
            if entry.file_type().is_file()
                && entry
                    .path()
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| e.eq_ignore_ascii_case("unity"))
                && let Ok(text) = fs::read_to_string(entry.path())
            {
                scan_yaml(&text);
            }
        }
    }

    // 2. Scan prefabs & ScriptableObject `.asset` files in `Resources/` folders (outside `Editor/`).
    let assets_dir = project_root.join("Assets");
    if assets_dir.is_dir() {
        for entry in WalkDir::new(&assets_dir).into_iter().filter_map(|e| e.ok()) {
            if !entry.file_type().is_file() {
                continue;
            }
            let Ok(rel) = entry.path().strip_prefix(project_root) else {
                continue;
            };
            let rel_str = rel.to_string_lossy().replace('\\', "/");
            let segs: Vec<&str> = rel_str.split('/').collect();
            if segs.iter().any(|s| s.eq_ignore_ascii_case("Editor"))
                || !segs.iter().any(|s| s.eq_ignore_ascii_case("Resources"))
            {
                continue;
            }
            if entry
                .path()
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| {
                    e.eq_ignore_ascii_case("prefab") || e.eq_ignore_ascii_case("asset")
                })
                && let Ok(text) = fs::read_to_string(entry.path())
            {
                scan_yaml(&text);
            }
        }
    }
    guids
}

/// Returns `true` when `pod install` output indicates a transient CDN / transport drop where
/// retrying (and falling back to HTTP/1.1) can succeed.
fn is_transient_pod_network_error(output: &str) -> bool {
    const TRANSIENT_CURL_CODES: &[&str] = &[
        "curl: (18)", // partial file / transfer closed mid-stream
        "curl: (28)", // operation timed out
        "curl: (35)", // SSL connect error
        "curl: (52)", // empty reply from server
        "curl: (56)", // recv failure / connection reset
        "curl: (92)", // HTTP/2 framing layer error
    ];
    TRANSIENT_CURL_CODES
        .iter()
        .any(|code| output.contains(code))
}

/// Returns `true` when a managed precompiled plugin DLL is eligible for staging into an iOS
/// player build. Always excludes analyzers, non-iOS plugins, and `Editor/` paths; keeps
/// iOS-compatible plugins under `Tests/` when a compiled player assembly actually referenced
/// that DLL during compilation (preventing runtime `FileNotFoundException`).
fn is_eligible_ios_managed_plugin(plugin: &Plugin, graph_plugin_paths: &HashSet<&Path>) -> bool {
    if plugin.analyzer || !plugin.compatible_with("iOS") || !plugin.file.is_file() {
        return false;
    }
    if plugin
        .path
        .split('/')
        .any(|seg| seg.eq_ignore_ascii_case("Editor"))
    {
        return false;
    }
    if plugin
        .path
        .split('/')
        .any(|seg| seg.eq_ignore_ascii_case("Tests"))
        && !graph_plugin_paths.contains(plugin.file.as_path())
    {
        return false;
    }
    !plugin.file_name().is_empty()
}

fn compile_ios_scripts(
    project: &Project,
    out_dir: &Path,
    scenes_out_dir: &Path,
    extra_reachable_guids: &BTreeSet<String>,
    serialize_reference_types: &BTreeSet<(String, String)>,
    is_release: bool,
    extra_scripting_defines: &[String],
    runtime_slot: &mut crate::execute_method::RuntimeHandle<'_>,
) -> Result<IosCompiledManaged> {
    let plugins = unbound_runtime::prepare_plugins(project);
    let graph = project.script_graph_with_plugins(CompileMode::Player, "iOS", &plugins)?;
    let mut graph_sources = crate::package_gate::collect_graph_source_paths(&graph);
    graph_sources.extend(
        plugins
            .iter()
            .filter(|p| p.compatible_with("iOS"))
            .map(|p| p.file.clone()),
    );
    crate::package_gate::verify_player_outputs(project, &graph_sources)?;
    let editor_only_assemblies: BTreeSet<String> = graph
        .assemblies
        .iter()
        .filter(|a| a.editor_only)
        .map(|a| a.name.to_ascii_lowercase())
        .collect();
    let is_excluded_asm = |name: &str| {
        let simple = name.strip_suffix(".dll").unwrap_or(name);
        is_test_or_editor_assembly(simple)
            || editor_only_assemblies.contains(&simple.to_ascii_lowercase())
    };
    let mut result = IosCompiledManaged::default();
    result.link_rules = scan_unity_link_xml(&project.root, &project.packages)?;
    if !result.link_rules.source_files.is_empty() {
        println!(
            "Scanned {} Unity link.xml file(s) ({} assembly rule(s)) for NativeAOT trimmer roots",
            result.link_rules.source_files.len(),
            result.link_rules.assemblies.len()
        );
    }

    let mut initializer_types: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    let mut preserved_types: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    let mut serializable_types: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();

    // Discover custom attributes derived from `UnityEngine.Scripting.PreserveAttribute` so
    // types attributed with them are rooted under NativeAOT just like UnityLinker does.
    let mut preserve_attr_names: BTreeSet<String> = [
        "Preserve".to_string(),
        "PreserveAttribute".to_string(),
        "UnityEngine.Scripting.Preserve".to_string(),
        "UnityEngine.Scripting.PreserveAttribute".to_string(),
        // Common Unity DI attributes (Zenject/Extenject, VContainer, Reflex) that derive from
        // PreserveAttribute in precompiled assemblies and rely on reflection instantiation.
        "Inject".to_string(),
        "InjectAttribute".to_string(),
        "InjectLocal".to_string(),
        "InjectOptional".to_string(),
    ]
    .into_iter()
    .collect();
    let mut source_cache: Vec<(usize, usize, Option<String>)> = Vec::new();
    for (ai, asm) in graph.assemblies.iter().enumerate() {
        for (si, src) in asm.sources.iter().enumerate() {
            let text = unbound_project::script_class::read_source_text(&src.file);
            if let Some(ref t) = text
                && t.contains("PreserveAttribute")
            {
                for derived in extract_preserve_derived_attribute_names(t) {
                    preserve_attr_names.insert(derived);
                }
            }
            source_cache.push((ai, si, text));
        }
    }

    // Build script GUID -> (assembly, namespace, class_name, execution_order) table from sources + .meta.
    let file_aliases = project.compat_guid_aliases_by_file();
    let mut player_class_bases: Vec<(String, String, String, bool, Vec<String>)> = Vec::new();
    let mut all_player_types_by_simple: BTreeMap<String, Vec<(String, String)>> = BTreeMap::new();
    let mut di_bound_type_refs: BTreeSet<String> = BTreeSet::new();
    for (ai, si, source_text) in source_cache {
        let asm = &graph.assemblies[ai];
        let src = &asm.sources[si];
        let stem = src.file.file_stem().and_then(|s| s.to_str()).unwrap_or("");
        let (namespace, class_name) = source_text
            .as_deref()
            .and_then(|text| unbound_project::script_class::script_class(text, stem))
            .unwrap_or_else(|| {
                let ns = source_text
                    .as_deref()
                    .and_then(extract_first_namespace)
                    .unwrap_or_default();
                (ns, stem.to_string())
            });
        if !class_name.is_empty() {
            let full_name = if namespace.is_empty() {
                class_name.clone()
            } else {
                format!("{namespace}.{class_name}")
            };
            if !is_excluded_asm(&asm.name) {
                all_player_types_by_simple
                    .entry(class_name.clone())
                    .or_default()
                    .push((asm.name.clone(), full_name.clone()));
                if let Some(text) = source_text.as_deref() {
                    for (decl_simple, decl_full) in
                        extract_declared_concrete_types(text, &namespace)
                    {
                        let entry = all_player_types_by_simple
                            .entry(decl_simple.clone())
                            .or_default();
                        let pair = (asm.name.clone(), decl_full);
                        if !entry.contains(&pair) {
                            entry.push(pair);
                        }
                        // Also register as a nested type inside the primary file class so nested
                        // DTOs (e.g. `Outer/InnerConfig`) are preserved when referenced by simple name.
                        if decl_simple != class_name {
                            let nested = (asm.name.clone(), format!("{full_name}/{decl_simple}"));
                            if !entry.contains(&nested) {
                                entry.push(nested);
                            }
                        }
                    }
                    if text.contains("RuntimeInitializeOnLoadMethod") {
                        initializer_types
                            .entry(asm.name.clone())
                            .or_default()
                            .insert(full_name.clone());
                    }
                    if source_uses_preserve_attribute(text, &preserve_attr_names) {
                        preserved_types
                            .entry(asm.name.clone())
                            .or_default()
                            .insert(full_name.clone());
                    }
                    classify_source_serialization_trim_roots(
                        &asm.name,
                        &full_name,
                        &namespace,
                        text,
                        &mut preserved_types,
                        &mut serializable_types,
                    );
                    for di_ref in extract_di_bound_type_names(text) {
                        di_bound_type_refs.insert(di_ref);
                    }
                    for (decl_full, decl_simple, instantiable, bases) in
                        extract_all_class_bases(text, &namespace)
                    {
                        player_class_bases.push((
                            asm.name.clone(),
                            decl_full,
                            decl_simple,
                            instantiable,
                            bases,
                        ));
                    }
                }
            }
            let meta_path = PathBuf::from(format!("{}.meta", src.file.display()));
            if let Ok(meta_text) = fs::read_to_string(&meta_path)
                && let Ok(meta_val) = unbound_yaml::parse_meta_value(&meta_text)
                && let Some(guid) = meta_val
                    .get("guid")
                    .and_then(|v| v.as_str())
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
            {
                let execution_order = meta_val
                    .get("MonoImporter")
                    .and_then(|m| m.get("executionOrder"))
                    .and_then(|v| v.as_i64())
                    .unwrap_or(0) as i32;
                let entry = IosScriptEntry {
                    assembly: asm.name.clone(),
                    namespace,
                    class_name,
                    execution_order,
                };
                if let Some(aliases) = file_aliases
                    .get(&src.file)
                    .or_else(|| file_aliases.get(&unbound_project::landing(&src.file)))
                {
                    for alias in aliases {
                        result
                            .script_map
                            .entry(alias.to_ascii_lowercase())
                            .or_insert_with(|| entry.clone());
                    }
                }
                result.script_map.insert(guid.to_ascii_lowercase(), entry);
            }
        }
    }

    resolve_di_bound_trim_roots(
        &di_bound_type_refs,
        &all_player_types_by_simple,
        &mut preserved_types,
    );

    // Preserve compiled player `MonoBehaviour` / `ScriptableObject` / `UIBehaviour` subclasses
    // (including transitive hierarchies like `DerivedKernel : BaseKernel : MonoBehaviour`) so
    // runtime `AddComponent<T>()` and `ScriptableObject.CreateInstance<T>()` work under NativeAOT.
    let mut unity_object_bases: BTreeSet<String> = [
        "MonoBehaviour",
        "ScriptableObject",
        "StateMachineBehaviour",
        "UIBehaviour",
        "Graphic",
        "MaskableGraphic",
        "Selectable",
        "TMP_Text",
        "Component",
    ]
    .into_iter()
    .map(String::from)
    .collect();
    loop {
        let mut changed = false;
        for (asm_name, full_name, simple_name, instantiable, bases) in &player_class_bases {
            if bases.iter().any(|b| {
                unity_object_bases.contains(b)
                    || b.ends_with("MonoBehaviour")
                    || b.ends_with("ScriptableObject")
            }) {
                if *instantiable {
                    preserved_types
                        .entry(asm_name.clone())
                        .or_default()
                        .insert(full_name.clone());
                }
                if unity_object_bases.insert(simple_name.clone()) {
                    changed = true;
                }
            }
        }
        if !changed {
            break;
        }
    }

    let mut request = project.compile_request(
        &graph,
        CompileMode::Player,
        false,
        if is_release {
            unbound_project::CodeOptimization::Release
        } else {
            unbound_project::CodeOptimization::Debug
        },
    );
    // Pin delegate arguments passed to `[DllImport]` / `Marshal.GetFunctionPointerForDelegate`
    // (including inside static constructors) so NativeAOT GC never collects reverse-P/Invoke
    // thunks retained by native iOS SDKs, while preserving the Unity profile's language version.
    request.pin_pinvoke_callbacks = true;
    for asm in &mut request.assemblies {
        if is_release {
            // Unity Release iOS builds do not define `DEVELOPMENT_BUILD` or `DEBUG`.
            asm.defines
                .retain(|d| d != "DEVELOPMENT_BUILD" && d != "DEBUG");
        }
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

    let mut compiled_assemblies: Vec<String> = Vec::new();
    if !request.assemblies.is_empty() {
        println!(
            "Compiling {} managed script assemblies for iOS...",
            request.assemblies.len()
        );
        let runtime = runtime_slot.get_or_init()?;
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
        if let Some(dir_str) = facades["outputDir"].as_str() {
            result.facade_dir = Some(PathBuf::from(dir_str));
        }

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
                "{} iOS script assembly(s) failed to compile",
                response.failed
            );
        }

        fs::create_dir_all(out_dir)?;
        for asm in &response.assemblies {
            if let Some(dll) = &asm.dll
                && dll.is_file()
            {
                let asm_simple = asm.name.strip_suffix(".dll").unwrap_or(&asm.name);
                if is_excluded_asm(asm_simple) {
                    continue;
                }
                let file_name = format!("{asm_simple}.dll");
                let dest = out_dir.join(&file_name);
                fs::copy(dll, &dest)?;
                result.packed_paths.push(format!("managed/{file_name}"));
                result.dll_paths.push(dest);
                if !compiled_assemblies.iter().any(|n| n == asm_simple) {
                    compiled_assemblies.push(asm_simple.to_string());
                }
            }
        }
    }

    // Copy runtime-compatible managed plugin DLLs as NativeAOT `<Reference>`s (trimmed unless
    // reachable from game code), excluding analyzers, Editor-folder DLLs, and unreferenced test
    // frameworks. Any iOS-compatible plugin DLL that a compiled player assembly actually
    // referenced during compilation (even inside a `Tests/` folder) must be staged so NativeAOT
    // resolves its runtime assembly references without `FileNotFoundException`.
    // Deduplicate by file name with the same version + release-profile GUID rules used by script
    // compilation so NativeAOT always links the exact copy Roslyn compiled against.
    let graph_plugin_paths: HashSet<&Path> = graph
        .assemblies
        .iter()
        .filter(|asm| !is_excluded_asm(&asm.name))
        .flat_map(|asm| asm.plugins.iter().map(PathBuf::as_path))
        .collect();
    let eligible_plugins: Vec<&Plugin> = plugins
        .iter()
        .filter(|plugin| {
            if !is_eligible_ios_managed_plugin(plugin, &graph_plugin_paths) {
                return false;
            }
            let file_name = plugin.file_name();
            let simple = file_name.strip_suffix(".dll").unwrap_or(file_name);
            !is_excluded_asm(simple)
        })
        .collect();
    let selected_plugins = unbound_project::assemblies::select_staged_plugins(
        eligible_plugins,
        &graph,
        &project.profile,
    );
    let mut plugin_dll_paths: Vec<PathBuf> = Vec::new();
    for plugin in selected_plugins {
        let file_name = plugin.file_name();
        let simple = file_name.strip_suffix(".dll").unwrap_or(file_name);
        let dest = out_dir.join(file_name);
        if !dest.exists() {
            fs::create_dir_all(out_dir)?;
            fs::copy(&plugin.file, &dest)?;
            result.packed_paths.push(format!("managed/{file_name}"));
            result.dll_paths.push(dest.clone());
        }
        plugin_dll_paths.push(dest);
        let meta_path = PathBuf::from(format!("{}.meta", plugin.file.display()));
        if let Ok(meta_text) = fs::read_to_string(&meta_path)
            && let Ok(meta_val) = unbound_yaml::parse_meta_value(&meta_text)
            && let Some(guid) = meta_val
                .get("guid")
                .and_then(|v| v.as_str())
                .map(str::trim)
                .filter(|s| s.len() == 32)
        {
            result
                .plugin_dll_guids
                .insert(guid.to_ascii_lowercase(), simple.to_string());
        }
    }

    // Apply all 8 desktop Cecil IL compatibility passes to staged iOS game and precompiled plugin
    // assemblies before NativeAOT compilation (and emit `Unbound.EngineMath.dll` when widened).
    if !result.dll_paths.is_empty() {
        let runtime = runtime_slot.get_or_init()?;
        if result.facade_dir.is_none()
            && let Ok(facades) = unbound_runtime::config::ensure_facades(project, runtime)
        {
            result.facade_dir = Some(facades.output_dir);
        }
        let mut search_dirs: Vec<PathBuf> = Vec::new();
        if let Some(ref fdir) = result.facade_dir {
            search_dirs.push(fdir.clone());
        }
        search_dirs.push(project.install.managed_engine_dir().to_path_buf());
        let plugin_dll_names: Vec<String> = plugin_dll_paths
            .iter()
            .filter_map(|p| p.file_name().and_then(|n| n.to_str()).map(String::from))
            .collect();
        let report = crate::il_passes::rewrite_mobile_assemblies(
            runtime,
            "iOS",
            out_dir,
            result.facade_dir.as_deref(),
            &project.version.to_string(),
            &search_dirs,
            &plugin_dll_names,
        )?;
        if let Some(engine_math_file) = report.engine_math_dll {
            let em_path = out_dir.join(&engine_math_file);
            if em_path.is_file() {
                result
                    .packed_paths
                    .push(format!("managed/{engine_math_file}"));
                result.dll_paths.push(em_path);
            }
        }
    }

    // Scan precompiled managed plugin DLLs for concrete MonoBehaviour / ScriptableObject /
    // Component subclasses and scan all staged player DLLs for Unity linker preservation
    // attributes (`[Preserve]`, `[RuntimeInitializeOnLoadMethod]`, `[assembly: AlwaysLinkAssembly]`,
    // `[assembly: Preserve]`) so NativeAOT preserves them for runtime reflection & initialization.
    let mut plugin_root_assemblies: BTreeSet<String> = BTreeSet::new();
    let mut plugin_initializer_assemblies: BTreeSet<String> = BTreeSet::new();
    if (!plugin_dll_paths.is_empty() || !result.dll_paths.is_empty())
        && let Ok(runtime) = runtime_slot.get_or_init()
    {
        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct ScannedPluginType {
            assembly: String,
            full_name: String,
        }
        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct ScanPluginTypesResponse {
            #[serde(default)]
            types: Vec<ScannedPluginType>,
            #[serde(default)]
            serializable_types: Vec<ScannedPluginType>,
            #[serde(default)]
            binary_formatter_rd_types: Vec<String>,
            #[serde(default)]
            odin_serializer_rd_types: Vec<String>,
            #[serde(default)]
            dynamic_dependency_types: Vec<ScannedPluginType>,
            #[serde(default)]
            root_assemblies: Vec<String>,
            #[serde(default)]
            initializer_assemblies: Vec<String>,
            #[serde(default)]
            assembly_references: BTreeMap<String, Vec<String>>,
            #[serde(default)]
            expanded_link_xml_types: BTreeMap<String, BTreeMap<String, Vec<String>>>,
        }
        let mut link_xml_wildcards: BTreeMap<String, Vec<String>> = BTreeMap::new();
        for (lower_asm, rule) in &result.link_rules.assemblies {
            if rule.preserve_all {
                continue;
            }
            let pats: Vec<String> = rule
                .types
                .keys()
                .filter(|pat| is_expandable_link_xml_wildcard(pat))
                .cloned()
                .collect();
            if !pats.is_empty() {
                link_xml_wildcards.insert(lower_asm.clone(), pats);
            }
        }
        let req = json!({
            "dllPaths": plugin_dll_paths.iter().map(|p| p.to_string_lossy().to_string()).collect::<Vec<_>>(),
            "preserveScanDllPaths": result.dll_paths.iter().map(|p| p.to_string_lossy().to_string()).collect::<Vec<_>>(),
            "linkXmlWildcards": link_xml_wildcards,
        });
        if let Ok(resp) = runtime.call::<_, ScanPluginTypesResponse>("scan-plugin-types", &req) {
            for (asm_key, pat_map) in resp.expanded_link_xml_types {
                if let Some(rule) = result
                    .link_rules
                    .assemblies
                    .get_mut(&asm_key.to_ascii_lowercase())
                {
                    for (pat, matched_types) in pat_map {
                        if let Some(mode) = rule.types.remove(&pat) {
                            for exact_ty in matched_types {
                                let merged = merge_preserve_mode(
                                    rule.types.get(&exact_ty).map(String::as_str),
                                    &mode,
                                );
                                rule.types.insert(exact_ty, merged);
                            }
                        }
                    }
                }
            }
            for ty in resp.types {
                if !ty.assembly.is_empty() && !ty.full_name.is_empty() {
                    result
                        .root_types
                        .entry(ty.assembly)
                        .or_default()
                        .insert(ty.full_name);
                }
            }
            for ty in resp.serializable_types {
                if !ty.assembly.is_empty() && !ty.full_name.is_empty() {
                    result
                        .serializable_types
                        .entry(ty.assembly)
                        .or_default()
                        .insert(ty.full_name);
                }
            }
            for rd_ty in resp.binary_formatter_rd_types {
                if !rd_ty.is_empty() {
                    result.binary_formatter_rd_types.insert(rd_ty);
                }
            }
            for rd_ty in resp.odin_serializer_rd_types {
                if !rd_ty.is_empty() {
                    result.odin_serializer_rd_types.insert(rd_ty);
                }
            }
            for dep in resp.dynamic_dependency_types {
                if !dep.assembly.is_empty() && !dep.full_name.is_empty() {
                    result
                        .dynamic_dependency_types
                        .insert((dep.assembly, dep.full_name));
                }
            }
            for asm in resp.root_assemblies {
                if !asm.is_empty() {
                    plugin_root_assemblies.insert(asm);
                }
            }
            for asm in resp.initializer_assemblies {
                if !asm.is_empty() {
                    plugin_initializer_assemblies.insert(asm);
                }
            }
            for (asm, refs) in resp.assembly_references {
                if !asm.is_empty() {
                    result.assembly_references.insert(asm, refs);
                }
            }
        }
    }

    // Choose NativeAOT trim roots:
    // - Small projects (<= 8 compiled player assemblies): root all compiled assemblies directly.
    // - Larger production projects: root `Assembly-CSharp*` and primary game script assemblies
    //   (`Assets/*.asmdef` or `Assets/Scripts/**/*.asmdef`) so DI-bound game classes keep their
    //   constructors, while third-party/UPM packages remain aggressively trimmed via
    //   `GameTrimRoots.xml` and `LinkXmlTrimRoots.xml`.
    if compiled_assemblies.len() <= 8 {
        result.root_assembly_names = compiled_assemblies.clone();
        result.initializer_assemblies = compiled_assemblies;
    } else {
        let compiled_set: BTreeSet<&str> = compiled_assemblies.iter().map(String::as_str).collect();
        let mut init_asms: BTreeSet<String> = BTreeSet::new();
        let assets_root = project.root.join("Assets");
        let mut primary_game_asms: BTreeSet<String> = BTreeSet::new();
        for asm in &graph.assemblies {
            if !compiled_set.contains(asm.name.as_str()) {
                continue;
            }
            let is_predefined =
                asm.name == "Assembly-CSharp" || asm.name == "Assembly-CSharp-firstpass";
            let is_primary_assets_asmdef = asm
                .asmdef
                .as_ref()
                .is_some_and(|p| is_primary_assets_asmdef_path(&assets_root, p));
            if is_predefined || is_primary_assets_asmdef {
                primary_game_asms.insert(asm.name.clone());
            }
        }
        for asm_name in &compiled_assemblies {
            if primary_game_asms.contains(asm_name) {
                result.root_assembly_names.push(asm_name.clone());
                init_asms.insert(asm_name.clone());
            }
        }
        let mut referenced_guids = collect_referenced_script_guids(&project.root, scenes_out_dir);
        referenced_guids.extend(extra_reachable_guids.iter().cloned());
        for guid in &referenced_guids {
            if let Some(entry) = result.script_map.get(guid)
                && compiled_set.contains(entry.assembly.as_str())
                && !result.root_assembly_names.contains(&entry.assembly)
            {
                let full_name = if entry.namespace.is_empty() {
                    entry.class_name.clone()
                } else {
                    format!("{}.{}", entry.namespace, entry.class_name)
                };
                result
                    .root_types
                    .entry(entry.assembly.clone())
                    .or_default()
                    .insert(full_name);
                init_asms.insert(entry.assembly.clone());
            }
        }
        // Always include UnityEngine.UI and Unity.TextMeshPro in initializer/runtime assembly list
        // when compiled so legacy GUID remapping and uGUI/TMP prefabs resolve cleanly.
        for ui_asm in ["UnityEngine.UI", "Unity.TextMeshPro"] {
            if compiled_set.contains(ui_asm) {
                init_asms.insert(ui_asm.to_string());
            }
        }
        // Root Unity.Addressables, Unity.ResourceManager, and reflection-based DI container
        // frameworks (Zenject/Extenject, VContainer) when compiled or staged as plugins: these
        // frameworks instantiate internal installers, managers, and provider types dynamically
        // via reflection / Activator.CreateInstance without [Preserve] on each concrete type.
        let staged_plugin_names: BTreeSet<String> = plugin_dll_paths
            .iter()
            .filter_map(|p| p.file_stem().and_then(|s| s.to_str()).map(String::from))
            .collect();
        for dynamic_runtime_asm in [
            "Unity.Addressables",
            "Unity.ResourceManager",
            "Unity.Localization",
            "Unity.InputSystem",
            "Zenject",
            "Extenject",
            "VContainer",
        ] {
            if compiled_set.contains(dynamic_runtime_asm)
                || staged_plugin_names.contains(dynamic_runtime_asm)
            {
                let asm = dynamic_runtime_asm.to_string();
                if !result.root_assembly_names.contains(&asm) {
                    result.root_assembly_names.push(asm.clone());
                }
                init_asms.insert(asm);
            }
        }
        // Preserve every `[SerializeReference]` type referenced in packed scenes, prefabs, and
        // `.asset` files (e.g. `PlayerSettings.preloadedAssets`, localization databases, custom
        // polymorphic configs) and register their defining assemblies with `TypeResolver`.
        for (sr_asm, sr_full) in serialize_reference_types {
            if compiled_set.contains(sr_asm.as_str())
                || staged_plugin_names.contains(sr_asm.as_str())
            {
                if !result.root_assembly_names.contains(sr_asm) {
                    result
                        .root_types
                        .entry(sr_asm.clone())
                        .or_default()
                        .insert(sr_full.clone());
                }
                init_asms.insert(sr_asm.clone());
            }
        }
        for (asm_name, types) in initializer_types {
            if compiled_set.contains(asm_name.as_str()) {
                init_asms.insert(asm_name.clone());
                if !result.root_assembly_names.contains(&asm_name) {
                    result.root_types.entry(asm_name).or_default().extend(types);
                }
            }
        }
        for (asm_name, types) in preserved_types {
            if compiled_set.contains(asm_name.as_str())
                && !result.root_assembly_names.contains(&asm_name)
            {
                result.root_types.entry(asm_name).or_default().extend(types);
            }
        }
        for (asm_name, types) in serializable_types {
            if compiled_set.contains(asm_name.as_str())
                && !result.root_assembly_names.contains(&asm_name)
            {
                result
                    .serializable_types
                    .entry(asm_name)
                    .or_default()
                    .extend(types);
            }
        }
        // Propagate constructor/field preservation up the base-class chain of every rooted,
        // DI-bound, or primary-assembly class so reflection frameworks that walk `Type.BaseType`
        // (e.g. Zenject `TypeAnalyzer.TryGetInfo`) do not fail on trimmed base constructors.
        let mut active_simple_names: BTreeSet<String> = BTreeSet::new();
        for (asm_name, full_name, simple_name, _, _) in &player_class_bases {
            let is_active = primary_game_asms.contains(asm_name)
                || result
                    .root_types
                    .get(asm_name)
                    .is_some_and(|s| s.contains(full_name))
                || result
                    .serializable_types
                    .get(asm_name)
                    .is_some_and(|s| s.contains(full_name));
            if is_active {
                active_simple_names.insert(simple_name.clone());
            }
        }
        loop {
            let mut changed = false;
            for (_, _, simple_name, _, bases) in &player_class_bases {
                if !active_simple_names.contains(simple_name) {
                    continue;
                }
                for base in bases {
                    if let Some(candidates) = all_player_types_by_simple.get(base) {
                        for (base_asm, base_full) in candidates {
                            if compiled_set.contains(base_asm.as_str())
                                && !result.root_assembly_names.contains(base_asm)
                                && !result
                                    .root_types
                                    .get(base_asm)
                                    .is_some_and(|s| s.contains(base_full))
                            {
                                result
                                    .serializable_types
                                    .entry(base_asm.clone())
                                    .or_default()
                                    .insert(base_full.clone());
                            }
                        }
                        if active_simple_names.insert(base.clone()) {
                            changed = true;
                        }
                    }
                }
            }
            if !changed {
                break;
            }
        }
        if result.root_assembly_names.is_empty() && result.root_types.is_empty() {
            result.root_assembly_names = compiled_assemblies.clone();
            result.initializer_assemblies = compiled_assemblies;
        } else {
            result.initializer_assemblies = init_asms.into_iter().collect();
        }
    }
    for asm in plugin_root_assemblies {
        if !result.root_assembly_names.contains(&asm) {
            result.root_assembly_names.push(asm);
        }
    }
    for asm in plugin_initializer_assemblies {
        if !result.initializer_assemblies.contains(&asm) {
            result.initializer_assemblies.push(asm);
        }
    }
    Ok(result)
}

// =============================================================================
// Xcode Project Staging & `project.pbxproj` Generation
// =============================================================================

struct StagedPlugin {
    xcode_rel_path: String,
    name: String,
    kind: IosPluginKind,
    embed: bool,
    compile_flags: Option<String>,
    framework_dependencies: Vec<String>,
}

fn stage_ios_plugins(
    xcode_dir: &Path,
    plugins: &[IosPluginEntry],
    deployment_target: &str,
    allow_bitcode_recompile: bool,
    skipped_sim_archives: &mut Vec<PathBuf>,
) -> Result<Vec<StagedPlugin>> {
    let plugins_root = xcode_dir.join("Libraries/Plugins");
    if plugins_root.exists() {
        fs::remove_dir_all(&plugins_root)?;
    }
    if plugins.is_empty() {
        return Ok(Vec::new());
    }
    fs::create_dir_all(&plugins_root)?;

    let mut staged = Vec::new();
    for entry in plugins {
        let rel_stripped = entry
            .rel_path
            .strip_prefix("Assets/Plugins/iOS/")
            .or_else(|| entry.rel_path.strip_prefix("Assets/Plugins/"))
            .or_else(|| entry.rel_path.strip_prefix("Assets/"))
            .unwrap_or(&entry.rel_path);
        let dest = plugins_root.join(rel_stripped);
        if let Some(parent) = dest.parent() {
            fs::create_dir_all(parent)?;
        }
        if entry.source_path.is_dir() {
            copy_dir_recursive(&entry.source_path, &dest)?;
        } else if entry.retag_arm64_for_sim {
            if let Err(err) = copy_and_retag_archive_for_ios_simulator(
                &entry.source_path,
                &dest,
                deployment_target,
                allow_bitcode_recompile,
            ) {
                if archive_contains_llvm_bitcode(&entry.source_path) {
                    eprintln!(
                        "Warning: skipping LLVM bitcode archive '{}' for iphonesimulator (arm64) after recompilation failed: {err:#}",
                        entry.rel_path
                    );
                    let _ = fs::remove_file(&dest);
                    skipped_sim_archives.push(entry.source_path.clone());
                    continue;
                }
                return Err(err);
            }
        } else {
            fs::copy(&entry.source_path, &dest)?;
        }
        let xcode_rel_path = format!("Libraries/Plugins/{}", rel_stripped.replace('\\', "/"));
        let name = entry
            .source_path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or(rel_stripped)
            .to_string();
        staged.push(StagedPlugin {
            xcode_rel_path,
            name,
            kind: entry.kind,
            embed: entry.embed,
            compile_flags: entry.compile_flags.clone(),
            framework_dependencies: entry.framework_dependencies.clone(),
        });
    }
    Ok(staged)
}

struct XcodeProjectSpec<'a> {
    product_name: &'a str,
    bundle_id: &'a str,
    version_name: &'a str,
    build_number: &'a str,
    deployment_target: &'a str,
    team_id: Option<&'a str>,
    has_google_service_plist: bool,
    has_managed_aot: bool,
    has_physx: bool,
    compile_launch_storyboard: bool,
    compile_asset_catalog: bool,
    fallback_bundle_icons: &'a [String],
    staged_plugins: &'a [StagedPlugin],
    /// When `true` (portable cross-OS Xcode export), wires a Run Script build phase running
    /// `Scripts/build_unbound_ios_libs.sh` before Sources/Frameworks so Xcode builds materialize
    /// `Libraries/libunbound_*.a` automatically on macOS.
    needs_native_lib_build_phase: bool,
}

// =============================================================================
// Native iOS PhysX 4.1 + NvCloth 1.1 + libtess2 + Mbed TLS Static Library Builder
// =============================================================================

const IOS_PHYSX_CACHE_VERSION: u32 = 3;

fn collect_dirs_recursive_ios(dir: &Path, into: &mut Vec<PathBuf>) -> Result<()> {
    into.push(dir.to_path_buf());
    let mut entries: Vec<PathBuf> = fs::read_dir(dir)
        .with_context(|| format!("reading {}", dir.display()))?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter(|p| p.is_dir())
        .collect();
    entries.sort();
    for entry in entries {
        collect_dirs_recursive_ios(&entry, into)?;
    }
    Ok(())
}

fn collect_ext_recursive_ios(dir: &Path, ext: &str, into: &mut Vec<PathBuf>) -> Result<()> {
    let mut entries: Vec<PathBuf> = fs::read_dir(dir)
        .with_context(|| format!("reading {}", dir.display()))?
        .filter_map(|e| e.ok().map(|e| e.path()))
        .collect();
    entries.sort();
    for entry in entries {
        if entry.is_dir() {
            collect_ext_recursive_ios(&entry, ext, into)?;
        } else if entry.extension().is_some_and(|e| e == ext) {
            into.push(entry);
        }
    }
    Ok(())
}

fn prepare_mbedtls_source_ios(native: &Path) -> Result<PathBuf> {
    let script = native.join("mbedtls/source.py");
    let py = std::env::var_os("PYTHON").unwrap_or_else(|| "python3".into());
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

struct IosPhysxSources {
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

fn gather_ios_physx_sources(workspace_root: &Path) -> Result<IosPhysxSources> {
    let native = workspace_root.join("native");
    let physx = native.join("physx");
    let nvcloth = native.join("nvcloth");
    let tess = native.join("libtess2");
    let mbedtls = prepare_mbedtls_source_ios(&native)?;

    let mut physx_includes = Vec::new();
    collect_dirs_recursive_ios(&physx.join("source"), &mut physx_includes)?;
    physx_includes.push(physx.join("include"));
    physx_includes.push(physx.join("pxshared/include"));

    let mut physx_sources = Vec::new();
    collect_ext_recursive_ios(&physx.join("source"), "cpp", &mut physx_sources)?;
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
    collect_ext_recursive_ios(&mbedtls.join("library"), "c", &mut mbedtls_sources)?;

    let tess_includes = vec![tess.join("Include"), tess.join("Source")];
    let mut tess_sources = Vec::new();
    collect_ext_recursive_ios(&tess.join("Source"), "c", &mut tess_sources)?;
    tess_sources.push(native.join("unbound_tess.c"));

    let mut headers = Vec::new();
    for dir in ["source", "include", "pxshared"] {
        collect_ext_recursive_ios(&physx.join(dir), "h", &mut headers)?;
        collect_ext_recursive_ios(&physx.join(dir), "inl", &mut headers)?;
    }
    collect_ext_recursive_ios(&nvcloth, "h", &mut headers)?;
    collect_ext_recursive_ios(&nvcloth, "inl", &mut headers)?;
    collect_ext_recursive_ios(&mbedtls.join("include"), "h", &mut headers)?;
    collect_ext_recursive_ios(&mbedtls.join("library"), "h", &mut headers)?;
    collect_ext_recursive_ios(&tess, "h", &mut headers)?;
    headers.sort();

    Ok(IosPhysxSources {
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

fn compute_ios_physx_fingerprint(
    repo_root: &Path,
    sources: &IosPhysxSources,
    sdk: IosSdk,
    deployment_target: &str,
    clang_version: &str,
) -> Result<String> {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-ios-physx\0");
    hasher.update(&IOS_PHYSX_CACHE_VERSION.to_le_bytes());
    hasher.update(sdk.rust_target().as_bytes());
    hasher.update(b"\0");
    hasher.update(deployment_target.as_bytes());
    hasher.update(b"\0");
    hasher.update(clang_version.as_bytes());
    hasher.update(b"\0");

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
                repo_root,
                &sources.mbedtls_root,
                path,
            );
            (rel, path)
        })
        .collect();
    entries.sort_by(|a, b| a.0.cmp(&b.0));
    for (rel, path) in entries {
        let meta = fs::metadata(path).with_context(|| format!("stat {}", path.display()))?;
        let bytes = fs::read(path).with_context(|| format!("reading {}", path.display()))?;
        hasher.update(rel.as_bytes());
        hasher.update(b"\0");
        hasher.update(&meta.len().to_le_bytes());
        hasher.update(&bytes);
    }
    Ok(hasher.finalize().to_hex()[..24].to_string())
}

fn ios_clang_target_triple(sdk: IosSdk, deployment_target: &str) -> String {
    let min_os = deployment_target.trim();
    let ver = if min_os.is_empty() { "15.0" } else { min_os };
    match sdk {
        IosSdk::Device => format!("arm64-apple-ios{ver}"),
        IosSdk::Simulator => format!("arm64-apple-ios{ver}-simulator"),
    }
}

fn resolve_xcode_tool(sdk: IosSdk, tool: &str) -> Result<PathBuf> {
    let out = Command::new("xcrun")
        .args(["--sdk", sdk.xcode_sdk_name(), "--find", tool])
        .output()
        .with_context(|| format!("locating Xcode `{tool}` via xcrun"))?;
    if !out.status.success() {
        bail!(
            "xcrun --sdk {} --find {tool} failed: {}",
            sdk.xcode_sdk_name(),
            String::from_utf8_lossy(&out.stderr).trim()
        );
    }
    Ok(PathBuf::from(String::from_utf8_lossy(&out.stdout).trim()))
}

/// Cross-compiles and content-hash caches static `libunbound_physx.a` (PhysX 4.1, NvCloth 1.1,
/// libtess2, Mbed TLS 3.6 + flat C shims) for `aarch64-apple-ios` or `aarch64-apple-ios-sim`,
/// then copies it into `Libraries/libunbound_physx.a`.
fn stage_ios_physx(
    workspace_root: &Path,
    toolchain: &IosToolchain,
    sdk: IosSdk,
    deployment_target: &str,
    libs_dir: &Path,
) -> Result<()> {
    let clang = resolve_xcode_tool(sdk, "clang")?;
    let clangxx = resolve_xcode_tool(sdk, "clang++")?;
    let libtool = resolve_xcode_tool(sdk, "libtool")?;

    let ver_out = Command::new(&clangxx).arg("--version").output()?;
    let clang_version = String::from_utf8_lossy(&ver_out.stdout)
        .lines()
        .next()
        .unwrap_or("apple-clang")
        .trim()
        .to_string();

    let sources = gather_ios_physx_sources(workspace_root)?;
    let fingerprint = compute_ios_physx_fingerprint(
        workspace_root,
        &sources,
        sdk,
        deployment_target,
        &clang_version,
    )?;

    let cache_dir = unbound_project::cache_root()
        .join("ios-physx")
        .join(format!("{}-{fingerprint}", sdk.rust_target()));
    let cached_a = cache_dir.join("libunbound_physx.a");

    if !cached_a.is_file() {
        let started = Instant::now();
        let target_triple = ios_clang_target_triple(sdk, deployment_target);
        println!(
            "Cross-compiling PhysX 4.1 static library for iOS ({}, {})...",
            sdk.rust_target(),
            target_triple
        );
        let work = std::env::temp_dir().join(format!(
            "unbound-ios-physx-{}-{}-{}",
            sdk.rust_target(),
            std::process::id(),
            &fingerprint[..8]
        ));
        if work.exists() {
            let _ = fs::remove_dir_all(&work);
        }
        fs::create_dir_all(&work)?;

        let build_result: Result<()> = (|| {
            let sysroot = toolchain.sdk_path.to_string_lossy().into_owned();
            let base_common = vec![
                "-target".to_string(),
                target_triple.clone(),
                "-arch".to_string(),
                "arm64".to_string(),
                "-isysroot".to_string(),
                sysroot,
                "-O2".to_string(),
                "-DNDEBUG".to_string(),
                "-fvisibility=hidden".to_string(),
                "-w".to_string(),
            ];

            let mut physx_flags = base_common.clone();
            physx_flags.extend([
                "-std=c++17".to_string(),
                "-fvisibility-inlines-hidden".to_string(),
                "-DPX_SUPPORT_PVD=0".to_string(),
                "-DPX_PHYSX_STATIC_LIB".to_string(),
                "-DDISABLE_CUDA_PHYSX".to_string(),
                "-DPX_NVTX=0".to_string(),
                "-DPX_COOKING".to_string(),
            ]);
            for inc in &sources.physx_includes {
                physx_flags.push(format!("-I{}", inc.display()));
            }

            let mut nvcloth_flags = base_common.clone();
            nvcloth_flags.extend([
                "-std=c++17".to_string(),
                "-fvisibility-inlines-hidden".to_string(),
                "-DNV_CLOTH_ENABLE_CUDA=0".to_string(),
                "-DNV_CLOTH_ENABLE_DX11=0".to_string(),
                "-U__ARM_NEON".to_string(),
                "-U__ARM_NEON__".to_string(),
            ]);
            for inc in &sources.nvcloth_includes {
                nvcloth_flags.push(format!("-I{}", inc.display()));
            }

            let mut mbedtls_flags = base_common.clone();
            mbedtls_flags.push("-std=c11".to_string());
            for inc in &sources.mbedtls_includes {
                mbedtls_flags.push(format!("-I{}", inc.display()));
            }

            let mut tess_flags = base_common;
            tess_flags.extend(["-std=c11".to_string(), "-ffp-contract=off".to_string()]);
            for inc in &sources.tess_includes {
                tess_flags.push(format!("-I{}", inc.display()));
            }

            let jobs = std::thread::available_parallelism()
                .map(|n| n.get())
                .unwrap_or(4)
                .clamp(1, 16);

            let compile_group = |tag: &str,
                                 compiler: &Path,
                                 flags: &[String],
                                 files: &[PathBuf]|
             -> Result<Vec<PathBuf>> {
                use std::sync::atomic::{AtomicUsize, Ordering};
                let obj_dir = work.join(format!("obj_{tag}"));
                fs::create_dir_all(&obj_dir)?;
                let pairs: Vec<(PathBuf, PathBuf)> = files
                    .iter()
                    .enumerate()
                    .map(|(i, src)| {
                        let stem = src.file_stem().and_then(|s| s.to_str()).unwrap_or("unit");
                        (src.clone(), obj_dir.join(format!("{i:04}_{stem}.o")))
                    })
                    .collect();

                let next_idx = AtomicUsize::new(0);
                let first_err: std::sync::Mutex<Option<String>> = std::sync::Mutex::new(None);
                let worker_count = jobs.min(pairs.len().max(1));

                std::thread::scope(|s| {
                    for _ in 0..worker_count {
                        s.spawn(|| {
                            loop {
                                if first_err.lock().unwrap().is_some() {
                                    break;
                                }
                                let idx = next_idx.fetch_add(1, Ordering::Relaxed);
                                if idx >= pairs.len() {
                                    break;
                                }
                                let (src, obj) = &pairs[idx];
                                let out = Command::new(compiler)
                                    .args(flags)
                                    .arg("-c")
                                    .arg(src)
                                    .arg("-o")
                                    .arg(obj)
                                    .output();
                                match out {
                                    Ok(o) if o.status.success() => {}
                                    Ok(o) => {
                                        let mut guard = first_err.lock().unwrap();
                                        if guard.is_none() {
                                            *guard = Some(format!(
                                                "compiling {} failed:\n{}",
                                                src.display(),
                                                String::from_utf8_lossy(&o.stderr)
                                            ));
                                        }
                                        break;
                                    }
                                    Err(err) => {
                                        let mut guard = first_err.lock().unwrap();
                                        if guard.is_none() {
                                            *guard = Some(format!(
                                                "spawning compiler for {}: {err}",
                                                src.display()
                                            ));
                                        }
                                        break;
                                    }
                                }
                            }
                        });
                    }
                });
                if let Some(err) = first_err.into_inner().unwrap() {
                    bail!("{err}");
                }
                Ok(pairs.into_iter().map(|(_, obj)| obj).collect())
            };

            let mut all_objs = Vec::new();
            all_objs.extend(compile_group(
                "physx",
                &clangxx,
                &physx_flags,
                &sources.physx_sources,
            )?);
            all_objs.extend(compile_group(
                "nvcloth",
                &clangxx,
                &nvcloth_flags,
                &sources.nvcloth_sources,
            )?);
            all_objs.extend(compile_group(
                "mbedtls",
                &clang,
                &mbedtls_flags,
                &sources.mbedtls_sources,
            )?);
            all_objs.extend(compile_group(
                "tess",
                &clang,
                &tess_flags,
                &sources.tess_sources,
            )?);
            all_objs.extend(compile_group(
                "shim_physx",
                &clangxx,
                &physx_flags,
                std::slice::from_ref(&sources.physx_shim),
            )?);
            all_objs.extend(compile_group(
                "shim_cloth",
                &clangxx,
                &nvcloth_flags,
                std::slice::from_ref(&sources.cloth_shim),
            )?);
            all_objs.extend(compile_group(
                "shim_tls",
                &clang,
                &mbedtls_flags,
                std::slice::from_ref(&sources.tls_shim),
            )?);

            let filelist_path = work.join("physx_objs.txt");
            let mut filelist = String::new();
            for obj in &all_objs {
                filelist.push_str(&obj.to_string_lossy());
                filelist.push('\n');
            }
            fs::write(&filelist_path, &filelist)?;

            let built_a = work.join("libunbound_physx.a");
            let lt_out = Command::new(&libtool)
                .args(["-static", "-no_warning_for_no_symbols", "-o"])
                .arg(&built_a)
                .arg("-filelist")
                .arg(&filelist_path)
                .output()
                .context("running Apple libtool for libunbound_physx.a")?;
            if !lt_out.status.success() {
                bail!(
                    "libtool failed archiving libunbound_physx.a: {}",
                    String::from_utf8_lossy(&lt_out.stderr).trim()
                );
            }

            fs::create_dir_all(&cache_dir)?;
            let tmp_cache = cache_dir.join(format!("libunbound_physx.{}.tmp", std::process::id()));
            fs::copy(&built_a, &tmp_cache)?;
            fs::rename(&tmp_cache, &cached_a)?;
            println!(
                "Built libunbound_physx.a ({}, {:.2} MiB) in {:.1}s",
                sdk.rust_target(),
                fs::metadata(&cached_a).map(|m| m.len()).unwrap_or(0) as f64 / (1024.0 * 1024.0),
                started.elapsed().as_secs_f64()
            );
            Ok(())
        })();

        let _ = fs::remove_dir_all(&work);
        build_result?;
    } else {
        println!(
            "Reused cached libunbound_physx.a ({}, {:.2} MiB)",
            sdk.rust_target(),
            fs::metadata(&cached_a).map(|m| m.len()).unwrap_or(0) as f64 / (1024.0 * 1024.0),
        );
    }

    fs::create_dir_all(libs_dir)?;
    fs::copy(&cached_a, libs_dir.join("libunbound_physx.a"))?;
    Ok(())
}

/// Probes whether `xcrun ibtool` can compile `LaunchScreen.storyboard` with the active Xcode
/// installation. Xcode requires the matching iOS platform runtime to run Interface Builder; when
/// only an older simulator runtime is installed, `ibtool` fails with "Platform Not Installed"
/// while `actool` and `UILaunchScreen` continue to work normally.
fn can_compile_launch_storyboard(storyboard_path: &Path, deployment_target: &str) -> bool {
    #[cfg(not(target_os = "macos"))]
    {
        let _ = (storyboard_path, deployment_target);
        true
    }
    #[cfg(target_os = "macos")]
    {
        let probe_dir = std::env::temp_dir().join(format!(
            "unbound-ibtool-probe-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        if fs::create_dir_all(&probe_dir).is_err() {
            return true;
        }
        let ok = Command::new("/usr/bin/xcrun")
            .args([
                "ibtool",
                "--errors",
                "--minimum-deployment-target",
                deployment_target,
                "--target-device",
                "iphone",
                "--compilation-directory",
            ])
            .arg(&probe_dir)
            .arg(storyboard_path)
            .output()
            .map(|o| o.status.success())
            .unwrap_or(false);
        let _ = fs::remove_dir_all(&probe_dir);
        ok
    }
}

/// Probes whether `xcrun actool` can compile `Images.xcassets` with the active Xcode installation.
fn can_compile_asset_catalog(xcassets_path: &Path, deployment_target: &str) -> bool {
    #[cfg(not(target_os = "macos"))]
    {
        let _ = (xcassets_path, deployment_target);
        true
    }
    #[cfg(target_os = "macos")]
    {
        let probe_dir = std::env::temp_dir().join(format!(
            "unbound-actool-probe-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        if fs::create_dir_all(&probe_dir).is_err() {
            return true;
        }
        let partial = probe_dir.join("partial.plist");
        let ok = Command::new("/usr/bin/xcrun")
            .args([
                "actool",
                "--output-format",
                "human-readable-text",
                "--platform",
                "iphoneos",
                "--minimum-deployment-target",
                deployment_target,
                "--target-device",
                "iphone",
                "--target-device",
                "ipad",
                "--app-icon",
                "AppIcon",
                "--output-partial-info-plist",
            ])
            .arg(&partial)
            .arg("--compile")
            .arg(&probe_dir)
            .arg(xcassets_path)
            .output()
            .map(|o| o.status.success())
            .unwrap_or(false);
        let _ = fs::remove_dir_all(&probe_dir);
        ok
    }
}

/// Produces pre-sized bundle-root PNG app icons (`AppIcon60x60@2x.png`, `AppIcon60x60@3x.png`,
/// `AppIcon76x76~ipad.png`, `AppIcon76x76@2x~ipad.png`, `AppIcon83.5x83.5@2x~ipad.png`) from
/// `Images.xcassets/AppIcon.appiconset/Icon-1024.png` for hosts whose Xcode SDK lacks the
/// matching iOS platform runtime for `actool`.
fn generate_fallback_bundle_app_icons(xcode_dir: &Path) -> Result<Vec<String>> {
    let src = xcode_dir.join("Images.xcassets/AppIcon.appiconset/Icon-1024.png");
    if !src.is_file() {
        return Ok(Vec::new());
    }
    let targets = [
        ("AppIcon60x60@2x.png", 120u32),
        ("AppIcon60x60@3x.png", 180u32),
        ("AppIcon76x76~ipad.png", 76u32),
        ("AppIcon76x76@2x~ipad.png", 152u32),
        ("AppIcon83.5x83.5@2x~ipad.png", 167u32),
    ];
    let mut created = Vec::new();
    for (name, px) in targets {
        let dst = xcode_dir.join(name);
        if resize_icon_to_png(&src, &dst, px, true).is_err() {
            let _ = fs::copy(&src, &dst);
        }
        if dst.is_file() {
            created.push(name.to_string());
        }
    }
    Ok(created)
}

fn pbx_id(label: &str) -> String {
    let hash = blake3::hash(label.as_bytes());
    let bytes = hash.as_bytes();
    let mut out = String::with_capacity(24);
    for b in &bytes[..12] {
        out.push_str(&format!("{b:02X}"));
    }
    out
}

fn pbx_quote(s: &str) -> String {
    let safe = !s.is_empty()
        && s.bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'.' | b'/' | b'$'));
    if safe {
        s.to_string()
    } else {
        format!("\"{}\"", s.replace('\\', "\\\\").replace('"', "\\\""))
    }
}

fn generate_xcode_project(xcode_dir: &Path, spec: &XcodeProjectSpec<'_>) -> Result<()> {
    let proj_dir = xcode_dir.join("Unity-iPhone.xcodeproj");
    let schemes_dir = proj_dir.join("xcshareddata/xcschemes");
    fs::create_dir_all(&schemes_dir)?;

    let project_id = pbx_id("PBXProject:Unity-iPhone");
    let target_id = pbx_id("PBXNativeTarget:Unity-iPhone");
    let main_group_id = pbx_id("PBXGroup:Main");
    let classes_group_id = pbx_id("PBXGroup:Classes");
    let libs_group_id = pbx_id("PBXGroup:Libraries");
    let scripts_group_id = pbx_id("PBXGroup:Scripts");
    let resources_group_id = pbx_id("PBXGroup:Resources");
    let products_group_id = pbx_id("PBXGroup:Products");
    let frameworks_group_id = pbx_id("PBXGroup:Frameworks");

    let prepare_libs_phase_id = pbx_id("PBXShellScriptBuildPhase:PrepareUnboundIosLibs");
    let sources_phase_id = pbx_id("PBXSourcesBuildPhase:Unity-iPhone");
    let frameworks_phase_id = pbx_id("PBXFrameworksBuildPhase:Unity-iPhone");
    let resources_phase_id = pbx_id("PBXResourcesBuildPhase:Unity-iPhone");
    let embed_phase_id = pbx_id("PBXCopyFilesBuildPhase:EmbedFrameworks");
    let prepare_libs_script_ref = pbx_id("PBXFileReference:Scripts/build_unbound_ios_libs.sh");

    let proj_cfg_list_id = pbx_id("XCConfigurationList:Project");
    let target_cfg_list_id = pbx_id("XCConfigurationList:Target");
    let proj_debug_cfg_id = pbx_id("XCBuildConfiguration:Project:Debug");
    let proj_release_cfg_id = pbx_id("XCBuildConfiguration:Project:Release");
    let target_debug_cfg_id = pbx_id("XCBuildConfiguration:Target:Debug");
    let target_release_cfg_id = pbx_id("XCBuildConfiguration:Target:Release");

    let product_ref_id = pbx_id("PBXFileReference:ProductApp");
    let main_mm_ref = pbx_id("PBXFileReference:Classes/main.mm");
    let main_mm_build = pbx_id("PBXBuildFile:Classes/main.mm");
    let app_ctrl_h_ref = pbx_id("PBXFileReference:Classes/UnityAppController.h");
    let app_ctrl_mm_ref = pbx_id("PBXFileReference:Classes/UnityAppController.mm");
    let app_ctrl_mm_build = pbx_id("PBXBuildFile:Classes/UnityAppController.mm");
    let info_plist_ref = pbx_id("PBXFileReference:Info.plist");
    let launch_sb_ref = pbx_id("PBXFileReference:LaunchScreen.storyboard");
    let launch_sb_build = pbx_id("PBXBuildFile:LaunchScreen.storyboard");
    let xcassets_ref = pbx_id("PBXFileReference:Images.xcassets");
    let xcassets_build = pbx_id("PBXBuildFile:Images.xcassets");
    let data_dir_ref = pbx_id("PBXFileReference:Data");
    let data_dir_build = pbx_id("PBXBuildFile:Data");
    let lib_unbound_ref = pbx_id("PBXFileReference:Libraries/libunbound_ios.a");
    let lib_unbound_build = pbx_id("PBXBuildFile:Libraries/libunbound_ios.a");
    let lib_managed_ref = pbx_id("PBXFileReference:Libraries/libunbound_managed.a");
    let lib_managed_build = pbx_id("PBXBuildFile:Libraries/libunbound_managed.a");
    let lib_managed_boot_ref = pbx_id("PBXFileReference:Libraries/libunbound_managed_bootstrap.a");
    let lib_physx_ref = pbx_id("PBXFileReference:Libraries/libunbound_physx.a");
    let lib_physx_build = pbx_id("PBXBuildFile:Libraries/libunbound_physx.a");
    let gs_plist_ref = pbx_id("PBXFileReference:GoogleService-Info.plist");
    let gs_plist_build = pbx_id("PBXBuildFile:GoogleService-Info.plist");

    // Collect Apple system frameworks (baseline + NativeAOT + plugin FrameworkDependencies).
    let mut system_frameworks: BTreeSet<String> = [
        "Foundation",
        "CoreFoundation",
        "UIKit",
        "Metal",
        "QuartzCore",
        "CoreGraphics",
        "CoreMotion",
        "AudioToolbox",
        "AVFoundation",
        "Security",
        "SystemConfiguration",
    ]
    .into_iter()
    .map(String::from)
    .collect();
    if spec.has_managed_aot {
        system_frameworks.insert("Network".to_string());
        system_frameworks.insert("GSS".to_string());
    }

    let mut has_swift = false;
    let mut header_dirs: BTreeSet<String> = [
        "$(SRCROOT)".to_string(),
        "$(SRCROOT)/Classes".to_string(),
        "$(SRCROOT)/Classes/PluginBase".to_string(),
        "$(SRCROOT)/Classes/PluginBase/Unity".to_string(),
        "$(SRCROOT)/Libraries/Plugins".to_string(),
    ]
    .into_iter()
    .collect();
    let mut library_dirs: BTreeSet<String> =
        ["$(SRCROOT)/Libraries".to_string()].into_iter().collect();
    let mut framework_dirs: BTreeSet<String> = BTreeSet::new();

    for p in spec.staged_plugins {
        if p.kind == IosPluginKind::SwiftSource {
            has_swift = true;
        }
        for fw in &p.framework_dependencies {
            system_frameworks.insert(fw.clone());
        }
        if let Some(parent) = Path::new(&p.xcode_rel_path).parent() {
            let parent_str = format!("$(SRCROOT)/{}", parent.to_string_lossy().replace('\\', "/"));
            match p.kind {
                IosPluginKind::Header
                | IosPluginKind::CSource
                | IosPluginKind::CppSource
                | IosPluginKind::ObjCSource
                | IosPluginKind::ObjCppSource => {
                    header_dirs.insert(parent_str);
                }
                IosPluginKind::StaticLib | IosPluginKind::DynamicLib => {
                    library_dirs.insert(parent_str);
                }
                IosPluginKind::Framework | IosPluginKind::XcFramework => {
                    framework_dirs.insert(parent_str);
                }
                _ => {}
            }
        }
    }
    if has_swift {
        // Expose Xcode's generated $(DERIVED_FILE_DIR)/UnityFramework-Swift.h before
        // $(SRCROOT)/Classes so both direct imports and the Classes/UnityFramework forwarding
        // shim resolve the real Swift-generated Objective-C interface header.
        header_dirs.insert("$(DERIVED_FILE_DIR)".to_string());
    }

    let mut build_files_section = String::new();
    let mut file_refs_section = String::new();
    let mut sources_phase_files = vec![main_mm_build.clone(), app_ctrl_mm_build.clone()];
    let mut frameworks_phase_files = vec![lib_unbound_build.clone()];
    let mut resources_phase_files = vec![data_dir_build.clone()];
    if spec.compile_launch_storyboard {
        resources_phase_files.push(launch_sb_build.clone());
    }
    if spec.compile_asset_catalog {
        resources_phase_files.push(xcassets_build.clone());
    }
    let mut embed_phase_files: Vec<String> = Vec::new();
    let mut libs_group_children = vec![lib_unbound_ref.clone()];
    let mut resources_group_children = vec![
        info_plist_ref.clone(),
        launch_sb_ref.clone(),
        xcassets_ref.clone(),
        data_dir_ref.clone(),
    ];
    let mut frameworks_group_children: Vec<String> = Vec::new();

    // Base build files & file references.
    build_files_section.push_str(&format!(
        "\t\t{main_mm_build} /* main.mm in Sources */ = {{isa = PBXBuildFile; fileRef = {main_mm_ref}; }};\n"
    ));
    build_files_section.push_str(&format!(
        "\t\t{app_ctrl_mm_build} /* UnityAppController.mm in Sources */ = {{isa = PBXBuildFile; fileRef = {app_ctrl_mm_ref}; }};\n"
    ));
    build_files_section.push_str(&format!(
        "\t\t{data_dir_build} /* Data in Resources */ = {{isa = PBXBuildFile; fileRef = {data_dir_ref}; }};\n"
    ));
    if spec.compile_launch_storyboard {
        build_files_section.push_str(&format!(
            "\t\t{launch_sb_build} /* LaunchScreen.storyboard in Resources */ = {{isa = PBXBuildFile; fileRef = {launch_sb_ref}; }};\n"
        ));
    }
    if spec.compile_asset_catalog {
        build_files_section.push_str(&format!(
            "\t\t{xcassets_build} /* Images.xcassets in Resources */ = {{isa = PBXBuildFile; fileRef = {xcassets_ref}; }};\n"
        ));
    }
    for icon_name in spec.fallback_bundle_icons {
        let icon_ref = pbx_id(&format!("PBXFileReference:{icon_name}"));
        let icon_build = pbx_id(&format!("PBXBuildFile:{icon_name}"));
        build_files_section.push_str(&format!(
            "\t\t{icon_build} /* {icon_name} in Resources */ = {{isa = PBXBuildFile; fileRef = {icon_ref}; }};\n"
        ));
        file_refs_section.push_str(&format!(
            "\t\t{icon_ref} /* {icon_name} */ = {{isa = PBXFileReference; lastKnownFileType = image.png; path = {}; sourceTree = \"<group>\"; }};\n",
            pbx_quote(icon_name)
        ));
        resources_phase_files.push(icon_build);
        resources_group_children.push(icon_ref);
    }
    build_files_section.push_str(&format!(
        "\t\t{lib_unbound_build} /* libunbound_ios.a in Frameworks */ = {{isa = PBXBuildFile; fileRef = {lib_unbound_ref}; }};\n"
    ));

    file_refs_section.push_str(&format!(
        "\t\t{product_ref_id} /* {}.app */ = {{isa = PBXFileReference; explicitFileType = wrapper.application; includeInIndex = 0; path = {}; sourceTree = BUILT_PRODUCTS_DIR; }};\n",
        spec.product_name,
        pbx_quote(&format!("{}.app", spec.product_name))
    ));
    file_refs_section.push_str(&format!(
        "\t\t{main_mm_ref} /* main.mm */ = {{isa = PBXFileReference; lastKnownFileType = sourcecode.cpp.objcpp; name = main.mm; path = Classes/main.mm; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{app_ctrl_h_ref} /* UnityAppController.h */ = {{isa = PBXFileReference; lastKnownFileType = sourcecode.c.h; name = UnityAppController.h; path = Classes/UnityAppController.h; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{app_ctrl_mm_ref} /* UnityAppController.mm */ = {{isa = PBXFileReference; lastKnownFileType = sourcecode.cpp.objcpp; name = UnityAppController.mm; path = Classes/UnityAppController.mm; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{info_plist_ref} /* Info.plist */ = {{isa = PBXFileReference; lastKnownFileType = text.plist.xml; path = Info.plist; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{launch_sb_ref} /* LaunchScreen.storyboard */ = {{isa = PBXFileReference; lastKnownFileType = file.storyboard; path = LaunchScreen.storyboard; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{xcassets_ref} /* Images.xcassets */ = {{isa = PBXFileReference; lastKnownFileType = folder.assetcatalog; path = Images.xcassets; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{data_dir_ref} /* Data */ = {{isa = PBXFileReference; lastKnownFileType = folder; path = Data; sourceTree = \"<group>\"; }};\n"
    ));
    file_refs_section.push_str(&format!(
        "\t\t{lib_unbound_ref} /* libunbound_ios.a */ = {{isa = PBXFileReference; lastKnownFileType = archive.ar; name = libunbound_ios.a; path = Libraries/libunbound_ios.a; sourceTree = \"<group>\"; }};\n"
    ));

    if spec.has_managed_aot {
        build_files_section.push_str(&format!(
            "\t\t{lib_managed_build} /* libunbound_managed.a in Frameworks */ = {{isa = PBXBuildFile; fileRef = {lib_managed_ref}; }};\n"
        ));
        file_refs_section.push_str(&format!(
            "\t\t{lib_managed_ref} /* libunbound_managed.a */ = {{isa = PBXFileReference; lastKnownFileType = archive.ar; name = libunbound_managed.a; path = Libraries/libunbound_managed.a; sourceTree = \"<group>\"; }};\n"
        ));
        file_refs_section.push_str(&format!(
            "\t\t{lib_managed_boot_ref} /* libunbound_managed_bootstrap.a */ = {{isa = PBXFileReference; lastKnownFileType = archive.ar; name = libunbound_managed_bootstrap.a; path = Libraries/libunbound_managed_bootstrap.a; sourceTree = \"<group>\"; }};\n"
        ));
        frameworks_phase_files.push(lib_managed_build);
        libs_group_children.push(lib_managed_ref);
        libs_group_children.push(lib_managed_boot_ref);
    }

    if spec.has_physx {
        build_files_section.push_str(&format!(
            "\t\t{lib_physx_build} /* libunbound_physx.a in Frameworks */ = {{isa = PBXBuildFile; fileRef = {lib_physx_ref}; }};\n"
        ));
        file_refs_section.push_str(&format!(
            "\t\t{lib_physx_ref} /* libunbound_physx.a */ = {{isa = PBXFileReference; lastKnownFileType = archive.ar; name = libunbound_physx.a; path = Libraries/libunbound_physx.a; sourceTree = \"<group>\"; }};\n"
        ));
        frameworks_phase_files.push(lib_physx_build);
        libs_group_children.push(lib_physx_ref);
    }

    if spec.has_google_service_plist {
        build_files_section.push_str(&format!(
            "\t\t{gs_plist_build} /* GoogleService-Info.plist in Resources */ = {{isa = PBXBuildFile; fileRef = {gs_plist_ref}; }};\n"
        ));
        file_refs_section.push_str(&format!(
            "\t\t{gs_plist_ref} /* GoogleService-Info.plist */ = {{isa = PBXFileReference; lastKnownFileType = text.plist.xml; path = \"GoogleService-Info.plist\"; sourceTree = \"<group>\"; }};\n"
        ));
        resources_phase_files.push(gs_plist_build);
        resources_group_children.push(gs_plist_ref);
    }

    if spec.needs_native_lib_build_phase {
        file_refs_section.push_str(&format!(
            "\t\t{prepare_libs_script_ref} /* build_unbound_ios_libs.sh */ = {{isa = PBXFileReference; lastKnownFileType = text.script.sh; name = build_unbound_ios_libs.sh; path = Scripts/build_unbound_ios_libs.sh; sourceTree = \"<group>\"; }};\n"
        ));
    }

    // Add staged iOS plugins.
    for p in spec.staged_plugins {
        let fref = pbx_id(&format!("PBXFileReference:Plugin:{}", p.xcode_rel_path));
        file_refs_section.push_str(&format!(
            "\t\t{fref} /* {} */ = {{isa = PBXFileReference; lastKnownFileType = {}; name = {}; path = {}; sourceTree = \"<group>\"; }};\n",
            p.name,
            p.kind.pbx_file_type(),
            pbx_quote(&p.name),
            pbx_quote(&p.xcode_rel_path),
        ));
        libs_group_children.push(fref.clone());

        if p.kind.is_compiled_source() {
            let bfile = pbx_id(&format!("PBXBuildFile:Source:{}", p.xcode_rel_path));
            let settings = match &p.compile_flags {
                Some(flags) => format!(" settings = {{COMPILER_FLAGS = {}; }};", pbx_quote(flags)),
                None => String::new(),
            };
            build_files_section.push_str(&format!(
                "\t\t{bfile} /* {} in Sources */ = {{isa = PBXBuildFile; fileRef = {fref};{settings} }};\n",
                p.name
            ));
            sources_phase_files.push(bfile);
        } else if p.kind.is_linked_binary() {
            let bfile = pbx_id(&format!("PBXBuildFile:Framework:{}", p.xcode_rel_path));
            build_files_section.push_str(&format!(
                "\t\t{bfile} /* {} in Frameworks */ = {{isa = PBXBuildFile; fileRef = {fref}; }};\n",
                p.name
            ));
            frameworks_phase_files.push(bfile);

            if p.embed
                && matches!(
                    p.kind,
                    IosPluginKind::Framework
                        | IosPluginKind::XcFramework
                        | IosPluginKind::DynamicLib
                )
            {
                let efile = pbx_id(&format!("PBXBuildFile:Embed:{}", p.xcode_rel_path));
                build_files_section.push_str(&format!(
                    "\t\t{efile} /* {} in Embed Frameworks */ = {{isa = PBXBuildFile; fileRef = {fref}; settings = {{ATTRIBUTES = (CodeSignOnCopy, RemoveHeadersOnCopy, ); }}; }};\n",
                    p.name
                ));
                embed_phase_files.push(efile);
            }
        } else if p.kind == IosPluginKind::Bundle {
            let bfile = pbx_id(&format!("PBXBuildFile:Resource:{}", p.xcode_rel_path));
            build_files_section.push_str(&format!(
                "\t\t{bfile} /* {} in Resources */ = {{isa = PBXBuildFile; fileRef = {fref}; }};\n",
                p.name
            ));
            resources_phase_files.push(bfile);
        }
    }

    // Add system frameworks as SDKROOT file references.
    for fw in &system_frameworks {
        let fref = pbx_id(&format!("PBXFileReference:SysFramework:{fw}"));
        let bfile = pbx_id(&format!("PBXBuildFile:SysFramework:{fw}"));
        file_refs_section.push_str(&format!(
            "\t\t{fref} /* {fw}.framework */ = {{isa = PBXFileReference; lastKnownFileType = wrapper.framework; name = {fw}.framework; path = System/Library/Frameworks/{fw}.framework; sourceTree = SDKROOT; }};\n"
        ));
        build_files_section.push_str(&format!(
            "\t\t{bfile} /* {fw}.framework in Frameworks */ = {{isa = PBXBuildFile; fileRef = {fref}; }};\n"
        ));
        frameworks_group_children.push(fref);
        frameworks_phase_files.push(bfile);
    }

    let format_id_list = |ids: &[String]| -> String {
        ids.iter()
            .map(|id| format!("\t\t\t\t{id},\n"))
            .collect::<String>()
    };

    let format_path_array = |items: &BTreeSet<String>| -> String {
        let mut s = String::from("(\n\t\t\t\t\t\"$(inherited)\",\n");
        for item in items {
            let formatted = if item.chars().any(char::is_whitespace)
                && !(item.starts_with('"') && item.ends_with('"'))
            {
                pbx_quote(&format!("\"{item}\""))
            } else {
                pbx_quote(item)
            };
            s.push_str(&format!("\t\t\t\t\t{formatted},\n"));
        }
        s.push_str("\t\t\t\t)");
        s
    };

    let mut ldflags = vec![
        "$(inherited)".to_string(),
        "-ObjC".to_string(),
        "-lc++".to_string(),
    ];
    if spec.has_managed_aot {
        // Force-load the tiny 6.8 KiB NativeAOT bootstrapper archive so its __mod_init_func
        // constructor registers the runtime initializer while libunbound_managed.a remains
        // fully dead-strippable.
        ldflags.push("-Wl,-force_load,$(SRCROOT)/Libraries/libunbound_managed_bootstrap.a".into());
        ldflags.push("-lz".into());
        ldflags.push("-licucore".into());
        ldflags.push("-ldl".into());
        ldflags.push("-lobjc".into());
        ldflags.push("-lm".into());
    }
    for fw in &system_frameworks {
        ldflags.push("-framework".to_string());
        ldflags.push(fw.clone());
    }
    let ldflags_array = {
        let mut s = String::from("(\n");
        for flag in &ldflags {
            s.push_str(&format!("\t\t\t\t\t{},\n", pbx_quote(flag)));
        }
        s.push_str("\t\t\t\t)");
        s
    };

    let managed_preproc_setting = if spec.has_managed_aot {
        "\t\t\t\tGCC_PREPROCESSOR_DEFINITIONS = (\n\t\t\t\t\t\"$(inherited)\",\n\t\t\t\t\t\"UNBOUND_IOS_HAS_MANAGED=1\",\n\t\t\t\t);\n"
    } else {
        ""
    };

    let team_setting = spec
        .team_id
        .map(|t| format!("\t\t\t\tDEVELOPMENT_TEAM = {};\n", pbx_quote(t)))
        .unwrap_or_default();
    let swift_settings = if has_swift {
        "\t\t\t\tALWAYS_EMBED_SWIFT_STANDARD_LIBRARIES = YES;\n\
         \t\t\t\tDEFINES_MODULE = YES;\n\
         \t\t\t\tSWIFT_OBJC_INTERFACE_HEADER_NAME = \"UnityFramework-Swift.h\";\n\
         \t\t\t\tSWIFT_VERSION = 5.0;\n"
    } else {
        ""
    };
    let header_paths_pbx = format_path_array(&header_dirs);
    let lib_paths_pbx = format_path_array(&library_dirs);
    let fw_paths_pbx = format_path_array(&framework_dirs);
    let target_build_phases = if spec.needs_native_lib_build_phase {
        format!(
            "\t\t\t\t{prepare_libs_phase_id} /* Prepare Unbound iOS Native Libraries */,\n\
             \t\t\t\t{sources_phase_id} /* Sources */,\n\
             \t\t\t\t{frameworks_phase_id} /* Frameworks */,\n\
             \t\t\t\t{resources_phase_id} /* Resources */,\n\
             \t\t\t\t{embed_phase_id} /* Embed Frameworks */,\n"
        )
    } else {
        format!(
            "\t\t\t\t{sources_phase_id} /* Sources */,\n\
             \t\t\t\t{frameworks_phase_id} /* Frameworks */,\n\
             \t\t\t\t{resources_phase_id} /* Resources */,\n\
             \t\t\t\t{embed_phase_id} /* Embed Frameworks */,\n"
        )
    };
    let shell_script_phase_section = if spec.needs_native_lib_build_phase {
        let mut phase_outputs = vec!["$(SRCROOT)/Libraries/libunbound_ios.a"];
        if spec.has_managed_aot {
            phase_outputs.push("$(SRCROOT)/Libraries/libunbound_managed.a");
            phase_outputs.push("$(SRCROOT)/Libraries/libunbound_managed_bootstrap.a");
        }
        if spec.has_physx {
            phase_outputs.push("$(SRCROOT)/Libraries/libunbound_physx.a");
        }
        let output_paths_pbx: String = phase_outputs
            .iter()
            .map(|p| format!("\t\t\t\t\"{p}\",\n"))
            .collect();
        format!(
            "\n/* Begin PBXShellScriptBuildPhase section */\n\
             \t\t{prepare_libs_phase_id} /* Prepare Unbound iOS Native Libraries */ = {{\n\
             \t\t\tisa = PBXShellScriptBuildPhase;\n\
             \t\t\talwaysOutOfDate = 1;\n\
             \t\t\tbuildActionMask = 2147483647;\n\
             \t\t\tfiles = (\n\
             \t\t\t);\n\
             \t\t\tinputFileListPaths = (\n\
             \t\t\t);\n\
             \t\t\tinputPaths = (\n\
             \t\t\t);\n\
             \t\t\tname = \"Prepare Unbound iOS Native Libraries\";\n\
             \t\t\toutputFileListPaths = (\n\
             \t\t\t);\n\
             \t\t\toutputPaths = (\n\
             {output_paths_pbx}\
             \t\t\t);\n\
             \t\t\trunOnlyForDeploymentPostprocessing = 0;\n\
             \t\t\tshellPath = /bin/sh;\n\
             \t\t\tshellScript = \"/bin/sh \\\"${{SRCROOT}}/Scripts/build_unbound_ios_libs.sh\\\"\\n\";\n\
             \t\t}};\n\
             /* End PBXShellScriptBuildPhase section */\n"
        )
    } else {
        String::new()
    };
    let scripts_group_main_entry = if spec.needs_native_lib_build_phase {
        format!("\t\t\t\t{scripts_group_id} /* Scripts */,\n")
    } else {
        String::new()
    };
    let scripts_group_def = if spec.needs_native_lib_build_phase {
        format!(
            "\t\t{scripts_group_id} /* Scripts */ = {{\n\
             \t\t\tisa = PBXGroup;\n\
             \t\t\tchildren = (\n\
             \t\t\t\t{prepare_libs_script_ref} /* build_unbound_ios_libs.sh */,\n\
             \t\t\t);\n\
             \t\t\tname = Scripts;\n\
             \t\t\tsourceTree = \"<group>\";\n\
             \t\t}};\n"
        )
    } else {
        String::new()
    };
    let user_script_sandboxing_setting = if spec.needs_native_lib_build_phase {
        "\t\t\t\tENABLE_USER_SCRIPT_SANDBOXING = NO;\n"
    } else {
        ""
    };

    let pbxproj = format!(
        r#"// !$*UTF8*$!
{{
	archiveVersion = 1;
	classes = {{
	}};
	objectVersion = 56;
	objects = {{

/* Begin PBXBuildFile section */
{build_files_section}/* End PBXBuildFile section */

/* Begin PBXCopyFilesBuildPhase section */
		{embed_phase_id} /* Embed Frameworks */ = {{
			isa = PBXCopyFilesBuildPhase;
			buildActionMask = 2147483647;
			dstPath = "";
			dstSubfolderSpec = 10;
			files = (
{embed_files}			);
			name = "Embed Frameworks";
			runOnlyForDeploymentPostprocessing = 0;
		}};
/* End PBXCopyFilesBuildPhase section */

/* Begin PBXFileReference section */
{file_refs_section}/* End PBXFileReference section */

/* Begin PBXFrameworksBuildPhase section */
		{frameworks_phase_id} /* Frameworks */ = {{
			isa = PBXFrameworksBuildPhase;
			buildActionMask = 2147483647;
			files = (
{frameworks_files}			);
			runOnlyForDeploymentPostprocessing = 0;
		}};
/* End PBXFrameworksBuildPhase section */

/* Begin PBXGroup section */
		{main_group_id} = {{
			isa = PBXGroup;
			children = (
				{classes_group_id} /* Classes */,
				{libs_group_id} /* Libraries */,
{scripts_group_main_entry}				{resources_group_id} /* Resources */,
				{frameworks_group_id} /* Frameworks */,
				{products_group_id} /* Products */,
			);
			sourceTree = "<group>";
		}};
		{classes_group_id} /* Classes */ = {{
			isa = PBXGroup;
			children = (
				{main_mm_ref} /* main.mm */,
				{app_ctrl_h_ref} /* UnityAppController.h */,
				{app_ctrl_mm_ref} /* UnityAppController.mm */,
			);
			name = Classes;
			sourceTree = "<group>";
		}};
		{libs_group_id} /* Libraries */ = {{
			isa = PBXGroup;
			children = (
{libs_children}			);
			name = Libraries;
			sourceTree = "<group>";
		}};
{scripts_group_def}		{resources_group_id} /* Resources */ = {{
			isa = PBXGroup;
			children = (
{resources_children}			);
			name = Resources;
			sourceTree = "<group>";
		}};
		{frameworks_group_id} /* Frameworks */ = {{
			isa = PBXGroup;
			children = (
{frameworks_children}			);
			name = Frameworks;
			sourceTree = "<group>";
		}};
		{products_group_id} /* Products */ = {{
			isa = PBXGroup;
			children = (
				{product_ref_id} /* {product_name}.app */,
			);
			name = Products;
			sourceTree = "<group>";
		}};
/* End PBXGroup section */

/* Begin PBXNativeTarget section */
		{target_id} /* Unity-iPhone */ = {{
			isa = PBXNativeTarget;
			buildConfigurationList = {target_cfg_list_id} /* Build configuration list for PBXNativeTarget "Unity-iPhone" */;
			buildPhases = (
{target_build_phases}			);
			buildRules = (
			);
			dependencies = (
			);
			name = "Unity-iPhone";
			productName = {product_name_q};
			productReference = {product_ref_id} /* {product_name}.app */;
			productType = "com.apple.product-type.application";
		}};
/* End PBXNativeTarget section */

/* Begin PBXProject section */
		{project_id} /* Project object */ = {{
			isa = PBXProject;
			attributes = {{
				LastUpgradeCheck = 1600;
				TargetAttributes = {{
					{target_id} = {{
						ProvisioningStyle = Automatic;
					}};
				}};
			}};
			buildConfigurationList = {proj_cfg_list_id} /* Build configuration list for PBXProject "Unity-iPhone" */;
			compatibilityVersion = "Xcode 14.0";
			developmentRegion = en;
			hasScannedForEncodings = 0;
			knownRegions = (
				en,
				Base,
			);
			mainGroup = {main_group_id};
			productRefGroup = {products_group_id} /* Products */;
			projectDirPath = "";
			projectRoot = "";
			targets = (
				{target_id} /* Unity-iPhone */,
			);
		}};
/* End PBXProject section */

/* Begin PBXResourcesBuildPhase section */
		{resources_phase_id} /* Resources */ = {{
			isa = PBXResourcesBuildPhase;
			buildActionMask = 2147483647;
			files = (
{resources_files}			);
			runOnlyForDeploymentPostprocessing = 0;
		}};
/* End PBXResourcesBuildPhase section */
{shell_script_phase_section}
/* Begin PBXSourcesBuildPhase section */
		{sources_phase_id} /* Sources */ = {{
			isa = PBXSourcesBuildPhase;
			buildActionMask = 2147483647;
			files = (
{sources_files}			);
			runOnlyForDeploymentPostprocessing = 0;
		}};
/* End PBXSourcesBuildPhase section */

/* Begin XCBuildConfiguration section */
		{proj_debug_cfg_id} /* Debug */ = {{
			isa = XCBuildConfiguration;
			buildSettings = {{
				ALWAYS_SEARCH_USER_PATHS = NO;
				CLANG_CXX_LANGUAGE_STANDARD = "gnu++17";
				CLANG_ENABLE_MODULES = YES;
				CLANG_ENABLE_OBJC_ARC = YES;
				DEBUG_INFORMATION_FORMAT = dwarf;
				ENABLE_BITCODE = NO;
				ENABLE_STRICT_OBJC_MSGSEND = YES;
{user_script_sandboxing_setting}				GCC_OPTIMIZATION_LEVEL = 0;
				IPHONEOS_DEPLOYMENT_TARGET = {deployment_target};
				SDKROOT = iphoneos;
				SUPPORTED_PLATFORMS = "iphoneos iphonesimulator";
				TARGETED_DEVICE_FAMILY = "1,2";
			}};
			name = Debug;
		}};
		{proj_release_cfg_id} /* Release */ = {{
			isa = XCBuildConfiguration;
			buildSettings = {{
				ALWAYS_SEARCH_USER_PATHS = NO;
				CLANG_CXX_LANGUAGE_STANDARD = "gnu++17";
				CLANG_ENABLE_MODULES = YES;
				CLANG_ENABLE_OBJC_ARC = YES;
				DEAD_CODE_STRIPPING = YES;
				DEBUG_INFORMATION_FORMAT = "dwarf-with-dsym";
				DEPLOYMENT_POSTPROCESSING = YES;
				ENABLE_BITCODE = NO;
				ENABLE_STRICT_OBJC_MSGSEND = YES;
{user_script_sandboxing_setting}				GCC_OPTIMIZATION_LEVEL = z;
				IPHONEOS_DEPLOYMENT_TARGET = {deployment_target};
				SDKROOT = iphoneos;
				SUPPORTED_PLATFORMS = "iphoneos iphonesimulator";
				STRIP_INSTALLED_PRODUCT = YES;
				STRIP_STYLE = "non-global";
				TARGETED_DEVICE_FAMILY = "1,2";
			}};
			name = Release;
		}};
		{target_debug_cfg_id} /* Debug */ = {{
			isa = XCBuildConfiguration;
			buildSettings = {{
				ASSETCATALOG_COMPILER_APPICON_NAME = AppIcon;
				CURRENT_PROJECT_VERSION = {build_number_q};
{team_setting}{managed_preproc_setting}				FRAMEWORK_SEARCH_PATHS = {fw_paths_pbx};
				GCC_PRECOMPILE_PREFIX_HEADER = YES;
				GCC_PREFIX_HEADER = Classes/Prefix.pch;
				HEADER_SEARCH_PATHS = {header_paths_pbx};
				INFOPLIST_FILE = Info.plist;
				LD_RUNPATH_SEARCH_PATHS = (
					"$(inherited)",
					"@executable_path/Frameworks",
				);
				LIBRARY_SEARCH_PATHS = {lib_paths_pbx};
				MARKETING_VERSION = {version_name_q};
				OTHER_LDFLAGS = {ldflags_array};
				PRODUCT_BUNDLE_IDENTIFIER = {bundle_id_q};
				PRODUCT_NAME = {product_name_q};
{swift_settings}			}};
			name = Debug;
		}};
		{target_release_cfg_id} /* Release */ = {{
			isa = XCBuildConfiguration;
			buildSettings = {{
				ASSETCATALOG_COMPILER_APPICON_NAME = AppIcon;
				CURRENT_PROJECT_VERSION = {build_number_q};
				DEAD_CODE_STRIPPING = YES;
{team_setting}{managed_preproc_setting}				FRAMEWORK_SEARCH_PATHS = {fw_paths_pbx};
				GCC_PRECOMPILE_PREFIX_HEADER = YES;
				GCC_PREFIX_HEADER = Classes/Prefix.pch;
				HEADER_SEARCH_PATHS = {header_paths_pbx};
				INFOPLIST_FILE = Info.plist;
				LD_RUNPATH_SEARCH_PATHS = (
					"$(inherited)",
					"@executable_path/Frameworks",
				);
				LIBRARY_SEARCH_PATHS = {lib_paths_pbx};
				MARKETING_VERSION = {version_name_q};
				OTHER_LDFLAGS = {ldflags_array};
				PRODUCT_BUNDLE_IDENTIFIER = {bundle_id_q};
				PRODUCT_NAME = {product_name_q};
{swift_settings}			}};
			name = Release;
		}};
/* End XCBuildConfiguration section */

/* Begin XCConfigurationList section */
		{proj_cfg_list_id} /* Build configuration list for PBXProject "Unity-iPhone" */ = {{
			isa = XCConfigurationList;
			buildConfigurations = (
				{proj_debug_cfg_id} /* Debug */,
				{proj_release_cfg_id} /* Release */,
			);
			defaultConfigurationIsVisible = 0;
			defaultConfigurationName = Release;
		}};
		{target_cfg_list_id} /* Build configuration list for PBXNativeTarget "Unity-iPhone" */ = {{
			isa = XCConfigurationList;
			buildConfigurations = (
				{target_debug_cfg_id} /* Debug */,
				{target_release_cfg_id} /* Release */,
			);
			defaultConfigurationIsVisible = 0;
			defaultConfigurationName = Release;
		}};
/* End XCConfigurationList section */
	}};
	rootObject = {project_id} /* Project object */;
}}
"#,
        embed_files = format_id_list(&embed_phase_files),
        frameworks_files = format_id_list(&frameworks_phase_files),
        libs_children = format_id_list(&libs_group_children),
        resources_children = format_id_list(&resources_group_children),
        frameworks_children = format_id_list(&frameworks_group_children),
        resources_files = format_id_list(&resources_phase_files),
        sources_files = format_id_list(&sources_phase_files),
        product_name = spec.product_name,
        product_name_q = pbx_quote(spec.product_name),
        bundle_id_q = pbx_quote(spec.bundle_id),
        version_name_q = pbx_quote(spec.version_name),
        build_number_q = pbx_quote(spec.build_number),
        deployment_target = pbx_quote(spec.deployment_target),
    );
    fs::write(proj_dir.join("project.pbxproj"), pbxproj)?;

    let xcscheme = format!(
        r#"<?xml version="1.0" encoding="UTF-8"?>
<Scheme LastUpgradeVersion = "1600" version = "1.7">
   <BuildAction parallelizeBuildables = "YES" buildImplicitDependencies = "YES">
      <BuildActionEntries>
         <BuildActionEntry buildForTesting = "YES" buildForRunning = "YES" buildForProfiling = "YES" buildForArchiving = "YES" buildForAnalyzing = "YES">
            <BuildableReference BuildableIdentifier = "primary" BlueprintIdentifier = "{target_id}" BuildableName = "{}.app" BlueprintName = "Unity-iPhone" ReferencedContainer = "container:Unity-iPhone.xcodeproj">
            </BuildableReference>
         </BuildActionEntry>
      </BuildActionEntries>
   </BuildAction>
   <LaunchAction buildConfiguration = "Release" selectedDebuggerIdentifier = "Xcode.DebuggerFoundation.Debugger.LLDB" selectedLauncherIdentifier = "Xcode.DebuggerFoundation.Launcher.LLDB" launchStyle = "0" useCustomWorkingDirectory = "NO" ignoresPersistentStateOnLaunch = "NO" debugDocumentVersioning = "YES" allowLocationSimulation = "YES">
      <BuildableProductRunnable runnableDebuggingMode = "0">
         <BuildableReference BuildableIdentifier = "primary" BlueprintIdentifier = "{target_id}" BuildableName = "{}.app" BlueprintName = "Unity-iPhone" ReferencedContainer = "container:Unity-iPhone.xcodeproj">
         </BuildableReference>
      </BuildableProductRunnable>
   </LaunchAction>
   <ArchiveAction buildConfiguration = "Release" revealArchiveInOrganizer = "YES">
   </ArchiveAction>
</Scheme>
"#,
        xml_escape(spec.product_name),
        xml_escape(spec.product_name),
    );
    fs::write(schemes_dir.join("Unity-iPhone.xcscheme"), xcscheme)?;
    Ok(())
}

// =============================================================================
// Generated Objective-C++ Runtime Host & Unity Native Plugin Headers
// =============================================================================

fn generate_ios_app_icon_catalog(project_root: &Path, xcode_dir: &Path) -> Result<()> {
    let xcassets = xcode_dir.join("Images.xcassets");
    let appiconset = xcassets.join("AppIcon.appiconset");
    fs::create_dir_all(&appiconset)?;

    fs::write(
        xcassets.join("Contents.json"),
        "{\n  \"info\" : {\n    \"author\" : \"xcode\",\n    \"version\" : 1\n  }\n}\n",
    )?;

    fs::write(
        appiconset.join("Contents.json"),
        r#"{
  "images" : [
    {
      "filename" : "Icon-1024.png",
      "idiom" : "universal",
      "platform" : "ios",
      "size" : "1024x1024"
    }
  ],
  "info" : {
    "author" : "xcode",
    "version" : 1
  }
}
"#,
    )?;

    let icon_dst = appiconset.join("Icon-1024.png");
    if let Some(src_icon) = find_project_ios_icon(project_root) {
        if resize_icon_to_png(&src_icon, &icon_dst, 1024, true).is_ok() && icon_dst.is_file() {
            return Ok(());
        }
        // Fallback via macOS `sips` for formats not decoded by the Rust `image` crate (e.g. PSD/TIFF/WebP),
        // then re-run `resize_icon_to_png` so the final 1024x1024 PNG is guaranteed opaque RGB8.
        #[cfg(target_os = "macos")]
        {
            let tmp_png = appiconset.join(".sips-tmp.png");
            let sips_ok = Command::new("/usr/bin/sips")
                .args(["-s", "format", "png", "-z", "1024", "1024"])
                .arg(&src_icon)
                .arg("--out")
                .arg(&tmp_png)
                .status()
                .map(|s| s.success())
                .unwrap_or(false);
            let converted = sips_ok
                && resize_icon_to_png(&tmp_png, &icon_dst, 1024, true).is_ok()
                && icon_dst.is_file();
            let _ = fs::remove_file(&tmp_png);
            if converted {
                return Ok(());
            }
        }
    }

    // Clean fallback solid/gradient 1024x1024 opaque RGB PNG when no PlayerSettings icon is set.
    write_fallback_app_icon_png(&icon_dst, 1024, 1024)?;
    Ok(())
}

fn find_project_ios_icon(project_root: &Path) -> Option<PathBuf> {
    let settings = unbound_project::Settings::read(project_root).ok()?;
    let guid = settings.icon_guid_for("iOS")?;
    resolve_icon_path_by_guid(project_root, guid)
}

fn write_fallback_app_icon_png(path: &Path, width: u32, height: u32) -> Result<()> {
    // Minimal valid uncompressed-DEFLATE RGB8 PNG (opaque, App Store compliant).
    fn crc32(bytes: &[u8]) -> u32 {
        let mut crc = 0xFFFF_FFFFu32;
        for &b in bytes {
            crc ^= u32::from(b);
            for _ in 0..8 {
                let mask = (crc & 1).wrapping_neg();
                crc = (crc >> 1) ^ (0xEDB8_8320u32 & mask);
            }
        }
        !crc
    }
    fn adler32(bytes: &[u8]) -> u32 {
        let mut s1 = 1u32;
        let mut s2 = 0u32;
        for &b in bytes {
            s1 = (s1 + u32::from(b)) % 65521;
            s2 = (s2 + s1) % 65521;
        }
        (s2 << 16) | s1
    }
    fn push_chunk(out: &mut Vec<u8>, chunk_type: &[u8; 4], data: &[u8]) {
        out.extend_from_slice(&(data.len() as u32).to_be_bytes());
        let start = out.len();
        out.extend_from_slice(chunk_type);
        out.extend_from_slice(data);
        let c = crc32(&out[start..]);
        out.extend_from_slice(&c.to_be_bytes());
    }

    let row_len = 1 + (width as usize) * 3;
    let mut raw = Vec::with_capacity(row_len * (height as usize));
    for y in 0..height {
        raw.push(0); // filter type None
        let t = y as f32 / height.max(1) as f32;
        let r = (24.0 + t * 28.0) as u8;
        let g = (48.0 + t * 64.0) as u8;
        let b = (96.0 + t * 92.0) as u8;
        for _ in 0..width {
            raw.push(r);
            raw.push(g);
            raw.push(b);
        }
    }

    // Wrap raw scanlines in valid zlib stored blocks (max 65535 bytes per block).
    let mut zlib = Vec::with_capacity(raw.len() + (raw.len() / 65535 + 1) * 5 + 6);
    zlib.push(0x78);
    zlib.push(0x01);
    let mut offset = 0usize;
    while offset < raw.len() {
        let end = (offset + 65535).min(raw.len());
        let block = &raw[offset..end];
        let is_final = end == raw.len();
        zlib.push(u8::from(is_final));
        let len = block.len() as u16;
        zlib.extend_from_slice(&len.to_le_bytes());
        zlib.extend_from_slice(&(!len).to_le_bytes());
        zlib.extend_from_slice(block);
        offset = end;
    }
    zlib.extend_from_slice(&adler32(&raw).to_be_bytes());

    let mut png = Vec::with_capacity(zlib.len() + 64);
    png.extend_from_slice(&[137, 80, 78, 71, 13, 10, 26, 10]);
    let mut ihdr = [0u8; 13];
    ihdr[0..4].copy_from_slice(&width.to_be_bytes());
    ihdr[4..8].copy_from_slice(&height.to_be_bytes());
    ihdr[8] = 8; // bit depth
    ihdr[9] = 2; // color type RGB (no alpha)
    push_chunk(&mut png, b"IHDR", &ihdr);
    push_chunk(&mut png, b"IDAT", &zlib);
    push_chunk(&mut png, b"IEND", &[]);
    fs::write(path, png)?;
    Ok(())
}

fn write_unity_ios_runtime_sources(xcode_dir: &Path) -> Result<()> {
    let classes_dir = xcode_dir.join("Classes");
    let plugin_base_dir = classes_dir.join("PluginBase");
    let unity_headers_dir = plugin_base_dir.join("Unity");
    let unity_classes_dir = classes_dir.join("Unity");
    let unity_fw_headers_dir = classes_dir.join("UnityFramework");
    let ui_dir = classes_dir.join("UI");
    fs::create_dir_all(&unity_headers_dir)?;
    fs::create_dir_all(&unity_classes_dir)?;
    fs::create_dir_all(&unity_fw_headers_dir)?;
    fs::create_dir_all(&ui_dir)?;

    fs::write(classes_dir.join("Prefix.pch"), PREFIX_PCH)?;
    fs::write(classes_dir.join("Preprocessor.h"), PREPROCESSOR_H)?;
    fs::write(classes_dir.join("UnityInterface.h"), UNITY_INTERFACE_H)?;
    fs::write(
        unity_classes_dir.join("UnityInterface.h"),
        UNITY_INTERFACE_H,
    )?;
    fs::write(ui_dir.join("Keyboard.mm"), KEYBOARD_MM)?;
    fs::write(
        plugin_base_dir.join("AppDelegateListener.h"),
        APP_DELEGATE_LISTENER_H,
    )?;
    fs::write(
        plugin_base_dir.join("LifeCycleListener.h"),
        LIFE_CYCLE_LISTENER_H,
    )?;
    fs::write(
        unity_fw_headers_dir.join("UnityFramework.h"),
        UNITY_FRAMEWORK_H,
    )?;
    fs::write(
        unity_fw_headers_dir.join("UnityFramework-Swift.h"),
        UNITY_FRAMEWORK_SWIFT_H,
    )?;
    fs::write(
        unity_headers_dir.join("IUnityInterface.h"),
        IUNITY_INTERFACE_H,
    )?;
    fs::write(
        unity_headers_dir.join("IUnityGraphics.h"),
        IUNITY_GRAPHICS_H,
    )?;
    fs::write(
        unity_headers_dir.join("IUnityGraphicsMetal.h"),
        IUNITY_GRAPHICS_METAL_H,
    )?;
    fs::write(
        classes_dir.join("UnityAppController.h"),
        UNITY_APP_CONTROLLER_H,
    )?;
    fs::write(
        classes_dir.join("UnityAppController.mm"),
        UNITY_APP_CONTROLLER_MM,
    )?;
    fs::write(classes_dir.join("main.mm"), MAIN_MM)?;
    Ok(())
}

const PREFIX_PCH: &str = include_str!("../templates/ios/Prefix.pch");

const PREPROCESSOR_H: &str = include_str!("../templates/ios/Preprocessor.h");

const KEYBOARD_MM: &str = include_str!("../templates/ios/Keyboard.mm");

const APP_DELEGATE_LISTENER_H: &str = include_str!("../templates/ios/AppDelegateListener.h");

const LIFE_CYCLE_LISTENER_H: &str = include_str!("../templates/ios/LifeCycleListener.h");

const UNITY_FRAMEWORK_H: &str = include_str!("../templates/ios/UnityFramework.h");

const UNITY_FRAMEWORK_SWIFT_H: &str = include_str!("../templates/ios/UnityFramework-Swift.h");

const IUNITY_INTERFACE_H: &str = include_str!("../templates/ios/IUnityInterface.h");

const UNITY_INTERFACE_H: &str = include_str!("../templates/ios/UnityInterface.h");

const IUNITY_GRAPHICS_H: &str = include_str!("../templates/ios/IUnityGraphics.h");

const IUNITY_GRAPHICS_METAL_H: &str = include_str!("../templates/ios/IUnityGraphicsMetal.h");

const UNITY_APP_CONTROLLER_H: &str = include_str!("../templates/ios/UnityAppController.h");

const UNITY_APP_CONTROLLER_MM: &str = include_str!("../templates/ios/UnityAppController.mm");

const MAIN_MM: &str = include_str!("../templates/ios/main.mm");

const LAUNCH_SCREEN_STORYBOARD: &str = include_str!("../templates/ios/LaunchScreen.storyboard");

// =============================================================================
// Packaging & General Helpers
// =============================================================================

fn package_ipa(app_dir: &Path, ipa_path: &Path) -> Result<()> {
    if let Some(parent) = ipa_path.parent() {
        fs::create_dir_all(parent)?;
    }
    let file = fs::File::create(ipa_path)?;
    let mut zip = zip::ZipWriter::new(file);
    let options = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated);
    let app_name = app_dir
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("Unity-iPhone.app");

    for entry in WalkDir::new(app_dir).into_iter().filter_map(|e| e.ok()) {
        let path = entry.path();
        let Ok(rel) = path.strip_prefix(app_dir) else {
            continue;
        };
        if rel.as_os_str().is_empty() {
            continue;
        }
        let zip_path = format!(
            "Payload/{app_name}/{}",
            rel.to_string_lossy().replace('\\', "/")
        );
        if entry.file_type().is_dir() {
            zip.add_directory(format!("{zip_path}/"), options)?;
        } else if entry.file_type().is_file() {
            #[cfg(unix)]
            let file_opts = {
                use std::os::unix::fs::PermissionsExt;
                let mode = fs::metadata(path)?.permissions().mode();
                options.unix_permissions(mode)
            };
            #[cfg(not(unix))]
            let file_opts = options;
            zip.start_file(&zip_path, file_opts)?;
            let bytes = fs::read(path)?;
            zip.write_all(&bytes)?;
        }
    }
    zip.finish()?;
    Ok(())
}

fn copy_dir_skip_meta(src: &Path, dst: &Path) -> Result<()> {
    fs::create_dir_all(dst)?;
    for entry in fs::read_dir(src)? {
        let entry = entry?;
        let src_path = entry.path();
        let name = entry.file_name();
        if name
            .to_str()
            .is_some_and(|n| n.ends_with(".meta") || n == ".DS_Store")
        {
            continue;
        }
        let dst_path = dst.join(name);
        let ft = entry.file_type()?;
        if ft.is_dir() {
            copy_dir_skip_meta(&src_path, &dst_path)?;
        } else if ft.is_symlink() {
            #[cfg(unix)]
            {
                let target = fs::read_link(&src_path)?;
                let _ = fs::remove_file(&dst_path);
                std::os::unix::fs::symlink(target, &dst_path)?;
            }
            #[cfg(not(unix))]
            {
                if src_path.is_dir() {
                    copy_dir_skip_meta(&src_path, &dst_path)?;
                } else if src_path.is_file() {
                    fs::copy(&src_path, &dst_path)?;
                }
            }
        } else if ft.is_file() {
            fs::copy(&src_path, &dst_path)?;
        }
    }
    Ok(())
}

fn copy_dir_recursive(src: &Path, dst: &Path) -> Result<()> {
    fs::create_dir_all(dst)?;
    for entry in fs::read_dir(src)? {
        let entry = entry?;
        let src_path = entry.path();
        let dst_path = dst.join(entry.file_name());
        let ft = entry.file_type()?;
        if ft.is_dir() {
            copy_dir_recursive(&src_path, &dst_path)?;
        } else if ft.is_symlink() {
            #[cfg(unix)]
            {
                let target = fs::read_link(&src_path)?;
                let _ = fs::remove_file(&dst_path);
                std::os::unix::fs::symlink(target, &dst_path)?;
            }
            #[cfg(not(unix))]
            fs::copy(&src_path, &dst_path)?;
        } else {
            fs::copy(&src_path, &dst_path)?;
        }
    }
    Ok(())
}

fn dir_size(dir: &Path) -> Result<u64> {
    let mut total = 0u64;
    for entry in WalkDir::new(dir).into_iter().filter_map(|e| e.ok()) {
        if entry.file_type().is_file() {
            total += entry.metadata().map(|m| m.len()).unwrap_or(0);
        }
    }
    Ok(total)
}

fn find_on_path(bin: &str) -> Option<PathBuf> {
    let paths = std::env::var_os("PATH")?;
    for dir in std::env::split_paths(&paths) {
        let candidate = dir.join(bin);
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

fn find_cargo() -> Result<PathBuf> {
    if let Some(p) = find_on_path("cargo") {
        return Ok(p);
    }
    if let Some(home) = std::env::var_os("HOME") {
        let p = PathBuf::from(home).join(".cargo/bin/cargo");
        if p.is_file() {
            return Ok(p);
        }
    }
    bail!("could not locate `cargo` executable")
}

fn find_dotnet() -> Option<PathBuf> {
    if let Some(root) = std::env::var_os("DOTNET_ROOT") {
        let p = PathBuf::from(root).join("dotnet");
        if p.is_file() {
            return Some(p);
        }
    }
    if let Some(home) = std::env::var_os("HOME") {
        let p = PathBuf::from(home).join(".dotnet/dotnet");
        if p.is_file() {
            return Some(p);
        }
    }
    for candidate in ["/usr/local/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet"] {
        let p = PathBuf::from(candidate);
        if p.is_file() {
            return Some(p);
        }
    }
    find_on_path("dotnet")
}

pub(crate) fn sanitize_bundle_id(company: &str, product: &str) -> String {
    let clean = |s: &str, fallback: &str| -> String {
        let filtered: String = s
            .chars()
            .filter(|c| c.is_ascii_alphanumeric())
            .collect::<String>()
            .to_ascii_lowercase();
        if filtered.is_empty() {
            fallback.to_string()
        } else {
            filtered
        }
    };
    format!(
        "com.{}.{}",
        clean(company, "unbound"),
        clean(product, "app")
    )
}

fn sanitize_filename(name: &str) -> String {
    let filtered: String = name
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.') {
                c
            } else {
                '_'
            }
        })
        .collect();
    if filtered.is_empty() {
        "UnboundApp".to_string()
    } else {
        filtered
    }
}

fn orientation_label(orientation: i64) -> &'static str {
    match orientation {
        0 => "Portrait",
        1 => "PortraitUpsideDown",
        2 => "LandscapeRight",
        3 => "LandscapeLeft",
        _ => "AutoRotation",
    }
}

fn supported_orientations(default_orientation: i64, autorotate: [bool; 4]) -> Vec<&'static str> {
    // UIKit UIInterfaceOrientationLandscapeLeft == UIDeviceOrientationLandscapeRight (Unity LandscapeRight = 2),
    // and UIInterfaceOrientationLandscapeRight == UIDeviceOrientationLandscapeLeft (Unity LandscapeLeft = 3).
    match default_orientation {
        0 => vec!["UIInterfaceOrientationPortrait"],
        1 => vec!["UIInterfaceOrientationPortraitUpsideDown"],
        2 => vec!["UIInterfaceOrientationLandscapeLeft"],
        3 => vec!["UIInterfaceOrientationLandscapeRight"],
        _ => {
            let all = [
                (autorotate[0], "UIInterfaceOrientationPortrait"),
                (autorotate[1], "UIInterfaceOrientationPortraitUpsideDown"),
                (autorotate[2], "UIInterfaceOrientationLandscapeLeft"),
                (autorotate[3], "UIInterfaceOrientationLandscapeRight"),
            ];
            let list: Vec<&'static str> = all
                .into_iter()
                .filter_map(|(ok, name)| ok.then_some(name))
                .collect();
            if list.is_empty() {
                vec![
                    "UIInterfaceOrientationPortrait",
                    "UIInterfaceOrientationLandscapeRight",
                    "UIInterfaceOrientationLandscapeLeft",
                ]
            } else {
                list
            }
        }
    }
}

fn tail_lines(text: &str, max_lines: usize) -> String {
    let lines: Vec<&str> = text.lines().collect();
    let start = lines.len().saturating_sub(max_lines);
    lines[start..].join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn edm4u_ios_pods_parses_sources_versions_flags_and_generates_podfile() {
        let xml = r#"
        <dependencies>
          <iosPods>
            <sources>
              <source>https://github.com/CocoaPods/Specs.git</source>
            </sources>
            <iosPod name="Firebase/Analytics" version="10.29.0" minTargetSdk="13.0" bitcodeEnabled="false" />
            <iosPod name="Firebase/Analytics" version="11.2.0" minTargetSdk="15.0" addToAllTargets="true" />
            <iosPod name="AppLovinSDK" version="12.6.0" minTargetSdk="12.0">
              <sources>
                <source>https://github.com/AppLovin/AppLovin-MAX-Specs.git</source>
              </sources>
            </iosPod>
            <iosPod name="AppsFlyerFramework" version="6.15.2" modular_headers="true" />
          </iosPods>
        </dependencies>
        "#;

        let mut res = EdmIosResolution::default();
        parse_edm4u_ios_xml_into(xml, &mut res).unwrap();

        assert_eq!(res.pods.len(), 3);
        let fb = &res.pods["Firebase/Analytics"];
        assert_eq!(fb.version.as_deref(), Some("11.2.0"));
        assert_eq!(fb.min_target_sdk.as_deref(), Some("15.0"));
        assert!(fb.add_to_all_targets);

        let podfile = generate_podfile(&res, "14.0");
        assert!(podfile.contains("platform :ios, '15.0'"));
        assert!(podfile.contains("source 'https://cdn.cocoapods.org/'"));
        assert!(podfile.contains("source 'https://github.com/AppLovin/AppLovin-MAX-Specs.git'"));
        assert!(podfile.contains("pod 'Firebase/Analytics', '11.2.0'"));
        assert!(podfile.contains("pod 'AppLovinSDK', '12.6.0'"));
        assert!(podfile.contains("pod 'AppsFlyerFramework', '6.15.2', :modular_headers => true"));
        assert!(podfile.contains("use_frameworks! :linkage => :static"));
        assert!(podfile.contains("ENABLE_BITCODE"));
    }

    #[test]
    fn info_plist_merges_sdk_overrides_cleanly() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-plist-test-{}", std::process::id()));
        let ios_plugins = dir.join("Assets/Plugins/iOS");
        fs::create_dir_all(&ios_plugins).unwrap();
        fs::write(
            ios_plugins.join("Info.plist"),
            r#"<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0">
<dict>
    <key>GADApplicationIdentifier</key>
    <string>ca-app-pub-3940256099942544~1458002511</string>
    <key>NSUserTrackingUsageDescription</key>
    <string>Used to deliver relevant ads.</string>
    <key>SKAdNetworkItems</key>
    <array>
        <dict>
            <key>SKAdNetworkIdentifier</key>
            <string>cstr6suwn9.skadnetwork</string>
        </dict>
    </array>
</dict>
</plist>
"#,
        )
        .unwrap();

        let merged = generate_merged_info_plist(
            &dir,
            "SampleGame",
            "com.example.sample",
            "1.2.3",
            "7",
            "15.0",
            &["UIInterfaceOrientationPortrait"],
            true,
            false,
        );
        let _ = fs::remove_dir_all(&dir);

        assert!(
            merged.contains("<key>CFBundleIdentifier</key>\n\t<string>com.example.sample</string>")
        );
        assert!(merged.contains("<key>GADApplicationIdentifier</key>\n\t<string>ca-app-pub-3940256099942544~1458002511</string>"));
        assert!(merged.contains("<key>NSUserTrackingUsageDescription</key>"));
        assert!(merged.contains("cstr6suwn9.skadnetwork"));
    }

    #[test]
    fn scan_ios_plugins_honors_sdk_and_framework_dependencies() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-plugin-scan-test-{}",
            std::process::id()
        ));
        let ios_dir = dir.join("Assets/Plugins/iOS");
        fs::create_dir_all(&ios_dir).unwrap();
        let mm_path = ios_dir.join("SdkBridge.mm");
        fs::write(&mm_path, "// bridge").unwrap();
        fs::write(
            format!("{}.meta", mm_path.display()),
            r#"fileFormatVersion: 2
guid: 11111111111111111111111111111111
PluginImporter:
  platformData:
  - first:
      iPhone: iOS
    second:
      enabled: 1
      settings:
        CompileFlags: -fno-objc-arc
        FrameworkDependencies: StoreKit;AdSupport;AppTrackingTransparency
        SDK: AnySDK
"#,
        )
        .unwrap();

        let dev_only = ios_dir.join("libdeviceonly.a");
        fs::write(&dev_only, b"!<arch>\n").unwrap();
        fs::write(
            format!("{}.meta", dev_only.display()),
            r#"fileFormatVersion: 2
guid: 22222222222222222222222222222222
PluginImporter:
  platformData:
  - first:
      iPhone: iOS
    second:
      enabled: 1
      settings:
        SDK: DeviceSDK
"#,
        )
        .unwrap();

        let sim_plugins = scan_ios_plugins(&dir, IosSdk::Simulator).unwrap();
        let dev_plugins = scan_ios_plugins(&dir, IosSdk::Device).unwrap();
        let _ = fs::remove_dir_all(&dir);

        assert_eq!(sim_plugins.len(), 1);
        assert_eq!(
            sim_plugins[0].compile_flags.as_deref(),
            Some("-fno-objc-arc")
        );
        assert_eq!(
            sim_plugins[0].framework_dependencies,
            vec!["StoreKit", "AdSupport", "AppTrackingTransparency"]
        );
        assert_eq!(dev_plugins.len(), 2);
    }

    #[test]
    fn generate_xcode_project_wires_managed_aot_libraries_and_force_load() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-pbx-aot-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        generate_xcode_project(
            &dir,
            &XcodeProjectSpec {
                product_name: "SampleAot",
                bundle_id: "com.example.sampleaot",
                version_name: "1.0.0",
                build_number: "1",
                deployment_target: "15.0",
                team_id: None,
                has_google_service_plist: false,
                has_managed_aot: true,
                has_physx: true,
                compile_launch_storyboard: true,
                compile_asset_catalog: true,
                fallback_bundle_icons: &[],
                staged_plugins: &[],
                needs_native_lib_build_phase: false,
            },
        )
        .unwrap();
        let pbx = fs::read_to_string(dir.join("Unity-iPhone.xcodeproj/project.pbxproj")).unwrap();
        let _ = fs::remove_dir_all(&dir);

        assert!(pbx.contains("libunbound_managed.a"));
        assert!(pbx.contains("libunbound_managed_bootstrap.a"));
        assert!(
            pbx.contains("-Wl,-force_load,$(SRCROOT)/Libraries/libunbound_managed_bootstrap.a")
        );
        assert!(pbx.contains("UNBOUND_IOS_HAS_MANAGED=1"));
        assert!(pbx.contains("libunbound_physx.a"));
        assert!(pbx.contains("-licucore"));
        assert!(pbx.contains("-lz"));
        assert!(pbx.contains("GSS.framework"));
    }

    #[test]
    fn astc_utex_umesh_and_material_packing_roundtrip() {
        let rgba = vec![180u8; 16 * 16 * 4];
        let blocks = unbound_assets::texture::compress_astc_rgba(&rgba, 16, 16, 4, 50).unwrap();
        assert_eq!(blocks.len(), 16 * 16); // 4x4 blocks * 16 bytes
        let utex = unbound_bundle::utex::encode_mips(
            unbound_bundle::utex::UtexFormat::Astc4x4,
            true,
            16,
            16,
            0,
            1,
            &[(16, 16, &blocks[..])],
        )
        .unwrap();
        assert_eq!(&utex[..4], b"UTEX");
        let parsed = unbound_bundle::utex::decode(&utex).unwrap();
        assert_eq!(parsed.format, unbound_bundle::utex::UtexFormat::Astc4x4);
        assert!(parsed.srgb);
        assert_eq!(parsed.mips.len(), 1);
        assert_eq!(parsed.mips[0].data, blocks);

        let docs = b"ios-canonical-umesh-docs";
        let mesh_json = br#"{"name":"Tri","vertexCount":3,"submeshes":[[0,1,2]]}"#.to_vec();
        let umesh = unbound_bundle::umesh::encode(4300000, docs, &[mesh_json.clone()]).unwrap();
        assert_eq!(&umesh[..4], b"UMSH");
        assert_eq!(unbound_bundle::umesh::read_docs_blob(&umesh).unwrap(), docs);
        assert_eq!(
            unbound_bundle::umesh::read_mesh_json(&umesh, 0).unwrap(),
            mesh_json
        );
    }

    #[test]
    fn dedup_baked_ios_scenes_removes_duplicate_unity_only_when_udoc_exists() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-dedup-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let scenes_dir = dir.join("scenes");
        fs::create_dir_all(&scenes_dir).unwrap();
        fs::write(scenes_dir.join("0.unity"), "%YAML 1.1\n").unwrap();
        fs::write(scenes_dir.join("0.udoc"), b"UDZ1baked").unwrap();
        fs::write(scenes_dir.join("1.unity"), "%YAML 1.1\n").unwrap();

        let mut packed = vec!["scenes/0.unity".to_string(), "scenes/1.unity".to_string()];
        let removed = dedup_baked_ios_scenes(&dir, &mut packed);
        assert_eq!(removed, 1);
        assert_eq!(packed, vec!["scenes/0.udoc", "scenes/1.unity"]);
        assert!(!scenes_dir.join("0.unity").exists());
        assert!(scenes_dir.join("0.udoc").is_file());
        assert!(scenes_dir.join("1.unity").is_file());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn scans_upm_packages_for_edm4u_pods_and_native_plugins() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-upm-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let pkg_root = dir.join("Library/PackageCache/com.example.sdk@1.0.0");
        fs::create_dir_all(pkg_root.join("Editor")).unwrap();
        fs::create_dir_all(pkg_root.join("Runtime/Plugins/iOS")).unwrap();
        fs::create_dir_all(pkg_root.join("Tests/iOS")).unwrap();

        fs::write(
            pkg_root.join("Editor/SdkDependencies.xml"),
            r#"<dependencies><iosPods><iosPod name="ExampleSdkPod" version="2.3.0" minTargetSdk="14.0" /></iosPods></dependencies>"#,
        )
        .unwrap();
        fs::write(
            pkg_root.join("Runtime/Plugins/iOS/ExampleBridge.mm"),
            "extern \"C\" void example_bridge(void) {}\n",
        )
        .unwrap();
        fs::write(
            pkg_root.join("Tests/iOS/IgnoredTestBridge.mm"),
            "extern \"C\" void ignored_test(void) {}\n",
        )
        .unwrap();

        let pkg = unbound_project::packages::Package {
            name: "com.example.sdk".into(),
            version: "1.0.0".into(),
            source: unbound_project::packages::PackageSource::Registry,
            root: pkg_root,
            testable: false,
            replaces: None,
            replaced_requested_version: None,
            compat_version: None,
            compat: None,
        };

        let edm = scan_edm4u_ios_pods_with_packages(&dir, std::slice::from_ref(&pkg)).unwrap();
        assert!(edm.pods.contains_key("ExampleSdkPod"));
        assert_eq!(edm.pods["ExampleSdkPod"].version.as_deref(), Some("2.3.0"));
        assert_eq!(edm.effective_deployment_target("13.0"), "14.0");

        let plugins =
            scan_ios_plugins_with_packages(&dir, std::slice::from_ref(&pkg), IosSdk::Device)
                .unwrap();
        assert_eq!(plugins.len(), 1);
        assert_eq!(
            plugins[0].rel_path,
            "Packages/com.example.sdk/Runtime/Plugins/iOS/ExampleBridge.mm"
        );
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn runtime_sources_include_unity_plugin_headers_and_pause_abi() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-hdrs-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        write_unity_ios_runtime_sources(&dir).unwrap();

        assert!(dir.join("Classes/Prefix.pch").is_file());
        assert!(dir.join("Classes/Preprocessor.h").is_file());
        assert!(dir.join("Classes/UI/Keyboard.mm").is_file());
        assert!(
            dir.join("Classes/PluginBase/AppDelegateListener.h")
                .is_file()
        );
        assert!(dir.join("Classes/PluginBase/LifeCycleListener.h").is_file());
        assert!(
            dir.join("Classes/UnityFramework/UnityFramework.h")
                .is_file()
        );
        let swift_compat =
            fs::read_to_string(dir.join("Classes/UnityFramework/UnityFramework-Swift.h")).unwrap();
        assert!(swift_compat.contains("#ifndef UNBOUND_UNITY_FRAMEWORK_SWIFT_H"));
        assert!(swift_compat.contains("#if __has_include(<UnityFramework-Swift.h>)"));
        assert!(swift_compat.contains("#import <UnityFramework-Swift.h>"));
        assert!(swift_compat.contains("#import <Foundation/Foundation.h>"));

        let header = fs::read_to_string(dir.join("Classes/UnityAppController.h")).unwrap();
        assert!(header.contains("UnityUpdateMuteState(int mute)"));
        let pch = fs::read_to_string(dir.join("Classes/Prefix.pch")).unwrap();
        assert!(pch.contains("UnityUpdateMuteState(int mute)"));
        assert!(header.contains("UnityPause"));
        assert!(header.contains("UnityIsPaused"));
        assert!(header.contains("_didResignActive"));
        assert!(header.contains("UnityGetMetalDevice"));
        assert!(header.contains("GetAppController"));

        assert!(is_test_or_editor_assembly("UnityEngine.TestRunner"));
        assert!(is_test_or_editor_assembly("nunit.framework"));
        assert!(is_test_or_editor_assembly("Example.Editor"));
        assert!(!is_test_or_editor_assembly("Assembly-CSharp"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn unity_link_xml_parses_and_converts_to_nativeaot_trim_descriptor() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-linkxml-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("Assets/Runtime")).unwrap();
        fs::create_dir_all(dir.join("Assets/Editor")).unwrap();
        let pkg_root = dir.join("Library/PackageCache/com.example.di@1.0.0");
        fs::create_dir_all(pkg_root.join("Runtime")).unwrap();

        fs::write(
            dir.join("Assets/link.xml"),
            r#"<linker>
  <!-- Strip comments and normalize Version=... suffixes -->
  <assembly fullname="Example.Runtime, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null">
    <type fullname="Example.Runtime.Bootstrap" preserve="all" />
    <namespace fullname="Example.Runtime.Models" preserve="fields" />
  </assembly>
  <assembly fullname="Example.FullKeep" preserve="all" />
  <assembly fullname="Missing.WinRT.Assembly" preserve="all" />
  <assembly fullname="mscorlib">
    <namespace fullname="System.Globalization" preserve="all" />
  </assembly>
</linker>"#,
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Editor/link.xml"),
            r#"<linker><assembly fullname="Ignored.EditorOnly" preserve="all" /></linker>"#,
        )
        .unwrap();
        fs::write(
            pkg_root.join("Runtime/link.xml"),
            r#"<linker>
  <assembly fullname="example.di">
    <type fullname="Example.DI.Container" preserve="all" />
    <type fullname="Example.DI.Factory*" preserve="methods" />
  </assembly>
</linker>"#,
        )
        .unwrap();

        let pkg = unbound_project::packages::Package {
            name: "com.example.di".into(),
            version: "1.0.0".into(),
            source: unbound_project::packages::PackageSource::Registry,
            root: pkg_root,
            testable: false,
            replaces: None,
            replaced_requested_version: None,
            compat_version: None,
            compat: None,
        };

        let rules = scan_unity_link_xml(&dir, std::slice::from_ref(&pkg)).unwrap();
        assert_eq!(rules.source_files.len(), 2);
        assert!(!rules.assemblies.contains_key("ignored.editoronly"));
        assert!(rules.assemblies["example.fullkeep"].preserve_all);
        assert_eq!(
            rules.assemblies["example.runtime"]
                .types
                .get("Example.Runtime.Models.*")
                .map(String::as_str),
            Some("fields")
        );

        let mut available = BTreeMap::new();
        available.insert("example.runtime".into(), "Example.Runtime".into());
        available.insert("example.fullkeep".into(), "Example.FullKeep".into());
        available.insert("example.di".into(), "Example.DI".into());

        let xml = generate_nativeaot_trim_descriptor(&rules, &available).unwrap();
        assert!(xml.contains(r#"<assembly fullname="Example.DI">"#));
        assert!(xml.contains(r#"<type fullname="Example.DI.Container" preserve="all" />"#));
        assert!(xml.contains(r#"<type fullname="Example.DI.Factory*" preserve="methods" />"#));
        assert!(xml.contains(r#"<assembly fullname="Example.FullKeep">"#));
        assert!(xml.contains(r#"<type fullname="*" preserve="all" />"#));
        assert!(xml.contains(r#"<type fullname="Example.Runtime.Models.*" preserve="fields" />"#));
        assert!(!xml.contains("Missing.WinRT.Assembly"));
        assert!(!xml.contains("mscorlib"));

        let derived = extract_preserve_derived_attribute_names(
            "public sealed class ServiceAttribute : PreserveAttribute {}",
        );
        assert!(derived.contains(&"Service".to_string()));
        assert!(derived.contains(&"ServiceAttribute".to_string()));
        let attrs: BTreeSet<String> = derived.into_iter().collect();
        assert!(source_uses_preserve_attribute(
            "[Service(typeof(IFoo))]\npublic class Foo {}",
            &attrs
        ));
        assert!(!source_uses_preserve_attribute(
            "public class ServiceHelper {}",
            &attrs
        ));
        assert_eq!(
            extract_all_class_bases(
                "public class DerivedKernel : BaseKernel, IDisposable {}",
                ""
            ),
            vec![(
                "DerivedKernel".to_string(),
                "DerivedKernel".to_string(),
                true,
                vec!["BaseKernel".to_string(), "IDisposable".to_string()]
            )]
        );
        assert_eq!(
            extract_all_class_bases("public abstract class BaseKernel<T> : MonoBehaviour {}", ""),
            vec![(
                "BaseKernel".to_string(),
                "BaseKernel".to_string(),
                false,
                vec!["MonoBehaviour".to_string()]
            )]
        );
        let multi = r#"
            namespace Demo.Pool {
                public class PoolOwner : MonoBehaviour {
                    string openBrace = "{";
                    string verbatimBrace = @"{""{";
                    char charBrace = '{';
                    /* block comment with unbalanced { and class Fake : MonoBehaviour */
                    void Check(bool flag, int a, int b) {
                        Subclass x = flag ? a : b;
                    }
                    public class NestedMarker : Component {}
                }
                [RequireComponent(typeof(Collider))] public class AttrComp : MonoBehaviour {}
                public abstract class BasePool<T> : MonoBehaviour where T : class {}
                public class PoolStorage : MonoBehaviour {}
            }
        "#;
        let all_bases = extract_all_class_bases(multi, "Demo.Pool");
        assert!(all_bases.contains(&(
            "Demo.Pool.PoolOwner".to_string(),
            "PoolOwner".to_string(),
            true,
            vec!["MonoBehaviour".to_string()]
        )));
        assert!(all_bases.contains(&(
            "Demo.Pool.PoolStorage".to_string(),
            "PoolStorage".to_string(),
            true,
            vec!["MonoBehaviour".to_string()]
        )));
        assert!(all_bases.contains(&(
            "Demo.Pool.AttrComp".to_string(),
            "AttrComp".to_string(),
            true,
            vec!["MonoBehaviour".to_string()]
        )));
        assert!(all_bases.contains(&(
            "Demo.Pool.PoolOwner/NestedMarker".to_string(),
            "NestedMarker".to_string(),
            true,
            vec!["Component".to_string()]
        )));
        assert!(all_bases.contains(&(
            "Demo.Pool.BasePool".to_string(),
            "BasePool".to_string(),
            false,
            vec!["MonoBehaviour".to_string()]
        )));
        assert!(
            !all_bases
                .iter()
                .any(|(_, simple, _, _)| simple == "x" || simple == "Fake")
        );
        assert_eq!(
            extract_serializable_type_names(
                "[Serializable]\npublic class HelperStep {\n  public int count;\n}\n[System.Serializable]\npublic struct InnerItem {}",
                "Example.Tools"
            ),
            vec![
                "Example.Tools.HelperStep".to_string(),
                "Example.Tools.InnerItem".to_string()
            ]
        );
        assert_eq!(
            extract_serializable_type_names(
                "public class OuterHost {\n  public void Helper<T>() where T : class {}\n  [Serializable]\n  public class NestedA {\n    [Serializable]\n    public class DeepB {\n      public float delay;\n    }\n  }\n}\n[Serializable]\npublic class TopWithChild {\n  [Serializable]\n  public class ChildCfg {}\n}",
                "Example.Net"
            ),
            vec![
                "Example.Net.OuterHost+NestedA".to_string(),
                "Example.Net.OuterHost+NestedA+DeepB".to_string(),
                "Example.Net.TopWithChild".to_string(),
                "Example.Net.TopWithChild+ChildCfg".to_string(),
            ]
        );
        assert_eq!(
            extract_first_namespace(
                "// header\nusing System;\nnamespace Example.Cfg\n{\n  public enum Mode { A }\n}"
            ),
            Some("Example.Cfg".to_string())
        );
        assert_eq!(
            extract_first_namespace("namespace Example.FileScoped;\npublic class Foo {}"),
            Some("Example.FileScoped".to_string())
        );
        assert_eq!(
            extract_serializable_type_names(
                "[CustomTag(42), Serializable, OtherAttr]\npublic partial class CombinedAttrConfig {}\n[AttrA, System.SerializableAttribute, AttrB]\npublic struct CombinedAttrStruct {}",
                "Example.Cfg"
            ),
            vec![
                "Example.Cfg.CombinedAttrConfig".to_string(),
                "Example.Cfg.CombinedAttrStruct".to_string(),
            ]
        );
        assert_eq!(
            extract_serializable_type_names(
                "[Serializable]\npublic class SerializableDictionary<TKey, TValue> : ISerializationCallbackReceiver {}\n[Serializable]\npublic abstract class BasePayload {}\n[Serializable]\npublic static class NotSerializableStatic {}",
                "Example.Collections"
            ),
            vec![
                "Example.Collections.SerializableDictionary`2".to_string(),
                "Example.Collections.BasePayload".to_string(),
            ]
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn generates_app_icon_asset_catalog_and_launch_screen_in_xcode_project() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-icon-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let proj_dir = dir.join("Project");
        let xcode_dir = dir.join("Xcode");
        fs::create_dir_all(proj_dir.join("Assets")).unwrap();
        fs::create_dir_all(&xcode_dir).unwrap();

        generate_ios_app_icon_catalog(&proj_dir, &xcode_dir).unwrap();
        assert!(xcode_dir.join("Images.xcassets/Contents.json").is_file());
        let appicon_json =
            fs::read_to_string(xcode_dir.join("Images.xcassets/AppIcon.appiconset/Contents.json"))
                .unwrap();
        assert!(appicon_json.contains("Icon-1024.png"));
        let png_bytes =
            fs::read(xcode_dir.join("Images.xcassets/AppIcon.appiconset/Icon-1024.png")).unwrap();
        assert_eq!(&png_bytes[..8], &[137, 80, 78, 71, 13, 10, 26, 10]);

        generate_xcode_project(
            &xcode_dir,
            &XcodeProjectSpec {
                product_name: "IconSample",
                bundle_id: "com.example.iconsample",
                version_name: "1.0.0",
                build_number: "1",
                deployment_target: "15.0",
                team_id: None,
                has_google_service_plist: false,
                has_managed_aot: false,
                has_physx: false,
                compile_launch_storyboard: true,
                compile_asset_catalog: true,
                fallback_bundle_icons: &[],
                staged_plugins: &[],
                needs_native_lib_build_phase: false,
            },
        )
        .unwrap();

        let pbx =
            fs::read_to_string(xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj")).unwrap();
        assert!(pbx.contains("Images.xcassets in Resources"));
        assert!(pbx.contains("LaunchScreen.storyboard in Resources"));
        assert!(pbx.contains("ASSETCATALOG_COMPILER_APPICON_NAME = AppIcon;"));

        let plist = generate_merged_info_plist(
            &proj_dir,
            "IconSample",
            "com.example.iconsample",
            "1.0.0",
            "1",
            "15.0",
            &["UIInterfaceOrientationPortrait"],
            true,
            false,
        );
        assert!(plist.contains("<key>UILaunchStoryboardName</key>"));
        assert!(plist.contains("<string>LaunchScreen</string>"));
        assert!(!plist.contains("<key>CFBundleIcons</key>"));

        // Verify fallback when ibtool/actool cannot compile on the host: Images.xcassets and
        // LaunchScreen.storyboard stay in the project file tree, pre-sized PNGs are bundled, and
        // Info.plist uses UILaunchScreen + CFBundleIcons.
        let fallback_icons = generate_fallback_bundle_app_icons(&xcode_dir).unwrap();
        assert!(!fallback_icons.is_empty());
        generate_xcode_project(
            &xcode_dir,
            &XcodeProjectSpec {
                product_name: "IconSample",
                bundle_id: "com.example.iconsample",
                version_name: "1.0.0",
                build_number: "1",
                deployment_target: "15.0",
                team_id: None,
                has_google_service_plist: false,
                has_managed_aot: false,
                has_physx: false,
                compile_launch_storyboard: false,
                compile_asset_catalog: false,
                fallback_bundle_icons: &fallback_icons,
                staged_plugins: &[],
                needs_native_lib_build_phase: false,
            },
        )
        .unwrap();
        let pbx_fallback =
            fs::read_to_string(xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj")).unwrap();
        assert!(!pbx_fallback.contains("Images.xcassets in Resources"));
        assert!(pbx_fallback.contains("Images.xcassets"));
        assert!(pbx_fallback.contains("AppIcon60x60@2x.png in Resources"));
        assert!(!pbx_fallback.contains("LaunchScreen.storyboard in Resources"));
        assert!(pbx_fallback.contains("LaunchScreen.storyboard"));
        let plist_fallback = generate_merged_info_plist(
            &proj_dir,
            "IconSample",
            "com.example.iconsample",
            "1.0.0",
            "1",
            "15.0",
            &["UIInterfaceOrientationPortrait"],
            false,
            true,
        );
        assert!(plist_fallback.contains("<key>UILaunchScreen</key>"));
        assert!(!plist_fallback.contains("<key>UILaunchStoryboardName</key>"));
        assert!(plist_fallback.contains("<key>CFBundleIcons</key>"));
        assert!(plist_fallback.contains("<string>AppIcon60x60</string>"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn extract_di_and_json_dto_types_and_declared_concrete_types() {
        let src = r#"
            namespace SampleGame.Config {
                public class OuterService {
                    public class NestedPriceConfig {
                        [JsonProperty("price")] public int Price;
                    }
                    public void Install(DiContainer c) {
                        c.BindInterfacesAndSelfTo<ScoreTracker>().AsSingle();
                        c.Bind<IShopService>().To<ShopServiceImpl>().AsSingle();
                        di.AddService<TelemetryMetricsService>();
                        var cfg = JsonConvert.DeserializeObject<NestedPriceConfig>(json);
                        var save = JsonUtility.FromJson<PlayerSaveData>(raw);
                    }
                }
                [JsonConverter(typeof(CustomEnumConverter))]
                public enum Kind { A, B }
                [JsonObject(NamingStrategyType = typeof(CustomNamingStrategy))]
                public struct BonusEntry { public float Value; }
                public abstract class IgnoredBase {}
            }
        "#;
        let di = extract_di_bound_type_names(src);
        assert!(di.contains(&"ScoreTracker".to_string()));
        assert!(di.contains(&"ShopServiceImpl".to_string()));
        assert!(di.contains(&"TelemetryMetricsService".to_string()));
        assert!(di.contains(&"NestedPriceConfig".to_string()));
        assert!(di.contains(&"PlayerSaveData".to_string()));
        assert!(di.contains(&"CustomEnumConverter".to_string()));
        assert!(di.contains(&"CustomNamingStrategy".to_string()));

        let declared = extract_declared_concrete_types(src, "SampleGame.Config");
        assert!(declared.contains(&(
            "OuterService".to_string(),
            "SampleGame.Config.OuterService".to_string()
        )));
        assert!(declared.contains(&(
            "NestedPriceConfig".to_string(),
            "SampleGame.Config.NestedPriceConfig".to_string()
        )));
        assert!(declared.contains(&(
            "BonusEntry".to_string(),
            "SampleGame.Config.BonusEntry".to_string()
        )));
        assert!(!declared.iter().any(|(s, _)| s == "IgnoredBase"));
    }

    #[test]
    fn link_trim_roots_preserves_newtonsoft_json_converters_when_present() {
        let mut compiled = IosCompiledManaged::default();
        assert!(build_link_trim_roots_xml(&compiled).is_none());

        compiled
            .dll_paths
            .push(PathBuf::from("Newtonsoft.Json.dll"));
        let xml = build_link_trim_roots_xml(&compiled).expect("Newtonsoft.Json trim descriptor");
        assert!(xml.contains("assembly fullname=\"Newtonsoft.Json\""));
        assert!(xml.contains("Newtonsoft.Json.Converters.StringEnumConverter"));
        assert!(xml.contains("Newtonsoft.Json.Serialization.CamelCaseNamingStrategy"));
    }

    #[test]
    fn reanchors_macho_arm64_subtractor_relocs_to_nearest_section_anchor() {
        // Build a minimal 64-bit Mach-O relocatable object with 1 section (__TEXT,__const),
        // 4 defined nlist entries:
        //   #0 at offset 0 (strong base)
        //   #1 at offset 0x20000 (strong anchor)
        //   #2 at offset 0x20008 (N_WEAK_DEF - must be skipped as an anchor)
        //   #3 at offset 0x10000 (strong non-zero base)
        // And 5 relocation entries:
        //   [0..1] paired SUBTRACTOR(idx=0) + UNSIGNED at r_addr=0x20010 -> re-anchored to #1
        //   [2..3] paired SUBTRACTOR(idx=3, non-zero base) + UNSIGNED at r_addr=0x20014 -> untouched
        //   [4]    unpaired SUBTRACTOR(idx=0) at r_addr=0x20018 -> untouched
        let header_size = 32usize;
        let seg_cmd_size = 72 + 80; // LC_SEGMENT_64 + 1 section_64
        let symtab_cmd_size = 24; // LC_SYMTAB
        let sec_fileoff = header_size + seg_cmd_size + symtab_cmd_size;
        let sec_size = 0x20020usize;
        let nreloc = 5usize;
        let nsyms = 4usize;
        let reloff = sec_fileoff + sec_size;
        let symoff = reloff + nreloc * 8;
        let stroff = symoff + nsyms * 16;
        let mut buf = vec![0u8; stroff + 16];

        // mach_header_64
        buf[0..4].copy_from_slice(&0xfeed_facfu32.to_le_bytes());
        buf[16..20].copy_from_slice(&2u32.to_le_bytes()); // ncmds = 2
        buf[20..24].copy_from_slice(&((seg_cmd_size + symtab_cmd_size) as u32).to_le_bytes());

        // LC_SEGMENT_64
        let seg = header_size;
        buf[seg..seg + 4].copy_from_slice(&0x19u32.to_le_bytes());
        buf[seg + 4..seg + 8].copy_from_slice(&(seg_cmd_size as u32).to_le_bytes());
        buf[seg + 64..seg + 68].copy_from_slice(&1u32.to_le_bytes()); // nsects = 1

        // section_64
        let s = seg + 72;
        buf[s..s + 7].copy_from_slice(b"__const");
        buf[s + 16..s + 22].copy_from_slice(b"__TEXT");
        buf[s + 32..s + 40].copy_from_slice(&0x1000u64.to_le_bytes()); // addr
        buf[s + 40..s + 48].copy_from_slice(&(sec_size as u64).to_le_bytes()); // size
        buf[s + 48..s + 52].copy_from_slice(&(sec_fileoff as u32).to_le_bytes()); // fileoff
        buf[s + 56..s + 60].copy_from_slice(&(reloff as u32).to_le_bytes()); // reloff
        buf[s + 60..s + 64].copy_from_slice(&(nreloc as u32).to_le_bytes()); // nreloc = 5

        // LC_SYMTAB
        let st = seg + seg_cmd_size;
        buf[st..st + 4].copy_from_slice(&0x02u32.to_le_bytes());
        buf[st + 4..st + 8].copy_from_slice(&(symtab_cmd_size as u32).to_le_bytes());
        buf[st + 8..st + 12].copy_from_slice(&(symoff as u32).to_le_bytes());
        buf[st + 12..st + 16].copy_from_slice(&(nsyms as u32).to_le_bytes());
        buf[st + 16..st + 20].copy_from_slice(&(stroff as u32).to_le_bytes());
        buf[st + 20..st + 24].copy_from_slice(&16u32.to_le_bytes());

        // Initial in-section addends
        let r_addr0 = 0x20010i32;
        let r_addr1 = 0x20014i32;
        let r_addr2 = 0x20018i32;
        buf[sec_fileoff + r_addr0 as usize..sec_fileoff + r_addr0 as usize + 4]
            .copy_from_slice(&(-r_addr0).to_le_bytes());
        buf[sec_fileoff + r_addr1 as usize..sec_fileoff + r_addr1 as usize + 4]
            .copy_from_slice(&(-0x10014i32).to_le_bytes());
        buf[sec_fileoff + r_addr2 as usize..sec_fileoff + r_addr2 as usize + 4]
            .copy_from_slice(&(-r_addr2).to_le_bytes());

        // Reloc [0..1]: paired SUBTRACTOR(idx=0) + UNSIGNED(idx=1) at r_addr0
        let sub0: u32 = (1 << 28) | (1 << 27) | (2 << 25) | 0;
        let uns0: u32 = (0 << 28) | (1 << 27) | (2 << 25) | 1;
        buf[reloff..reloff + 4].copy_from_slice(&r_addr0.to_le_bytes());
        buf[reloff + 4..reloff + 8].copy_from_slice(&sub0.to_le_bytes());
        buf[reloff + 8..reloff + 12].copy_from_slice(&r_addr0.to_le_bytes());
        buf[reloff + 12..reloff + 16].copy_from_slice(&uns0.to_le_bytes());

        // Reloc [2..3]: paired SUBTRACTOR(idx=3, non-zero base) + UNSIGNED(idx=1) at r_addr1
        let sub1: u32 = (1 << 28) | (1 << 27) | (2 << 25) | 3;
        buf[reloff + 16..reloff + 20].copy_from_slice(&r_addr1.to_le_bytes());
        buf[reloff + 20..reloff + 24].copy_from_slice(&sub1.to_le_bytes());
        buf[reloff + 24..reloff + 28].copy_from_slice(&r_addr1.to_le_bytes());
        buf[reloff + 28..reloff + 32].copy_from_slice(&uns0.to_le_bytes());

        // Reloc [4]: unpaired SUBTRACTOR(idx=0) at r_addr2
        buf[reloff + 32..reloff + 36].copy_from_slice(&r_addr2.to_le_bytes());
        buf[reloff + 36..reloff + 40].copy_from_slice(&sub0.to_le_bytes());

        // nlist_64 entries
        let write_nlist = |b: &mut [u8], i: usize, n_desc: u16, addr: u64| {
            let o = symoff + i * 16;
            b[o + 4] = 0x0e; // N_SECT
            b[o + 5] = 1; // n_sect = 1
            b[o + 6..o + 8].copy_from_slice(&n_desc.to_le_bytes());
            b[o + 8..o + 16].copy_from_slice(&addr.to_le_bytes());
        };
        write_nlist(&mut buf, 0, 0, 0x1000);
        write_nlist(&mut buf, 1, 0, 0x21000);
        write_nlist(&mut buf, 2, 0x0080, 0x21008); // N_WEAK_DEF
        write_nlist(&mut buf, 3, 0, 0x11000);

        let count = reanchor_macho_arm64_subtractor_relocs(&mut buf).unwrap();
        assert_eq!(count, 1);

        // Reloc 0 re-anchored to #1 (skipping closer weak #2)
        let patched_info = u32::from_le_bytes(buf[reloff + 4..reloff + 8].try_into().unwrap());
        assert_eq!(patched_info & 0x00ff_ffff, 1);
        let patched_addend = i32::from_le_bytes(
            buf[sec_fileoff + r_addr0 as usize..sec_fileoff + r_addr0 as usize + 4]
                .try_into()
                .unwrap(),
        );
        assert_eq!(patched_addend, -0x10);

        // Reloc 2 (non-zero base) and Reloc 4 (unpaired) remained untouched
        let untouched1 = u32::from_le_bytes(buf[reloff + 20..reloff + 24].try_into().unwrap());
        assert_eq!(untouched1 & 0x00ff_ffff, 3);
        let untouched2 = u32::from_le_bytes(buf[reloff + 36..reloff + 40].try_into().unwrap());
        assert_eq!(untouched2 & 0x00ff_ffff, 0);
    }

    #[test]
    fn ios_physx_sources_and_fingerprint_are_deterministic_and_exclude_windows() {
        let root = find_unbound_repo_root().unwrap();
        let sources = gather_ios_physx_sources(&root).unwrap();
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
            "Windows-only PhysX files must be excluded from iOS builds"
        );
        assert!(sources.physx_shim.is_file());
        assert!(sources.cloth_shim.is_file());
        assert!(sources.tls_shim.is_file());

        let fp_dev =
            compute_ios_physx_fingerprint(&root, &sources, IosSdk::Device, "15.0", "clang-17")
                .unwrap();
        let fp_dev2 =
            compute_ios_physx_fingerprint(&root, &sources, IosSdk::Device, "15.0", "clang-17")
                .unwrap();
        let fp_sim =
            compute_ios_physx_fingerprint(&root, &sources, IosSdk::Simulator, "15.0", "clang-17")
                .unwrap();
        let fp_os16 =
            compute_ios_physx_fingerprint(&root, &sources, IosSdk::Device, "16.0", "clang-17")
                .unwrap();
        assert_eq!(fp_dev, fp_dev2);
        assert_ne!(fp_dev, fp_sim);
        assert_ne!(fp_dev, fp_os16);
        assert_eq!(
            ios_clang_target_triple(IosSdk::Device, "15.0"),
            "arm64-apple-ios15.0"
        );
        assert_eq!(
            ios_clang_target_triple(IosSdk::Simulator, "15.0"),
            "arm64-apple-ios15.0-simulator"
        );
    }

    #[test]
    fn ios_orientations_uikit_mapping_plist_and_opaque_icon_resizing() {
        // Unity LandscapeLeft (3) -> UIKit UIInterfaceOrientationLandscapeRight;
        // Unity LandscapeRight (2) -> UIKit UIInterfaceOrientationLandscapeLeft.
        assert_eq!(
            supported_orientations(0, [true; 4]),
            vec!["UIInterfaceOrientationPortrait"]
        );
        assert_eq!(
            supported_orientations(3, [true; 4]),
            vec!["UIInterfaceOrientationLandscapeRight"]
        );
        assert_eq!(
            supported_orientations(2, [true; 4]),
            vec!["UIInterfaceOrientationLandscapeLeft"]
        );
        assert_eq!(
            supported_orientations(4, [false, false, false, true]),
            vec!["UIInterfaceOrientationLandscapeRight"]
        );

        let dir = std::env::temp_dir().join(format!("unbound-ios-ux-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("Assets/Icons")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();

        let src_png = dir.join("Assets/Icons/ios_icon.png");
        let mut rgba = image::RgbaImage::from_pixel(512, 512, image::Rgba([20, 200, 120, 128]));
        rgba.put_pixel(0, 0, image::Rgba([255, 0, 0, 0]));
        rgba.save_with_format(&src_png, image::ImageFormat::Png)
            .unwrap();
        let guid = "fedcba9876543210fedcba9876543210";
        fs::write(
            dir.join("Assets/Icons/ios_icon.png.meta"),
            format!("fileFormatVersion: 2\nguid: {guid}\n"),
        )
        .unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectSettings.asset"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  \
                 productName: MobileUxApp\n  bundleVersion: 3.2.1\n  buildNumber:\n    iPhone: 88\n  \
                 m_BuildTargetPlatformIcons:\n  - m_BuildTarget: iPhone\n    m_Icons:\n    \
                 - m_Textures:\n      - {{fileID: 2800000, guid: {guid}, type: 3}}\n      \
                 m_Width: 1024\n      m_Kind: 4\n"
            ),
        )
        .unwrap();

        let xcode_dir = dir.join("XcodeProject");
        generate_ios_app_icon_catalog(&dir, &xcode_dir).unwrap();
        let icon_1024 = xcode_dir.join("Images.xcassets/AppIcon.appiconset/Icon-1024.png");
        let decoded_1024 = image::open(&icon_1024).unwrap();
        assert_eq!((decoded_1024.width(), decoded_1024.height()), (1024, 1024));
        assert!(
            !decoded_1024.color().has_alpha(),
            "iOS App Store icon must be opaque RGB without alpha"
        );

        let fallback = generate_fallback_bundle_app_icons(&xcode_dir).unwrap();
        assert_eq!(fallback.len(), 5);
        for (name, expected_px) in [
            ("AppIcon60x60@2x.png", 120),
            ("AppIcon60x60@3x.png", 180),
            ("AppIcon76x76~ipad.png", 76),
            ("AppIcon76x76@2x~ipad.png", 152),
            ("AppIcon83.5x83.5@2x~ipad.png", 167),
        ] {
            let p = xcode_dir.join(name);
            let img = image::open(&p).unwrap();
            assert_eq!((img.width(), img.height()), (expected_px, expected_px));
            assert!(!img.color().has_alpha());
        }

        let plist = generate_merged_info_plist(
            &dir,
            "MobileUxApp",
            "com.example.mobileux",
            "3.2.1",
            "88",
            "15.0",
            &["UIInterfaceOrientationLandscapeRight"],
            false,
            true,
        );
        assert!(plist.contains("<key>UIInterfaceOrientation</key>"));
        assert!(plist.contains("<string>UIInterfaceOrientationLandscapeRight</string>"));
        assert!(plist.contains("<key>UISupportedInterfaceOrientations~ipad</key>"));
        assert!(plist.contains("<key>CFBundleDisplayName</key>\n\t<string>MobileUxApp</string>"));
        assert!(plist.contains("<key>CFBundleShortVersionString</key>\n\t<string>3.2.1</string>"));
        assert!(plist.contains("<key>CFBundleVersion</key>\n\t<string>88</string>"));
        assert!(plist.contains("<string>AppIcon83.5x83.5</string>"));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn validate_ios_build_host_enforces_export_vs_macos_compile() {
        let base = |out: &str| IosBuildArgs {
            project: PathBuf::from("/tmp/proj"),
            out: PathBuf::from(out),
            simulator: false,
            device: false,
            ipa: false,
            release: true,
            bundle_id: None,
            deployment_target: None,
            team_id: None,
            skip_scripts: false,
            export_xcode: false,
            no_xcodebuild: false,
            pod_install: false,
            no_pod_install: false,
            run_build_callbacks: false,
            no_build_callbacks: false,
            scenes: Vec::new(),
            extra_scripting_defines: Vec::new(),
            no_build_player_handler: false,
        };

        // Full compile fails loudly on Linux and Windows with actionable export instructions.
        for non_mac in ["linux", "windows"] {
            let err = validate_ios_build_host(non_mac, &base("/tmp/out")).unwrap_err();
            let msg = err.to_string();
            assert!(
                msg.contains("--export-xcode") && msg.contains("ios-xcode"),
                "expected actionable export hint for {non_mac}, got: {msg}"
            );

            // Explicit export succeeds on Linux and Windows.
            let mut export_args = base("/tmp/out");
            export_args.export_xcode = true;
            assert_eq!(
                validate_ios_build_host(non_mac, &export_args).unwrap(),
                IosBuildMode::ExportXcodeProject
            );

            // --no-xcodebuild on non-macOS also enters portable export mode.
            let mut no_xb = base("/tmp/out");
            no_xb.no_xcodebuild = true;
            assert_eq!(
                validate_ios_build_host(non_mac, &no_xb).unwrap(),
                IosBuildMode::ExportXcodeProject
            );

            // --ipa or *.ipa rejected in export mode.
            let mut ipa_export = base("/tmp/out");
            ipa_export.export_xcode = true;
            ipa_export.ipa = true;
            assert!(validate_ios_build_host(non_mac, &ipa_export).is_err());

            let mut ipa_ext = base("/tmp/game.ipa");
            ipa_ext.export_xcode = true;
            assert!(validate_ios_build_host(non_mac, &ipa_ext).is_err());

            // --pod-install rejected in export mode on non-macOS.
            let mut pod_export = base("/tmp/out");
            pod_export.export_xcode = true;
            pod_export.pod_install = true;
            assert!(validate_ios_build_host(non_mac, &pod_export).is_err());
        }

        // macOS preserves FullMacOsBuild by default and with --no-xcodebuild, and supports --export-xcode.
        assert_eq!(
            validate_ios_build_host("macos", &base("/tmp/out")).unwrap(),
            IosBuildMode::FullMacOsBuild
        );
        let mut mac_no_xb = base("/tmp/out");
        mac_no_xb.no_xcodebuild = true;
        assert_eq!(
            validate_ios_build_host("macos", &mac_no_xb).unwrap(),
            IosBuildMode::FullMacOsBuild
        );
        let mut mac_export = base("/tmp/out");
        mac_export.export_xcode = true;
        mac_export.pod_install = true;
        assert_eq!(
            validate_ios_build_host("macos", &mac_export).unwrap(),
            IosBuildMode::ExportXcodeProject
        );
        assert_eq!(
            resolve_sdk(&mac_export, IosBuildMode::ExportXcodeProject),
            IosSdk::Device
        );
        assert_eq!(
            resolve_sdk(&base("/tmp/out"), IosBuildMode::FullMacOsBuild),
            IosSdk::Simulator
        );
    }

    #[test]
    fn portable_xcode_export_has_relative_paths_escaping_and_run_script_phase() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-portable-export-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let proj_dir = dir.join("HostProject");
        let xcode_dir = dir.join("ExportedXcode");
        fs::create_dir_all(proj_dir.join("Assets/LocalPods/MySdk")).unwrap();
        fs::create_dir_all(proj_dir.join("Assets/Plugins/iOS")).unwrap();
        fs::create_dir_all(xcode_dir.join("UnboundManaged/Assemblies")).unwrap();
        let fake_facade_dir = dir.join("HostFacades");
        fs::create_dir_all(&fake_facade_dir).unwrap();
        fs::write(fake_facade_dir.join("UnityEngine.UIModule.dll"), b"facade").unwrap();
        fs::write(
            fake_facade_dir.join("UnityEngine.CoreModule.dll"),
            b"skip-core",
        )
        .unwrap();
        fs::write(
            proj_dir.join("Assets/LocalPods/MySdk/MySdk.podspec"),
            "Pod::Spec.new { |s| s.name = 'MySdk' }\n",
        )
        .unwrap();
        let dll_path = xcode_dir.join("UnboundManaged/Assemblies/Assembly-CSharp.dll");
        fs::write(&dll_path, b"dll").unwrap();

        let mut compiled = IosCompiledManaged::default();
        compiled.dll_paths.push(dll_path);
        compiled
            .packed_paths
            .push("managed/Assembly-CSharp.dll".into());
        compiled.root_assembly_names.push("Assembly-CSharp".into());
        compiled
            .root_types
            .entry("Assembly-CSharp".into())
            .or_default()
            .insert("Demo.Bootstrap".into());
        compiled.facade_dir = Some(fake_facade_dir.clone());

        let manifest = IosExportManifest {
            schema_version: 1,
            export_host_os: "linux".into(),
            product_name: "Space & Time".into(),
            bundle_identifier: "com.example.spacetime".into(),
            sdk: "iphoneos".into(),
            configuration: "Release".into(),
            deployment_target: "15.0".into(),
            has_managed_aot: true,
            has_physx: true,
            precompiled_native_libs: false,
            required_libraries: vec![
                "Libraries/libunbound_ios.a".into(),
                "Libraries/libunbound_managed.a".into(),
                "Libraries/libunbound_managed_bootstrap.a".into(),
                "Libraries/libunbound_physx.a".into(),
            ],
            managed_assemblies: compiled.packed_paths.clone(),
        };

        stage_portable_managed_aot_inputs(&xcode_dir, &compiled, &manifest).unwrap();
        write_export_build_scripts_and_readme(&xcode_dir, &manifest, true).unwrap();

        let mut edm = EdmIosResolution::default();
        parse_edm4u_ios_xml_into(
            r#"<dependencies><iosPods><iosPod name="MySdk" path="Assets/LocalPods/MySdk" /></iosPods></dependencies>"#,
            &mut edm,
        )
        .unwrap();
        let local_overrides = stage_local_pods_for_export(&edm, &proj_dir, &xcode_dir).unwrap();
        let podfile =
            generate_podfile_with_local_overrides(&edm, "15.0", None, Some(&local_overrides));
        fs::write(xcode_dir.join("Podfile"), &podfile).unwrap();

        let staged_plugin = StagedPlugin {
            xcode_rel_path: "Libraries/Plugins/Bridge & Helper.mm".into(),
            name: "Bridge & Helper.mm".into(),
            kind: IosPluginKind::ObjCppSource,
            embed: false,
            compile_flags: Some("-fno-objc-arc".into()),
            framework_dependencies: vec!["StoreKit".into()],
        };
        generate_xcode_project(
            &xcode_dir,
            &XcodeProjectSpec {
                product_name: "Space & Time",
                bundle_id: "com.example.spacetime",
                version_name: "1.0.0",
                build_number: "1",
                deployment_target: "15.0",
                team_id: None,
                has_google_service_plist: false,
                has_managed_aot: true,
                has_physx: true,
                compile_launch_storyboard: true,
                compile_asset_catalog: true,
                fallback_bundle_icons: &[],
                staged_plugins: &[staged_plugin],
                needs_native_lib_build_phase: true,
            },
        )
        .unwrap();

        let host_prefix = dir.to_string_lossy().into_owned();
        let pbx =
            fs::read_to_string(xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj")).unwrap();
        let scheme = fs::read_to_string(
            xcode_dir.join("Unity-iPhone.xcodeproj/xcshareddata/xcschemes/Unity-iPhone.xcscheme"),
        )
        .unwrap();
        let props = fs::read_to_string(xcode_dir.join("UnboundManaged/ios_game.props")).unwrap();
        let script =
            fs::read_to_string(xcode_dir.join("Scripts/build_unbound_ios_libs.sh")).unwrap();
        let manifest_json =
            fs::read_to_string(xcode_dir.join("UnboundManaged/export-manifest.json")).unwrap();

        // Zero host path leakage across all exported text files.
        for (label, text) in [
            ("project.pbxproj", &pbx),
            ("Unity-iPhone.xcscheme", &scheme),
            ("ios_game.props", &props),
            ("build_unbound_ios_libs.sh", &script),
            ("Podfile", &podfile),
            ("export-manifest.json", &manifest_json),
        ] {
            assert!(
                !text.contains(&host_prefix),
                "{label} leaked absolute host path '{host_prefix}'"
            );
            assert!(
                !text.contains('\r'),
                "{label} must use LF line endings for macOS portability"
            );
        }

        // Verify Run Script build phase ordering, sandboxing opt-out, quoting, and escaping.
        let run_script_pos = pbx
            .find("Prepare Unbound iOS Native Libraries */,\n")
            .expect("missing Run Script build phase in target buildPhases");
        let sources_pos = pbx
            .find("/* Sources */,\n")
            .expect("missing Sources build phase");
        assert!(
            run_script_pos < sources_pos,
            "Run Script build phase must run before Sources/Frameworks"
        );
        assert!(pbx.contains("isa = PBXShellScriptBuildPhase;"));
        assert!(pbx.contains("ENABLE_USER_SCRIPT_SANDBOXING = NO;"));
        assert!(pbx.contains("Scripts/build_unbound_ios_libs.sh"));
        assert!(pbx.contains("\"$(SRCROOT)/Libraries/libunbound_ios.a\","));
        assert!(pbx.contains("\"$(SRCROOT)/Libraries/libunbound_managed.a\","));
        assert!(pbx.contains("\"$(SRCROOT)/Libraries/libunbound_managed_bootstrap.a\","));
        assert!(pbx.contains("\"$(SRCROOT)/Libraries/libunbound_physx.a\","));
        assert!(pbx.contains("PRODUCT_NAME = \"Space & Time\";"));
        let cargo_bin_pos = script
            .find("${HOME}/.cargo/bin")
            .expect("script must include rustup cargo bin on PATH");
        let brew_bin_pos = script
            .find("/opt/homebrew/bin")
            .expect("script must include homebrew bin on PATH");
        assert!(
            cargo_bin_pos < brew_bin_pos,
            "rustup cargo bin must precede Homebrew on PATH"
        );
        assert!(
            script.contains(
                "cd \"$UNBOUND_REPO_ROOT\"\n  unset SDKROOT IPHONEOS_DEPLOYMENT_TARGET MACOSX_DEPLOYMENT_TARGET PLATFORM_NAME ARCHS VALID_ARCHS CC CXX CFLAGS CXXFLAGS LDFLAGS\n  exec cargo run"
            ),
            "repo fallback must cd to UNBOUND_REPO_ROOT and unset Xcode cross-SDK vars before cargo run"
        );
        let mut sanitized = Command::new("env");
        clear_xcode_phase_env_from(
            &mut sanitized,
            [
                ("XCODE_VERSION_ACTUAL".into(), "2620".into()),
                ("TARGETNAME".into(), "Unity-iPhone".into()),
                ("SDKROOT".into(), "/fake/iPhoneSimulator.sdk".into()),
                ("IPHONEOS_DEPLOYMENT_TARGET".into(), "15.0".into()),
                ("PLATFORM_NAME".into(), "iphonesimulator".into()),
                ("PATH".into(), "/usr/bin:/bin".into()),
                ("DOTNET_ROOT".into(), "/usr/local/share/dotnet".into()),
                ("UNBOUND_REPO_ROOT".into(), "/repo".into()),
            ],
        );
        let kept: Vec<(String, Option<String>)> = sanitized
            .get_envs()
            .map(|(k, v)| {
                (
                    k.to_string_lossy().into_owned(),
                    v.map(|val| val.to_string_lossy().into_owned()),
                )
            })
            .collect();
        assert!(kept.iter().any(|(k, v)| k == "PATH" && v.is_some()));
        assert!(kept.iter().any(|(k, v)| k == "DOTNET_ROOT" && v.is_some()));
        assert!(
            kept.iter()
                .any(|(k, v)| k == "UNBOUND_REPO_ROOT" && v.is_some())
        );
        assert!(!kept.iter().any(|(k, _)| k == "TARGETNAME"));
        assert!(!kept.iter().any(|(k, _)| k == "SDKROOT"));
        assert!(!kept.iter().any(|(k, _)| k == "PLATFORM_NAME"));

        // Control: outside an Xcode build phase, only explicit cross-SDK/compiler overrides are
        // cleared while unrelated host environment variables remain inherited.
        let mut outside_xcode = Command::new("env");
        clear_xcode_phase_env_from(
            &mut outside_xcode,
            [
                ("SDKROOT".into(), "/fake/iPhoneSimulator.sdk".into()),
                ("CC".into(), "/fake/clang".into()),
                ("CUSTOM_CI_VAR".into(), "keep-me".into()),
            ],
        );
        let removed_outside: Vec<String> = outside_xcode
            .get_envs()
            .filter_map(|(k, v)| v.is_none().then_some(k.to_string_lossy().into_owned()))
            .collect();
        assert!(removed_outside.iter().any(|k| k == "SDKROOT"));
        assert!(removed_outside.iter().any(|k| k == "CC"));
        assert!(!removed_outside.iter().any(|k| k == "CUSTOM_CI_VAR"));
        assert!(pbx.contains("path = \"Libraries/Plugins/Bridge & Helper.mm\";"));
        assert!(scheme.contains("BuildableName = \"Space &amp; Time.app\""));

        // Verify relative MSBuild props and staged facades/pods.
        assert!(props.contains("$(MSBuildThisFileDirectory)Assemblies/Assembly-CSharp.dll"));
        assert!(props.contains("$(MSBuildThisFileDirectory)Facades/UnityEngine.UIModule.dll"));
        assert!(!props.contains("UnityEngine.CoreModule.dll"));
        assert!(props.contains("$(MSBuildThisFileDirectory)GameTrimRoots.xml"));
        assert!(
            xcode_dir
                .join("UnboundManaged/Facades/UnityEngine.UIModule.dll")
                .is_file()
        );
        assert!(xcode_dir.join("LocalPods/MySdk/MySdk.podspec").is_file());
        assert!(podfile.contains(":path => 'LocalPods/MySdk'"));

        // Control: macOS full build omits PBXShellScriptBuildPhase.
        let mac_dir = dir.join("MacFull");
        fs::create_dir_all(&mac_dir).unwrap();
        generate_xcode_project(
            &mac_dir,
            &XcodeProjectSpec {
                product_name: "MacApp",
                bundle_id: "com.example.macapp",
                version_name: "1.0.0",
                build_number: "1",
                deployment_target: "15.0",
                team_id: None,
                has_google_service_plist: false,
                has_managed_aot: true,
                has_physx: true,
                compile_launch_storyboard: true,
                compile_asset_catalog: true,
                fallback_bundle_icons: &[],
                staged_plugins: &[],
                needs_native_lib_build_phase: false,
            },
        )
        .unwrap();
        let mac_pbx =
            fs::read_to_string(mac_dir.join("Unity-iPhone.xcodeproj/project.pbxproj")).unwrap();
        assert!(!mac_pbx.contains("PBXShellScriptBuildPhase"));
        assert!(!mac_pbx.contains("build_unbound_ios_libs.sh"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn xcode_project_emits_unity_framework_swift_compat_header_and_swift_settings() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-swift-hdr-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = fs::remove_dir_all(&dir);

        // Case 1: Project without `.swift` plugins (both export and direct build).
        for (subdir, needs_native_lib_build_phase) in
            [("NoSwiftExport", true), ("NoSwiftMac", false)]
        {
            let xcode_dir = dir.join(subdir);
            fs::create_dir_all(&xcode_dir).unwrap();
            write_unity_ios_runtime_sources(&xcode_dir).unwrap();
            let objc_plugin = StagedPlugin {
                xcode_rel_path: "Libraries/Plugins/Analytics/Wrapper.mm".into(),
                name: "Wrapper.mm".into(),
                kind: IosPluginKind::ObjCppSource,
                embed: false,
                compile_flags: None,
                framework_dependencies: Vec::new(),
            };
            generate_xcode_project(
                &xcode_dir,
                &XcodeProjectSpec {
                    product_name: "NoSwiftApp",
                    bundle_id: "com.example.noswift",
                    version_name: "1.0.0",
                    build_number: "1",
                    deployment_target: "15.0",
                    team_id: None,
                    has_google_service_plist: false,
                    has_managed_aot: true,
                    has_physx: false,
                    compile_launch_storyboard: true,
                    compile_asset_catalog: true,
                    fallback_bundle_icons: &[],
                    staged_plugins: &[objc_plugin],
                    needs_native_lib_build_phase,
                },
            )
            .unwrap();

            let swift_hdr = xcode_dir.join("Classes/UnityFramework/UnityFramework-Swift.h");
            assert!(swift_hdr.is_file());
            assert!(!xcode_dir.join("Classes/UnityFramework-Swift.h").exists());
            let pbx = fs::read_to_string(xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj"))
                .unwrap();
            assert!(pbx.contains("\"$(SRCROOT)/Classes\""));
            assert!(!pbx.contains("$(SRCROOT)/Classes/UnityFramework"));
            assert!(!pbx.contains("SWIFT_VERSION"));
            assert!(!pbx.contains("SWIFT_OBJC_INTERFACE_HEADER_NAME"));
            assert!(!pbx.contains("DEFINES_MODULE"));
            assert!(!pbx.contains("$(DERIVED_FILE_DIR)"));
        }

        // Case 2: Project with `.swift` plugin(s) configures Swift ObjC header generation without
        // clobbering it with an unconditional empty stub.
        for (subdir, needs_native_lib_build_phase) in
            [("WithSwiftExport", true), ("WithSwiftMac", false)]
        {
            let xcode_dir = dir.join(subdir);
            fs::create_dir_all(&xcode_dir).unwrap();
            write_unity_ios_runtime_sources(&xcode_dir).unwrap();
            let plugins = [
                StagedPlugin {
                    xcode_rel_path: "Libraries/Plugins/Analytics/Wrapper.mm".into(),
                    name: "Wrapper.mm".into(),
                    kind: IosPluginKind::ObjCppSource,
                    embed: false,
                    compile_flags: None,
                    framework_dependencies: Vec::new(),
                },
                StagedPlugin {
                    xcode_rel_path: "Libraries/Plugins/Analytics/StoreBridge.swift".into(),
                    name: "StoreBridge.swift".into(),
                    kind: IosPluginKind::SwiftSource,
                    embed: false,
                    compile_flags: None,
                    framework_dependencies: vec!["StoreKit".into()],
                },
            ];
            generate_xcode_project(
                &xcode_dir,
                &XcodeProjectSpec {
                    product_name: "SwiftApp",
                    bundle_id: "com.example.swiftapp",
                    version_name: "1.0.0",
                    build_number: "1",
                    deployment_target: "15.0",
                    team_id: None,
                    has_google_service_plist: false,
                    has_managed_aot: true,
                    has_physx: false,
                    compile_launch_storyboard: true,
                    compile_asset_catalog: true,
                    fallback_bundle_icons: &[],
                    staged_plugins: &plugins,
                    needs_native_lib_build_phase,
                },
            )
            .unwrap();

            let pbx = fs::read_to_string(xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj"))
                .unwrap();
            assert_eq!(pbx.matches("SWIFT_VERSION = 5.0;").count(), 2);
            assert_eq!(
                pbx.matches("SWIFT_OBJC_INTERFACE_HEADER_NAME = \"UnityFramework-Swift.h\";")
                    .count(),
                2
            );
            assert_eq!(pbx.matches("DEFINES_MODULE = YES;").count(), 2);
            assert_eq!(
                pbx.matches("ALWAYS_EMBED_SWIFT_STANDARD_LIBRARIES = YES;")
                    .count(),
                2
            );
            let derived_pos = pbx
                .find("\"$(DERIVED_FILE_DIR)\"")
                .expect("Swift target must expose $(DERIVED_FILE_DIR) in HEADER_SEARCH_PATHS");
            let classes_pos = pbx
                .find("\"$(SRCROOT)/Classes\"")
                .expect("missing $(SRCROOT)/Classes in HEADER_SEARCH_PATHS");
            assert!(
                derived_pos < classes_pos,
                "$(DERIVED_FILE_DIR) must precede $(SRCROOT)/Classes in HEADER_SEARCH_PATHS"
            );
            assert!(!pbx.contains("$(SRCROOT)/Classes/UnityFramework"));
            // Forwarding shim delegates to <UnityFramework-Swift.h> and never creates a top-level
            // Classes/UnityFramework-Swift.h that could shadow Xcode's generated header.
            let swift_hdr =
                fs::read_to_string(xcode_dir.join("Classes/UnityFramework/UnityFramework-Swift.h"))
                    .unwrap();
            assert!(swift_hdr.contains("#import <UnityFramework-Swift.h>"));
            assert!(!xcode_dir.join("Classes/UnityFramework-Swift.h").exists());
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn is_macho_dylib_detects_thin_and_fat_dylibs_without_external_tools() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-macho-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        // Thin 64-bit LE Mach-O MH_DYLIB (filetype = 6).
        let mut thin_dylib = vec![0u8; 32];
        thin_dylib[0..4].copy_from_slice(&0xfeed_facfu32.to_le_bytes());
        thin_dylib[12..16].copy_from_slice(&6u32.to_le_bytes());
        let p_dylib = dir.join("libdyn");
        fs::write(&p_dylib, &thin_dylib).unwrap();
        assert!(is_macho_dylib(&p_dylib));

        // Thin 64-bit LE Mach-O MH_OBJECT (filetype = 1).
        let mut thin_obj = thin_dylib.clone();
        thin_obj[12..16].copy_from_slice(&1u32.to_le_bytes());
        let p_obj = dir.join("libobj");
        fs::write(&p_obj, &thin_obj).unwrap();
        assert!(!is_macho_dylib(&p_obj));

        // Fat binary wrapping one thin 64-bit LE MH_DYLIB at offset 64.
        let mut fat = vec![0u8; 96];
        fat[0..4].copy_from_slice(&0xcafe_babeu32.to_be_bytes());
        fat[4..8].copy_from_slice(&1u32.to_be_bytes());
        fat[16..20].copy_from_slice(&64u32.to_be_bytes());
        fat[64..96].copy_from_slice(&thin_dylib);
        let p_fat = dir.join("libfat");
        fs::write(&p_fat, &fat).unwrap();
        assert!(is_macho_dylib(&p_fat));

        // Static archive (`!<arch>\n`) must return false.
        let p_static = dir.join("libstatic.a");
        fs::write(&p_static, b"!<arch>\n0123456789abcdef").unwrap();
        assert!(!is_macho_dylib(&p_static));

        // Big-endian 32-bit MH_MAGIC MH_DYLIB.
        let mut be_dylib = vec![0u8; 32];
        be_dylib[0..4].copy_from_slice(&0xfeed_faceu32.to_be_bytes());
        be_dylib[12..16].copy_from_slice(&6u32.to_be_bytes());
        let p_be = dir.join("libbe");
        fs::write(&p_be, &be_dylib).unwrap();
        assert!(is_macho_dylib(&p_be));

        // 64-bit FAT_MAGIC_64 wrapping thin 64-bit LE MH_DYLIB at offset 64.
        let mut fat64 = vec![0u8; 96];
        fat64[0..4].copy_from_slice(&0xcafe_babfu32.to_be_bytes());
        fat64[4..8].copy_from_slice(&1u32.to_be_bytes());
        fat64[16..24].copy_from_slice(&64u64.to_be_bytes());
        fat64[64..96].copy_from_slice(&thin_dylib);
        let p_fat64 = dir.join("libfat64");
        fs::write(&p_fat64, &fat64).unwrap();
        assert!(is_macho_dylib(&p_fat64));

        // Truncated files (< 8 bytes and truncated fat header) must return false cleanly.
        let p_short = dir.join("short");
        fs::write(&p_short, b"\xcf\xfa\xed").unwrap();
        assert!(!is_macho_dylib(&p_short));

        let mut trunc_fat = vec![0u8; 16];
        trunc_fat[0..4].copy_from_slice(&0xcafe_babeu32.to_be_bytes());
        trunc_fat[4..8].copy_from_slice(&2u32.to_be_bytes());
        let p_trunc_fat = dir.join("trunc_fat");
        fs::write(&p_trunc_fat, &trunc_fat).unwrap();
        assert!(!is_macho_dylib(&p_trunc_fat));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn review_fixes_repo_override_stale_libs_local_pods_and_script_defaults() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-revfix-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);

        // 1. UNBOUND_REPO_ROOT override resolves before CARGO_MANIFEST_DIR.
        let fake_repo = dir.join("CustomUnboundRepo");
        fs::create_dir_all(fake_repo.join("crates/unbound-ios")).unwrap();
        fs::write(
            fake_repo.join("crates/unbound-ios/Cargo.toml"),
            "[package]\n",
        )
        .unwrap();
        assert_eq!(
            find_unbound_repo_root_with_override(Some(fake_repo.clone())).unwrap(),
            fake_repo
        );

        // 2. Re-export clears stale Unbound static archives and SDK stamp while preserving Plugins/.
        let libs_dir = dir.join("Export/Libraries");
        fs::create_dir_all(libs_dir.join("Plugins")).unwrap();
        for f in [
            "libunbound_ios.a",
            "libunbound_managed.a",
            "libunbound_managed_bootstrap.a",
            "libunbound_physx.a",
            ".unbound_sdk_stamp",
        ] {
            fs::write(libs_dir.join(f), b"stale").unwrap();
        }
        fs::write(libs_dir.join("Plugins/KeepMe.mm"), b"// plugin").unwrap();
        clear_stale_exported_ios_libs(&libs_dir).unwrap();
        assert!(!libs_dir.join("libunbound_managed.a").exists());
        assert!(!libs_dir.join(".unbound_sdk_stamp").exists());
        assert!(libs_dir.join("Plugins/KeepMe.mm").is_file());

        // 3. stage_local_pods_for_export handles Windows backslashes, .podspec file paths with
        //    sibling sources, and symlinks inside local pods.
        let proj = dir.join("Proj");
        let pod_a = proj.join("Assets/LocalPods/PodFileRef");
        fs::create_dir_all(pod_a.join("Sources")).unwrap();
        fs::write(pod_a.join("PodFileRef.podspec"), "Pod::Spec.new {}\n").unwrap();
        fs::write(pod_a.join("Sources/Helper.m"), "// helper").unwrap();
        #[cfg(unix)]
        std::os::unix::fs::symlink("Sources/Helper.m", pod_a.join("HelperLink.m")).unwrap();

        let mut edm = EdmIosResolution::default();
        parse_edm4u_ios_xml_into(
            r#"<dependencies><iosPods>
                <iosPod name="PodFileRef" path="Assets\LocalPods\PodFileRef\PodFileRef.podspec" />
            </iosPods></dependencies>"#,
            &mut edm,
        )
        .unwrap();
        let xcode_dir = dir.join("Export");
        let staged = stage_local_pods_for_export(&edm, &proj, &xcode_dir).unwrap();
        assert_eq!(
            staged.get("PodFileRef").map(String::as_str),
            Some("LocalPods/PodFileRef")
        );
        assert!(
            xcode_dir
                .join("LocalPods/PodFileRef/PodFileRef.podspec")
                .is_file()
        );
        assert!(
            xcode_dir
                .join("LocalPods/PodFileRef/Sources/Helper.m")
                .is_file()
        );
        #[cfg(unix)]
        assert!(
            fs::symlink_metadata(xcode_dir.join("LocalPods/PodFileRef/HelperLink.m"))
                .unwrap()
                .file_type()
                .is_symlink()
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn ios_sdk_unity_sdk_version_and_plugin_rescan_after_meta_activation() {
        assert_eq!(IosSdk::Simulator.unity_sdk_version(), "SimulatorSDK");
        assert_eq!(IosSdk::Device.unity_sdk_version(), "DeviceSDK");

        let dir =
            std::env::temp_dir().join(format!("unbound-ios-plugin-rescan-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let sim_dir = dir.join("Assets/Audio/Plugins/iOS/iphonesimulator/Profile");
        let dev_dir = dir.join("Assets/Audio/Plugins/iOS/iphoneos/Profile");
        fs::create_dir_all(&sim_dir).unwrap();
        fs::create_dir_all(&dev_dir).unwrap();

        let sim_lib = sim_dir.join("libSoundEngine.a");
        let dev_lib = dev_dir.join("libSoundEngine.a");
        fs::write(&sim_lib, b"!<arch>\n").unwrap();
        fs::write(&dev_lib, b"!<arch>\n").unwrap();

        let meta_for = |guid: &str, ios_enabled: u8| {
            format!(
                concat!(
                    "fileFormatVersion: 2\n",
                    "guid: {guid}\n",
                    "PluginImporter:\n",
                    "  externalObjects: {{}}\n",
                    "  serializedVersion: 3\n",
                    "  defineConstraints: []\n",
                    "  isPreloaded: 0\n",
                    "  isOverridable: 0\n",
                    "  isExplicitlyReferenced: 0\n",
                    "  platformData:\n",
                    "    Any:\n",
                    "      enabled: 0\n",
                    "      settings: {{}}\n",
                    "    iOS:\n",
                    "      enabled: {ios_enabled}\n",
                    "      settings:\n",
                    "        CPU: AnyCPU\n",
                    "  userData: \n",
                    "  assetBundleName: \n",
                    "  assetBundleVariant: \n",
                ),
                guid = guid,
                ios_enabled = ios_enabled,
            )
        };

        // Before preprocess: only device archive is enabled.
        fs::write(
            format!("{}.meta", sim_lib.display()),
            meta_for("11111111111111111111111111111111", 0),
        )
        .unwrap();
        fs::write(
            format!("{}.meta", dev_lib.display()),
            meta_for("22222222222222222222222222222222", 1),
        )
        .unwrap();

        let (before, _) =
            scan_ios_plugins_with_skipped(&dir, &[], IosSdk::Simulator, false, false, &[]).unwrap();
        assert_eq!(before.len(), 1);
        assert!(
            before[0]
                .rel_path
                .contains("iphoneos/Profile/libSoundEngine.a")
        );

        // After preprocess PluginImporter.SaveAndReimport(): simulator archive enabled, device deactivated.
        fs::write(
            format!("{}.meta", sim_lib.display()),
            meta_for("11111111111111111111111111111111", 1),
        )
        .unwrap();
        fs::write(
            format!("{}.meta", dev_lib.display()),
            meta_for("22222222222222222222222222222222", 0),
        )
        .unwrap();

        let (after, _) =
            scan_ios_plugins_with_skipped(&dir, &[], IosSdk::Simulator, false, false, &[]).unwrap();
        assert_eq!(after.len(), 1);
        assert!(
            after[0]
                .rel_path
                .contains("iphonesimulator/Profile/libSoundEngine.a")
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn reconcile_postprocess_podfile_merges_unity_framework_into_unity_iphone() {
        let single_target_pbx = "\
/* Begin PBXNativeTarget section */
\t\tAABBCCDD0011223344556677 /* Unity-iPhone */ = {
\t\t\tisa = PBXNativeTarget;
\t\t\tname = \"Unity-iPhone\";
\t\t};
/* End PBXNativeTarget section */
";
        let edm_podfile = "\
source 'https://cdn.cocoapods.org/'
platform :ios, '13.0'

target 'UnityFramework' do
  pod 'AlphaSDK', '1.2.3'
  pod 'BetaSDK/Core', '~> 4.0'
  pod 'BetaSDK/Analytics', '~> 4.0'
  pod 'SharedPod', '2.0'
end
target 'Unity-iPhone' do
  pod 'SharedPod', '2.0'
  pod 'AppOnlyPod', '3.0'
end
use_frameworks! :linkage => :static
";
        let reconciled =
            reconcile_postprocess_podfile(edm_podfile, single_target_pbx, "12.0", None)
                .expect("should reconcile UnityFramework target");
        assert!(!reconciled.contains("target 'UnityFramework'"));
        assert_eq!(reconciled.matches("target 'Unity-iPhone' do").count(), 1);
        assert_eq!(reconciled.matches("pod 'SharedPod'").count(), 1);
        assert!(reconciled.contains("pod 'AlphaSDK', '1.2.3'"));
        assert!(reconciled.contains("pod 'BetaSDK/Core', '~> 4.0'"));
        assert!(reconciled.contains("pod 'BetaSDK/Analytics', '~> 4.0'"));
        assert!(reconciled.contains("pod 'AppOnlyPod', '3.0'"));
        assert!(reconciled.contains("use_frameworks! :linkage => :static"));
        assert!(reconciled.contains("post_install do |installer|"));
        assert!(reconciled.contains("ENABLE_BITCODE"));
        // Higher platform version from Podfile ('13.0') wins over base '12.0'.
        assert!(reconciled.contains("platform :ios, '13.0'"));
        assert!(reconciled.contains("IPHONEOS_DEPLOYMENT_TARGET'] = '13.0'"));

        // Higher EDM4U deployment_target ('15.0') must raise a downgraded postprocess Podfile
        // `platform :ios, '13.0'` line (both with target merge and without target merge).
        let raised = reconcile_postprocess_podfile(edm_podfile, single_target_pbx, "15.0", None)
            .expect("should raise downgraded platform :ios during target merge");
        assert!(raised.contains("platform :ios, '15.0'"), "{raised}");
        assert!(!raised.contains("platform :ios, '13.0'"), "{raised}");
        assert!(raised.contains("IPHONEOS_DEPLOYMENT_TARGET'] = '15.0'"));

        let single_target_podfile = "platform :ios, '13.0'\ntarget 'Unity-iPhone' do\n  pod 'Firebase/Core', '12.6.0'\nend\n";
        let raised_only =
            reconcile_postprocess_podfile(single_target_podfile, single_target_pbx, "15.0", None)
                .expect("should raise downgraded platform :ios without target merge");
        assert!(
            raised_only.contains("platform :ios, '15.0'"),
            "{raised_only}"
        );
        assert!(
            reconcile_postprocess_podfile(single_target_podfile, single_target_pbx, "13.0", None)
                .is_none(),
            "matching platform :ios should require no rewrite"
        );
    }

    #[test]
    fn reconcile_postprocess_podfile_preserves_extensions_custom_post_install_and_nested_targets() {
        let single_target_pbx = "\
\t\tAABBCCDD0011223344556677 = {
\t\t\tisa = PBXNativeTarget;
\t\t\tname = \"Unity-iPhone\";
\t\t};
";
        let custom_podfile = "\
platform :ios, '14.0'
target 'Unity-iPhone' do
  pod 'MainPod'
  target 'UnityFramework' do
    inherit! :search_paths
    pod 'MainPod', '1.5'
    pod 'ExtraPod', '2.0'
  end
end

target 'NotificationServiceExtension' do
  pod 'PushExtPod', '1.0'
end

post_install do |installer|
  # custom hook
end
";
        let reconciled =
            reconcile_postprocess_podfile(custom_podfile, single_target_pbx, "13.0", None)
                .expect("should unwrap nested UnityFramework");
        assert!(!reconciled.contains("target 'UnityFramework'"));
        assert!(!reconciled.contains("inherit! :search_paths"));
        // Richer declaration with version replaces bare `pod 'MainPod'`.
        assert_eq!(reconciled.matches("pod 'MainPod'").count(), 1);
        assert!(reconciled.contains("pod 'MainPod', '1.5'"));
        assert!(reconciled.contains("pod 'ExtraPod', '2.0'"));
        // Extension target and custom post_install preserved verbatim with no duplicate hook.
        assert!(reconciled.contains("target 'NotificationServiceExtension' do"));
        assert!(reconciled.contains("pod 'PushExtPod', '1.0'"));
        assert_eq!(reconciled.matches("post_install do").count(), 1);
        assert!(reconciled.contains("# custom hook"));
    }

    #[test]
    fn reconcile_postprocess_podfile_skips_when_unity_framework_exists_or_not_referenced() {
        let two_target_pbx = "\
// !$*UTF8*$!
{
\tarchiveVersion = 1;
\tclasses = {
\t};
\tobjectVersion = 54;
\tobjects = {
/* Begin PBXGroup section */
\t\t0000 = {
\t\t\tisa = PBXGroup;
\t\t\tname = UnityFramework;
\t\t};
/* End PBXGroup section */
/* Begin PBXNativeTarget section */
\t\t1111 /* Unity-iPhone */ = {
\t\t\tisa = PBXNativeTarget;
\t\t\tname = \"Unity-iPhone\";
\t\t};
\t\t2222 /* UnityFramework */ = {
\t\t\tisa = PBXNativeTarget;
\t\t\tname = UnityFramework;
\t\t};
/* End PBXNativeTarget section */
\t};
\trootObject = 9999;
}
";
        assert!(pbxproj_has_native_target(two_target_pbx, "Unity-iPhone"));
        assert!(pbxproj_has_native_target(two_target_pbx, "UnityFramework"));
        assert!(!pbxproj_has_native_target(two_target_pbx, "MissingTarget"));

        let podfile_with_fw = "target 'UnityFramework' do\n  pod 'Foo', '1.0'\nend\n";
        assert!(
            reconcile_postprocess_podfile(podfile_with_fw, two_target_pbx, "13.0", None).is_none()
        );

        let single_target_pbx = "\
// !$*UTF8*$!
{
\tarchiveVersion = 1;
\tclasses = {
\t};
\tobjectVersion = 54;
\tobjects = {
\t\t0000 = {
\t\t\tisa = PBXGroup;
\t\t\tname = UnityFramework;
\t\t};
\t\t1111 /* Unity-iPhone */ = {
\t\t\tisa = PBXNativeTarget;
\t\t\tname = \"Unity-iPhone\";
\t\t};
\t};
\trootObject = 9999;
}
";
        assert!(pbxproj_has_native_target(single_target_pbx, "Unity-iPhone"));
        assert!(!pbxproj_has_native_target(
            single_target_pbx,
            "UnityFramework"
        ));

        let podfile_single = "target 'Unity-iPhone' do\n  pod 'Foo', '1.0'\nend\n";
        assert!(
            reconcile_postprocess_podfile(podfile_single, single_target_pbx, "13.0", None)
                .is_none()
        );

        // `beginning = ...` must not be treated as a Ruby `begin` block opener, and inline
        // one-line target bodies must be preserved when merging into `Unity-iPhone`.
        let podfile_edge = "\
beginning = true
begin_setup = 'ok'
target 'UnityFramework' do pod 'InlinePod', '1.0' end
target 'Unity-iPhone' do
  pod 'AppPod', '2.0'
end
";
        let merged_edge =
            reconcile_postprocess_podfile(podfile_edge, single_target_pbx, "13.0", None)
                .expect("should merge inline UnityFramework target after begin-prefixed vars");
        assert!(!merged_edge.contains("target 'UnityFramework'"));
        assert!(merged_edge.contains("beginning = true"));
        assert!(merged_edge.contains("pod 'InlinePod', '1.0'"));
        assert!(merged_edge.contains("pod 'AppPod', '2.0'"));

        // Portable local pod override rewrites host path back to staged LocalPods path.
        let mut overrides = BTreeMap::new();
        overrides.insert(
            "LocalPlugin".to_string(),
            "LocalPods/LocalPlugin".to_string(),
        );
        let podfile_with_host_path = "target 'UnityFramework' do\n  pod 'LocalPlugin', :path => '/Users/dev/proj/Assets/LocalPlugin'\nend\ntarget 'Unity-iPhone' do end\n";
        let rewritten = reconcile_postprocess_podfile(
            podfile_with_host_path,
            single_target_pbx,
            "13.0",
            Some(&overrides),
        )
        .expect("should reconcile and rewrite local pod path");
        assert!(rewritten.contains("pod 'LocalPlugin', :path => 'LocalPods/LocalPlugin'"));
        assert!(!rewritten.contains("/Users/dev/proj"));
    }

    fn make_synthetic_macho64_object(
        cputype: u32,
        platform: Option<u32>,
        legacy_iphoneos: bool,
        entries: &[(&str, u8)],
    ) -> Vec<u8> {
        let with_desc: Vec<(&str, u8, u16)> =
            entries.iter().map(|&(name, ty)| (name, ty, 0u16)).collect();
        make_synthetic_macho64_object_with_desc(cputype, platform, legacy_iphoneos, &with_desc)
    }

    fn make_synthetic_macho64_object_with_desc(
        cputype: u32,
        platform: Option<u32>,
        legacy_iphoneos: bool,
        entries: &[(&str, u8, u16)],
    ) -> Vec<u8> {
        let mut cmds = Vec::new();
        let mut ncmds = 0u32;
        if let Some(plat) = platform {
            cmds.extend_from_slice(&MACHO_LC_BUILD_VERSION.to_le_bytes());
            cmds.extend_from_slice(&24u32.to_le_bytes());
            cmds.extend_from_slice(&plat.to_le_bytes());
            cmds.extend_from_slice(&0x000d_0000u32.to_le_bytes());
            cmds.extend_from_slice(&0x0012_0000u32.to_le_bytes());
            cmds.extend_from_slice(&0u32.to_le_bytes());
            ncmds += 1;
        }
        if legacy_iphoneos {
            cmds.extend_from_slice(&MACHO_LC_VERSION_MIN_IPHONEOS.to_le_bytes());
            cmds.extend_from_slice(&16u32.to_le_bytes());
            cmds.extend_from_slice(&0x000c_0000u32.to_le_bytes());
            cmds.extend_from_slice(&0x000c_0000u32.to_le_bytes());
            ncmds += 1;
        }
        let mut symtab_bytes = Vec::new();
        let mut strtab_bytes = vec![0u8];
        if !entries.is_empty() {
            for &(name, n_type, n_desc) in entries {
                let strx = strtab_bytes.len() as u32;
                strtab_bytes.extend_from_slice(name.as_bytes());
                strtab_bytes.push(0);
                symtab_bytes.extend_from_slice(&strx.to_le_bytes());
                symtab_bytes.push(n_type);
                symtab_bytes.push(1); // n_sect
                symtab_bytes.extend_from_slice(&n_desc.to_le_bytes());
                symtab_bytes.extend_from_slice(&0u64.to_le_bytes());
            }
            ncmds += 1;
        }
        let symtab_cmd_size = if !entries.is_empty() { 24u32 } else { 0 };
        let sizeofcmds = cmds.len() as u32 + symtab_cmd_size;
        let symoff = 32u32 + sizeofcmds;
        let stroff = symoff + symtab_bytes.len() as u32;

        if !entries.is_empty() {
            cmds.extend_from_slice(&MACHO_LC_SYMTAB.to_le_bytes());
            cmds.extend_from_slice(&24u32.to_le_bytes());
            cmds.extend_from_slice(&symoff.to_le_bytes());
            cmds.extend_from_slice(&(entries.len() as u32).to_le_bytes());
            cmds.extend_from_slice(&stroff.to_le_bytes());
            cmds.extend_from_slice(&(strtab_bytes.len() as u32).to_le_bytes());
        }

        let mut out = Vec::new();
        // MH_MAGIC_64 in little-endian (`0xcf, 0xfa, 0xed, 0xfe`) -> read as BE is MACHO_MH_CIGAM_64.
        out.extend_from_slice(&MACHO_MH_MAGIC_64.to_le_bytes());
        out.extend_from_slice(&cputype.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes()); // cpusubtype
        out.extend_from_slice(&1u32.to_le_bytes()); // MH_OBJECT
        out.extend_from_slice(&ncmds.to_le_bytes());
        out.extend_from_slice(&sizeofcmds.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes()); // flags
        out.extend_from_slice(&0u32.to_le_bytes()); // reserved
        out.extend_from_slice(&cmds);
        out.extend_from_slice(&symtab_bytes);
        out.extend_from_slice(&strtab_bytes);
        out
    }

    fn make_synthetic_ar_archive(members: &[(&str, &[u8])]) -> Vec<u8> {
        let mut out = b"!<arch>\n".to_vec();
        for &(name, data) in members {
            let (hdr_name, ext_name_bytes) = if name.len() > 16 || name.contains(' ') {
                let mut padded = name.as_bytes().to_vec();
                padded.push(0);
                while !padded.len().is_multiple_of(4) {
                    padded.push(0);
                }
                (format!("#1/{}", padded.len()), padded)
            } else {
                (name.to_string(), Vec::new())
            };
            let total_size = ext_name_bytes.len() + data.len();
            let hdr = format!("{hdr_name:<16}0           0     0     100644  {total_size:<10}`\n");
            assert_eq!(hdr.len(), 60);
            out.extend_from_slice(hdr.as_bytes());
            out.extend_from_slice(&ext_name_bytes);
            out.extend_from_slice(data);
            if total_size % 2 == 1 {
                out.push(b'\n');
            }
        }
        out
    }

    fn make_synthetic_fat_binary(slices: &[(u32, &[u8])]) -> Vec<u8> {
        let mut out = Vec::new();
        out.extend_from_slice(&MACHO_FAT_MAGIC.to_be_bytes());
        out.extend_from_slice(&(slices.len() as u32).to_be_bytes());
        let mut offset = (8 + slices.len() * 20) as u32;
        for &(cpu, data) in slices {
            out.extend_from_slice(&cpu.to_be_bytes());
            out.extend_from_slice(&0u32.to_be_bytes()); // cpusubtype
            out.extend_from_slice(&offset.to_be_bytes());
            out.extend_from_slice(&(data.len() as u32).to_be_bytes());
            out.extend_from_slice(&0u32.to_be_bytes()); // align
            offset += data.len() as u32;
        }
        for &(_, data) in slices {
            out.extend_from_slice(data);
        }
        out
    }

    #[test]
    fn pure_rust_macho_simulator_pruning_and_export_stubs_round_trip() {
        const CPU_TYPE_X86_64: u32 = 0x0100_0007;
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;
        const N_UNDF_EXT: u8 = MACHO_N_UNDF | MACHO_N_EXT;

        let dir =
            std::env::temp_dir().join(format!("unbound-ios-sim-prune-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let plugins_dir = dir.join("Assets/Plugins/iOS");
        fs::create_dir_all(&plugins_dir).unwrap();

        let dev_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOS),
            false,
            &[
                ("_plugin_init", N_SECT_EXT),
                ("_plugin_DefaultName_get", N_SECT_EXT),
                ("__ZN3Foo3barEv", N_SECT_EXT),
                ("_OBJC_CLASS_$_Plugin", N_SECT_EXT),
                ("_extern_dep", N_UNDF_EXT),
            ],
        );
        let sim_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("_sim_ok", N_SECT_EXT)],
        );
        let x86_obj = make_synthetic_macho64_object(
            CPU_TYPE_X86_64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("_x86_only_sym", N_SECT_EXT)],
        );
        let legacy_dev_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            None,
            true,
            &[("_legacy_sym", N_SECT_EXT)],
        );

        let dev_ar = make_synthetic_ar_archive(&[("dev.o", &dev_obj)]);
        let sim_ar = make_synthetic_ar_archive(&[("sim.o", &sim_obj)]);
        let x86_ar = make_synthetic_ar_archive(&[("x86.o", &x86_obj)]);
        let mixed_sim_first_ar =
            make_synthetic_ar_archive(&[("sim.o", &sim_obj), ("dev.o", &dev_obj)]);
        let mixed_dev_first_ar =
            make_synthetic_ar_archive(&[("dev.o", &dev_obj), ("sim.o", &sim_obj)]);
        let fat_dev_ar = make_synthetic_fat_binary(&[
            (CPU_TYPE_X86_64, &x86_ar),
            (
                MACHO_CPU_TYPE_ARM64,
                &make_synthetic_ar_archive(&[("leg.o", &legacy_dev_obj)]),
            ),
        ]);

        let dev_path = plugins_dir.join("libDeviceOnly.a");
        let sim_path = plugins_dir.join("libSimArm64.a");
        let x86_path = plugins_dir.join("libX86Only.a");
        let fat_path = plugins_dir.join("libLegacyFat.a");
        let mixed_a_path = dir.join("libMixedSimFirst.a");
        let mixed_b_path = dir.join("libMixedDevFirst.a");
        fs::write(&dev_path, &dev_ar).unwrap();
        fs::write(&sim_path, &sim_ar).unwrap();
        fs::write(&x86_path, &x86_ar).unwrap();
        fs::write(&fat_path, &fat_dev_ar).unwrap();
        fs::write(&mixed_a_path, &mixed_sim_first_ar).unwrap();
        fs::write(&mixed_b_path, &mixed_dev_first_ar).unwrap();

        // Mixed archives with any device-only arm64 member must be rejected regardless of order.
        assert!(!binary_supports_ios_simulator_arm64(
            &mixed_a_path,
            IosPluginKind::StaticLib
        ));
        assert!(!binary_supports_ios_simulator_arm64(
            &mixed_b_path,
            IosPluginKind::StaticLib
        ));

        // Simulator scan keeps arm64-simulator directly, retags complete arm64 device archives
        // (both LC_BUILD_VERSION and legacy LC_VERSION_MIN_IPHONEOS), and skips x86_64-only.
        let (kept_sim, skipped_sim) =
            scan_ios_plugins_with_skipped(&dir, &[], IosSdk::Simulator, true, false, &[]).unwrap();
        assert_eq!(kept_sim.len(), 3);
        let sim_entry = kept_sim
            .iter()
            .find(|e| e.rel_path.ends_with("libSimArm64.a"))
            .expect("libSimArm64.a kept");
        assert!(!sim_entry.retag_arm64_for_sim);
        let dev_entry = kept_sim
            .iter()
            .find(|e| e.rel_path.ends_with("libDeviceOnly.a"))
            .expect("libDeviceOnly.a retagged");
        assert!(dev_entry.retag_arm64_for_sim);
        let fat_entry = kept_sim
            .iter()
            .find(|e| e.rel_path.ends_with("libLegacyFat.a"))
            .expect("libLegacyFat.a retagged");
        assert!(fat_entry.retag_arm64_for_sim);
        assert_eq!(skipped_sim, vec![x86_path.clone()]);

        // Staging retagged device archives produces Simulator-compatible arm64 slices without
        // modifying the source archives.
        let staged_xcode = dir.join("StagedRetagXcode");
        let mut staged_skipped = Vec::new();
        let staged_libs =
            stage_ios_plugins(&staged_xcode, &kept_sim, "15.0", false, &mut staged_skipped)
                .unwrap();
        for lib in &staged_libs {
            assert!(binary_supports_ios_simulator_arm64(
                &staged_xcode.join(&lib.xcode_rel_path),
                IosPluginKind::StaticLib
            ));
        }
        assert!(!binary_supports_ios_simulator_arm64(
            &dev_path,
            IosPluginKind::StaticLib
        ));
        assert!(!binary_supports_ios_simulator_arm64(
            &fat_path,
            IosPluginKind::StaticLib
        ));

        // Device builds keep all archives untouched (no simulator pruning or retagging).
        let (kept_dev, skipped_dev) =
            scan_ios_plugins_with_skipped(&dir, &[], IosSdk::Device, true, false, &[]).unwrap();
        assert_eq!(kept_dev.len(), 4);
        assert!(kept_dev.iter().all(|e| !e.retag_arm64_for_sim));
        assert!(skipped_dev.is_empty());

        // Export stub staging records candidate C exports and registers placeholder C file.
        let stub_inputs = vec![dev_path.clone(), x86_path.clone(), fat_path.clone()];
        let xcode_dir = dir.join("ExportedXcode");
        let staged = stage_sim_skipped_stubs_for_export(&xcode_dir, &stub_inputs)
            .unwrap()
            .expect("should stage simulator stubs placeholder");
        assert_eq!(staged.xcode_rel_path, SIM_SKIPPED_STUBS_REL_PATH);
        let syms_txt = fs::read_to_string(xcode_dir.join(SIM_SKIPPED_EXPORTS_REL_PATH)).unwrap();
        assert!(syms_txt.lines().any(|l| l == "plugin_init"));
        assert!(syms_txt.lines().any(|l| l == "plugin_DefaultName_get"));
        assert!(syms_txt.lines().any(|l| l == "x86_only_sym"));
        assert!(syms_txt.lines().any(|l| l == "legacy_sym"));
        assert!(!syms_txt.contains("ZN3Foo3barEv"));
        assert!(!syms_txt.contains("OBJC_CLASS"));
        assert!(!syms_txt.contains("extern_dep"));

        // Materializing stubs populates weak C functions only for managed-referenced exports.
        let needed: BTreeSet<String> = ["plugin_init", "plugin_DefaultName_get", "unrelated_sym"]
            .into_iter()
            .map(str::to_string)
            .collect();
        let count = materialize_sim_skipped_stubs_from_needed(&xcode_dir, &needed).unwrap();
        assert_eq!(count, 2);
        let stub_c = fs::read_to_string(xcode_dir.join(SIM_SKIPPED_STUBS_REL_PATH)).unwrap();
        assert!(stub_c.contains("__attribute__((weak)) intptr_t plugin_init(void)"));
        assert!(stub_c.contains("strdup(\"[DEFAULT]\")"));
        assert!(!stub_c.contains("unrelated_sym"));
        assert!(!stub_c.contains("legacy_sym"));

        // xcframework plist check distinguishes device-arm64 + sim-x86_64 and tvos-sim-arm64
        // from ios-sim-arm64.
        let xcfw_no_arm64_sim = "<dict><key>SupportedPlatform</key><string>ios</string><key>SupportedArchitectures</key><array><string>arm64</string></array></dict>\
            <dict><key>SupportedPlatform</key><string>ios</string><key>SupportedPlatformVariant</key><string>simulator</string><key>SupportedArchitectures</key><array><string>x86_64</string></array></dict>";
        assert!(!xcframework_plist_supports_ios_simulator_arm64(
            xcfw_no_arm64_sim
        ));
        let xcfw_tvos_sim_only = "<dict><key>SupportedPlatform</key><string>ios</string><key>SupportedArchitectures</key><array><string>arm64</string></array></dict>\
            <dict><key>SupportedPlatform</key><string>tvos</string><key>SupportedPlatformVariant</key><string>simulator</string><key>SupportedArchitectures</key><array><string>arm64</string></array></dict>";
        assert!(!xcframework_plist_supports_ios_simulator_arm64(
            xcfw_tvos_sim_only
        ));
        let xcfw_with_arm64_sim = "<dict><key>SupportedPlatform</key><string>ios</string><key>SupportedPlatformVariant</key><string>simulator</string><key>SupportedArchitectures</key><array><string>arm64</string><string>x86_64</string></array></dict>";
        assert!(xcframework_plist_supports_ios_simulator_arm64(
            xcfw_with_arm64_sim
        ));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn incomplete_universal_simulator_archive_is_pruned_and_exports_all_slices() {
        const CPU_TYPE_X86_64: u32 = 0x0100_0007;
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;
        const N_UNDF_EXT: u8 = MACHO_N_UNDF | MACHO_N_EXT;

        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-sim-incomplete-fat-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        // 1. Incomplete universal simulator archive: arm64 wrapper references an internal core export
        //    that is omitted from arm64 but strongly defined in x86_64.
        let arm64_wrapper = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[
                ("_CSharp_AudioInit", N_SECT_EXT),
                ("__ZN4Core4InitEv", N_UNDF_EXT),
            ],
        );
        let x64_wrapper = make_synthetic_macho64_object(
            CPU_TYPE_X86_64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[
                ("_CSharp_AudioInit", N_SECT_EXT),
                ("_x64_extra_c_export", N_SECT_EXT),
                ("__ZN4Core4InitEv", N_UNDF_EXT),
            ],
        );
        let x64_core = make_synthetic_macho64_object(
            CPU_TYPE_X86_64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("__ZN4Core4InitEv", N_SECT_EXT)],
        );
        let incomplete_fat = make_synthetic_fat_binary(&[
            (
                CPU_TYPE_X86_64,
                &make_synthetic_ar_archive(&[("wrap.o", &x64_wrapper), ("core.o", &x64_core)]),
            ),
            (
                MACHO_CPU_TYPE_ARM64,
                &make_synthetic_ar_archive(&[("wrap.o", &arm64_wrapper)]),
            ),
        ]);
        let incomplete_path = dir.join("libIncompleteSim.a");
        fs::write(&incomplete_path, &incomplete_fat).unwrap();
        assert!(!binary_supports_ios_simulator_arm64(
            &incomplete_path,
            IosPluginKind::StaticLib
        ));

        // Export extraction on a skipped universal archive visits both arm64 and peer slices.
        let mut exports = BTreeSet::new();
        extract_defined_c_exports_from_archive(&incomplete_path, &mut exports);
        assert!(exports.contains("CSharp_AudioInit"));
        assert!(exports.contains("x64_extra_c_export"));

        // 2. Control: complete universal simulator archive where arm64 defines the core export.
        let arm64_core = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("__ZN4Core4InitEv", N_SECT_EXT)],
        );
        let complete_fat = make_synthetic_fat_binary(&[
            (
                CPU_TYPE_X86_64,
                &make_synthetic_ar_archive(&[("wrap.o", &x64_wrapper), ("core.o", &x64_core)]),
            ),
            (
                MACHO_CPU_TYPE_ARM64,
                &make_synthetic_ar_archive(&[("wrap.o", &arm64_wrapper), ("core.o", &arm64_core)]),
            ),
        ]);
        let complete_path = dir.join("libCompleteSim.a");
        fs::write(&complete_path, &complete_fat).unwrap();
        assert!(binary_supports_ios_simulator_arm64(
            &complete_path,
            IosPluginKind::StaticLib
        ));

        // 3. Control: weak/linkonce export in x86_64 referenced by arm64 does not reject the slice.
        let arm64_weak_ref = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[
                ("_CSharp_AudioInit", N_SECT_EXT),
                ("__ZN3Std6HelperEv", N_UNDF_EXT),
            ],
        );
        let x64_weak_def = make_synthetic_macho64_object_with_desc(
            CPU_TYPE_X86_64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[
                ("_CSharp_AudioInit", N_SECT_EXT, 0),
                ("__ZN3Std6HelperEv", N_SECT_EXT, MACHO_N_WEAK_DEF),
            ],
        );
        let weak_peer_fat = make_synthetic_fat_binary(&[
            (
                CPU_TYPE_X86_64,
                &make_synthetic_ar_archive(&[("weak.o", &x64_weak_def)]),
            ),
            (
                MACHO_CPU_TYPE_ARM64,
                &make_synthetic_ar_archive(&[("ref.o", &arm64_weak_ref)]),
            ),
        ]);
        let weak_peer_path = dir.join("libWeakPeerSim.a");
        fs::write(&weak_peer_path, &weak_peer_fat).unwrap();
        assert!(binary_supports_ios_simulator_arm64(
            &weak_peer_path,
            IosPluginKind::StaticLib
        ));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sibling_iphoneos_arm64_archive_is_retagged_for_ios_simulator() {
        const CPU_TYPE_X86_64: u32 = 0x0100_0007;
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;

        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-sim-retag-sibling-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);

        let sim_dir = dir.join("Assets/Plugins/iOS/iphonesimulator/Profile");
        let dev_dir = dir.join("Assets/Plugins/iOS/iphoneos/Profile");
        fs::create_dir_all(&sim_dir).unwrap();
        fs::create_dir_all(&dev_dir).unwrap();

        // Simulator plugin ships x86_64-only archive; sibling iphoneos archive ships arm64 LC_BUILD_VERSION.
        let x64_obj = make_synthetic_macho64_object(
            CPU_TYPE_X86_64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("_audio_init", N_SECT_EXT)],
        );
        let dev_arm64_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOS),
            false,
            &[("_audio_init", N_SECT_EXT)],
        );
        let sim_archive = sim_dir.join("libAudioEngine.a");
        let dev_archive = dev_dir.join("libAudioEngine.a");
        fs::write(
            &sim_archive,
            make_synthetic_ar_archive(&[("x64.o", &x64_obj)]),
        )
        .unwrap();
        let dev_bytes = make_synthetic_ar_archive(&[("arm64.o", &dev_arm64_obj)]);
        fs::write(&dev_archive, &dev_bytes).unwrap();
        // Enable only the iphonesimulator archive for SimulatorSDK via PluginImporter .meta.
        fs::write(
            sim_dir.join("libAudioEngine.a.meta"),
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nPluginImporter:\n  platformData:\n    iOS:\n      enabled: 1\n      settings:\n        SDK: SimulatorSDK\n",
        )
        .unwrap();
        fs::write(
            dev_dir.join("libAudioEngine.a.meta"),
            "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nPluginImporter:\n  platformData:\n    iOS:\n      enabled: 1\n      settings:\n        SDK: DeviceSDK\n",
        )
        .unwrap();

        // Legacy LC_VERSION_MIN_IPHONEOS sibling is also retaggable (0x25 -> 0x2a).
        let legacy_arm64_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            None,
            true,
            &[("_legacy_init", N_SECT_EXT)],
        );
        let legacy_sim_archive = sim_dir.join("libLegacyOnly.a");
        let legacy_dev_archive = dev_dir.join("libLegacyOnly.a");
        fs::write(
            &legacy_sim_archive,
            make_synthetic_ar_archive(&[("x64.o", &x64_obj)]),
        )
        .unwrap();
        let legacy_dev_bytes = make_synthetic_ar_archive(&[("legacy.o", &legacy_arm64_obj)]);
        fs::write(&legacy_dev_archive, &legacy_dev_bytes).unwrap();
        fs::write(
            sim_dir.join("libLegacyOnly.a.meta"),
            "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nPluginImporter:\n  platformData:\n    iOS:\n      enabled: 1\n      settings:\n        SDK: SimulatorSDK\n",
        )
        .unwrap();
        fs::write(
            dev_dir.join("libLegacyOnly.a.meta"),
            "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\nPluginImporter:\n  platformData:\n    iOS:\n      enabled: 1\n      settings:\n        SDK: DeviceSDK\n",
        )
        .unwrap();

        // Control: x86_64-only simulator archive with no iphoneos sibling is skipped cleanly.
        let orphan_sim_archive = sim_dir.join("libX86Orphan.a");
        fs::write(
            &orphan_sim_archive,
            make_synthetic_ar_archive(&[("x64.o", &x64_obj)]),
        )
        .unwrap();
        fs::write(
            sim_dir.join("libX86Orphan.a.meta"),
            "fileFormatVersion: 2\nguid: 55555555555555555555555555555555\nPluginImporter:\n  platformData:\n    iOS:\n      enabled: 1\n      settings:\n        SDK: SimulatorSDK\n",
        )
        .unwrap();

        assert_eq!(
            find_sibling_iphoneos_arm64_archive(&sim_archive, false).as_deref(),
            Some(dev_archive.as_path())
        );
        assert_eq!(
            find_sibling_iphoneos_arm64_archive(&legacy_sim_archive, false).as_deref(),
            Some(legacy_dev_archive.as_path())
        );
        assert!(find_sibling_iphoneos_arm64_archive(&orphan_sim_archive, false).is_none());

        let (kept, skipped) =
            scan_ios_plugins_with_skipped(&dir, &[], IosSdk::Simulator, true, false, &[]).unwrap();
        assert_eq!(kept.len(), 2);
        let audio = kept
            .iter()
            .find(|e| {
                e.rel_path
                    .ends_with("iphonesimulator/Profile/libAudioEngine.a")
            })
            .expect("libAudioEngine.a retagged");
        assert_eq!(audio.source_path, dev_archive);
        assert!(audio.retag_arm64_for_sim);
        let legacy = kept
            .iter()
            .find(|e| {
                e.rel_path
                    .ends_with("iphonesimulator/Profile/libLegacyOnly.a")
            })
            .expect("libLegacyOnly.a retagged");
        assert_eq!(legacy.source_path, legacy_dev_archive);
        assert!(legacy.retag_arm64_for_sim);
        assert_eq!(skipped, vec![orphan_sim_archive]);

        let xcode_dir = dir.join("XcodeOut");
        let mut staged_skipped = Vec::new();
        let staged =
            stage_ios_plugins(&xcode_dir, &kept, "15.0", false, &mut staged_skipped).unwrap();
        assert_eq!(staged.len(), 2);
        for lib in &staged {
            let staged_path = xcode_dir.join(&lib.xcode_rel_path);
            assert!(binary_supports_ios_simulator_arm64(
                &staged_path,
                IosPluginKind::StaticLib
            ));
        }
        // Source iphoneos archives remain completely untouched.
        assert_eq!(fs::read(&dev_archive).unwrap(), dev_bytes);
        assert_eq!(fs::read(&legacy_dev_archive).unwrap(), legacy_dev_bytes);
        assert!(!binary_supports_ios_simulator_arm64(
            &dev_archive,
            IosPluginKind::StaticLib
        ));
        assert!(!binary_supports_ios_simulator_arm64(
            &legacy_dev_archive,
            IosPluginKind::StaticLib
        ));

        // Control: device-only Mach-O dylib with BOTH LC_VERSION_MIN_IPHONEOS and
        // LC_SOURCE_VERSION (0x2A) must NOT be misclassified as simulator.
        let mut fw_cmds = Vec::new();
        fw_cmds.extend_from_slice(&MACHO_LC_VERSION_MIN_IPHONEOS.to_le_bytes());
        fw_cmds.extend_from_slice(&16u32.to_le_bytes());
        fw_cmds.extend_from_slice(&0x000c_0000u32.to_le_bytes());
        fw_cmds.extend_from_slice(&0x000c_0000u32.to_le_bytes());
        fw_cmds.extend_from_slice(&MACHO_LC_SOURCE_VERSION.to_le_bytes());
        fw_cmds.extend_from_slice(&16u32.to_le_bytes());
        fw_cmds.extend_from_slice(&0u64.to_le_bytes());
        let mut device_with_srcver = Vec::new();
        device_with_srcver.extend_from_slice(&MACHO_MH_MAGIC_64.to_le_bytes());
        device_with_srcver.extend_from_slice(&MACHO_CPU_TYPE_ARM64.to_le_bytes());
        device_with_srcver.extend_from_slice(&0u32.to_le_bytes());
        device_with_srcver.extend_from_slice(&6u32.to_le_bytes()); // MH_DYLIB
        device_with_srcver.extend_from_slice(&2u32.to_le_bytes()); // ncmds
        device_with_srcver.extend_from_slice(&(fw_cmds.len() as u32).to_le_bytes());
        device_with_srcver.extend_from_slice(&0u32.to_le_bytes());
        device_with_srcver.extend_from_slice(&0u32.to_le_bytes());
        device_with_srcver.extend_from_slice(&fw_cmds);
        let dev_fw_dir = dir.join("Assets/Plugins/iOS/DeviceOnly.framework");
        fs::create_dir_all(&dev_fw_dir).unwrap();
        fs::write(dev_fw_dir.join("DeviceOnly"), &device_with_srcver).unwrap();
        assert!(!binary_supports_ios_simulator_arm64(
            &dev_fw_dir,
            IosPluginKind::Framework
        ));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sanitize_pbxproj_prunes_device_only_and_missing_force_load_for_simulator() {
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-sim-sanitize-pbxproj-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let xcode_dir = dir.join("XcodeProject");
        fs::create_dir_all(xcode_dir.join("Unity-iPhone.xcodeproj")).unwrap();
        fs::create_dir_all(xcode_dir.join("Vendor/DeviceOnly.framework")).unwrap();
        fs::create_dir_all(xcode_dir.join("Vendor/SimReady.framework")).unwrap();

        let dev_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOS),
            false,
            &[("_dev_api_call", N_SECT_EXT)],
        );
        let sim_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("_sim_api_call", N_SECT_EXT)],
        );
        fs::write(
            xcode_dir.join("Vendor/DeviceOnly.framework/DeviceOnly"),
            &dev_obj,
        )
        .unwrap();
        fs::write(
            xcode_dir.join("Vendor/SimReady.framework/SimReady"),
            &sim_obj,
        )
        .unwrap();
        // Existing local device-only static archive referenced only via -force_load.
        fs::create_dir_all(xcode_dir.join("Libraries/DeviceForceLoad")).unwrap();
        let dev_ar = make_synthetic_ar_archive(&[("dev_fl.o", &dev_obj)]);
        fs::write(
            xcode_dir.join("Libraries/DeviceForceLoad/libDeviceOnlyForce.a"),
            &dev_ar,
        )
        .unwrap();

        // Mix multi-line PBXProject.WriteToFile entries and single-line Xcode entries.
        let pbxproj = r#"// !$*UTF8*$!
{
	objects = {
/* Begin PBXBuildFile section */
		AAAA1111AAAA1111AAAA1111 /* DeviceOnly.framework in Frameworks */ = {
			isa = PBXBuildFile;
			fileRef = BBBB1111BBBB1111BBBB1111;
		};
		AAAA2222AAAA2222AAAA2222 /* SimReady.framework in Frameworks */ = {isa = PBXBuildFile; fileRef = BBBB2222BBBB2222BBBB2222; };
/* End PBXBuildFile section */

/* Begin PBXFileReference section */
		BBBB1111BBBB1111BBBB1111 /* DeviceOnly.framework */ = {
			isa = PBXFileReference;
			lastKnownFileType = wrapper.framework;
			name = DeviceOnly.framework;
			path = Vendor/DeviceOnly.framework;
			sourceTree = SOURCE_ROOT;
		};
		BBBB2222BBBB2222BBBB2222 /* SimReady.framework */ = {isa = PBXFileReference; lastKnownFileType = wrapper.framework; name = SimReady.framework; path = Vendor/SimReady.framework; sourceTree = SOURCE_ROOT; };
/* End PBXFileReference section */

/* Begin PBXFrameworksBuildPhase section */
		CCCC1111CCCC1111CCCC1111 /* Frameworks */ = {
			isa = PBXFrameworksBuildPhase;
			files = (
				AAAA1111AAAA1111AAAA1111 /* DeviceOnly.framework in Frameworks */,
				AAAA2222AAAA2222AAAA2222 /* SimReady.framework in Frameworks */,
			);
		};
/* End PBXFrameworksBuildPhase section */

/* Begin XCBuildConfiguration section */
		DDDD1111DDDD1111DDDD1111 /* Release */ = {
			isa = XCBuildConfiguration;
			buildSettings = {
				OTHER_LDFLAGS = (
					"$(inherited)",
					"-ObjC",
					"-force_load",
					"$(PROJECT_DIR)/Libraries/MissingPlugin/libMissing.a",
					"-force_load",
					"$(PROJECT_DIR)/Libraries/DeviceForceLoad/libDeviceOnlyForce.a",
					"-force_load",
					"$(PODS_ROOT)/SamplePod/libSamplePod.a",
					"-force_load",
					"$(BUILT_PRODUCTS_DIR)/libBuilt.a",
					"-force_load",
					"$(PROJECT_DIR)/Pods/SamplePod/libDeferredPod.a",
				);
			};
			name = Release;
		};
/* End XCBuildConfiguration section */
	};
}
"#;
        let pbxproj_path = xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj");
        fs::write(&pbxproj_path, pbxproj).unwrap();

        let skipped = sanitize_pbxproj_for_ios_simulator(&xcode_dir).unwrap();
        assert_eq!(skipped.len(), 2);
        assert!(
            skipped
                .iter()
                .any(|p| p.ends_with("Vendor/DeviceOnly.framework/DeviceOnly"))
        );
        assert!(
            skipped
                .iter()
                .any(|p| p.ends_with("Libraries/DeviceForceLoad/libDeviceOnlyForce.a"))
        );

        let updated = fs::read_to_string(&pbxproj_path).unwrap();
        // Device-only framework unlinked from Frameworks build phase, but PBXFileReference stays for headers.
        let frameworks_phase = updated
            .split("/* Begin PBXFrameworksBuildPhase section */")
            .nth(1)
            .and_then(|s| s.split("/* End PBXFrameworksBuildPhase section */").next())
            .expect("PBXFrameworksBuildPhase section present");
        assert!(!frameworks_phase.contains("AAAA1111AAAA1111AAAA1111"));
        assert!(updated.contains("BBBB1111BBBB1111BBBB1111"));
        // Control: simulator-compatible framework remains linked.
        assert!(frameworks_phase.contains("AAAA2222AAAA2222AAAA2222"));
        // Missing & device-only -force_load pairs pruned while Xcode build-var & Pods/ flags remain.
        assert!(!updated.contains("libMissing.a"));
        assert!(!updated.contains("libDeviceOnlyForce.a"));
        assert!(updated.contains("$(PODS_ROOT)/SamplePod/libSamplePod.a"));
        assert!(updated.contains("$(BUILT_PRODUCTS_DIR)/libBuilt.a"));
        assert!(updated.contains("$(PROJECT_DIR)/Pods/SamplePod/libDeferredPod.a"));
        assert!(updated.contains("\"-ObjC\""));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn parse_ld_undefined_and_write_sim_postprocess_stubs() {
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;
        let ld_stderr = "\
Undefined entries for architecture arm64:
  \"_sample_c_init\", referenced from:
      _bridge_start in Bridge.o
  \"_kSampleDataKey\", referenced from:
      _bridge_start in Bridge.o
  \"_OBJC_CLASS_$_SampleVendorSdk\", referenced from:
      __OBJC_CLASSLIST_REFERENCES_$_ in Bridge.o
  \"_OBJC_METACLASS_$_SampleVendorSdk\", referenced from:
      __OBJC_METACLASS_RO_$_SubVendorSdk in Bridge.o
ld: unresolved entries not found for architecture arm64
";
        let undefs = parse_ld_undefined_symbols(ld_stderr);
        assert!(undefs.contains("_sample_c_init"));
        assert!(undefs.contains("_kSampleDataKey"));
        assert!(undefs.contains("_OBJC_CLASS_$_SampleVendorSdk"));
        assert!(undefs.contains("_OBJC_METACLASS_$_SampleVendorSdk"));
        assert_eq!(undefs.len(), 4);

        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-sim-postprocess-stubs-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        // Verify Mach-O extraction registers both _OBJC_CLASS_$_ and _OBJC_METACLASS_$_.
        let objc_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOS),
            false,
            &[("_OBJC_CLASS_$_SampleVendorSdk", N_SECT_EXT)],
        );
        let objc_path = dir.join("SampleVendor.o");
        fs::write(&objc_path, &objc_obj).unwrap();
        let mut extracted = BTreeMap::new();
        extract_defined_sim_exports_from_binary(&objc_path, &mut extracted);
        assert_eq!(
            extracted.get("_OBJC_CLASS_$_SampleVendorSdk"),
            Some(&SimExportKind::ObjcClass)
        );
        assert_eq!(
            extracted.get("_OBJC_METACLASS_$_SampleVendorSdk"),
            Some(&SimExportKind::ObjcClass)
        );

        let xcode_dir = dir.join("XcodeProject");
        let mut syms = BTreeMap::new();
        syms.insert("_sample_c_init".to_string(), SimExportKind::CFunc);
        syms.insert("_kSampleDataKey".to_string(), SimExportKind::CData);
        syms.insert(
            "_OBJC_CLASS_$_SampleVendorSdk".to_string(),
            SimExportKind::ObjcClass,
        );
        syms.insert(
            "_OBJC_METACLASS_$_SampleVendorSdk".to_string(),
            SimExportKind::ObjcClass,
        );

        let staged = write_sim_postprocess_stubs_mm(&xcode_dir, &syms).unwrap();
        assert_eq!(staged.xcode_rel_path, SIM_POSTPROCESS_STUBS_REL_PATH);
        let mm = fs::read_to_string(xcode_dir.join(SIM_POSTPROCESS_STUBS_REL_PATH)).unwrap();
        assert!(mm.contains("__attribute__((weak)) intptr_t sample_c_init(void)"));
        assert!(mm.contains("__attribute__((weak)) void* kSampleDataKey = NULL;"));
        // Class + metaclass entries coalesce into a single @interface/@implementation pair.
        assert_eq!(
            mm.matches("@implementation SampleVendorSdk\n@end").count(),
            1
        );

        let _ = fs::remove_dir_all(&dir);
    }

    fn make_ranlib_valid_macho64_object(entries: &[&str]) -> Vec<u8> {
        const LC_SEGMENT_64: u32 = 0x19;
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;

        let mut symtab_bytes = Vec::new();
        let mut strtab_bytes = vec![0u8];
        for &name in entries {
            let strx = strtab_bytes.len() as u32;
            strtab_bytes.extend_from_slice(name.as_bytes());
            strtab_bytes.push(0);
            symtab_bytes.extend_from_slice(&strx.to_le_bytes());
            symtab_bytes.push(N_SECT_EXT);
            symtab_bytes.push(1); // section 1 (__TEXT,__text)
            symtab_bytes.extend_from_slice(&0u16.to_le_bytes());
            symtab_bytes.extend_from_slice(&0u64.to_le_bytes());
        }
        while !strtab_bytes.len().is_multiple_of(8) {
            strtab_bytes.push(0);
        }

        let seg_cmd_size = 72u32 + 80u32;
        let symtab_cmd_size = 24u32;
        let sizeofcmds = seg_cmd_size + symtab_cmd_size;
        let text_off = 32u32 + sizeofcmds;
        let text_bytes: [u8; 8] = [0x1f, 0x20, 0x03, 0xd5, 0xc0, 0x03, 0x5f, 0xd6];
        let symoff = text_off + text_bytes.len() as u32;
        let stroff = symoff + symtab_bytes.len() as u32;

        let mut out = Vec::new();
        out.extend_from_slice(&MACHO_MH_MAGIC_64.to_le_bytes());
        out.extend_from_slice(&MACHO_CPU_TYPE_ARM64.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&1u32.to_le_bytes()); // MH_OBJECT
        out.extend_from_slice(&2u32.to_le_bytes()); // LC_SEGMENT_64 + LC_SYMTAB
        out.extend_from_slice(&sizeofcmds.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());

        out.extend_from_slice(&LC_SEGMENT_64.to_le_bytes());
        out.extend_from_slice(&seg_cmd_size.to_le_bytes());
        out.extend_from_slice(&[0u8; 16]);
        out.extend_from_slice(&0u64.to_le_bytes());
        out.extend_from_slice(&(text_bytes.len() as u64).to_le_bytes());
        out.extend_from_slice(&(text_off as u64).to_le_bytes());
        out.extend_from_slice(&(text_bytes.len() as u64).to_le_bytes());
        out.extend_from_slice(&7u32.to_le_bytes());
        out.extend_from_slice(&5u32.to_le_bytes());
        out.extend_from_slice(&1u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        let mut sectname = [0u8; 16];
        sectname[..6].copy_from_slice(b"__text");
        let mut segname = [0u8; 16];
        segname[..6].copy_from_slice(b"__TEXT");
        out.extend_from_slice(&sectname);
        out.extend_from_slice(&segname);
        out.extend_from_slice(&0u64.to_le_bytes());
        out.extend_from_slice(&(text_bytes.len() as u64).to_le_bytes());
        out.extend_from_slice(&text_off.to_le_bytes());
        out.extend_from_slice(&2u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&0x8000_0400u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());

        out.extend_from_slice(&MACHO_LC_SYMTAB.to_le_bytes());
        out.extend_from_slice(&symtab_cmd_size.to_le_bytes());
        out.extend_from_slice(&symoff.to_le_bytes());
        out.extend_from_slice(&(entries.len() as u32).to_le_bytes());
        out.extend_from_slice(&stroff.to_le_bytes());
        out.extend_from_slice(&(strtab_bytes.len() as u32).to_le_bytes());

        out.extend_from_slice(&text_bytes);
        out.extend_from_slice(&symtab_bytes);
        out.extend_from_slice(&strtab_bytes);
        out
    }

    #[test]
    fn deduplicate_archive_members_drops_overlapping_duplicate_objects() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-dedup-archive-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let dup_a = make_ranlib_valid_macho64_object(&["_rng_next", "_rng_init"]);
        let dup_b = make_ranlib_valid_macho64_object(&["_rng_next", "_rng_init"]);
        // Control: same basename with a unique extra C++ export must NOT be dropped.
        let partial_distinct =
            make_ranlib_valid_macho64_object(&["_rng_next", "__ZN6Custom3runEv"]);
        // Exact duplicate C++-only object SHOULD be dropped.
        let cpp_dup_a = make_ranlib_valid_macho64_object(&["__ZN4Math3addEii"]);
        let cpp_dup_b = make_ranlib_valid_macho64_object(&["__ZN4Math3addEii"]);
        let unique = make_ranlib_valid_macho64_object(&["_unique_helper"]);
        // Include a 64-bit BSD archive index table to ensure it is stripped cleanly.
        let fake_symdef64 = [0u8; 16];
        let archive_bytes = make_synthetic_ar_archive(&[
            ("__.SYMDEF_64 SORTED", &fake_symdef64),
            ("rng.c.o", &dup_a),
            ("unique.c.o", &unique),
            ("rng.c.o", &dup_b),
            ("rng.c.o", &partial_distinct),
            ("math.cpp.o", &cpp_dup_a),
            ("math.cpp.o", &cpp_dup_b),
        ]);
        let archive_path = dir.join("libMerged.a");
        fs::write(&archive_path, &archive_bytes).unwrap();

        let removed = deduplicate_archive_members(&archive_path).unwrap();
        assert_eq!(removed, 2);
        // Verify unique C++ export from partial_distinct survived while exact duplicates were removed.
        let mut surviving = BTreeSet::new();
        visit_defined_binary_exports(&archive_path, &mut |sym, _| {
            surviving.insert(sym.to_string());
        });
        assert!(surviving.contains("_rng_next"));
        assert!(surviving.contains("__ZN6Custom3runEv"));
        assert!(surviving.contains("__ZN4Math3addEii"));
        assert!(surviving.contains("_unique_helper"));
        // Running a second time is a no-op (control).
        assert_eq!(deduplicate_archive_members(&archive_path).unwrap(), 0);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn scan_ios_plugins_honors_explicit_ios_meta_under_editor_dir() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-editor-meta-plugin-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let editor_plugin_dir = dir.join("Assets/Tools/Editor/Native");
        fs::create_dir_all(&editor_plugin_dir).unwrap();

        let included = editor_plugin_dir.join("IncludedBridge.mm");
        let excluded = editor_plugin_dir.join("EditorOnlyHelper.mm");
        fs::write(&included, "void included_bridge(void) {}\n").unwrap();
        fs::write(&excluded, "void editor_only(void) {}\n").unwrap();

        // Explicit .meta enabling iOS platform overrides Editor/ directory exclusion.
        fs::write(
            editor_plugin_dir.join("IncludedBridge.mm.meta"),
            "fileFormatVersion: 2\nPluginImporter:\n  platformData:\n  - first:\n      iPhone: iOS\n    second:\n      enabled: 1\n",
        )
        .unwrap();
        // Control: Editor/ file with no iOS-enabled .meta remains excluded.
        fs::write(
            editor_plugin_dir.join("EditorOnlyHelper.mm.meta"),
            "fileFormatVersion: 2\nPluginImporter:\n  platformData:\n  - first:\n      Editor: Editor\n    second:\n      enabled: 1\n",
        )
        .unwrap();

        let (kept, _) =
            scan_ios_plugins_with_skipped(&dir, &[], IosSdk::Device, true, false, &[]).unwrap();
        assert!(
            kept.iter()
                .any(|p| p.rel_path.ends_with("IncludedBridge.mm"))
        );
        assert!(
            !kept
                .iter()
                .any(|p| p.rel_path.ends_with("EditorOnlyHelper.mm"))
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn ios_templates_expose_unity_abi_url_and_pause_hooks() {
        let app_controller_h = include_str!("../templates/ios/UnityAppController.h");
        let app_controller_mm = include_str!("../templates/ios/UnityAppController.mm");
        let prefix_pch = include_str!("../templates/ios/Prefix.pch");

        assert!(app_controller_h.contains("void UnitySetAbsoluteURL(const char* url);"));
        assert!(app_controller_h.contains("extern const char* AppControllerClassName;"));
        assert!(prefix_pch.contains("int UnityIsPaused(void);"));
        assert!(prefix_pch.contains("void UnityPause(int pause);"));
        assert!(prefix_pch.contains("void UnitySetAbsoluteURL(const char* url);"));
        assert!(prefix_pch.contains("extern const char* AppControllerClassName;"));
        assert!(
            app_controller_mm
                .contains("const char* AppControllerClassName = \"UnityAppController\";")
        );
        assert!(app_controller_mm.contains("void UnitySetAbsoluteURL(const char* url)"));
        assert!(app_controller_mm.contains("sourceApplication:(NSString*)sourceApplication"));
        assert!(app_controller_mm.contains("annotation:(id)annotation"));
        // Both openURL delegate entry points route through the private helper to prevent mutual recursion.
        assert_eq!(
            app_controller_mm
                .matches("[self unboundHandleOpenURL:url options:options]")
                .count(),
            2
        );
    }

    #[test]
    fn unsigned_device_retry_only_applies_to_implicit_project_team_signing_failures() {
        let missing_profile_log = "Unity-iPhone.xcodeproj: error: No profiles for 'com.example.app' were found: Xcode couldn't find any iOS App Development provisioning profiles matching 'com.example.app'. Automatic signing is disabled and unable to generate a profile.";
        let no_cert_log = "error: No signing certificate \"iOS Development\" found: No \"iOS Development\" signing certificate matching team ID \"TEAM123456\" with a private key was found.";
        let linker_error_log = "clang: error: linker command failed with exit code 1 (use -v to see invocation)\nld: unresolved reference \"_missing_entry\" for architecture arm64";

        // Implicit team ID from ProjectSettings + missing profile / cert -> retry unsigned.
        assert!(should_retry_unsigned_device_build(
            IosSdk::Device,
            Some("TEAM123456"),
            false,
            missing_profile_log,
        ));
        assert!(should_retry_unsigned_device_build(
            IosSdk::Device,
            Some("TEAM123456"),
            false,
            no_cert_log,
        ));

        // Control: explicit CLI --team-id must NOT silently fall back to unsigned.
        assert!(!should_retry_unsigned_device_build(
            IosSdk::Device,
            Some("TEAM123456"),
            true,
            missing_profile_log,
        ));

        // Control: non-signing linker/compiler failures must NOT trigger unsigned retry.
        assert!(!should_retry_unsigned_device_build(
            IosSdk::Device,
            Some("TEAM123456"),
            false,
            linker_error_log,
        ));

        // Control: Simulator builds already disable signing and must NOT trigger device retry.
        assert!(!should_retry_unsigned_device_build(
            IosSdk::Simulator,
            Some("TEAM123456"),
            false,
            missing_profile_log,
        ));

        // Control: no team ID already disabled signing on the first attempt.
        assert!(!should_retry_unsigned_device_build(
            IosSdk::Device,
            None,
            false,
            missing_profile_log,
        ));
    }

    #[test]
    fn sanitize_postprocess_pbxproj_remaps_force_load_to_plugins_on_device_and_prunes_missing() {
        const N_SECT_EXT: u8 = 0x0e | MACHO_N_EXT;

        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-device-force-load-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        // Nest xcode_dir under a parent directory named "Libraries" to prove prefix remapping
        // never rewrites ancestor path segments above xcode_dir.
        let xcode_dir = dir.join("Libraries/XcodeProject");
        fs::create_dir_all(xcode_dir.join("Unity-iPhone.xcodeproj")).unwrap();
        fs::create_dir_all(xcode_dir.join("Libraries/Plugins/SampleKit/Plugins/iOS")).unwrap();
        fs::create_dir_all(xcode_dir.join("Libraries/Plugins/Vendor v4.12/iOS")).unwrap();

        let dev_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOS),
            false,
            &[("_sample_kit_entry", N_SECT_EXT)],
        );
        let dev_ar = make_synthetic_ar_archive(&[("sample.o", &dev_obj)]);
        fs::write(
            xcode_dir.join("Libraries/Plugins/SampleKit/Plugins/iOS/libSample.a"),
            &dev_ar,
        )
        .unwrap();
        fs::write(
            xcode_dir.join("Libraries/Plugins/Vendor v4.12/iOS/libSpaced.a"),
            &dev_ar,
        )
        .unwrap();

        let abs_unmapped = xcode_dir
            .join("Libraries/SampleKit/Plugins/iOS/libSample.a")
            .to_string_lossy()
            .into_owned();
        let abs_expected = xcode_dir
            .join("Libraries/Plugins/SampleKit/Plugins/iOS/libSample.a")
            .to_string_lossy()
            .into_owned();

        let pbxproj = format!(
            r#"// !$*UTF8*$!
{{
	objects = {{
		CCCC1111CCCC1111CCCC1111 /* Release */ = {{
			isa = XCBuildConfiguration;
			buildSettings = {{
				OTHER_LDFLAGS = (
					"$(inherited)",
					"-force_load $(PROJECT_DIR)/Libraries/SampleKit/Plugins/iOS/libSample.a",
					"-Wl,-force_load,$(SRCROOT)/Libraries/SampleKit/Plugins/iOS/libSample.a",
					"-force_load",
					"$(PROJECT_DIR)/Libraries/SampleKit/Plugins/iOS/libSample.a",
					"-force_load \"{abs_unmapped}\"",
					"-force_load \"$(SRCROOT)/Libraries/Plugins/Vendor v4.12/iOS/libSpaced.a\"",
					"-force_load \"$(PROJECT_DIR)/Libraries/Vendor v4.12/iOS/libSpaced.a\"",
					"-force_load",
					"\"$(PROJECT_DIR)/Libraries/Vendor v4.12/iOS/libSpaced.a\"",
					"-force_load $(PROJECT_DIR)/Libraries/MissingKit/libMissing.a",
					"-force_load $(PODS_ROOT)/SamplePod/libPod.a",
				);
			}};
			name = Release;
		}};
	}};
}}
"#
        );
        let pbxproj_path = xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj");
        fs::write(&pbxproj_path, &pbxproj).unwrap();

        // Device build remaps Unity's Libraries/<subpath> to Libraries/Plugins/<subpath>, preserves
        // escaped-quoted existing spaced paths, preserves inner quotes on remapped spaced paths,
        // never corrupts ancestor `/Libraries/` segments, and prunes truly missing flags.
        let skipped_dev = sanitize_postprocess_pbxproj(&xcode_dir, IosSdk::Device).unwrap();
        assert!(skipped_dev.is_empty());
        let updated_dev = fs::read_to_string(&pbxproj_path).unwrap();
        assert!(updated_dev.contains(
            "\"-force_load $(PROJECT_DIR)/Libraries/Plugins/SampleKit/Plugins/iOS/libSample.a\""
        ));
        assert!(updated_dev.contains(
            "\"-Wl,-force_load,$(SRCROOT)/Libraries/Plugins/SampleKit/Plugins/iOS/libSample.a\""
        ));
        assert!(
            updated_dev
                .contains("\"$(PROJECT_DIR)/Libraries/Plugins/SampleKit/Plugins/iOS/libSample.a\"")
        );
        assert!(updated_dev.contains(&format!("\"-force_load \\\"{abs_expected}\\\"\"")));
        assert!(updated_dev.contains(
            "\"-force_load \\\"$(SRCROOT)/Libraries/Plugins/Vendor v4.12/iOS/libSpaced.a\\\"\""
        ));
        assert!(updated_dev.contains(
            "\"-force_load \\\"$(PROJECT_DIR)/Libraries/Plugins/Vendor v4.12/iOS/libSpaced.a\\\"\""
        ));
        assert!(
            updated_dev.contains(
                "\"\\\"$(PROJECT_DIR)/Libraries/Plugins/Vendor v4.12/iOS/libSpaced.a\\\"\""
            )
        );
        assert!(!updated_dev.contains("libMissing.a"));
        assert!(updated_dev.contains("$(PODS_ROOT)/SamplePod/libPod.a"));

        // Control: Simulator build prunes the remapped and spaced device-only archives and returns
        // them for weak-stub extraction.
        fs::write(&pbxproj_path, &pbxproj).unwrap();
        let skipped_sim = sanitize_postprocess_pbxproj(&xcode_dir, IosSdk::Simulator).unwrap();
        assert!(!skipped_sim.is_empty());
        assert!(
            skipped_sim
                .iter()
                .any(|p| p.ends_with("Libraries/Plugins/SampleKit/Plugins/iOS/libSample.a"))
        );
        assert!(
            skipped_sim
                .iter()
                .any(|p| p.ends_with("Libraries/Plugins/Vendor v4.12/iOS/libSpaced.a"))
        );
        let updated_sim = fs::read_to_string(&pbxproj_path).unwrap();
        assert!(!updated_sim.contains("libSample.a"));
        assert!(!updated_sim.contains("libSpaced.a"));
        assert!(!updated_sim.contains("libMissing.a"));
        assert!(updated_sim.contains("$(PODS_ROOT)/SamplePod/libPod.a"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sanitize_postprocess_pbxproj_handles_modulemaps_swift_bridge_and_unity_framework() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-modulemap-sanitize-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let xcode_dir = dir.join("XcodeProject");
        fs::create_dir_all(xcode_dir.join("Unity-iPhone.xcodeproj")).unwrap();
        write_unity_ios_runtime_sources(&xcode_dir).unwrap();
        assert!(xcode_dir.join("Classes/UnityInterface.h").is_file());
        assert!(xcode_dir.join("Classes/Unity/UnityInterface.h").is_file());

        // Simulate a postprocessor placing module.modulemap under Unity's Libraries/<subpath>/
        // while Unbound staged the plugin header under Libraries/Plugins/<subpath>/, and also
        // adding a bogus SDKROOT UnityFramework.framework + modulemap resource entry.
        let post_dir = xcode_dir.join("Libraries/HapticsKit/Plugins/iOS/Swift");
        let staged_dir = xcode_dir.join("Libraries/Plugins/HapticsKit/Plugins/iOS/Swift");
        fs::create_dir_all(&post_dir).unwrap();
        fs::create_dir_all(&staged_dir).unwrap();
        fs::write(
            post_dir.join("module.modulemap"),
            "module HapticsPrivate {\n    header \"HapticsBridge.h\"\n    export *\n}\n",
        )
        .unwrap();
        fs::write(
            staged_dir.join("HapticsBridge.h"),
            "typedef void (*HapticCb)(void);\n",
        )
        .unwrap();

        let pbxproj = r#"// !$*UTF8*$!
{
	objects = {
		111111111111111111111111 /* module.modulemap in Resources */ = {isa = PBXBuildFile; fileRef = 222222222222222222222222 /* module.modulemap */; };
		333333333333333333333333 /* UnityFramework.framework in Frameworks */ = {isa = PBXBuildFile; fileRef = 444444444444444444444444 /* UnityFramework.framework */; };
		222222222222222222222222 /* module.modulemap */ = {isa = PBXFileReference; lastKnownFileType = file; name = module.modulemap; path = Libraries/HapticsKit/Plugins/iOS/Swift/module.modulemap; sourceTree = SOURCE_ROOT; };
		444444444444444444444444 /* UnityFramework.framework */ = {isa = PBXFileReference; lastKnownFileType = wrapper.framework; name = UnityFramework.framework; path = System/Library/Frameworks/UnityFramework.framework; sourceTree = SDKROOT; };
		555555555555555555555555 /* Frameworks */ = {
			isa = PBXFrameworksBuildPhase;
			files = (
				333333333333333333333333 /* UnityFramework.framework in Frameworks */,
			);
		};
		666666666666666666666666 /* Resources */ = {
			isa = PBXResourcesBuildPhase;
			files = (
				111111111111111111111111 /* module.modulemap in Resources */,
			);
		};
		777777777777777777777777 /* Release */ = {
			isa = XCBuildConfiguration;
			buildSettings = {
				SWIFT_INCLUDE_PATHS = Libraries/HapticsKit/Plugins/iOS/Swift/;
			};
			name = Release;
		};
	};
}
"#;
        let pbxproj_path = xcode_dir.join("Unity-iPhone.xcodeproj/project.pbxproj");
        fs::write(&pbxproj_path, pbxproj).unwrap();

        let skipped = sanitize_postprocess_pbxproj(&xcode_dir, IosSdk::Device).unwrap();
        assert!(skipped.is_empty());
        assert!(!post_dir.join("module.modulemap").exists());
        assert!(staged_dir.join("module.modulemap").is_file());

        let updated = fs::read_to_string(&pbxproj_path).unwrap();
        assert!(
            updated
                .contains("SWIFT_INCLUDE_PATHS = Libraries/Plugins/HapticsKit/Plugins/iOS/Swift/;")
        );
        assert!(!updated.contains("111111111111111111111111 /* module.modulemap in Resources */,"));
        assert!(
            !updated
                .contains("333333333333333333333333 /* UnityFramework.framework in Frameworks */,")
        );

        let swift_bridge =
            fs::read_to_string(xcode_dir.join("Classes/UnityFramework/UnityFramework-Swift.h"))
                .unwrap();
        assert!(swift_bridge.contains("#if !__has_feature(objc_modules)"));
        assert!(swift_bridge.contains("#import \"HapticsBridge.h\""));

        // Control: path prefix replacement must respect path boundaries (never corrupt sibling dir).
        let mut pbx_sibling =
            "SWIFT_INCLUDE_PATHS = (Libraries/Foo, Libraries/Foo/Sub, Libraries/FooBar/Sub);"
                .to_string();
        assert!(replace_pbx_path_prefix(
            &mut pbx_sibling,
            "Libraries/Foo",
            "Libraries/Plugins/Foo"
        ));
        assert_eq!(
            pbx_sibling,
            "SWIFT_INCLUDE_PATHS = (Libraries/Plugins/Foo, Libraries/Plugins/Foo/Sub, Libraries/FooBar/Sub);"
        );

        // Control: when a separate UnityFramework PBXNativeTarget exists, UnityFramework.framework
        // must NOT be pruned from PBXFrameworksBuildPhase.
        let pbx_with_uf = format!(
            "{}\n\t\t888888888888888888888888 /* UnityFramework */ = {{\n\t\t\tisa = PBXNativeTarget;\n\t\t\tname = UnityFramework;\n\t\t}};\n",
            pbxproj.trim_end_matches("}\n")
        );
        let pbx_with_uf = format!("{pbx_with_uf}\t}};\n}}\n");
        fs::write(&pbxproj_path, pbx_with_uf).unwrap();
        sanitize_postprocess_pbxproj(&xcode_dir, IosSdk::Device).unwrap();
        let kept_uf = fs::read_to_string(&pbxproj_path).unwrap();
        assert!(
            kept_uf
                .contains("333333333333333333333333 /* UnityFramework.framework in Frameworks */,"),
            "UnityFramework.framework must stay linked when a UnityFramework target exists"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn generate_xcode_project_quotes_search_paths_with_spaces() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-spaced-search-paths-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let plugins = vec![
            StagedPlugin {
                xcode_rel_path:
                    "Libraries/Plugins/Packages/com.example.haptics/Vendor v4.12/Plugins/iOS/SampleKit.framework"
                        .into(),
                name: "SampleKit.framework".into(),
                kind: IosPluginKind::Framework,
                embed: false,
                compile_flags: None,
                framework_dependencies: Vec::new(),
            },
            StagedPlugin {
                xcode_rel_path: "Libraries/Plugins/CleanDir/CleanKit.framework".into(),
                name: "CleanKit.framework".into(),
                kind: IosPluginKind::Framework,
                embed: false,
                compile_flags: None,
                framework_dependencies: Vec::new(),
            },
        ];
        generate_xcode_project(
            &dir,
            &XcodeProjectSpec {
                product_name: "SpaceTest",
                bundle_id: "com.example.spacetest",
                version_name: "1.0.0",
                build_number: "1",
                deployment_target: "15.0",
                team_id: None,
                has_google_service_plist: false,
                has_managed_aot: false,
                has_physx: false,
                compile_launch_storyboard: false,
                compile_asset_catalog: false,
                fallback_bundle_icons: &[],
                staged_plugins: &plugins,
                needs_native_lib_build_phase: false,
            },
        )
        .unwrap();

        let pbx = fs::read_to_string(dir.join("Unity-iPhone.xcodeproj/project.pbxproj")).unwrap();
        assert!(pbx.contains(
            "\"\\\"$(SRCROOT)/Libraries/Plugins/Packages/com.example.haptics/Vendor v4.12/Plugins/iOS\\\"\""
        ));
        // Control: paths without whitespace remain cleanly single-quoted in pbxproj.
        assert!(pbx.contains("\"$(SRCROOT)/Libraries/Plugins/CleanDir\""));
        assert!(!pbx.contains("\"\\\"$(SRCROOT)/Libraries/Plugins/CleanDir\\\"\""));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn deduplicate_staged_plugin_archives_handles_fat_archives_and_all_load_detection() {
        const CPU_TYPE_X86_64: u32 = 0x0100_0007;

        assert!(pbxproj_has_all_load(
            "OTHER_LDFLAGS = (\n\t\"$(inherited)\",\n\t\"-all_load\",\n);\n"
        ));
        assert!(pbxproj_has_all_load(
            "OTHER_LDFLAGS = \"-ObjC -all_load\";\n"
        ));
        assert!(!pbxproj_has_all_load(
            "OTHER_LDFLAGS = (\n\t\"$(inherited)\",\n\t\"-ObjC\",\n);\n"
        ));

        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-fat-dedup-archive-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let plugin_dir = dir.join("Libraries/Plugins/SampleRpc");
        fs::create_dir_all(&plugin_dir).unwrap();

        let dup_a = make_ranlib_valid_macho64_object(&["_proto_desc_init", "_proto_status_init"]);
        let dup_b = make_ranlib_valid_macho64_object(&["_proto_desc_init", "_proto_status_init"]);
        let unique = make_ranlib_valid_macho64_object(&["_rpc_channel_open"]);
        let arm64_ar = make_synthetic_ar_archive(&[
            ("dup_member.o", &dup_a),
            ("dup_member.o", &dup_b),
            ("channel.o", &unique),
        ]);
        let x86_obj = make_synthetic_macho64_object(
            CPU_TYPE_X86_64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("_x86_sim_only", 0x0e | MACHO_N_EXT)],
        );
        let x86_ar = make_synthetic_ar_archive(&[("x86.o", &x86_obj)]);
        let fat_bytes = make_synthetic_fat_binary(&[
            (CPU_TYPE_X86_64, &x86_ar),
            (MACHO_CPU_TYPE_ARM64, &arm64_ar),
        ]);
        let fat_path = plugin_dir.join("libSampleFat.a");
        fs::write(&fat_path, &fat_bytes).unwrap();

        let removed = deduplicate_staged_plugin_archives_for_all_load(&dir).unwrap();
        assert_eq!(removed, 1);
        let mut surviving = BTreeSet::new();
        visit_defined_binary_exports(&fat_path, &mut |sym, _| {
            surviving.insert(sym.to_string());
        });
        assert!(surviving.contains("_proto_desc_init"));
        assert!(surviving.contains("_proto_status_init"));
        assert!(surviving.contains("_rpc_channel_open"));
        // Control: second pass is a no-op.
        assert_eq!(
            deduplicate_staged_plugin_archives_for_all_load(&dir).unwrap(),
            0
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn eligible_ios_managed_plugin_keeps_graph_referenced_tests_dll() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_ios_plugin_filter_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let test_dir = dir.join("Assets/ThirdParty/Tests");
        let editor_dir = dir.join("Assets/ThirdParty/Editor");
        fs::create_dir_all(&test_dir).unwrap();
        fs::create_dir_all(&editor_dir).unwrap();
        let ref_dll = test_dir.join("SharedDep.dll");
        let unref_dll = test_dir.join("UnusedTestDep.dll");
        let editor_dll = editor_dir.join("EditorHelper.dll");
        fs::write(&ref_dll, b"stub").unwrap();
        fs::write(&unref_dll, b"stub").unwrap();
        fs::write(&editor_dll, b"stub").unwrap();

        let any_meta = unbound_yaml::parse_value(
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000001\nPluginImporter:\n  platformData:\n  - first:\n      Any:\n    second:\n      enabled: 1\n",
        )
        .unwrap();
        let p_ref = unbound_project::plugins::plugin_from_meta(
            &ref_dll,
            "Assets/ThirdParty/Tests/SharedDep.dll".to_string(),
            &any_meta,
        );
        let p_unref = unbound_project::plugins::plugin_from_meta(
            &unref_dll,
            "Assets/ThirdParty/Tests/UnusedTestDep.dll".to_string(),
            &any_meta,
        );
        let p_editor = unbound_project::plugins::plugin_from_meta(
            &editor_dll,
            "Assets/ThirdParty/Editor/EditorHelper.dll".to_string(),
            &any_meta,
        );

        let mut graph_plugins: HashSet<&Path> = HashSet::new();
        graph_plugins.insert(ref_dll.as_path());
        assert!(is_eligible_ios_managed_plugin(&p_ref, &graph_plugins));
        assert!(!is_eligible_ios_managed_plugin(&p_unref, &graph_plugins));
        assert!(!is_eligible_ios_managed_plugin(&p_editor, &graph_plugins));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn detects_transient_pod_network_errors() {
        assert!(is_transient_pod_network_error(
            "curl: (18) transfer closed with 21456281 bytes remaining to read"
        ));
        assert!(is_transient_pod_network_error(
            "curl: (56) Recv failure: Connection reset by peer"
        ));
        assert!(is_transient_pod_network_error(
            "curl: (92) HTTP/2 stream 1 was not closed cleanly"
        ));
        assert!(!is_transient_pod_network_error(
            "[!] Unable to find a specification for `NonexistentPod`"
        ));
    }

    #[test]
    fn builds_odin_serializer_rd_xml_for_closed_generic_formatters() {
        let mut compiled = IosCompiledManaged::default();
        assert!(build_game_odin_serializer_rd_xml(&compiled).is_none());
        compiled.odin_serializer_rd_types.insert(
            "Sirenix.Serialization.DictionaryFormatter`2[[Game.Kind, GameAsm],[Game.Item, GameAsm]]"
                .to_string(),
        );
        compiled
            .odin_serializer_rd_types
            .insert("Sirenix.Serialization.EnumSerializer`1[[Game.Kind, GameAsm]]".to_string());
        compiled.odin_serializer_rd_types.insert(
            "System.Collections.Generic.EnumEqualityComparer`1[[Game.Kind, GameAsm]]".to_string(),
        );
        let xml = build_game_odin_serializer_rd_xml(&compiled).expect("non-empty rd.xml");
        assert!(xml.contains("<Assembly Name=\"Sirenix.Serialization\">"));
        assert!(xml.contains("<Assembly Name=\"System.Private.CoreLib\">"));
        assert!(xml.contains(
            "Name=\"Sirenix.Serialization.DictionaryFormatter`2[[Game.Kind, GameAsm],[Game.Item, GameAsm]]\" Dynamic=\"Required All\""
        ));
        assert!(xml.contains(
            "Name=\"Sirenix.Serialization.EnumSerializer`1[[Game.Kind, GameAsm]]\" Dynamic=\"Required All\""
        ));
        assert!(xml.contains(
            "Name=\"System.Collections.Generic.EnumEqualityComparer`1[[Game.Kind, GameAsm]]\" Dynamic=\"Required All\""
        ));
    }

    #[test]
    fn builds_dynamic_deps_cs_for_closed_generic_reflection_types() {
        let mut compiled = IosCompiledManaged::default();
        assert!(build_game_dynamic_deps_cs(&compiled).is_none());
        compiled.dynamic_dependency_types.insert((
            "Leopotam.Ecs".to_string(),
            "Leopotam.Ecs.RemoveOneFrame`1[[Game.LevelSignal, Assembly-CSharp]]".to_string(),
        ));
        compiled.dynamic_dependency_types.insert((
            "Leopotam.Ecs".to_string(),
            "Leopotam.Ecs.EcsFilter`1+Exclude`1[[Game.LevelSignal, Assembly-CSharp],[Game.Flag, Assembly-CSharp]]"
                .to_string(),
        ));
        let cs = build_game_dynamic_deps_cs(&compiled).expect("non-empty GameDynamicDeps.g.cs");
        assert!(cs.contains("internal static partial class IosScriptRegistry"));
        assert!(cs.contains("static partial void RegisterGenerated() { }"));
        assert!(cs.contains(
            "[DynamicDependency(DynamicallyAccessedMemberTypes.All, \"Leopotam.Ecs.RemoveOneFrame`1[[Game.LevelSignal, Assembly-CSharp]]\", \"Leopotam.Ecs\")]"
        ));
        assert!(cs.contains(
            "[DynamicDependency(DynamicallyAccessedMemberTypes.All, \"Leopotam.Ecs.EcsFilter`1+Exclude`1[[Game.LevelSignal, Assembly-CSharp],[Game.Flag, Assembly-CSharp]]\", \"Leopotam.Ecs\")]"
        ));
        let props = render_ios_game_props(
            "<UnboundIosLibsOutputDir>out</UnboundIosLibsOutputDir>",
            &[],
            &[],
            &[],
            &[],
            &["$(MSBuildThisFileDirectory)GameDynamicDeps.g.cs".to_string()],
        );
        assert!(
            props.contains(
                "<Compile Include=\"$(MSBuildThisFileDirectory)GameDynamicDeps.g.cs\" />"
            )
        );
    }

    #[test]
    fn recognizes_root_assets_and_scripts_asmdefs_as_primary_game_assemblies() {
        let assets = Path::new("/proj/Assets");
        assert!(is_primary_assets_asmdef_path(
            assets,
            Path::new("/proj/Assets/GameMain.asmdef")
        ));
        assert!(is_primary_assets_asmdef_path(
            assets,
            Path::new("/proj/Assets/Scripts/Gameplay/Game.asmdef")
        ));
        // Control: third-party/plugin subfolders are not rooted as primary game assemblies.
        assert!(!is_primary_assets_asmdef_path(
            assets,
            Path::new("/proj/Assets/Plugins/Vendor/Vendor.asmdef")
        ));
        assert!(!is_primary_assets_asmdef_path(
            assets,
            Path::new(
                "/proj/Packages/com.unity.2d.spriteshape/Runtime/Unity.2D.SpriteShape.Runtime.asmdef"
            )
        ));
    }

    #[test]
    fn detects_llvm_bitcode_arm64_static_archive_for_simulator_recompilation() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_ios_bitcode_detect_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        // Synthetic LLVM bitcode wrapper header (`0x0B17C0DE` LE + `"BC\xC0\xDE"` payload).
        let bc_wrapper = [
            0xDE, 0xC0, 0x17, 0x0B, 0x00, 0x00, 0x00, 0x00, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00,
            0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, b'B', b'C', 0xC0, 0xDE, 0x35, 0x14, 0x00, 0x00,
        ];
        let bc_ar = make_synthetic_ar_archive(&[("bitcode_unit.o", &bc_wrapper)]);
        let bc_path = dir.join("libBitcodePlugin.a");
        fs::write(&bc_path, &bc_ar).unwrap();

        // Bitcode archive must NOT be accepted directly for arm64 iOS Simulator.
        assert!(!binary_supports_ios_simulator_arm64(
            &bc_path,
            IosPluginKind::StaticLib
        ));
        // Recognized as retaggable/recompilable only when `allow_bitcode_recompile` is enabled
        // (full macOS builds), and rejected during portable `--export-xcode` (`false`).
        assert!(archive_has_retaggable_iphoneos_arm64(&bc_path, true));
        assert!(!archive_has_retaggable_iphoneos_arm64(&bc_path, false));

        // Control: regular arm64 iOS Simulator Mach-O archive is still accepted directly.
        let sim_obj = make_synthetic_macho64_object(
            MACHO_CPU_TYPE_ARM64,
            Some(MACHO_PLATFORM_IOSSIMULATOR),
            false,
            &[("_sim_entry", 0x0E | 0x01)],
        );
        let sim_ar = make_synthetic_ar_archive(&[("sim_unit.o", &sim_obj)]);
        let sim_path = dir.join("libSimPlugin.a");
        fs::write(&sim_path, &sim_ar).unwrap();
        assert!(binary_supports_ios_simulator_arm64(
            &sim_path,
            IosPluginKind::StaticLib
        ));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn expandable_link_xml_wildcard_skips_leading_nested_wildcards() {
        assert!(is_expandable_link_xml_wildcard("Example.Foo*"));
        assert!(is_expandable_link_xml_wildcard("Example.Outer/Inner*"));
        assert!(!is_expandable_link_xml_wildcard("*"));
        assert!(!is_expandable_link_xml_wildcard("*/Foo*"));
        assert!(!is_expandable_link_xml_wildcard("*+Foo*"));
        assert!(!is_expandable_link_xml_wildcard("Example.ExactType"));
    }

    #[test]
    fn filter_excluded_ios_plugins_honors_include_in_build_delegate_exclusions() {
        let mut plugins = vec![
            IosPluginEntry {
                source_path: PathBuf::from("/tmp/Bridge.mm"),
                rel_path: "Packages/com.example.sdk/Runtime/Plugins/iOS/Bridge.mm".into(),
                kind: IosPluginKind::ObjCppSource,
                embed: false,
                compile_flags: None,
                framework_dependencies: Vec::new(),
                retag_arm64_for_sim: false,
            },
            IosPluginEntry {
                source_path: PathBuf::from("/tmp/Analytics.m"),
                rel_path: "Assets/Analytics/Plugins/iOS/Analytics.m".into(),
                kind: IosPluginKind::ObjCSource,
                embed: false,
                compile_flags: None,
                framework_dependencies: Vec::new(),
                retag_arm64_for_sim: false,
            },
        ];
        let excluded =
            vec!["Packages\\com.example.sdk\\Runtime\\Plugins\\iOS\\Bridge.mm".to_string()];
        let removed = filter_excluded_ios_plugins(&mut plugins, &excluded);
        assert_eq!(removed, 1);
        assert_eq!(plugins.len(), 1);
        assert_eq!(
            plugins[0].rel_path,
            "Assets/Analytics/Plugins/iOS/Analytics.m"
        );
    }

    #[test]
    fn classifies_json_and_datacontract_dtos_as_preserve_all_and_plain_serializable_as_fields() {
        let mut preserved: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
        let mut serializable: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();

        // Multi-DTO file WITHOUT `[Serializable]` containing `[DataContract]`/`[DataMember]`,
        // `[JsonProperty]`, `[JsonObject]`, `[JsonConstructor]`, a nested DTO, and a static helper.
        let dto_src = r#"
namespace Game.Dto
{
    [DataContract]
    public class OrderDto
    {
        [DataMember] public string Id { get; set; }
    }

    public class ItemDto
    {
        [JsonProperty("sku")] public string Sku { get; set; }

        [JsonObject(MemberSerialization.OptIn)]
        public class NestedEntry
        {
            [JsonConstructor]
            public NestedEntry(int qty) { Qty = qty; }
            [JsonProperty("qty")] public int Qty { get; }
        }
    }

    public static class DtoHelpers
    {
        public static string Normalize(string s) => s;
    }
}
"#;
        classify_source_serialization_trim_roots(
            "Assembly-CSharp",
            "Game.Dto.OrderDto",
            "Game.Dto",
            dto_src,
            &mut preserved,
            &mut serializable,
        );

        // Control: plain `[Serializable]` file without JSON/DataContract attributes stays in
        // `serializable_types` (`preserve="fields"` + `.ctor`), and unannotated siblings are skipped.
        let plain_src = r#"
namespace Game.Data
{
    [Serializable]
    public class SaveBlob
    {
        public int score;

        [Serializable]
        public struct Entry
        {
            public int id;
        }
    }

    public class UnannotatedHelper
    {
        public int temp;
    }
}
"#;
        classify_source_serialization_trim_roots(
            "Assembly-CSharp",
            "Game.Data.SaveBlob",
            "Game.Data",
            plain_src,
            &mut preserved,
            &mut serializable,
        );

        let pset = preserved.get("Assembly-CSharp").expect("preserved set");
        assert!(pset.contains("Game.Dto.OrderDto"));
        assert!(pset.contains("Game.Dto.ItemDto"));
        assert!(pset.contains("Game.Dto.ItemDto/NestedEntry"));
        assert!(!pset.contains("Game.Dto.DtoHelpers"));
        assert!(!pset.contains("Game.Data.SaveBlob"));

        let sset = serializable
            .get("Assembly-CSharp")
            .expect("serializable set");
        assert!(sset.contains("Game.Data.SaveBlob"));
        assert!(sset.contains("Game.Data.SaveBlob/Entry"));
        assert!(!sset.contains("Game.Data.UnannotatedHelper"));
        assert!(!sset.contains("Game.Dto.OrderDto"));

        let compiled = IosCompiledManaged {
            root_types: preserved,
            serializable_types: serializable,
            ..Default::default()
        };
        let xml = build_game_trim_roots_xml(&compiled).expect("non-empty trim xml");
        assert!(xml.contains("<type fullname=\"Game.Dto.OrderDto\" preserve=\"all\" />"));
        assert!(xml.contains("<type fullname=\"Game.Dto.ItemDto\" preserve=\"all\" />"));
        assert!(
            xml.contains("<type fullname=\"Game.Dto.ItemDto/NestedEntry\" preserve=\"all\" />")
        );
        assert!(xml.contains(
            "<type fullname=\"Game.Data.SaveBlob\" preserve=\"fields\"><method name=\".ctor\" /></type>"
        ));
        assert!(xml.contains(
            "<type fullname=\"Game.Data.SaveBlob/Entry\" preserve=\"fields\"><method name=\".ctor\" /></type>"
        ));
    }

    #[test]
    fn resolves_di_and_json_deserialized_types_into_preserve_all_roots() {
        let mut all_by_simple: BTreeMap<String, Vec<(String, String)>> = BTreeMap::new();
        all_by_simple.insert(
            "ConfigModel".to_string(),
            vec![
                (
                    "Assembly-CSharp".to_string(),
                    "Game.A.ConfigModel".to_string(),
                ),
                (
                    "Assembly-CSharp".to_string(),
                    "Game.B.ConfigModel".to_string(),
                ),
            ],
        );
        all_by_simple.insert(
            "PlayerService".to_string(),
            vec![(
                "Assembly-CSharp".to_string(),
                "Game.PlayerService".to_string(),
            )],
        );

        let caller_src = r#"
public class Bootstrap
{
    void Init(Container c, string raw)
    {
        c.Bind<IService>().To<PlayerService>();
        var cfg = JsonConvert.DeserializeObject<Game.B.ConfigModel>(raw);
    }
}
"#;
        let di_refs: BTreeSet<String> = extract_di_bound_type_names(caller_src)
            .into_iter()
            .collect();
        let mut preserved: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
        resolve_di_bound_trim_roots(&di_refs, &all_by_simple, &mut preserved);

        let pset = preserved.get("Assembly-CSharp").expect("preserved set");
        assert!(pset.contains("Game.PlayerService"));
        assert!(pset.contains("Game.B.ConfigModel"));
        // Qualified reference must not pull in the unrelated namespace sibling.
        assert!(!pset.contains("Game.A.ConfigModel"));

        let compiled = IosCompiledManaged {
            root_types: preserved,
            ..Default::default()
        };
        let xml = build_game_trim_roots_xml(&compiled).expect("non-empty trim xml");
        assert!(xml.contains("<type fullname=\"Game.PlayerService\" preserve=\"all\" />"));
        assert!(xml.contains("<type fullname=\"Game.B.ConfigModel\" preserve=\"all\" />"));
    }
}
