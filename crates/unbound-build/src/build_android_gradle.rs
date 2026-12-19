//! Gradle, EDM4U, `.androidlib`, `google-services.json`, rich `AndroidManifest.xml` merging,
//! `PluginImporter` Android metadata filtering, and `com.unity3d.player` / `com.unbound.android`
//! Java compatibility layer for `unbound build android`.
use crate::build_android::{AndroidAbi, AndroidToolchain};
use anyhow::{Context, Result, anyhow, bail};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File};
use std::path::{Path, PathBuf};
use std::process::Command;
use unbound_project::Project;
use walkdir::WalkDir;
use zip::ZipArchive;

/// An `<exclude>` entry inside an EDM4U `<androidPackage>`.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
pub struct EdmExclusion {
    pub group: Option<String>,
    pub module: Option<String>,
}

/// A single `<androidPackage>` dependency parsed from an EDM4U `*Dependencies.xml` file.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EdmAndroidPackage {
    pub group: String,
    pub artifact: String,
    pub version: String,
    pub exclusions: BTreeSet<EdmExclusion>,
    pub repositories: BTreeSet<String>,
}

impl EdmAndroidPackage {
    pub fn coordinate(&self) -> String {
        format!("{}:{}:{}", self.group, self.artifact, self.version)
    }
}

/// Aggregated EDM4U resolution across all `*Dependencies.xml` files in a Unity project.
#[derive(Debug, Default, Clone)]
pub struct EdmResolution {
    pub repositories: BTreeSet<String>,
    pub packages: BTreeMap<String, EdmAndroidPackage>,
    pub source_files: Vec<PathBuf>,
}

/// A Unity 6000.0 `.androidlib` Android library folder (e.g. `FirebaseApp.androidlib`).
#[derive(Debug, Clone)]
pub struct AndroidLibModule {
    pub module_name: String,
    pub namespace: String,
    pub manifest: Option<PathBuf>,
    pub res_dir: Option<PathBuf>,
    pub assets_dir: Option<PathBuf>,
    pub java_sources: Vec<PathBuf>,
    pub kotlin_sources: Vec<PathBuf>,
    pub jars: Vec<PathBuf>,
    pub aars: Vec<PathBuf>,
    pub native_libs: BTreeMap<String, Vec<PathBuf>>,
}

/// Full collected Android SDK / plugin artifacts across `Assets/` and `Packages/`.
#[derive(Debug, Default)]
pub struct AndroidSdkPlugins {
    /// All ABI name (`arm64-v8a`, `armeabi-v7a`, `x86_64`) -> list of native `.so` files (including `.aar`/`.androidlib`).
    pub native_libs: BTreeMap<String, Vec<PathBuf>>,
    /// Direct project `.so` files only (excluding `.aar` and `.androidlib`, which AGP merges itself).
    pub direct_native_libs: BTreeMap<String, Vec<PathBuf>>,
    /// `.so` file names whose `PluginImporter` `.meta` sets `isPreloaded: 1`.
    pub preloaded_native_libs: BTreeSet<String>,
    /// Standalone `.jar` files (and jars extracted from `.aar` for direct mode).
    pub jars: Vec<PathBuf>,
    /// Direct standalone `.jar` files (not extracted from `.aar`, for Gradle `app/libs/`).
    pub direct_jars: Vec<PathBuf>,
    /// Raw `.aar` archive paths (copied directly into Gradle `app/libs/`).
    pub aars: Vec<PathBuf>,
    /// `.java` sources for direct mode (includes `.androidlib` java sources).
    pub java_sources: Vec<PathBuf>,
    /// Direct project `.java` sources only (for Gradle `:app`, excluding `.androidlib` subprojects).
    pub direct_java_sources: Vec<PathBuf>,
    /// `.kt` Kotlin sources (triggers Kotlin Gradle plugin when non-empty).
    pub kotlin_sources: Vec<PathBuf>,
    /// Extracted `.aar` and project `res/` directories for direct mode.
    pub res_dirs: Vec<PathBuf>,
    /// Direct project `Assets/Plugins/Android/res` directories (for Gradle mode).
    pub project_res_dirs: Vec<PathBuf>,
    /// Extracted `.aar` and project `assets/` directories.
    pub asset_dirs: Vec<PathBuf>,
    /// Direct project `Assets/Plugins/Android/assets` directories (for Gradle mode).
    pub project_asset_dirs: Vec<PathBuf>,
    /// Custom `AndroidManifest.xml` files (project override + `.aar` manifests for direct mode).
    pub manifests: Vec<PathBuf>,
    /// Project-level `AndroidManifest.xml` files (excluding `.aar`/`.androidlib` which AGP merges).
    pub project_manifests: Vec<PathBuf>,
    /// Unity `.androidlib` library subprojects.
    pub androidlibs: Vec<AndroidLibModule>,
    /// Parsed EDM4U `*Dependencies.xml` repositories and packages.
    pub edm: EdmResolution,
    /// Optional `google-services.json` detected in the project.
    pub google_services_json: Option<PathBuf>,
    /// Optional Unity Gradle templates.
    pub main_template_gradle: Option<PathBuf>,
    pub launcher_template_gradle: Option<PathBuf>,
    pub base_project_template_gradle: Option<PathBuf>,
    pub settings_template_gradle: Option<PathBuf>,
    pub gradle_template_properties: Option<PathBuf>,
    pub proguard_user: Option<PathBuf>,
}

impl AndroidSdkPlugins {
    pub fn has_any_gradle_template(&self) -> bool {
        self.main_template_gradle.is_some()
            || self.launcher_template_gradle.is_some()
            || self.base_project_template_gradle.is_some()
            || self.settings_template_gradle.is_some()
            || self.gradle_template_properties.is_some()
            || self.proguard_user.is_some()
    }

    /// Returns `true` if the project contains any Android SDK feature that benefits from or
    /// requires full Gradle / AGP resolution.
    pub fn requires_gradle_mode(&self) -> bool {
        !self.aars.is_empty()
            || !self.androidlibs.is_empty()
            || !self.edm.packages.is_empty()
            || !self.edm.source_files.is_empty()
            || !self.kotlin_sources.is_empty()
            || self.google_services_json.is_some()
            || self.has_any_gradle_template()
    }

    pub fn has_kotlin(&self) -> bool {
        !self.kotlin_sources.is_empty()
            || self
                .androidlibs
                .iter()
                .any(|lib| !lib.kotlin_sources.is_empty())
    }
}

/// Discovers a usable Gradle executable, checking explicit env vars, PATH, `~/.gradle/wrapper/dists`,
/// Unity Hub AndroidPlayer, and Homebrew.
pub fn find_gradle_executable() -> Option<PathBuf> {
    let gradle_name = if cfg!(windows) {
        "gradle.bat"
    } else {
        "gradle"
    };
    if let Ok(explicit) = std::env::var("UNBOUND_GRADLE") {
        let p = PathBuf::from(explicit);
        if p.is_file() {
            return Some(p);
        }
    }
    if let Some(h) = std::env::var_os("GRADLE_HOME")
        && let Some(found) = find_gradle_in_root(&PathBuf::from(h), gradle_name)
    {
        return Some(found);
    }
    if let Some(path) = std::env::var_os("PATH")
        && let Some(found) = std::env::split_paths(&path)
            .map(|dir| dir.join(gradle_name))
            .find(|p| p.is_file())
    {
        return Some(found);
    }
    // Check cached Gradle wrapper distributions under `~/.gradle/wrapper/dists/`.
    if let Some(home) = home_dir() {
        let dists = home.join(".gradle/wrapper/dists");
        if dists.is_dir() {
            let mut found = Vec::new();
            for entry in WalkDir::new(&dists)
                .max_depth(5)
                .into_iter()
                .filter_map(|e| e.ok())
            {
                if entry.file_type().is_file()
                    && entry.file_name().to_str() == Some(gradle_name)
                    && entry
                        .path()
                        .parent()
                        .and_then(|p| p.file_name())
                        .and_then(|n| n.to_str())
                        == Some("bin")
                {
                    found.push(entry.path().to_path_buf());
                }
            }
            found.sort_by(|a, b| {
                compare_version_strings(&a.to_string_lossy(), &b.to_string_lossy())
            });
            if let Some(latest) = found.pop() {
                return Some(latest);
            }
        }
    }
    // Check Homebrew common locations on macOS.
    for candidate in ["/opt/homebrew/bin/gradle", "/usr/local/bin/gradle"] {
        let p = PathBuf::from(candidate);
        if p.is_file() {
            return Some(p);
        }
    }
    // Check Unity Hub AndroidPlayer bundled Gradle.
    for player in crate::build_android::unity_android_player_roots() {
        if let Some(found) = find_gradle_in_root(&player.join("Tools/gradle"), gradle_name) {
            return Some(found);
        }
    }
    None
}

fn find_gradle_in_root(gradle_root: &Path, gradle_name: &str) -> Option<PathBuf> {
    let g = gradle_root.join("bin").join(gradle_name);
    if g.is_file() {
        return Some(g);
    }
    find_gradle_launcher_jar(&gradle_root.join("lib"))
}

fn find_gradle_launcher_jar(lib_dir: &Path) -> Option<PathBuf> {
    let entries = fs::read_dir(lib_dir).ok()?;
    let mut jars: Vec<PathBuf> = entries
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter(|p| {
            p.is_file()
                && p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.starts_with("gradle-launcher-") && n.ends_with(".jar"))
        })
        .collect();
    jars.sort_by(|a, b| compare_version_strings(&a.to_string_lossy(), &b.to_string_lossy()));
    jars.pop()
}

fn build_gradle_command(gradle_path: &Path, java_home: Option<&Path>) -> Command {
    let is_launcher_jar = gradle_path
        .extension()
        .and_then(|e| e.to_str())
        .is_some_and(|e| e.eq_ignore_ascii_case("jar"));
    if is_launcher_jar {
        let java_name = if cfg!(windows) { "java.exe" } else { "java" };
        let java_bin = java_home
            .map(|h| h.join("bin").join(java_name))
            .filter(|p| p.is_file())
            .unwrap_or_else(|| PathBuf::from(java_name));
        let mut cmd = Command::new(java_bin);
        cmd.arg("-Xmx4096m")
            .arg("-classpath")
            .arg(gradle_path)
            .arg("org.gradle.launcher.GradleMain");
        cmd
    } else {
        Command::new(gradle_path)
    }
}

/// Detects the best Android Gradle Plugin version (prefers an already-cached AGP 8.x version).
pub fn detect_agp_version() -> String {
    if let Ok(v) = std::env::var("UNBOUND_AGP_VERSION")
        && !v.trim().is_empty()
    {
        return v.trim().to_string();
    }
    if let Some(cached) =
        find_highest_cached_gradle_module("com.android.tools.build", "gradle", "8.")
    {
        return cached;
    }
    "8.7.2".to_string()
}

/// Detects the best Kotlin Gradle plugin version when Kotlin sources are present.
pub fn detect_kotlin_plugin_version() -> String {
    if let Ok(v) = std::env::var("UNBOUND_KOTLIN_VERSION")
        && !v.trim().is_empty()
    {
        return v.trim().to_string();
    }
    if let Some(cached) =
        find_highest_cached_gradle_module("org.jetbrains.kotlin", "kotlin-gradle-plugin", "")
    {
        return cached;
    }
    "2.0.21".to_string()
}

fn find_highest_cached_gradle_module(group: &str, artifact: &str, prefix: &str) -> Option<String> {
    let home = home_dir()?;
    let dir = home
        .join(".gradle/caches/modules-2/files-2.1")
        .join(group)
        .join(artifact);
    let mut versions: Vec<String> = fs::read_dir(&dir)
        .ok()?
        .filter_map(|e| e.ok())
        .filter(|e| e.path().is_dir())
        .filter_map(|e| e.file_name().into_string().ok())
        .filter(|v| prefix.is_empty() || v.starts_with(prefix))
        .collect();
    versions.sort_by(|a, b| compare_version_strings(a, b));
    versions.pop()
}

/// Resolves a real `JAVA_HOME` suitable for Gradle (important on macOS where `/usr/bin/java` is a stub).
pub fn resolve_java_home_for_gradle(toolchain_java_home: Option<&Path>) -> Option<PathBuf> {
    if let Some(h) = toolchain_java_home {
        return Some(h.to_path_buf());
    }
    if let Some(h) = std::env::var_os("JAVA_HOME") {
        let p = PathBuf::from(h);
        if p.is_dir() {
            return Some(p);
        }
    }
    #[cfg(target_os = "macos")]
    {
        for args in [&["-v", "17"][..], &[][..]] {
            if let Ok(out) = Command::new("/usr/libexec/java_home").args(args).output()
                && out.status.success()
            {
                let path = String::from_utf8_lossy(&out.stdout).trim().to_string();
                if !path.is_empty() {
                    let p = PathBuf::from(path);
                    if p.is_dir() {
                        return Some(p);
                    }
                }
            }
        }
    }
    None
}

fn home_dir() -> Option<PathBuf> {
    std::env::var_os("HOME")
        .or_else(|| std::env::var_os("USERPROFILE"))
        .map(PathBuf::from)
}

pub(crate) fn compare_version_strings(a: &str, b: &str) -> std::cmp::Ordering {
    let parse = |s: &str| -> Vec<u64> {
        s.split(|c: char| !c.is_ascii_digit())
            .filter_map(|n| n.parse::<u64>().ok())
            .collect()
    };
    parse(a).cmp(&parse(b)).then_with(|| a.cmp(b))
}

// =============================================================================
// PluginImporter-aware Android SDK & Plugin Collection
// =============================================================================

/// Maps a Unity `PluginImporter` Android `CPU` setting or folder segment to an Android ABI name.
pub fn map_android_cpu_to_abi(cpu: &str) -> Option<&'static str> {
    match cpu.trim().to_ascii_lowercase().as_str() {
        "arm64" | "arm64-v8a" | "aarch64" => Some("arm64-v8a"),
        "armv7" | "armeabi-v7a" | "arm" => Some("armeabi-v7a"),
        "x86_64" | "x64" => Some("x86_64"),
        "x86" => Some("x86"),
        _ => None,
    }
}

fn detect_so_abi_from_path(path: &Path) -> Option<&'static str> {
    for component in path.components() {
        let Some(s) = component.as_os_str().to_str() else {
            continue;
        };
        if let Some(abi) = map_android_cpu_to_abi(s) {
            return Some(abi);
        }
    }
    None
}

/// Checks whether a `.so` file should be included for Android, returning its target ABI and
/// `isPreloaded` flag according to its `.meta` `PluginImporter` settings and folder layout.
pub fn inspect_native_so_for_android(
    project_root: &Path,
    path: &Path,
) -> Option<(&'static str, bool)> {
    let rel = path
        .strip_prefix(project_root)
        .unwrap_or(path)
        .to_string_lossy()
        .replace('\\', "/");
    let under_android_dir = rel.to_ascii_lowercase().contains("plugins/android/");

    if let Some(plugin) = unbound_project::plugins::native_plugin(path, &rel) {
        if !plugin.compatible_with("Android") {
            return None;
        }
        let abi = plugin
            .android_cpu()
            .as_deref()
            .and_then(map_android_cpu_to_abi)
            .or_else(|| detect_so_abi_from_path(path))
            .unwrap_or("arm64-v8a");
        return Some((abi, plugin.is_preloaded()));
    }

    if under_android_dir {
        let abi = detect_so_abi_from_path(path).unwrap_or("arm64-v8a");
        return Some((abi, false));
    }
    None
}

/// Builds the deduplicated list of root directories scanned for Android plugins, `.androidlib`
/// modules, and EDM4U `*Dependencies.xml` files. Embedded packages under `Packages/` are already
/// covered by the `Packages/` root and are not added a second time.
fn collect_android_scan_roots(
    project_root: &Path,
    packages: &[unbound_project::packages::Package],
) -> Vec<PathBuf> {
    let mut scan_roots: Vec<PathBuf> = Vec::new();
    let mut seen_roots: Vec<PathBuf> = Vec::new();
    let mut push_root = |dir: PathBuf| {
        if !dir.is_dir() {
            return;
        }
        let canon = fs::canonicalize(&dir).unwrap_or_else(|_| dir.clone());
        if seen_roots
            .iter()
            .any(|existing| canon.starts_with(existing))
        {
            return;
        }
        // If a newly added root is an ancestor of an already-recorded root, replace the child so
        // overlapping trees are never walked twice.
        let mut idx = 0;
        while idx < seen_roots.len() {
            if seen_roots[idx].starts_with(&canon) {
                seen_roots.remove(idx);
                scan_roots.remove(idx);
            } else {
                idx += 1;
            }
        }
        seen_roots.push(canon);
        scan_roots.push(dir);
    };
    push_root(project_root.join("Assets"));
    push_root(project_root.join("Packages"));
    for pkg in packages {
        if pkg.source != unbound_project::packages::PackageSource::BuiltIn {
            push_root(pkg.root.clone());
        }
    }
    scan_roots
}

/// Collects all Android SDK artifacts from the project: `.androidlib`, `.aar`, `.jar`, `.java`,
/// `.kt`, `.so`, `res/`, `assets/`, `AndroidManifest.xml`, Gradle templates, `google-services.json`,
/// and EDM4U `*Dependencies.xml`.
pub fn collect_android_sdk_plugins(
    project: &Project,
    abis: &[AndroidAbi],
    aar_extract_root: &Path,
) -> Result<AndroidSdkPlugins> {
    collect_android_sdk_plugins_for_roots(&project.root, &project.packages, abis, aar_extract_root)
}

pub fn collect_android_sdk_plugins_for_roots(
    project_root: &Path,
    packages: &[unbound_project::packages::Package],
    abis: &[AndroidAbi],
    aar_extract_root: &Path,
) -> Result<AndroidSdkPlugins> {
    let mut out = AndroidSdkPlugins::default();
    let wanted_abis: BTreeSet<&str> = abis.iter().map(|a| a.android_name()).collect();

    // 1. Scan EDM4U `*Dependencies.xml` and local `m2repository` folders across `Assets/`,
    //    `Packages/`, and all resolved non-built-in UPM package roots.
    let scan_roots = collect_android_scan_roots(project_root, packages);
    out.edm = scan_edm4u_dependencies_in_roots(project_root, &scan_roots)?;

    // 2. Detect `google-services.json` anywhere under `Assets/`.
    out.google_services_json = find_google_services_json(project_root);

    // 3. Discover `.androidlib` folders across `Assets/` and resolved packages (skipping `Editor/`).
    let mut androidlib_dirs: BTreeSet<PathBuf> = BTreeSet::new();
    let mut seen_androidlibs: BTreeSet<PathBuf> = BTreeSet::new();
    for root in &scan_roots {
        let mut iter = WalkDir::new(root).into_iter();
        while let Some(Ok(entry)) = iter.next() {
            if !entry.file_type().is_dir() {
                continue;
            }
            let p = entry.path();
            if should_skip_plugin_scan_dir(p) {
                iter.skip_current_dir();
                continue;
            }
            if p.file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.to_ascii_lowercase().ends_with(".androidlib"))
            {
                let canon_lib = fs::canonicalize(p).unwrap_or_else(|_| p.to_path_buf());
                if !seen_androidlibs.insert(canon_lib) {
                    androidlib_dirs.insert(p.to_path_buf());
                    iter.skip_current_dir();
                    continue;
                }
                let rel = p
                    .strip_prefix(project_root)
                    .unwrap_or(p)
                    .to_string_lossy()
                    .replace('\\', "/");
                if is_plugin_enabled_for_android(p, &rel) {
                    let lib = collect_androidlib_module(
                        project_root,
                        p,
                        &wanted_abis,
                        aar_extract_root,
                        out.androidlibs.len(),
                    )?;
                    // Also record native `.so`s from `.androidlib` for `manifest.json` preload list.
                    for (abi, libs) in &lib.native_libs {
                        out.native_libs
                            .entry(abi.clone())
                            .or_default()
                            .extend(libs.iter().cloned());
                    }
                    out.androidlibs.push(lib);
                    androidlib_dirs.insert(p.to_path_buf());
                }
                iter.skip_current_dir();
            }
        }
    }

    // 4. Scan `Assets/Plugins/Android/` for direct resources, manifests, and Gradle templates,
    //    then scan `Assets/` and resolved packages for Android-compatible plugins (`.so`, `.aar`,
    //    `.jar`, `.java`, `.kt`), skipping `Editor/`, `Tests/`, `Samples/`, `m2repository/`, and
    //    already-collected `.androidlib` subtrees.
    let mut aar_index = 0usize;
    let android_dir = project_root.join("Assets/Plugins/Android");
    if android_dir.is_dir() {
        let direct_res = android_dir.join("res");
        if direct_res.is_dir() {
            out.res_dirs.push(direct_res.clone());
            out.project_res_dirs.push(direct_res);
        }
        let direct_assets = android_dir.join("assets");
        if direct_assets.is_dir() {
            out.asset_dirs.push(direct_assets.clone());
            out.project_asset_dirs.push(direct_assets);
        }
    }

    let mut seen_plugin_files: BTreeSet<PathBuf> = BTreeSet::new();
    for root in &scan_roots {
        let mut iter = WalkDir::new(root).into_iter();
        while let Some(Ok(entry)) = iter.next() {
            let path = entry.path();
            if entry.file_type().is_dir() {
                if androidlib_dirs.contains(path)
                    || path == android_dir.join("res")
                    || path == android_dir.join("assets")
                    || should_skip_plugin_scan_dir(path)
                {
                    iter.skip_current_dir();
                }
                continue;
            }
            if !entry.file_type().is_file() {
                continue;
            }
            let Some(file_name) = path.file_name().and_then(|n| n.to_str()) else {
                continue;
            };
            if file_name.ends_with(".meta") || file_name.starts_with('.') {
                continue;
            }

            let in_android_dir = path.starts_with(&android_dir);
            // Special Unity Android manifest & Gradle templates live directly in
            // `Assets/Plugins/Android/` and use `TextScriptImporter` / `DefaultImporter` (not
            // `PluginImporter`), so handle them before plugin platform filtering.
            if in_android_dir && path.parent() == Some(android_dir.as_path()) {
                match file_name {
                    "AndroidManifest.xml"
                    | "mainTemplate.gradle"
                    | "launcherTemplate.gradle"
                    | "baseProjectTemplate.gradle"
                    | "settingsTemplate.gradle"
                    | "gradleTemplate.properties"
                    | "proguard-user.txt" => {
                        let canon_file =
                            fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
                        if !seen_plugin_files.insert(canon_file) {
                            continue;
                        }
                        match file_name {
                            "AndroidManifest.xml" => {
                                out.manifests.push(path.to_path_buf());
                                out.project_manifests.push(path.to_path_buf());
                            }
                            "mainTemplate.gradle" => {
                                out.main_template_gradle = Some(path.to_path_buf());
                            }
                            "launcherTemplate.gradle" => {
                                out.launcher_template_gradle = Some(path.to_path_buf());
                            }
                            "baseProjectTemplate.gradle" => {
                                out.base_project_template_gradle = Some(path.to_path_buf());
                            }
                            "settingsTemplate.gradle" => {
                                out.settings_template_gradle = Some(path.to_path_buf());
                            }
                            "gradleTemplate.properties" => {
                                out.gradle_template_properties = Some(path.to_path_buf());
                            }
                            "proguard-user.txt" => {
                                out.proguard_user = Some(path.to_path_buf());
                            }
                            _ => {}
                        }
                        continue;
                    }
                    _ => {}
                }
            }

            let ext = path
                .extension()
                .and_then(|e| e.to_str())
                .unwrap_or("")
                .to_ascii_lowercase();
            if !matches!(ext.as_str(), "so" | "jar" | "aar" | "java" | "kt") {
                continue;
            }

            let canon_file = fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
            if !seen_plugin_files.insert(canon_file) {
                continue;
            }

            let rel = path
                .strip_prefix(project_root)
                .unwrap_or(path)
                .to_string_lossy()
                .replace('\\', "/");

            if !is_plugin_enabled_for_android(path, &rel) {
                continue;
            }

            match ext.as_str() {
                "so" => {
                    if let Some((abi, is_preloaded)) =
                        inspect_native_so_for_android(project_root, path)
                        && wanted_abis.contains(abi)
                    {
                        out.native_libs
                            .entry(abi.to_string())
                            .or_default()
                            .push(path.to_path_buf());
                        out.direct_native_libs
                            .entry(abi.to_string())
                            .or_default()
                            .push(path.to_path_buf());
                        if is_preloaded {
                            out.preloaded_native_libs.insert(file_name.to_string());
                        }
                    }
                }
                "jar" => {
                    out.jars.push(path.to_path_buf());
                    out.direct_jars.push(path.to_path_buf());
                }
                "java" => {
                    out.java_sources.push(path.to_path_buf());
                    out.direct_java_sources.push(path.to_path_buf());
                }
                "kt" => out.kotlin_sources.push(path.to_path_buf()),
                "aar" => {
                    out.aars.push(path.to_path_buf());
                    let dir = aar_extract_root.join(format!("aar_{aar_index}"));
                    aar_index += 1;
                    extract_aar_into_plugins(path, &dir, &wanted_abis, &mut out)?;
                }
                _ => {}
            }
        }
    }

    // Also include `.androidlib` extracted artifacts in direct-mode lists so direct APK builds
    // stay functional if forced.
    for lib in &out.androidlibs {
        if let Some(m) = &lib.manifest {
            out.manifests.push(m.clone());
        }
        if let Some(r) = &lib.res_dir {
            out.res_dirs.push(r.clone());
        }
        if let Some(a) = &lib.assets_dir {
            out.asset_dirs.push(a.clone());
        }
        out.jars.extend(lib.jars.iter().cloned());
        out.java_sources.extend(lib.java_sources.iter().cloned());
    }

    Ok(out)
}

fn collect_androidlib_module(
    project_root: &Path,
    dir: &Path,
    wanted_abis: &BTreeSet<&str>,
    aar_extract_root: &Path,
    index: usize,
) -> Result<AndroidLibModule> {
    let raw_name = dir
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("androidlib")
        .trim_end_matches(".androidlib");
    let sanitized: String = raw_name
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '_' {
                c
            } else {
                '_'
            }
        })
        .collect();
    let module_name = format!("androidlib_{}_{}", index, sanitized);

    let manifest_path = dir.join("AndroidManifest.xml");
    let manifest = manifest_path.is_file().then_some(manifest_path.clone());
    let namespace = manifest
        .as_ref()
        .and_then(|m| fs::read_to_string(m).ok())
        .and_then(|xml| extract_manifest_package(&xml))
        .unwrap_or_else(|| format!("com.unbound.androidlib.{}", sanitized.to_ascii_lowercase()));

    let res_dir = dir.join("res").is_dir().then(|| dir.join("res"));
    let assets_dir = dir.join("assets").is_dir().then(|| dir.join("assets"));

    let mut java_sources = Vec::new();
    let mut kotlin_sources = Vec::new();
    let mut jars = Vec::new();
    let mut aars = Vec::new();
    let mut native_libs: BTreeMap<String, Vec<PathBuf>> = BTreeMap::new();

    for entry in WalkDir::new(dir).into_iter().filter_map(|e| e.ok()) {
        if !entry.file_type().is_file() {
            continue;
        }
        let p = entry.path();
        if p.file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.ends_with(".meta") || n.starts_with('.'))
        {
            continue;
        }
        match p
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("")
            .to_ascii_lowercase()
            .as_str()
        {
            "java" => java_sources.push(p.to_path_buf()),
            "kt" => kotlin_sources.push(p.to_path_buf()),
            "jar" => jars.push(p.to_path_buf()),
            "aar" => {
                aars.push(p.to_path_buf());
                // Also inspect `.aar` inside `.androidlib` for native `.so` names.
                let extract_dir = aar_extract_root.join(format!("androidlib_{index}_aar"));
                let mut temp = AndroidSdkPlugins::default();
                let _ = extract_aar_into_plugins(p, &extract_dir, wanted_abis, &mut temp);
                for (abi, libs) in temp.native_libs {
                    native_libs.entry(abi).or_default().extend(libs);
                }
            }
            "so" => {
                let abi = inspect_native_so_for_android(project_root, p)
                    .map(|(a, _)| a)
                    .or_else(|| detect_so_abi_from_path(p))
                    .unwrap_or("arm64-v8a");
                if wanted_abis.contains(abi) {
                    native_libs
                        .entry(abi.to_string())
                        .or_default()
                        .push(p.to_path_buf());
                }
            }
            _ => {}
        }
    }

    Ok(AndroidLibModule {
        module_name,
        namespace,
        manifest,
        res_dir,
        assets_dir,
        java_sources,
        kotlin_sources,
        jars,
        aars,
        native_libs,
    })
}

fn extract_aar_into_plugins(
    aar_path: &Path,
    dest: &Path,
    wanted_abis: &BTreeSet<&str>,
    out: &mut AndroidSdkPlugins,
) -> Result<()> {
    fs::create_dir_all(dest)?;
    let file = File::open(aar_path).with_context(|| format!("opening {}", aar_path.display()))?;
    let mut archive = ZipArchive::new(file)?;
    for i in 0..archive.len() {
        let mut entry = archive.by_index(i)?;
        let Some(rel) = entry.enclosed_name() else {
            continue;
        };
        let target = dest.join(&rel);
        if entry.is_dir() {
            fs::create_dir_all(&target)?;
            continue;
        }
        if let Some(parent) = target.parent() {
            fs::create_dir_all(parent)?;
        }
        let mut out_file = File::create(&target)?;
        std::io::copy(&mut entry, &mut out_file)?;
    }

    let classes_jar = dest.join("classes.jar");
    if classes_jar.is_file() {
        out.jars.push(classes_jar);
    }
    let libs_dir = dest.join("libs");
    if libs_dir.is_dir() {
        for entry in WalkDir::new(&libs_dir).into_iter().filter_map(|e| e.ok()) {
            if entry.file_type().is_file()
                && entry.path().extension().and_then(|e| e.to_str()) == Some("jar")
            {
                out.jars.push(entry.path().to_path_buf());
            }
        }
    }
    let jni_dir = dest.join("jni");
    if jni_dir.is_dir() {
        for &abi in wanted_abis {
            let abi_dir = jni_dir.join(abi);
            if abi_dir.is_dir() {
                for entry in WalkDir::new(&abi_dir).into_iter().filter_map(|e| e.ok()) {
                    if entry.file_type().is_file()
                        && entry.path().extension().and_then(|e| e.to_str()) == Some("so")
                    {
                        out.native_libs
                            .entry(abi.to_string())
                            .or_default()
                            .push(entry.path().to_path_buf());
                    }
                }
            }
        }
    }
    if dest.join("res").is_dir() {
        out.res_dirs.push(dest.join("res"));
    }
    if dest.join("assets").is_dir() {
        out.asset_dirs.push(dest.join("assets"));
    }
    if dest.join("AndroidManifest.xml").is_file() {
        out.manifests.push(dest.join("AndroidManifest.xml"));
    }
    Ok(())
}

// =============================================================================
// EDM4U (`*Dependencies.xml`) Auto-Resolver
// =============================================================================

/// Scans `Assets/` and `Packages/` (including `Editor/` folders) for Unity EDM4U
/// `*Dependencies.xml` files and local `m2repository` folders, aggregating all `<androidPackages>`
/// specs, exclusions, and Maven repositories.
#[allow(dead_code)]
pub fn scan_edm4u_dependencies(project_root: &Path) -> Result<EdmResolution> {
    let roots = vec![project_root.join("Assets"), project_root.join("Packages")];
    scan_edm4u_dependencies_in_roots(project_root, &roots)
}

/// Scans an explicit list of root directories (`Assets/`, `Packages/`, resolved UPM packages) for
/// EDM4U `*Dependencies.xml` files and local `m2repository` directories.
pub fn scan_edm4u_dependencies_in_roots(
    project_root: &Path,
    roots: &[PathBuf],
) -> Result<EdmResolution> {
    let mut resolution = EdmResolution::default();
    let mut xml_files = Vec::new();
    for dir in roots {
        if !dir.is_dir() {
            continue;
        }
        let mut iter = WalkDir::new(dir).into_iter();
        while let Some(Ok(entry)) = iter.next() {
            let p = entry.path();
            if entry.file_type().is_dir() {
                if let Some(name) = p.file_name().and_then(|n| n.to_str()) {
                    if name.eq_ignore_ascii_case("m2repository") {
                        resolution
                            .repositories
                            .insert(format!("file://{}", p.to_string_lossy().replace('\\', "/")));
                        iter.skip_current_dir();
                        continue;
                    }
                    if name.ends_with('~')
                        || name.eq_ignore_ascii_case("Tests")
                        || name.eq_ignore_ascii_case("Samples")
                    {
                        iter.skip_current_dir();
                        continue;
                    }
                }
                continue;
            }
            if !entry.file_type().is_file() {
                continue;
            }
            let Some(name) = entry.file_name().to_str() else {
                continue;
            };
            if name.to_ascii_lowercase().ends_with("dependencies.xml") {
                xml_files.push(p.to_path_buf());
            }
        }
    }
    xml_files.sort();
    xml_files.dedup();
    for path in xml_files {
        let Ok(xml) = fs::read_to_string(&path) else {
            continue;
        };
        if !xml.contains("<androidPackages") && !xml.contains("<androidPackage") {
            continue;
        }
        parse_edm4u_xml_into(&xml, project_root, &mut resolution)?;
        resolution.source_files.push(path);
    }
    Ok(resolution)
}

fn should_skip_plugin_scan_dir(path: &Path) -> bool {
    let Some(name) = path.file_name().and_then(|n| n.to_str()) else {
        return false;
    };
    name.eq_ignore_ascii_case("Editor")
        || name.eq_ignore_ascii_case("Tests")
        || name.eq_ignore_ascii_case("Samples")
        || name.eq_ignore_ascii_case("m2repository")
        || name.eq_ignore_ascii_case("UnityTemplatesBackup")
        || name.ends_with('~')
}

/// Checks whether a plugin file or `.androidlib` folder is enabled for Android according to its
/// Unity `.meta` file. Handles modern `PluginImporter` maps, sequence-form `platformData`, and
/// legacy Unity 2017 `serializedVersion: 2` repeated `data:` entries.
fn is_plugin_enabled_for_android(path: &Path, rel: &str) -> bool {
    let meta_path = PathBuf::from(format!("{}.meta", path.display()));
    let Ok(meta_text) = fs::read_to_string(&meta_path) else {
        // Without a `.meta`, Android-specific files under `Android/` or with `.aar`/`.androidlib`
        // default to enabled, whereas arbitrary `.so` files outside `Android/` do not.
        let lower_rel = rel.to_ascii_lowercase();
        let ext = path
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        return lower_rel.contains("/android/") || matches!(ext.as_str(), "aar" | "androidlib");
    };

    // Legacy Unity 2017 `PluginImporter` format uses repeated `data:` keys inside `platformData:`,
    // which YAML maps deduplicate. Check the Android block directly before falling back.
    if meta_text.contains("PluginImporter:") && meta_text.contains("\n    data:\n") {
        if let Some(enabled) = parse_legacy_plugin_platform_enabled(&meta_text, "Android") {
            return enabled;
        }
    }

    if let Some(plugin) = unbound_project::plugins::native_plugin(path, rel) {
        return plugin.compatible_with("Android");
    }
    true
}

/// Parses legacy Unity `PluginImporter` `platformData` with repeated `data:` blocks to check
/// whether `Android` is enabled (or `Any` is enabled and `Exclude Android` is not set).
fn parse_legacy_plugin_platform_enabled(meta_text: &str, platform: &str) -> Option<bool> {
    let (_, rest) = meta_text.split_once("platformData:")?;
    let mut any_enabled: Option<bool> = None;
    let mut exclude_platform = false;
    let mut platform_enabled: Option<bool> = None;

    for raw_block in rest.split("\n    data:\n").skip(1) {
        // Stop at the next top-level `PluginImporter:` sibling (indent <= 2 spaces).
        let mut block = String::new();
        for line in raw_block.lines() {
            let trimmed = line.trim();
            if !trimmed.is_empty() && !line.starts_with("    ") {
                break;
            }
            block.push_str(line);
            block.push('\n');
        }
        let is_any = block.contains("'': Any") || block.contains("Any:");
        let is_target = block.contains(&format!("{platform}: {platform}"))
            || block.contains(&format!("'': {platform}"));
        let enabled = block
            .lines()
            .find_map(|l| l.trim().strip_prefix("enabled:"))
            .and_then(|v| v.trim().parse::<i32>().ok())
            .map(|n| n != 0);
        if is_any {
            if enabled == Some(true) {
                any_enabled = Some(true);
            } else if any_enabled.is_none() {
                any_enabled = enabled;
            }
            if block.contains(&format!("Exclude {platform}: 1")) {
                exclude_platform = true;
            }
        }
        if is_target && enabled.is_some() {
            platform_enabled = enabled;
        }
    }

    if any_enabled == Some(true) {
        Some(!exclude_platform)
    } else {
        platform_enabled
    }
}

/// Parses a single EDM4U `*Dependencies.xml` document into `EdmResolution`.
pub fn parse_edm4u_xml_into(xml: &str, project_root: &Path, out: &mut EdmResolution) -> Result<()> {
    let clean = strip_xml_comments(xml);
    let blocks = extract_xml_elements(&clean, "androidPackages");
    let targets: Vec<&str> = if blocks.is_empty() {
        vec![clean.as_str()]
    } else {
        blocks.iter().map(String::as_str).collect()
    };

    for block in targets {
        // Parse top-level `<repositories>` inside `<androidPackages>` (excluding ones nested in `<androidPackage>`).
        let pkg_elements = extract_xml_elements(block, "androidPackage");
        let mut stripped_for_top_repos = block.to_string();
        for pkg_el in &pkg_elements {
            stripped_for_top_repos = stripped_for_top_repos.replacen(pkg_el, "", 1);
        }
        for repo in extract_repository_urls(&stripped_for_top_repos, project_root) {
            out.repositories.insert(repo);
        }

        for pkg_el in pkg_elements {
            let header = opening_tag_slice(&pkg_el);
            let Some(spec_raw) = extract_xml_attr(header, "spec") else {
                continue;
            };
            let version_attr = extract_xml_attr(header, "version");
            let Some((group, artifact, version)) =
                parse_maven_spec(&spec_raw, version_attr.as_deref())
            else {
                continue;
            };

            let mut pkg_repos = BTreeSet::new();
            for repo in extract_repository_urls(&pkg_el, project_root) {
                out.repositories.insert(repo.clone());
                pkg_repos.insert(repo);
            }

            let mut exclusions = BTreeSet::new();
            for ex_el in extract_xml_elements(&pkg_el, "exclude") {
                let ex_header = opening_tag_slice(&ex_el);
                let ex_group = extract_xml_attr(ex_header, "group")
                    .or_else(|| extract_first_tag_text(&ex_el, "group"));
                let ex_module = extract_xml_attr(ex_header, "module")
                    .or_else(|| extract_first_tag_text(&ex_el, "module"));
                if ex_group.is_some() || ex_module.is_some() {
                    exclusions.insert(EdmExclusion {
                        group: ex_group,
                        module: ex_module,
                    });
                }
            }

            let key = format!("{group}:{artifact}");
            match out.packages.get_mut(&key) {
                Some(existing) => {
                    if compare_version_strings(&version, &existing.version)
                        == std::cmp::Ordering::Greater
                    {
                        existing.version = version;
                    }
                    existing.exclusions.extend(exclusions);
                    existing.repositories.extend(pkg_repos);
                }
                None => {
                    out.packages.insert(
                        key,
                        EdmAndroidPackage {
                            group,
                            artifact,
                            version,
                            exclusions,
                            repositories: pkg_repos,
                        },
                    );
                }
            }
        }
    }
    Ok(())
}

fn parse_maven_spec(
    spec: &str,
    fallback_version: Option<&str>,
) -> Option<(String, String, String)> {
    let parts: Vec<&str> = spec.trim().split(':').collect();
    if parts.len() >= 3 {
        let group = parts[0].trim();
        let artifact = parts[1].trim();
        let version = parts[2].trim();
        if !group.is_empty() && !artifact.is_empty() && !version.is_empty() {
            return Some((
                group.to_string(),
                artifact.to_string(),
                normalize_edm_version(version),
            ));
        }
    } else if parts.len() == 2
        && let Some(ver) = fallback_version
    {
        let group = parts[0].trim();
        let artifact = parts[1].trim();
        if !group.is_empty() && !artifact.is_empty() && !ver.trim().is_empty() {
            return Some((
                group.to_string(),
                artifact.to_string(),
                normalize_edm_version(ver.trim()),
            ));
        }
    }
    None
}

fn normalize_edm_version(version: &str) -> String {
    // EDM4U uses `[1.2.3]` for exact pinned versions; Gradle supports it or plain `1.2.3`.
    let trimmed = version.trim();
    if trimmed.starts_with('[')
        && trimmed.ends_with(']')
        && !trimmed.contains(',')
        && trimmed.len() > 2
    {
        trimmed[1..trimmed.len() - 1].to_string()
    } else {
        trimmed.to_string()
    }
}

fn extract_repository_urls(xml: &str, project_root: &Path) -> Vec<String> {
    let mut repos = Vec::new();
    for el in extract_xml_elements(xml, "repository") {
        let raw = inner_xml_text(&el).trim().to_string();
        if raw.is_empty() {
            continue;
        }
        if raw.starts_with("http://") || raw.starts_with("https://") || raw.starts_with("file://") {
            repos.push(raw);
        } else {
            // Relative path such as `Assets/GeneratedLocalRepo/Firebase/m2repository`.
            let abs = project_root.join(&raw);
            let abs = fs::canonicalize(&abs).unwrap_or(abs);
            let url = format!("file://{}", abs.to_string_lossy().replace('\\', "/"));
            repos.push(url);
        }
    }
    repos
}

// =============================================================================
// `google-services.json` -> `res/values/googleservices.xml`
// =============================================================================

/// Finds `google-services.json` in a Unity project (`Assets/google-services.json`,
/// `Assets/StreamingAssets/google-services.json`, `Assets/Plugins/Android/google-services.json`,
/// or anywhere under `Assets/`).
pub fn find_google_services_json(project_root: &Path) -> Option<PathBuf> {
    for rel in [
        "Assets/google-services.json",
        "Assets/StreamingAssets/google-services.json",
        "Assets/Plugins/Android/google-services.json",
    ] {
        let p = project_root.join(rel);
        if p.is_file() {
            return Some(p);
        }
    }
    let assets = project_root.join("Assets");
    if assets.is_dir() {
        for entry in WalkDir::new(&assets).into_iter().filter_map(|e| e.ok()) {
            if entry.file_type().is_file()
                && entry
                    .file_name()
                    .to_str()
                    .is_some_and(|n| n.eq_ignore_ascii_case("google-services.json"))
            {
                return Some(entry.path().to_path_buf());
            }
        }
    }
    None
}

/// Parses a Firebase `google-services.json` file and emits Android `res/values/googleservices.xml`
/// string resources read by `FirebaseInitProvider` and Firebase SDKs at runtime.
pub fn generate_google_services_xml(json_path: &Path, package_name: &str) -> Result<String> {
    let text = fs::read_to_string(json_path)
        .with_context(|| format!("reading {}", json_path.display()))?;
    generate_google_services_xml_from_str(&text, package_name)
}

pub fn generate_google_services_xml_from_str(
    json_text: &str,
    package_name: &str,
) -> Result<String> {
    let root: serde_json::Value =
        serde_json::from_str(json_text).context("parsing google-services.json")?;
    let project_info = root.get("project_info").and_then(|v| v.as_object());
    let clients = root
        .get("client")
        .and_then(|v| v.as_array())
        .ok_or_else(|| anyhow!("google-services.json missing 'client' array"))?;

    let client = clients
        .iter()
        .find(|c| {
            c.pointer("/client_info/android_client_info/package_name")
                .and_then(|v| v.as_str())
                == Some(package_name)
        })
        .or_else(|| clients.first())
        .ok_or_else(|| anyhow!("google-services.json has empty 'client' array"))?;

    let mut entries: Vec<(&str, String)> = Vec::new();
    let mut push_if = |key: &'static str, val: Option<&str>| {
        if let Some(s) = val
            && !s.trim().is_empty()
        {
            entries.push((key, s.trim().to_string()));
        }
    };

    if let Some(pi) = project_info {
        push_if(
            "gcm_defaultSenderId",
            pi.get("project_number").and_then(|v| v.as_str()),
        );
        push_if(
            "firebase_database_url",
            pi.get("firebase_url").and_then(|v| v.as_str()),
        );
        push_if("project_id", pi.get("project_id").and_then(|v| v.as_str()));
        push_if(
            "google_storage_bucket",
            pi.get("storage_bucket").and_then(|v| v.as_str()),
        );
    }

    push_if(
        "google_app_id",
        client
            .pointer("/client_info/mobilesdk_app_id")
            .and_then(|v| v.as_str()),
    );

    if let Some(api_key) = client
        .pointer("/api_key/0/current_key")
        .and_then(|v| v.as_str())
    {
        push_if("google_api_key", Some(api_key));
        push_if("google_crash_reporting_api_key", Some(api_key));
    }

    // `default_web_client_id`: first `oauth_client` with `client_type == 3`.
    let web_client = client
        .get("oauth_client")
        .and_then(|v| v.as_array())
        .into_iter()
        .flatten()
        .chain(
            client
                .pointer("/services/appinvite_service/other_platform_oauth_client")
                .and_then(|v| v.as_array())
                .into_iter()
                .flatten(),
        )
        .find(|o| o.get("client_type").and_then(|v| v.as_i64()) == Some(3))
        .and_then(|o| o.get("client_id").and_then(|v| v.as_str()));
    push_if("default_web_client_id", web_client);

    push_if(
        "ga_trackingId",
        client
            .pointer("/services/analytics_service/analytics_property/tracking_id")
            .and_then(|v| v.as_str()),
    );

    let mut xml = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<resources>\n");
    for (name, val) in entries {
        xml.push_str(&format!(
            "    <string name=\"{name}\" translatable=\"false\">{}</string>\n",
            xml_escape(&val)
        ));
    }
    xml.push_str("</resources>\n");
    Ok(xml)
}

// =============================================================================
// Rich XML-Aware `AndroidManifest.xml` Merger
// =============================================================================

/// Android launcher window display and aspect-ratio manifest settings derived from `PlayerSettings`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AndroidDisplayManifestConfig {
    /// `PlayerSettings.Android.resizeableActivity` (`android:resizeableActivity` on launcher `<activity>`).
    pub resizeable_activity: bool,
    /// Explicit max aspect ratio to declare (`android:maxAspectRatio` and `android.max_aspect`):
    /// `Some(1.86)` for LegacyWideScreen (mode 0), `None` for NativeAspect (mode 1),
    /// `Some(android_max_aspect_ratio)` for Custom (mode 2, when finite and > 0).
    pub max_aspect_ratio: Option<f32>,
    /// Explicit min aspect ratio to declare (`android:minAspectRatio` on launcher `<activity>`):
    /// `Some(android_min_aspect_ratio)` for Custom (mode 2, when finite and > 1.0).
    pub min_aspect_ratio: Option<f32>,
    /// `PlayerSettings.Android.renderOutsideSafeArea` (`unity.render-outside-safearea` meta-data).
    pub render_outside_safe_area: bool,
}

impl Default for AndroidDisplayManifestConfig {
    fn default() -> Self {
        Self {
            resizeable_activity: true,
            max_aspect_ratio: None,
            min_aspect_ratio: None,
            render_outside_safe_area: true,
        }
    }
}

impl AndroidDisplayManifestConfig {
    /// Legacy Wide Screen aspect ratio cap (`androidSupportedAspectRatio == 0`).
    pub const LEGACY_MAX_ASPECT_RATIO: f32 = 1.86;

    /// Derives manifest display/aspect-ratio settings from `Settings` loaded via `Settings::read`
    /// (which populates Unity 6000.0 defaults; `Settings::default()` is zero-initialized).
    pub fn from_settings(settings: &unbound_project::Settings) -> Self {
        let (max_aspect_ratio, min_aspect_ratio) = match settings.android_supported_aspect_ratio {
            0 => (Some(Self::LEGACY_MAX_ASPECT_RATIO), None),
            2 => (
                (settings.android_max_aspect_ratio.is_finite()
                    && settings.android_max_aspect_ratio > 0.0)
                    .then_some(settings.android_max_aspect_ratio),
                (settings.android_min_aspect_ratio.is_finite()
                    && settings.android_min_aspect_ratio > 1.0)
                    .then_some(settings.android_min_aspect_ratio),
            ),
            _ => (None, None),
        };
        Self {
            resizeable_activity: settings.android_resizeable_activity,
            max_aspect_ratio,
            min_aspect_ratio,
            render_outside_safe_area: settings.android_render_outside_safe_area,
        }
    }
}

fn format_aspect_ratio(ratio: f32) -> String {
    let raw = format!("{ratio:.4}");
    let trimmed = raw.trim_end_matches('0');
    if let Some(whole) = trimmed.strip_suffix('.') {
        format!("{whole}.0")
    } else {
        trimmed.to_string()
    }
}

/// Options for generating the merged `AndroidManifest.xml`.
pub struct ManifestMergeOptions<'a> {
    pub package_name: &'a str,
    pub version_name: &'a str,
    pub version_code: i32,
    pub min_sdk: u32,
    pub target_sdk: u32,
    pub screen_orientation: &'a str,
    pub is_game: bool,
    pub display: AndroidDisplayManifestConfig,
    /// When `true`, emits `android:icon="@mipmap/ic_launcher"` on `<application>` (unless a
    /// plugin manifest already specifies `android:icon`).
    pub has_app_icon: bool,
    /// When `true` (Gradle / AGP 8 mode), omit `package="..."`, `versionCode`, `versionName`,
    /// `<uses-sdk>`, and keep `${applicationId}` placeholders for AGP expansion.
    pub for_gradle_agp8: bool,
    pub plugin_manifests: &'a [PathBuf],
}

/// Merges the base Unbound launcher manifest with any number of plugin / SDK `AndroidManifest.xml`
/// files, supporting multi-line `<provider>`, `<activity>`, `<service>`, `<receiver>`, `<queries>`,
/// `<meta-data>`, `<uses-permission>`, `<uses-feature>`, `<intent-filter>` deep links, and
/// `${applicationId}` placeholders.
pub fn generate_merged_manifest_xml(opts: &ManifestMergeOptions<'_>) -> Result<String> {
    let mut manifest_texts = Vec::new();
    for path in opts.plugin_manifests {
        if let Ok(text) = fs::read_to_string(path) {
            manifest_texts.push(text);
        }
    }
    merge_manifest_strings(opts, &manifest_texts)
}

pub fn merge_manifest_strings(
    opts: &ManifestMergeOptions<'_>,
    plugin_manifest_texts: &[String],
) -> Result<String> {
    let mut permissions: BTreeMap<String, String> = BTreeMap::new();
    permissions.insert(
        "android.permission.VIBRATE".into(),
        "<uses-permission android:name=\"android.permission.VIBRATE\" />".into(),
    );
    permissions.insert(
        "android.permission.ACCESS_NETWORK_STATE".into(),
        "<uses-permission android:name=\"android.permission.ACCESS_NETWORK_STATE\" />".into(),
    );
    let mut features: BTreeMap<String, String> = BTreeMap::new();
    let mut queries_blocks: Vec<String> = Vec::new();
    let mut meta_data: BTreeMap<String, String> = BTreeMap::new();
    let mut properties: BTreeMap<String, String> = BTreeMap::new();
    let mut providers: Vec<String> = Vec::new();
    let mut services: Vec<String> = Vec::new();
    let mut receivers: Vec<String> = Vec::new();
    let mut activities: Vec<String> = Vec::new();
    let mut custom_launcher_activity: Option<String> = None;
    let mut custom_app_icon: Option<String> = None;
    let mut app_extra_attrs: BTreeMap<String, String> = BTreeMap::new();
    let mut app_tools_list_attrs: BTreeMap<String, Vec<String>> = BTreeMap::new();
    let mut uses_tools_ns = false;

    for raw in plugin_manifest_texts {
        let clean = strip_xml_comments(raw.trim_start_matches('\u{feff}'));
        if clean.contains("tools:") {
            uses_tools_ns = true;
        }
        let prepared = if opts.for_gradle_agp8 {
            clean
        } else {
            clean
                .replace("${applicationId}", opts.package_name)
                .replace("${packageName}", opts.package_name)
        };

        for el in extract_xml_elements(&prepared, "uses-permission") {
            let key = extract_xml_attr(opening_tag_slice(&el), "android:name")
                .unwrap_or_else(|| el.clone());
            permissions.insert(key, el);
        }
        for el in extract_xml_elements(&prepared, "uses-permission-sdk-23") {
            let key = extract_xml_attr(opening_tag_slice(&el), "android:name")
                .unwrap_or_else(|| el.clone());
            permissions.insert(format!("sdk23:{key}"), el);
        }
        for el in extract_xml_elements(&prepared, "uses-feature") {
            let hdr = opening_tag_slice(&el);
            let key = extract_xml_attr(hdr, "android:name")
                .or_else(|| extract_xml_attr(hdr, "android:glEsVersion"))
                .unwrap_or_else(|| el.clone());
            features.insert(key, el);
        }
        for el in extract_xml_elements(&prepared, "queries") {
            queries_blocks.push(el);
        }

        // Extract `<application>` children so nested `<meta-data>` inside `<activity>`/`<provider>`/`<service>`
        // stays attached to its parent element rather than being duplicated at `<application>` level.
        for app_block in extract_xml_elements(&prepared, "application") {
            let app_header = opening_tag_slice(&app_block);
            if custom_app_icon.is_none()
                && let Some(icon) = extract_xml_attr(app_header, "android:icon")
                && !icon.trim().is_empty()
                // Unity's template manifests declare `@drawable/app_icon` or `@mipmap/app_icon`
                // expecting the player builder to generate icons from ProjectSettings.asset;
                // let our staged `@mipmap/ic_launcher` supply it cleanly without dangling refs.
                && !matches!(icon.trim(), "@drawable/app_icon" | "@mipmap/app_icon")
            {
                custom_app_icon = Some(icon);
            }
            for (attr_name, attr_val) in extract_xml_attrs(app_header) {
                let val_trimmed = attr_val.trim();
                if val_trimmed.is_empty() || attr_name.starts_with("xmlns:") {
                    continue;
                }
                if matches!(
                    attr_name.as_str(),
                    "android:label"
                        | "android:icon"
                        | "android:hasCode"
                        | "android:extractNativeLibs"
                        | "android:appCategory"
                        | "android:debuggable"
                ) {
                    continue;
                }
                if attr_name == "android:roundIcon"
                    && matches!(
                        val_trimmed,
                        "@drawable/app_icon_round" | "@mipmap/app_icon_round"
                    )
                {
                    continue;
                }
                if attr_name.starts_with("tools:") {
                    if !opts.for_gradle_agp8 {
                        continue;
                    }
                    uses_tools_ns = true;
                    if matches!(
                        attr_name.as_str(),
                        "tools:replace" | "tools:remove" | "tools:ignore"
                    ) {
                        let items = app_tools_list_attrs.entry(attr_name).or_default();
                        for part in val_trimmed
                            .split(',')
                            .map(str::trim)
                            .filter(|s| !s.is_empty())
                        {
                            if !items.iter().any(|existing| existing == part) {
                                items.push(part.to_string());
                            }
                        }
                    } else {
                        app_extra_attrs.insert(attr_name, val_trimmed.to_string());
                    }
                    continue;
                }
                app_extra_attrs.insert(attr_name, val_trimmed.to_string());
            }
            let app_inner = strip_outer_tag(&app_block);
            for child in extract_direct_child_elements(&app_inner) {
                match child.tag.as_str() {
                    "meta-data" => {
                        let key = extract_xml_attr(opening_tag_slice(&child.raw), "android:name")
                            .unwrap_or_else(|| child.raw.clone());
                        meta_data.insert(key, child.raw);
                    }
                    "property" => {
                        let key = extract_xml_attr(opening_tag_slice(&child.raw), "android:name")
                            .unwrap_or_else(|| child.raw.clone());
                        properties.insert(key, child.raw);
                    }
                    "provider" => providers.push(child.raw),
                    "service" => services.push(child.raw),
                    "receiver" => receivers.push(child.raw),
                    "activity" | "activity-alias" => {
                        let is_launcher = child.raw.contains("android.intent.action.MAIN")
                            && child.raw.contains("android.intent.category.LAUNCHER");
                        if is_launcher {
                            custom_launcher_activity = Some(ensure_lib_name_meta(
                                &child.raw,
                                opts.screen_orientation,
                                opts.display,
                                opts.target_sdk,
                            ));
                        } else {
                            activities.push(child.raw);
                        }
                    }
                    _ => {}
                }
            }
        }
    }

    let tools_ns = if uses_tools_ns {
        "\n    xmlns:tools=\"http://schemas.android.com/tools\""
    } else {
        ""
    };
    let manifest_attrs = if opts.for_gradle_agp8 {
        String::new()
    } else {
        format!(
            "\n    package=\"{}\"\n    android:versionCode=\"{}\"\n    android:versionName=\"{}\"",
            xml_escape(opts.package_name),
            opts.version_code,
            xml_escape(opts.version_name),
        )
    };
    let uses_sdk_xml = if opts.for_gradle_agp8 {
        String::new()
    } else {
        format!(
            "    <uses-sdk\n        android:minSdkVersion=\"{}\"\n        android:targetSdkVersion=\"{}\" />\n",
            opts.min_sdk, opts.target_sdk
        )
    };

    let mut top_extra = String::new();
    for perm in permissions.values() {
        top_extra.push_str(&indent_xml(perm, "    "));
        top_extra.push('\n');
    }
    for feat in features.values() {
        if !feat.contains("0x00030000") {
            top_extra.push_str(&indent_xml(feat, "    "));
            top_extra.push('\n');
        }
    }
    for q in &queries_blocks {
        top_extra.push_str(&indent_xml(q, "    "));
        top_extra.push('\n');
    }

    meta_data
        .entry("unity.render-outside-safearea".to_string())
        .or_insert_with(|| {
            format!(
                "<meta-data android:name=\"unity.render-outside-safearea\" android:value=\"{}\" />",
                if opts.display.render_outside_safe_area {
                    "true"
                } else {
                    "false"
                }
            )
        });
    if let Some(max_ratio) = opts.display.max_aspect_ratio {
        let ratio_str = format_aspect_ratio(max_ratio);
        meta_data
            .entry("android.max_aspect".to_string())
            .or_insert_with(|| {
                format!(
                    "<meta-data android:name=\"android.max_aspect\" android:value=\"{ratio_str}\" />"
                )
            });
    }

    let launcher_activity = custom_launcher_activity.unwrap_or_else(|| {
        let mut aspect_attrs = String::new();
        if let Some(max_ratio) = opts.display.max_aspect_ratio {
            aspect_attrs.push_str(&format!(
                "\n    android:maxAspectRatio=\"{}\"",
                format_aspect_ratio(max_ratio)
            ));
        }
        if opts.target_sdk >= 29
            && let Some(min_ratio) = opts.display.min_aspect_ratio
        {
            aspect_attrs.push_str(&format!(
                "\n    android:minAspectRatio=\"{}\"",
                format_aspect_ratio(min_ratio)
            ));
        }
        format!(
            r#"<activity
    android:name="com.unity3d.player.UnityPlayerActivity"
    android:exported="true"
    android:launchMode="singleTask"
    android:screenOrientation="{orientation}"
    android:resizeableActivity="{resizeable}"{aspect_attrs}
    android:configChanges="mcc|mnc|locale|touchscreen|keyboard|keyboardHidden|navigation|orientation|screenLayout|uiMode|screenSize|smallestScreenSize|fontScale|layoutDirection|density">
    <meta-data android:name="android.app.lib_name" android:value="unbound" />
    <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
    </intent-filter>
</activity>"#,
            orientation = opts.screen_orientation,
            resizeable = if opts.display.resizeable_activity {
                "true"
            } else {
                "false"
            },
            aspect_attrs = aspect_attrs,
        )
    });

    let mut app_children = String::new();
    app_children.push_str(&indent_xml(&launcher_activity, "        "));
    app_children.push('\n');
    for act in &activities {
        app_children.push_str(&indent_xml(act, "        "));
        app_children.push('\n');
    }
    for md in meta_data.values() {
        app_children.push_str(&indent_xml(md, "        "));
        app_children.push('\n');
    }
    for prop in properties.values() {
        app_children.push_str(&indent_xml(prop, "        "));
        app_children.push('\n');
    }
    for prov in &providers {
        app_children.push_str(&indent_xml(prov, "        "));
        app_children.push('\n');
    }
    for svc in &services {
        app_children.push_str(&indent_xml(svc, "        "));
        app_children.push('\n');
    }
    for rcv in &receivers {
        app_children.push_str(&indent_xml(rcv, "        "));
        app_children.push('\n');
    }

    let app_category = if opts.is_game {
        " android:appCategory=\"game\""
    } else {
        ""
    };
    let app_icon = if let Some(ref icon) = custom_app_icon {
        format!("\n        android:icon=\"{}\"", xml_escape(icon))
    } else if opts.has_app_icon {
        "\n        android:icon=\"@mipmap/ic_launcher\"".to_string()
    } else {
        String::new()
    };
    let mut app_extra_attr_xml = String::new();
    for (k, v) in &app_extra_attrs {
        app_extra_attr_xml.push_str(&format!("\n        {k}=\"{}\"", xml_escape(v)));
    }
    for (k, items) in &app_tools_list_attrs {
        if !items.is_empty() {
            app_extra_attr_xml.push_str(&format!(
                "\n        {k}=\"{}\"",
                xml_escape(&items.join(","))
            ));
        }
    }

    Ok(format!(
        r#"<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android"{tools_ns}{manifest_attrs}>

{uses_sdk_xml}    <uses-feature android:glEsVersion="0x00030000" android:required="true" />
{top_extra}
    <application
        android:label="@string/app_name"{app_icon}
        android:hasCode="true"
        android:extractNativeLibs="true"{app_category}{app_extra_attr_xml}>
{app_children}    </application>
</manifest>
"#
    ))
}

fn ensure_lib_name_meta(
    activity_xml: &str,
    screen_orientation: &str,
    display: AndroidDisplayManifestConfig,
    target_sdk: u32,
) -> String {
    let mut out = activity_xml.to_string();
    // Android 12+ (`targetSdk >= 31`) requires explicit `android:exported="true"` on activities
    // with intent-filters (such as the launcher activity), and we apply PlayerSettings screen
    // orientation, resizeableActivity, and aspect-ratio bounds when the project manifest's
    // launcher activity does not override them.
    if let Some(tag_end) = out.find('>') {
        let header = out[..tag_end].to_string();
        let is_activity_alias = header.trim_start().starts_with("<activity-alias");
        let mut extra_attrs = String::new();
        if extract_xml_attr(&header, "android:exported").is_none() {
            extra_attrs.push_str(" android:exported=\"true\"");
        }
        if !is_activity_alias {
            if extract_xml_attr(&header, "android:resizeableActivity").is_none() {
                extra_attrs.push_str(if display.resizeable_activity {
                    " android:resizeableActivity=\"true\""
                } else {
                    " android:resizeableActivity=\"false\""
                });
            }
            if let Some(max_ratio) = display.max_aspect_ratio
                && extract_xml_attr(&header, "android:maxAspectRatio").is_none()
            {
                extra_attrs.push_str(&format!(
                    " android:maxAspectRatio=\"{}\"",
                    format_aspect_ratio(max_ratio)
                ));
            }
            if target_sdk >= 29
                && let Some(min_ratio) = display.min_aspect_ratio
                && extract_xml_attr(&header, "android:minAspectRatio").is_none()
            {
                extra_attrs.push_str(&format!(
                    " android:minAspectRatio=\"{}\"",
                    format_aspect_ratio(min_ratio)
                ));
            }
        }
        if !screen_orientation.is_empty() {
            let attr_match = header
                .find("android:screenOrientation=\"")
                .map(|pos| (pos + "android:screenOrientation=\"".len(), '"'))
                .or_else(|| {
                    header
                        .find("android:screenOrientation='")
                        .map(|pos| (pos + "android:screenOrientation='".len(), '\''))
                });
            if let Some((val_start, quote)) = attr_match {
                if let Some(rel_end) = header[val_start..].find(quote) {
                    let existing = &header[val_start..val_start + rel_end];
                    // Unity's Android manifest merge replaces default `fullSensor` / `unspecified`
                    // on the launcher activity with the PlayerSettings orientation (e.g.
                    // `sensorLandscape` when only landscape autorotation is enabled).
                    if (existing == "fullSensor" || existing == "unspecified")
                        && existing != screen_orientation
                    {
                        out.replace_range(
                            val_start..val_start + rel_end,
                            &xml_escape(screen_orientation),
                        );
                    }
                }
            } else if !header.contains("android:screenOrientation=") {
                extra_attrs.push_str(&format!(
                    " android:screenOrientation=\"{}\"",
                    xml_escape(screen_orientation)
                ));
            }
        }
        if !extra_attrs.is_empty()
            && let Some(new_tag_end) = out.find('>')
        {
            out.insert_str(new_tag_end, &extra_attrs);
        }
    }
    if out.contains("android.app.lib_name") {
        return out;
    }
    if let Some(pos) = out.rfind("</activity>") {
        let mut with_meta = String::with_capacity(out.len() + 80);
        with_meta.push_str(&out[..pos]);
        with_meta.push_str(
            "    <meta-data android:name=\"android.app.lib_name\" android:value=\"unbound\" />\n",
        );
        with_meta.push_str(&out[pos..]);
        with_meta
    } else {
        out
    }
}

/// Extracts the `package="..."` attribute from a `<manifest ...>` element.
pub fn extract_manifest_package(xml: &str) -> Option<String> {
    let clean = strip_xml_comments(xml);
    let idx = clean.find("<manifest")?;
    let slice = &clean[idx..];
    let end = slice.find('>')?;
    extract_xml_attr(&slice[..=end], "package")
}

/// Strips the `package="..."` attribute from a `<manifest ...>` tag for AGP 8 compatibility.
pub fn strip_manifest_package_attr(xml: &str) -> String {
    let Some(m_start) = xml.find("<manifest") else {
        return xml.to_string();
    };
    let Some(rel_end) = xml[m_start..].find('>') else {
        return xml.to_string();
    };
    let tag_end = m_start + rel_end;
    let header = &xml[m_start..tag_end];
    let cleaned_header = remove_xml_attr(header, "package");
    let mut out = String::with_capacity(xml.len());
    out.push_str(&xml[..m_start]);
    out.push_str(&cleaned_header);
    out.push_str(&xml[tag_end..]);
    out
}

fn remove_xml_attr(tag_header: &str, attr_name: &str) -> String {
    let bytes = tag_header.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        // Look for whitespace followed by `attr_name` followed by `=`
        if bytes[i].is_ascii_whitespace() {
            let ws_start = i;
            while i < bytes.len() && bytes[i].is_ascii_whitespace() {
                i += 1;
            }
            if tag_header[i..].starts_with(attr_name) {
                let after_name = i + attr_name.len();
                let mut j = after_name;
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
                if j < bytes.len() && bytes[j] == b'=' {
                    j += 1;
                    while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                        j += 1;
                    }
                    if j < bytes.len() && (bytes[j] == b'"' || bytes[j] == b'\'') {
                        let quote = bytes[j];
                        j += 1;
                        while j < bytes.len() && bytes[j] != quote {
                            j += 1;
                        }
                        if j < bytes.len() {
                            j += 1;
                        }
                        let mut res = String::with_capacity(tag_header.len());
                        res.push_str(&tag_header[..ws_start]);
                        res.push_str(&tag_header[j..]);
                        return res;
                    }
                }
            }
        } else {
            i += 1;
        }
    }
    tag_header.to_string()
}

// =============================================================================
// Full `com.unity3d.player` + `com.unbound.android` Java Compatibility Layer
// =============================================================================

/// Writes the complete `com.unity3d.player.*` and `com.unbound.android.UnboundProxyHandler`
/// Java compatibility sources into `java_root`.
pub fn write_full_java_compat_layer(java_root: &Path) -> Result<()> {
    let unity_pkg = java_root.join("com/unity3d/player");
    let unbound_pkg = java_root.join("com/unbound/android");
    fs::create_dir_all(&unity_pkg)?;
    fs::create_dir_all(&unbound_pkg)?;

    fs::write(
        unity_pkg.join("IUnityPlayerLifecycleEvents.java"),
        IUNITY_PLAYER_LIFECYCLE_EVENTS_JAVA,
    )?;
    fs::write(
        unity_pkg.join("IPermissionRequestCallbacks.java"),
        IPERMISSION_REQUEST_CALLBACKS_JAVA,
    )?;
    fs::write(unity_pkg.join("UnityPlayer.java"), UNITY_PLAYER_JAVA)?;
    fs::write(
        unity_pkg.join("UnityPlayerActivity.java"),
        UNITY_PLAYER_ACTIVITY_JAVA,
    )?;
    fs::write(
        unbound_pkg.join("UnboundProxyHandler.java"),
        UNBOUND_PROXY_HANDLER_JAVA,
    )?;
    Ok(())
}

/// Copies a `.java` or `.kt` source file into `java_root/<package-path>/<file_name>` by inspecting
/// its `package ...;` declaration so Gradle and `javac` always see a valid package layout.
pub fn copy_jvm_source_with_package_layout(src: &Path, java_root: &Path) -> Result<PathBuf> {
    let file_name = src
        .file_name()
        .ok_or_else(|| anyhow!("invalid JVM source path {}", src.display()))?;
    let pkg_rel = fs::read_to_string(src)
        .ok()
        .and_then(|text| extract_jvm_package(&text))
        .map(|pkg| pkg.replace('.', "/"));
    let dest_dir = match pkg_rel {
        Some(rel) => java_root.join(rel),
        None => java_root.to_path_buf(),
    };
    fs::create_dir_all(&dest_dir)?;
    let dest = dest_dir.join(file_name);
    fs::copy(src, &dest)?;
    Ok(dest)
}

fn extract_jvm_package(source: &str) -> Option<String> {
    for line in source.lines() {
        let trimmed = line.trim();
        if trimmed.starts_with("//") || trimmed.starts_with("/*") || trimmed.starts_with('*') {
            continue;
        }
        if let Some(rest) = trimmed.strip_prefix("package ") {
            let pkg = rest.trim().trim_end_matches(';').trim();
            if !pkg.is_empty()
                && pkg
                    .chars()
                    .all(|c| c.is_ascii_alphanumeric() || c == '.' || c == '_')
            {
                return Some(pkg.to_string());
            }
        }
    }
    None
}

const IUNITY_PLAYER_LIFECYCLE_EVENTS_JAVA: &str =
    include_str!("../templates/android/IUnityPlayerLifecycleEvents.java");

const IPERMISSION_REQUEST_CALLBACKS_JAVA: &str =
    include_str!("../templates/android/IPermissionRequestCallbacks.java");

const UNITY_PLAYER_JAVA: &str = include_str!("../templates/android/UnityPlayer.java");

const UNITY_PLAYER_ACTIVITY_JAVA: &str =
    include_str!("../templates/android/UnityPlayerActivity.java");

const UNBOUND_PROXY_HANDLER_JAVA: &str =
    include_str!("../templates/android/UnboundProxyHandler.java");

// =============================================================================
// Shared Mobile App Icon Resolution & PNG Resizing (Android Mipmaps + iOS Icons)
// =============================================================================

/// Android launcher icon mipmap density buckets `(folder_name, pixel_size)`.
pub const ANDROID_MIPMAP_SIZES: &[(&str, u32)] = &[
    ("mipmap-mdpi", 48),
    ("mipmap-hdpi", 72),
    ("mipmap-xhdpi", 96),
    ("mipmap-xxhdpi", 144),
    ("mipmap-xxxhdpi", 192),
];

/// Resolves a Unity asset GUID to its file path under `<project_root>/Assets/` via `.meta` files.
pub(crate) fn resolve_icon_path_by_guid(project_root: &Path, guid: &str) -> Option<PathBuf> {
    let target = guid.trim();
    if target.len() != 32 || !target.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    let assets_dir = project_root.join("Assets");
    if !assets_dir.is_dir() {
        return None;
    }
    for entry in WalkDir::new(&assets_dir).into_iter().filter_map(|e| e.ok()) {
        if !entry.file_type().is_file() {
            continue;
        }
        let path = entry.path();
        if !path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("meta"))
        {
            continue;
        }
        let Ok(meta_text) = fs::read_to_string(path) else {
            continue;
        };
        let has_guid = meta_text.lines().any(|l| {
            l.trim()
                .strip_prefix("guid:")
                .is_some_and(|g| g.trim().eq_ignore_ascii_case(target))
        });
        if has_guid {
            let asset_path = path.with_extension("");
            if asset_path.is_file() {
                return Some(asset_path);
            }
        }
    }
    None
}

/// Decodes a Unity icon texture (PNG/JPEG/TGA/BMP/GIF), resizes it to `size x size` with a
/// Lanczos3 filter, and writes a PNG to `dst`. When `opaque_rgb` is `true` (iOS App Store icons),
/// alpha is composited onto opaque black and encoded as 24-bit RGB without an alpha channel.
pub(crate) fn resize_icon_to_png(
    src: &Path,
    dst: &Path,
    size: u32,
    opaque_rgb: bool,
) -> Result<()> {
    let img =
        image::open(src).with_context(|| format!("decoding app icon image {}", src.display()))?;
    let resized = img.resize_exact(
        size.max(1),
        size.max(1),
        image::imageops::FilterType::Lanczos3,
    );
    if let Some(parent) = dst.parent() {
        fs::create_dir_all(parent)?;
    }
    if opaque_rgb {
        let rgba = resized.to_rgba8();
        let (w, h) = rgba.dimensions();
        let mut rgb = image::RgbImage::new(w, h);
        for (x, y, px) in rgba.enumerate_pixels() {
            let [r, g, b, a] = px.0;
            let af = u16::from(a);
            rgb.put_pixel(
                x,
                y,
                image::Rgb([
                    ((u16::from(r) * af + 127) / 255) as u8,
                    ((u16::from(g) * af + 127) / 255) as u8,
                    ((u16::from(b) * af + 127) / 255) as u8,
                ]),
            );
        }
        rgb.save_with_format(dst, image::ImageFormat::Png)
            .with_context(|| format!("writing opaque PNG icon {}", dst.display()))?;
    } else {
        resized
            .to_rgba8()
            .save_with_format(dst, image::ImageFormat::Png)
            .with_context(|| format!("writing PNG icon {}", dst.display()))?;
    }
    Ok(())
}

/// Generates Android `res/mipmap-{mdpi..xxxhdpi}/ic_launcher.png` from the project's configured
/// `ProjectSettings.asset` icon texture. Returns `Ok(true)` if icons were written, `Ok(false)`
/// when no icon is configured or resolvable.
pub(crate) fn stage_android_app_icons(project: &Project, res_stage: &Path) -> Result<bool> {
    let Some(guid) = project.settings.icon_guid_for("Android") else {
        return Ok(false);
    };
    let Some(src) = resolve_icon_path_by_guid(&project.root, guid) else {
        return Ok(false);
    };
    stage_android_app_icons_from_file(&src, res_stage)?;
    Ok(true)
}

/// Resizes `src` into all five standard Android `mipmap-*/ic_launcher.png` densities under `res_stage`.
pub(crate) fn stage_android_app_icons_from_file(src: &Path, res_stage: &Path) -> Result<()> {
    for &(bucket, px) in ANDROID_MIPMAP_SIZES {
        let dst = res_stage.join(bucket).join("ic_launcher.png");
        resize_icon_to_png(src, &dst, px, false)?;
    }
    Ok(())
}

// =============================================================================
// Full Gradle Project Generation & Invocation (`.apk` + `.aab`)
// =============================================================================

pub struct GradleProjectConfig<'a> {
    pub out_dir: &'a Path,
    pub package_name: &'a str,
    pub product_name: &'a str,
    pub version_name: &'a str,
    pub version_code: i32,
    pub unity_version: &'a str,
    pub min_sdk: u32,
    pub target_sdk: u32,
    pub screen_orientation: &'a str,
    pub is_game: bool,
    pub display: AndroidDisplayManifestConfig,
    pub has_app_icon: bool,
    pub abis: &'a [AndroidAbi],
    pub toolchain: &'a AndroidToolchain,
    pub res_stage: &'a Path,
    pub java_stage: &'a Path,
    pub lib_stage: &'a Path,
    pub assets_stage: &'a Path,
    pub plugins: &'a AndroidSdkPlugins,
    pub signing: Option<GradleSigningConfig<'a>>,
}

pub struct GradleSigningConfig<'a> {
    pub keystore: &'a Path,
    pub keystore_pass: &'a str,
    pub key_alias: &'a str,
    pub key_pass: &'a str,
}

/// Generates a complete, standard Android Gradle project (root + `:app` + `:<androidlib>`
/// subprojects + EDM4U repos & deps + `google-services.json` + signing config).
pub fn generate_gradle_project(cfg: &GradleProjectConfig<'_>) -> Result<()> {
    let out_dir = cfg.out_dir;
    if out_dir.exists() {
        fs::remove_dir_all(out_dir)?;
    }
    let app_dir = out_dir.join("app");
    let app_main = app_dir.join("src/main");
    fs::create_dir_all(&app_main)?;

    // 1. `local.properties`
    let sdk_escaped = cfg
        .toolchain
        .sdk_root
        .to_string_lossy()
        .replace('\\', "\\\\");
    fs::write(
        out_dir.join("local.properties"),
        format!("sdk.dir={sdk_escaped}\n"),
    )?;

    // 2. `gradle.properties`
    if let Some(props) = &cfg.plugins.gradle_template_properties {
        let content = fs::read_to_string(props)?;
        let content = sanitize_gradle_properties(&substitute_unity_template_tokens(&content, cfg));
        fs::write(out_dir.join("gradle.properties"), content)?;
    } else {
        fs::write(
            out_dir.join("gradle.properties"),
            "android.useAndroidX=true\nandroid.enableJetifier=true\norg.gradle.jvmargs=-Xmx4096m\n",
        )?;
    }

    // Parse optional `mainTemplate.gradle` and `launcherTemplate.gradle` once so `:unbound_compat`,
    // `.androidlib` subprojects, and `:app` share the exact same extracted metadata without redundant I/O.
    let main_template_content = cfg
        .plugins
        .main_template_gradle
        .as_ref()
        .map(fs::read_to_string)
        .transpose()?;
    let launcher_template_content = cfg
        .plugins
        .launcher_template_gradle
        .as_ref()
        .map(fs::read_to_string)
        .transpose()?;
    let compile_sdk = [
        main_template_content.as_deref(),
        launcher_template_content.as_deref(),
    ]
    .into_iter()
    .flatten()
    .filter_map(extract_template_compile_sdk)
    .max()
    .map_or(cfg.target_sdk, |sdk| sdk.max(cfg.target_sdk));
    let main_template_extra_deps = main_template_content
        .as_deref()
        .map(extract_main_template_extra_dependencies)
        .unwrap_or_default();

    // 3. Generate `:unbound_compat` library subproject (`com.unity3d.player.*` + `com.unbound.android.*`)
    //    so both `:app` and Unity `.androidlib` subprojects (e.g. `mobilenotifications.androidlib`)
    //    can compile against `com.unity3d.player.UnityPlayer` without duplicating classes.
    emit_unbound_compat_subproject(out_dir, cfg, compile_sdk, &main_template_extra_deps)?;

    // 4. Generate `.androidlib` library subprojects
    let mut subproject_names = Vec::new();
    for lib in &cfg.plugins.androidlibs {
        emit_androidlib_subproject(out_dir, lib, cfg, compile_sdk)?;
        subproject_names.push(lib.module_name.clone());
    }

    // 4. `settings.gradle` (staging any Unity EDM4U `.srcaar` local Maven repos as real `.aar` repos)
    let agp_version = detect_agp_version();
    let kotlin_version = detect_kotlin_plugin_version();
    let staged_repos = stage_local_maven_repositories(out_dir, &cfg.plugins.edm.repositories)?;
    let settings_gradle = generate_settings_gradle(cfg, &subproject_names, &staged_repos)?;
    fs::write(out_dir.join("settings.gradle"), settings_gradle)?;

    // 5. Stage standalone `.jar` and raw `.aar` files into `app/libs/` before generating
    //    `app/build.gradle` so every staged `.aar` is wired as a named `flatDir` module dependency
    //    (`implementation(name: '...', ext: 'aar')`), matching Unity's `mainTemplate.gradle`.
    let mut staged_aar_stems: Vec<String> = Vec::new();
    if !cfg.plugins.direct_jars.is_empty() || !cfg.plugins.aars.is_empty() {
        let libs_out = app_dir.join("libs");
        fs::create_dir_all(&libs_out)?;
        let mut used_names: BTreeSet<String> = BTreeSet::new();
        for (idx, src) in cfg
            .plugins
            .direct_jars
            .iter()
            .chain(cfg.plugins.aars.iter())
            .enumerate()
        {
            if let Some(name) = src.file_name().and_then(|n| n.to_str()) {
                let target_name = if used_names.insert(name.to_string()) {
                    name.to_string()
                } else {
                    format!("{idx}_{name}")
                };
                fs::copy(src, libs_out.join(&target_name))?;
                if Path::new(&target_name)
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| e.eq_ignore_ascii_case("aar"))
                    && let Some(stem) = Path::new(&target_name).file_stem().and_then(|s| s.to_str())
                {
                    staged_aar_stems.push(stem.to_string());
                }
            }
        }
        staged_aar_stems.sort();
    }

    // 6. Root `build.gradle`
    let root_gradle = generate_root_build_gradle(cfg, &agp_version, &kotlin_version)?;
    fs::write(out_dir.join("build.gradle"), root_gradle)?;

    // 7. `:app` `build.gradle`
    let app_gradle = generate_app_build_gradle(
        cfg,
        compile_sdk,
        &subproject_names,
        &staged_aar_stems,
        main_template_content.as_deref(),
        &main_template_extra_deps,
    )?;
    fs::write(app_dir.join("build.gradle"), app_gradle)?;

    // 7. Optional `proguard-user.txt`
    if let Some(pg) = &cfg.plugins.proguard_user {
        fs::copy(pg, app_dir.join("proguard-user.txt"))?;
    }

    // 8. Merged `AndroidManifest.xml` (AGP 8 format: no `package="..."`, keep `${applicationId}`).
    let merged_manifest = generate_merged_manifest_xml(&ManifestMergeOptions {
        package_name: cfg.package_name,
        version_name: cfg.version_name,
        version_code: cfg.version_code,
        min_sdk: cfg.min_sdk,
        target_sdk: cfg.target_sdk,
        screen_orientation: cfg.screen_orientation,
        is_game: cfg.is_game,
        display: cfg.display,
        has_app_icon: cfg.has_app_icon,
        for_gradle_agp8: true,
        plugin_manifests: &cfg.plugins.project_manifests,
    })?;
    fs::write(app_main.join("AndroidManifest.xml"), merged_manifest)?;

    // 9. Resources (`res/values/strings.xml`, `res/values/googleservices.xml`, project `res/`)
    copy_dir_recursive(cfg.res_stage, &app_main.join("res"))?;
    for proj_res in &cfg.plugins.project_res_dirs {
        copy_dir_recursive(proj_res, &app_main.join("res"))?;
    }
    if let Some(gs_json) = &cfg.plugins.google_services_json {
        fs::copy(gs_json, app_dir.join("google-services.json"))?;
        let user_applies_gms = cfg
            .plugins
            .main_template_gradle
            .as_ref()
            .and_then(|p| fs::read_to_string(p).ok())
            .is_some_and(|t| t.contains("com.google.gms.google-services"));
        if !user_applies_gms {
            let gs_xml = generate_google_services_xml(gs_json, cfg.package_name)?;
            let values_dir = app_main.join("res/values");
            fs::create_dir_all(&values_dir)?;
            fs::write(values_dir.join("googleservices.xml"), gs_xml)?;
        }
    }

    // 10. Project Java / Kotlin sources (`com.unity3d.player.*` & `UnboundProxyHandler` live in `:unbound_compat`).
    copy_dir_recursive_excluding(
        cfg.java_stage,
        &app_main.join("java"),
        &[
            "com/unity3d/player/UnityPlayer.java",
            "com/unity3d/player/UnityPlayerActivity.java",
            "com/unity3d/player/IUnityPlayerLifecycleEvents.java",
            "com/unity3d/player/IPermissionRequestCallbacks.java",
            "com/unbound/android/UnboundProxyHandler.java",
        ],
    )?;
    for kt in &cfg.plugins.kotlin_sources {
        copy_jvm_source_with_package_layout(kt, &app_main.join("java"))?;
    }

    // 11. Native `.so` libraries (`jniLibs/<abi>/*.so`) and APK `assets/`
    copy_dir_recursive(cfg.lib_stage, &app_main.join("jniLibs"))?;
    copy_dir_recursive(cfg.assets_stage, &app_main.join("assets"))?;
    for proj_assets in &cfg.plugins.project_asset_dirs {
        copy_dir_recursive(proj_assets, &app_main.join("assets"))?;
    }

    Ok(())
}

/// Default Unity Android theme styles (`BaseUnityTheme`, `UnityThemeSelector`,
/// `UnityThemeSelector.Translucent`). Emitted into the `unbound_compat` library module so custom
/// `AndroidManifest.xml` files referencing `@style/UnityThemeSelector` link cleanly under AAPT2,
/// while project-supplied, `.androidlib`, and AAR styles take precedence via AGP resource merging.
const UNITY_DEFAULT_ANDROID_STYLES: &[(&str, &str)] = &[
    (
        "BaseUnityTheme",
        "    <style name=\"BaseUnityTheme\" parent=\"android:Theme.NoTitleBar.Fullscreen\" />",
    ),
    (
        "UnityThemeSelector",
        "    <style name=\"UnityThemeSelector\" parent=\"BaseUnityTheme\" />",
    ),
    (
        "UnityThemeSelector.Translucent",
        "    <style name=\"UnityThemeSelector.Translucent\" parent=\"UnityThemeSelector\">\n        <item name=\"android:windowIsTranslucent\">true</item>\n        <item name=\"android:windowBackground\">@android:color/transparent</item>\n    </style>",
    ),
];

/// Formats the full default Unity Android `res/values/styles.xml`.
pub fn default_unity_android_styles_xml() -> String {
    render_unity_android_styles_xml(UNITY_DEFAULT_ANDROID_STYLES)
}

fn render_unity_android_styles_xml(styles: &[(&str, &str)]) -> String {
    let mut out = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<resources>\n");
    for &(_, body) in styles {
        out.push_str(body);
        out.push('\n');
    }
    out.push_str("</resources>\n");
    out
}

/// Scans unqualified `values/` resource directories in `res_dirs` and returns a `styles.xml`
/// document containing only the default Unity theme styles not already declared there (or `None`
/// if all three are already defined). Qualified directories such as `values-v28/` do not collide
/// with base `values/` in AAPT2 and are intentionally ignored.
pub fn generate_missing_unity_android_styles_xml(res_dirs: &[PathBuf]) -> Option<String> {
    let mut defined: BTreeSet<String> = BTreeSet::new();
    for res_dir in res_dirs {
        let values_dir = res_dir.join("values");
        let Ok(files) = fs::read_dir(&values_dir) else {
            continue;
        };
        for file in files.flatten() {
            let fp = file.path();
            if !fp
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("xml"))
            {
                continue;
            }
            let Ok(raw) = fs::read_to_string(&fp) else {
                continue;
            };
            let clean = strip_xml_comments(raw.trim_start_matches('\u{feff}'));
            for el in extract_xml_elements(&clean, "style") {
                if let Some(name) = extract_xml_attr(opening_tag_slice(&el), "name") {
                    defined.insert(name);
                }
            }
        }
    }

    let missing: Vec<(&str, &str)> = UNITY_DEFAULT_ANDROID_STYLES
        .iter()
        .copied()
        .filter(|&(name, _)| !defined.contains(name))
        .collect();
    if missing.is_empty() {
        None
    } else {
        Some(render_unity_android_styles_xml(&missing))
    }
}

fn emit_unbound_compat_subproject(
    gradle_root: &Path,
    cfg: &GradleProjectConfig<'_>,
    compile_sdk: u32,
    main_template_extra_deps: &[(String, String, String, String)],
) -> Result<()> {
    let mod_dir = gradle_root.join("unbound_compat");
    let main_dir = mod_dir.join("src/main");
    fs::create_dir_all(main_dir.join("res/values"))?;
    fs::write(
        main_dir.join("AndroidManifest.xml"),
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\" />\n",
    )?;
    fs::write(
        main_dir.join("res/values/styles.xml"),
        default_unity_android_styles_xml(),
    )?;
    if has_firebase_crashlytics(cfg.plugins, main_template_extra_deps) {
        fs::write(
            main_dir.join("res/values/crashlytics_build_id.xml"),
            generate_crashlytics_build_id_xml(
                cfg.package_name,
                cfg.version_name,
                cfg.version_code,
                cfg.unity_version,
            ),
        )?;
    }
    write_full_java_compat_layer(&main_dir.join("java"))?;
    let build_gradle = format!(
        r#"plugins {{
    id 'com.android.library'
}}

android {{
    namespace "com.unbound.compat"
    compileSdk {compile_sdk}

    defaultConfig {{
        minSdk {min_sdk}
    }}

    compileOptions {{
        sourceCompatibility JavaVersion.VERSION_17
        targetCompatibility JavaVersion.VERSION_17
    }}
}}
"#,
        compile_sdk = compile_sdk,
        min_sdk = cfg.min_sdk,
    );
    fs::write(mod_dir.join("build.gradle"), build_gradle)?;
    Ok(())
}

/// Asset ignore pattern matching Unity 6000.0.71f1's Android Gradle templates
/// (`mainTemplate.gradle` / `launcherTemplate.gradle`). Explicitly overrides
/// AGP's default pattern, which includes `<dir>_*` and `.*` and would otherwise
/// silently drop assets inside underscore-prefixed Unity folders (e.g. `_Project`, `_Scenes`).
const ANDROID_IGNORE_ASSETS_PATTERN: &str =
    "!.svn:!.git:!.ds_store:!*.scc:!CVS:!thumbs.db:!picasa.ini:!*~";

fn emit_androidlib_subproject(
    gradle_root: &Path,
    lib: &AndroidLibModule,
    cfg: &GradleProjectConfig<'_>,
    compile_sdk: u32,
) -> Result<()> {
    let mod_dir = gradle_root.join(&lib.module_name);
    let main_dir = mod_dir.join("src/main");
    fs::create_dir_all(&main_dir)?;

    // Copy manifest (stripping `package="..."` for AGP 8).
    if let Some(manifest) = &lib.manifest {
        let xml = fs::read_to_string(manifest)?;
        let cleaned = strip_manifest_package_attr(&xml);
        fs::write(main_dir.join("AndroidManifest.xml"), cleaned)?;
    } else {
        fs::write(
            main_dir.join("AndroidManifest.xml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\" />\n",
        )?;
    }

    if let Some(res) = &lib.res_dir {
        copy_dir_recursive(res, &main_dir.join("res"))?;
    }
    if let Some(assets) = &lib.assets_dir {
        copy_dir_recursive(assets, &main_dir.join("assets"))?;
    }
    for java_src in &lib.java_sources {
        copy_jvm_source_with_package_layout(java_src, &main_dir.join("java"))?;
    }
    for kt_src in &lib.kotlin_sources {
        copy_jvm_source_with_package_layout(kt_src, &main_dir.join("java"))?;
    }
    if !lib.jars.is_empty() || !lib.aars.is_empty() {
        let libs_out = mod_dir.join("libs");
        fs::create_dir_all(&libs_out)?;
        for jar in &lib.jars {
            if let Some(name) = jar.file_name() {
                fs::copy(jar, libs_out.join(name))?;
            }
        }
        for aar in &lib.aars {
            if let Some(name) = aar.file_name() {
                fs::copy(aar, libs_out.join(name))?;
            }
        }
    }
    for (abi, sos) in &lib.native_libs {
        let jni_abi = main_dir.join("jniLibs").join(abi);
        fs::create_dir_all(&jni_abi)?;
        for so in sos {
            if let Some(name) = so.file_name() {
                fs::copy(so, jni_abi.join(name))?;
            }
        }
    }

    let kotlin_plugin = if !lib.kotlin_sources.is_empty() {
        "    id 'org.jetbrains.kotlin.android'\n"
    } else {
        ""
    };
    let build_gradle = format!(
        r#"plugins {{
    id 'com.android.library'
{kotlin_plugin}}}

android {{
    namespace "{namespace}"
    compileSdk {compile_sdk}

    defaultConfig {{
        minSdk {min_sdk}
    }}

    compileOptions {{
        sourceCompatibility JavaVersion.VERSION_17
        targetCompatibility JavaVersion.VERSION_17
    }}

    androidResources {{
        ignoreAssetsPattern = "{ignore_assets_pattern}"
        noCompress += ['ushader']
    }}
}}

dependencies {{
    compileOnly project(':unbound_compat')
    implementation fileTree(dir: 'libs', include: ['*.jar', '*.aar'])
}}
"#,
        namespace = lib.namespace,
        compile_sdk = compile_sdk,
        min_sdk = cfg.min_sdk,
        ignore_assets_pattern = ANDROID_IGNORE_ASSETS_PATTERN,
    );
    fs::write(mod_dir.join("build.gradle"), build_gradle)?;
    Ok(())
}

/// Converts any Unity EDM4U `.srcaar` local Maven repositories (`<packaging>srcaar</packaging>`)
/// into a standard Gradle-consumable `.aar` Maven repository under `<gradle_out>/local-m2repository`,
/// and returns the ordered repository URL list for `settings.gradle` with real `.aar` repos taking
/// precedence over raw `.srcaar` repos.
fn stage_local_maven_repositories(
    gradle_out: &Path,
    repositories: &BTreeSet<String>,
) -> Result<Vec<String>> {
    let staged_root = gradle_out.join("local-m2repository");
    let mut staged_any = false;
    let mut local_aar_repos = Vec::new();
    let mut remote_repos = Vec::new();

    for repo in repositories {
        if let Some(raw_path) = repo.strip_prefix("file://") {
            let local_dir = PathBuf::from(raw_path);
            if !local_dir.is_dir() {
                continue;
            }
            if dir_contains_srcaar(&local_dir) {
                stage_srcaar_repo_into(&local_dir, &staged_root)?;
                staged_any = true;
            } else {
                local_aar_repos.push(repo.clone());
            }
        } else {
            remote_repos.push(repo.clone());
        }
    }

    let mut ordered = Vec::new();
    if staged_any {
        ordered.push(format!(
            "file://{}",
            staged_root.to_string_lossy().replace('\\', "/")
        ));
    }
    ordered.extend(local_aar_repos);
    ordered.extend(remote_repos);
    Ok(ordered)
}

fn dir_contains_srcaar(dir: &Path) -> bool {
    WalkDir::new(dir)
        .into_iter()
        .filter_map(|e| e.ok())
        .any(|e| {
            e.file_type().is_file()
                && e.path()
                    .extension()
                    .and_then(|ext| ext.to_str())
                    .is_some_and(|ext| ext.eq_ignore_ascii_case("srcaar"))
        })
}

fn stage_srcaar_repo_into(src_dir: &Path, dst_root: &Path) -> Result<()> {
    for entry in WalkDir::new(src_dir).into_iter().filter_map(|e| e.ok()) {
        if !entry.file_type().is_file() {
            continue;
        }
        let path = entry.path();
        if let Some(name) = path.file_name().and_then(|n| n.to_str())
            && (name.ends_with(".meta") || name == ".DS_Store")
        {
            continue;
        }
        let rel = path.strip_prefix(src_dir)?;
        let ext = path
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        let target = if ext == "srcaar" {
            dst_root.join(rel).with_extension("aar")
        } else {
            dst_root.join(rel)
        };
        if let Some(parent) = target.parent() {
            fs::create_dir_all(parent)?;
        }
        if ext == "pom" {
            let xml = fs::read_to_string(path)?;
            let patched = xml.trim_start_matches('\u{feff}').replace(
                "<packaging>srcaar</packaging>",
                "<packaging>aar</packaging>",
            );
            fs::write(&target, patched)?;
        } else {
            fs::copy(path, &target)?;
        }
    }
    Ok(())
}

fn generate_settings_gradle(
    cfg: &GradleProjectConfig<'_>,
    subprojects: &[String],
    repositories: &[String],
) -> Result<String> {
    let mut settings_extra_maven = Vec::new();
    if let Some(tpl) = &cfg.plugins.settings_template_gradle {
        let content = fs::read_to_string(tpl)?;
        // Unity's `settingsTemplate.gradle` wires `:launcher` / `:unityLibrary` and uses
        // Unity-internal macros (`**ARTIFACTORYREPOSITORY**`, `**DIR_UNITYPROJECT**`). Only emit
        // it verbatim when it does not reference Unity's multi-module layout or unexpanded macros.
        if !content.contains(":unityLibrary") && !content.contains("**ARTIFACTORYREPOSITORY**") {
            return Ok(substitute_unity_template_tokens(&content, cfg));
        }
        // Preserve project-declared custom `maven { ... }` blocks (e.g. authenticated private
        // repositories with `credentials`/`authentication`/`content`) outside EDM4U's generated
        // Android Resolver section.
        settings_extra_maven = extract_settings_template_extra_maven_blocks(&content);
    }

    let mut extra_repos = String::new();
    for block in &settings_extra_maven {
        for line in block.lines() {
            if line.trim().is_empty() {
                continue;
            }
            extra_repos.push_str("        ");
            extra_repos.push_str(line);
            extra_repos.push('\n');
        }
    }
    for repo in repositories {
        extra_repos.push_str(&format!(
            "        maven {{ url \"{}\" }}\n",
            groovy_escape(repo)
        ));
    }
    let mut includes = String::from("include ':app'\ninclude ':unbound_compat'\n");
    for sub in subprojects {
        includes.push_str(&format!("include ':{sub}'\n"));
    }

    Ok(format!(
        r#"pluginManagement {{
    repositories {{
        google()
        mavenCentral()
        gradlePluginPortal()
    }}
}}

dependencyResolutionManagement {{
    repositoriesMode.set(RepositoriesMode.PREFER_SETTINGS)
    repositories {{
        google()
        mavenCentral()
{extra_repos}        flatDir {{
            dirs "${{rootDir}}/app/libs"
        }}
    }}
}}

rootProject.name = "{product_name}"
{includes}"#,
        product_name = groovy_escape(cfg.product_name),
    ))
}

fn generate_root_build_gradle(
    cfg: &GradleProjectConfig<'_>,
    agp_version: &str,
    kotlin_version: &str,
) -> Result<String> {
    if let Some(tpl) = &cfg.plugins.base_project_template_gradle {
        let content = fs::read_to_string(tpl)?;
        // Only emit a project's `baseProjectTemplate.gradle` verbatim when it does not rely on
        // Unity-internal macros (`**BUILD_SCRIPT_DEPS**`) or `allprojects` repositories that
        // conflict with AGP 8 `RepositoriesMode.PREFER_SETTINGS`.
        if !content.contains("**BUILD_SCRIPT_DEPS**") && !content.contains("allprojects") {
            return Ok(substitute_unity_template_tokens(&content, cfg));
        }
    }
    let mut plugins_block =
        format!("    id 'com.android.application' version '{agp_version}' apply false\n");
    plugins_block.push_str(&format!(
        "    id 'com.android.library' version '{agp_version}' apply false\n"
    ));
    if cfg.plugins.has_kotlin() {
        plugins_block.push_str(&format!(
            "    id 'org.jetbrains.kotlin.android' version '{kotlin_version}' apply false\n"
        ));
    }
    Ok(format!("plugins {{\n{plugins_block}}}\n"))
}

fn generate_app_build_gradle(
    cfg: &GradleProjectConfig<'_>,
    compile_sdk: u32,
    subprojects: &[String],
    staged_aar_stems: &[String],
    main_template_content: Option<&str>,
    main_template_extra_deps: &[(String, String, String, String)],
) -> Result<String> {
    if let Some(content) = main_template_content {
        // Unity's default `mainTemplate.gradle` targets the `com.android.library` `unityLibrary`
        // module and contains Unity-internal macros (`**APPLY_PLUGINS**`, `**IL_CPP_BUILD_SETUP**`).
        // Only use it verbatim when the project explicitly supplies a standalone `:app` template.
        let is_standalone_app = content.contains("com.android.application")
            && !content.contains("**APPLY_PLUGINS**")
            && !content.contains("**IL_CPP_BUILD_SETUP**");
        if is_standalone_app {
            return Ok(substitute_unity_template_tokens(content, cfg));
        }
    }

    let kotlin_plugin = if cfg.plugins.has_kotlin() {
        "    id 'org.jetbrains.kotlin.android'\n"
    } else {
        ""
    };
    let abi_filters = cfg
        .abis
        .iter()
        .map(|a| format!("\"{}\"", a.android_name()))
        .collect::<Vec<_>>()
        .join(", ");

    let signing_block = if let Some(s) = &cfg.signing {
        format!(
            r#"
    signingConfigs {{
        unbound {{
            storeFile file("{ks}")
            storePassword "{ks_pass}"
            keyAlias "{alias}"
            keyPassword "{key_pass}"
        }}
    }}"#,
            ks = groovy_escape(&s.keystore.to_string_lossy()),
            ks_pass = groovy_escape(s.keystore_pass),
            alias = groovy_escape(s.key_alias),
            key_pass = groovy_escape(s.key_pass),
        )
    } else {
        String::new()
    };

    let signing_ref = if cfg.signing.is_some() {
        "signingConfig signingConfigs.unbound"
    } else {
        ""
    };

    let proguard_line = if cfg.plugins.proguard_user.is_some() {
        "proguardFiles getDefaultProguardFile('proguard-android.txt'), 'proguard-user.txt'"
    } else {
        ""
    };

    // Match Unity's `mainTemplate.gradle` ordering: standalone `.jar` plugins first, then
    // `.androidlib` subprojects and Maven/EDM4U dependencies, then local `.aar` plugins (so AGP's
    // manifest merger applies the same library precedence as Unity when Maven SDKs declare
    // `tools:replace` over local `.aar` manifests), and finally `:unbound_compat`.
    let mut deps = String::from("    implementation fileTree(dir: 'libs', include: ['*.jar'])\n");
    for sub in subprojects {
        deps.push_str(&format!("    implementation project(':{sub}')\n"));
    }
    for pkg in cfg.plugins.edm.packages.values() {
        if pkg.exclusions.is_empty() {
            deps.push_str(&format!(
                "    implementation(\"{}\")\n",
                groovy_escape(&pkg.coordinate())
            ));
        } else {
            deps.push_str(&format!(
                "    implementation(\"{}\") {{\n",
                groovy_escape(&pkg.coordinate())
            ));
            for ex in &pkg.exclusions {
                match (&ex.group, &ex.module) {
                    (Some(g), Some(m)) => {
                        deps.push_str(&format!(
                            "        exclude group: '{}', module: '{}'\n",
                            groovy_escape(g),
                            groovy_escape(m)
                        ));
                    }
                    (Some(g), None) => {
                        deps.push_str(&format!("        exclude group: '{}'\n", groovy_escape(g)));
                    }
                    (None, Some(m)) => {
                        deps.push_str(&format!("        exclude module: '{}'\n", groovy_escape(m)));
                    }
                    (None, None) => {}
                }
            }
            deps.push_str("    }\n");
        }
    }
    for (config, group, artifact, version) in main_template_extra_deps {
        let key = format!("{group}:{artifact}");
        if cfg.plugins.edm.packages.contains_key(&key) {
            continue;
        }
        deps.push_str(&format!(
            "    {config}(\"{}\")\n",
            groovy_escape(&format!("{group}:{artifact}:{version}"))
        ));
    }
    for stem in staged_aar_stems {
        deps.push_str(&format!(
            "    implementation(name: '{}', ext: 'aar')\n",
            groovy_escape(stem)
        ));
    }
    // Emit `:unbound_compat` last so project `.androidlib` subprojects, `.aar` plugins, and EDM4U
    // dependencies take higher AGP resource-merge precedence over our fallback styles/resources.
    deps.push_str("    implementation project(':unbound_compat')\n");

    Ok(format!(
        r#"plugins {{
    id 'com.android.application'
{kotlin_plugin}}}

android {{
    namespace "{package_name}"
    compileSdk {compile_sdk}

    defaultConfig {{
        applicationId "{package_name}"
        minSdk {min_sdk}
        targetSdk {target_sdk}
        versionCode {version_code}
        versionName "{version_name}"
        multiDexEnabled true
        ndk {{
            abiFilters {abi_filters}
        }}
    }}

    compileOptions {{
        sourceCompatibility JavaVersion.VERSION_17
        targetCompatibility JavaVersion.VERSION_17
    }}

    androidResources {{
        ignoreAssetsPattern = "{ignore_assets_pattern}"
        noCompress += ['ushader']
    }}

    packaging {{
        jniLibs {{
            useLegacyPackaging = true
            pickFirsts += ['**/libc++_shared.so']
        }}
        resources {{
            excludes += [
                'META-INF/DEPENDENCIES',
                'META-INF/LICENSE',
                'META-INF/LICENSE.txt',
                'META-INF/LICENSE.md',
                'META-INF/NOTICE',
                'META-INF/NOTICE.txt',
                'META-INF/NOTICE.md',
                'META-INF/AL2.0',
                'META-INF/LGPL2.1',
                'META-INF/*.kotlin_module',
                'DebugProbesKt.bin',
            ]
        }}
    }}
{signing_block}
    buildTypes {{
        debug {{
            {signing_ref}
        }}
        release {{
            minifyEnabled false
            {signing_ref}
            {proguard_line}
        }}
    }}

    lint {{
        abortOnError false
        checkReleaseBuilds false
    }}
}}

dependencies {{
{deps}}}
"#,
        package_name = groovy_escape(cfg.package_name),
        compile_sdk = compile_sdk,
        target_sdk = cfg.target_sdk,
        min_sdk = cfg.min_sdk,
        version_code = cfg.version_code,
        version_name = groovy_escape(cfg.version_name),
        ignore_assets_pattern = ANDROID_IGNORE_ASSETS_PATTERN,
    ))
}

fn strip_groovy_comments(line: &str, in_block_comment: &mut bool) -> String {
    let bytes = line.as_bytes();
    let mut out = String::with_capacity(line.len());
    let mut i = 0;
    let mut quote: Option<u8> = None;
    while i < bytes.len() {
        if *in_block_comment {
            if i + 1 < bytes.len() && bytes[i] == b'*' && bytes[i + 1] == b'/' {
                *in_block_comment = false;
                i += 2;
            } else {
                i += 1;
            }
            continue;
        }
        let b = bytes[i];
        if let Some(q) = quote {
            if b == b'\\' && i + 1 < bytes.len() {
                out.push('\\');
                let escaped = line[i + 1..].chars().next().unwrap();
                out.push(escaped);
                i += 1 + escaped.len_utf8();
                continue;
            }
            let ch = line[i..].chars().next().unwrap();
            out.push(ch);
            if b == q {
                quote = None;
            }
            i += ch.len_utf8();
            continue;
        }
        if b == b'\'' || b == b'"' {
            quote = Some(b);
            out.push(b as char);
            i += 1;
            continue;
        }
        if i + 1 < bytes.len() && b == b'/' && bytes[i + 1] == b'/' {
            break;
        }
        if i + 1 < bytes.len() && b == b'/' && bytes[i + 1] == b'*' {
            *in_block_comment = true;
            i += 2;
            continue;
        }
        let ch = line[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

/// Extracts an explicit numeric `compileSdk` / `compileSdkVersion` from top-level `android { ... }`
/// blocks in Unity's `mainTemplate.gradle` or `launcherTemplate.gradle` (ignoring comments and
/// Unity template macros such as `**APIVERSION**`).
fn extract_template_compile_sdk(content: &str) -> Option<u32> {
    let mut best: Option<u32> = None;
    let mut in_block_comment = false;
    let mut in_android = false;
    let mut android_depth: usize = 0;

    let parse_stmt = |stmt: &str| -> Option<u32> {
        let s = stmt.trim();
        for kw in ["compileSdkVersion", "compileSdk"] {
            if let Some(rest) = s.strip_prefix(kw) {
                if rest
                    .chars()
                    .next()
                    .is_some_and(|c| c.is_ascii_alphanumeric() || c == '_')
                {
                    continue;
                }
                let mut val = rest.trim();
                if let Some(after_eq) = val.strip_prefix('=') {
                    val = after_eq.trim();
                }
                if let Some(inner) = val.strip_prefix('(') {
                    val = inner.split(')').next().unwrap_or("").trim();
                }
                val = val.trim_end_matches(';').trim();
                if let Some(unquoted) = val
                    .strip_prefix('\'')
                    .and_then(|s| s.strip_suffix('\''))
                    .or_else(|| val.strip_prefix('"').and_then(|s| s.strip_suffix('"')))
                {
                    val = unquoted;
                }
                if let Some(api) = val.strip_prefix("android-") {
                    val = api;
                }
                if let Ok(sdk) = val.parse::<u32>()
                    && sdk > 0
                {
                    return Some(sdk);
                }
            }
        }
        None
    };

    for raw_line in content.lines() {
        let stripped = strip_groovy_comments(raw_line, &mut in_block_comment);
        let code = stripped.trim();
        if code.is_empty() {
            continue;
        }
        let (opens, closes) = count_braces_outside_quotes(code);

        if !in_android {
            if let Some(rest) = code.strip_prefix("android") {
                let rest = rest.trim_start();
                if let Some(after_open) = rest.strip_prefix('{') {
                    // Check inline statements on the same line (e.g. `android { compileSdk 36 }`).
                    let inline_body = after_open.split('}').next().unwrap_or("");
                    for stmt in inline_body.split(';') {
                        if let Some(sdk) = parse_stmt(stmt) {
                            best = Some(best.map_or(sdk, |prev| prev.max(sdk)));
                        }
                    }
                    android_depth = opens.saturating_sub(closes);
                    if android_depth > 0 {
                        in_android = true;
                    }
                }
            }
            continue;
        }

        if android_depth == 1 {
            for stmt in code.split(';') {
                if let Some(sdk) = parse_stmt(stmt) {
                    best = Some(best.map_or(sdk, |prev| prev.max(sdk)));
                }
            }
        }

        android_depth = android_depth.saturating_add(opens).saturating_sub(closes);
        if android_depth == 0 {
            in_android = false;
        }
    }
    best
}

fn extract_main_template_extra_dependencies(
    content: &str,
) -> Vec<(String, String, String, String)> {
    let mut out = Vec::new();
    let mut seen = BTreeSet::new();
    let mut in_deps = false;
    let mut brace_depth: usize = 0;
    let mut in_resolver_block = false;
    let mut in_block_comment = false;

    for raw_line in content.lines() {
        let trimmed_raw = raw_line.trim();
        if !in_block_comment && trimmed_raw.contains("Android Resolver Dependencies Start") {
            in_resolver_block = true;
            continue;
        }
        if !in_block_comment && trimmed_raw.contains("Android Resolver Dependencies End") {
            in_resolver_block = false;
            continue;
        }

        let stripped = strip_groovy_comments(raw_line, &mut in_block_comment);
        let code = stripped.trim();
        if code.is_empty() {
            continue;
        }

        if !in_deps {
            if let Some(rest) = code.strip_prefix("dependencies") {
                let rest = rest.trim_start();
                if rest.starts_with('{') {
                    in_deps = true;
                    brace_depth = rest
                        .chars()
                        .filter(|&c| c == '{')
                        .count()
                        .saturating_sub(rest.chars().filter(|&c| c == '}').count());
                    if brace_depth == 0 {
                        in_deps = false;
                    }
                }
            }
            continue;
        }

        let opens = code.chars().filter(|&c| c == '{').count();
        let closes = code.chars().filter(|&c| c == '}').count();

        if !in_resolver_block && brace_depth == 1 {
            for kw in ["implementation", "api", "compileOnly", "runtimeOnly"] {
                if let Some(rest) = code.strip_prefix(kw) {
                    let rest = rest.trim_start();
                    if rest.starts_with(char::is_alphanumeric) {
                        continue;
                    }
                    let rest = rest.trim_start_matches('(').trim_start();
                    let quoted = if let Some(s) = rest.strip_prefix('\'') {
                        s.split('\'').next()
                    } else if let Some(s) = rest.strip_prefix('"') {
                        s.split('"').next()
                    } else {
                        None
                    };
                    if let Some(spec) = quoted
                        && !spec.contains('$')
                        && let Some((g, a, v)) = parse_maven_spec(spec, None)
                    {
                        let key = format!("{g}:{a}");
                        if seen.insert(key) {
                            let app_config = if kw == "api" { "implementation" } else { kw };
                            out.push((app_config.to_string(), g, a, v));
                        }
                    }
                    break;
                }
            }
        }

        brace_depth = brace_depth.saturating_add(opens).saturating_sub(closes);
        if brace_depth == 0 {
            in_deps = false;
        }
    }
    out
}

/// Counts `{` and `}` characters outside single- or double-quoted Groovy string literals.
fn count_braces_outside_quotes(code: &str) -> (usize, usize) {
    let bytes = code.as_bytes();
    let mut opens = 0usize;
    let mut closes = 0usize;
    let mut i = 0usize;
    let mut quote: Option<u8> = None;
    while i < bytes.len() {
        let b = bytes[i];
        if let Some(q) = quote {
            if b == b'\\' && i + 1 < bytes.len() {
                i += 2;
                continue;
            }
            if b == q {
                quote = None;
            }
            i += 1;
            continue;
        }
        if b == b'\'' || b == b'"' {
            quote = Some(b);
        } else if b == b'{' {
            opens += 1;
        } else if b == b'}' {
            closes += 1;
        }
        i += 1;
    }
    (opens, closes)
}

/// Extracts custom `maven { ... }` blocks declared inside `dependencyResolutionManagement {
/// repositories { ... } }` of a Unity `settingsTemplate.gradle`, excluding EDM4U's generated
/// `// Android Resolver Repos Start..End` section and blocks that depend on unexpanded Unity
/// template macros or `unityProjectPath`.
fn extract_settings_template_extra_maven_blocks(content: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut in_block_comment = false;
    let mut in_resolver_block = false;
    let mut in_drm = false;
    let mut drm_depth: usize = 0;
    let mut in_repos = false;
    let mut repos_depth: usize = 0;
    let mut in_maven = false;
    let mut maven_depth: usize = 0;
    let mut current_maven: Vec<String> = Vec::new();

    for raw_line in content.lines() {
        let trimmed_raw = raw_line.trim();
        if !in_block_comment && trimmed_raw.contains("Android Resolver Repos Start") {
            in_resolver_block = true;
            continue;
        }
        if !in_block_comment && trimmed_raw.contains("Android Resolver Repos End") {
            in_resolver_block = false;
            continue;
        }

        let stripped = strip_groovy_comments(raw_line, &mut in_block_comment);
        let code = stripped.trim();
        if code.is_empty() {
            continue;
        }

        let (opens, closes) = count_braces_outside_quotes(code);

        if !in_drm {
            if let Some(rest) = code.strip_prefix("dependencyResolutionManagement") {
                if rest.trim_start().starts_with('{') {
                    in_drm = true;
                    drm_depth = opens.saturating_sub(closes);
                    if drm_depth == 0 {
                        in_drm = false;
                    }
                }
            }
            continue;
        }

        if !in_repos {
            if let Some(rest) = code.strip_prefix("repositories") {
                if rest.trim_start().starts_with('{') {
                    in_repos = true;
                    repos_depth = opens.saturating_sub(closes);
                    if repos_depth == 0 {
                        in_repos = false;
                    }
                }
            }
            drm_depth = drm_depth.saturating_add(opens).saturating_sub(closes);
            if drm_depth == 0 {
                in_drm = false;
                in_repos = false;
            }
            continue;
        }

        if in_maven {
            current_maven.push(stripped.trim_end().to_string());
            maven_depth = maven_depth.saturating_add(opens).saturating_sub(closes);
            if maven_depth == 0 {
                let block = dedent_block(&current_maven);
                if !block.contains("unityProjectPath") && !contains_unity_template_macro(&block) {
                    out.push(block);
                }
                current_maven.clear();
                in_maven = false;
            }
        } else if !in_resolver_block {
            if let Some(rest) = code.strip_prefix("maven") {
                if rest.trim_start().starts_with('{') {
                    if opens > closes {
                        in_maven = true;
                        maven_depth = opens - closes;
                        current_maven.clear();
                        current_maven.push(stripped.trim_end().to_string());
                    } else if opens == closes && opens > 0 {
                        let block = code.to_string();
                        if !block.contains("unityProjectPath")
                            && !contains_unity_template_macro(&block)
                        {
                            out.push(block);
                        }
                    }
                }
            }
        }

        repos_depth = repos_depth.saturating_add(opens).saturating_sub(closes);
        if repos_depth == 0 {
            in_repos = false;
            in_maven = false;
            current_maven.clear();
        }
        drm_depth = drm_depth.saturating_add(opens).saturating_sub(closes);
        if drm_depth == 0 {
            in_drm = false;
            in_repos = false;
            in_maven = false;
            current_maven.clear();
        }
    }
    out
}

/// Matches unexpanded Unity Gradle template macros like `**DIR_UNITYPROJECT**`.
fn contains_unity_template_macro(s: &str) -> bool {
    let bytes = s.as_bytes();
    let mut i = 0;
    while i + 4 < bytes.len() {
        if bytes[i] == b'*' && bytes[i + 1] == b'*' {
            let start = i + 2;
            let mut j = start;
            while j < bytes.len()
                && (bytes[j].is_ascii_uppercase() || bytes[j].is_ascii_digit() || bytes[j] == b'_')
            {
                j += 1;
            }
            if j > start && j + 1 < bytes.len() && bytes[j] == b'*' && bytes[j + 1] == b'*' {
                return true;
            }
        }
        i += 1;
    }
    false
}

fn dedent_block(lines: &[String]) -> String {
    let min_indent = lines
        .iter()
        .filter(|l| !l.trim().is_empty())
        .map(|l| l.len() - l.trim_start().len())
        .min()
        .unwrap_or(0);
    lines
        .iter()
        .map(|l| {
            if l.len() >= min_indent && l.is_char_boundary(min_indent) {
                &l[min_indent..]
            } else {
                l.trim_start()
            }
        })
        .collect::<Vec<_>>()
        .join("\n")
}

/// Returns `true` if Firebase Crashlytics is present in any discovered Android plugin,
/// `.androidlib`, EDM4U package, or `mainTemplate.gradle` dependency.
fn has_firebase_crashlytics(
    plugins: &AndroidSdkPlugins,
    extra_deps: &[(String, String, String, String)],
) -> bool {
    let contains_crashlytics = |s: &str| s.to_ascii_lowercase().contains("crashlytics");
    if plugins.edm.packages.keys().any(|k| contains_crashlytics(k)) {
        return true;
    }
    if extra_deps
        .iter()
        .any(|(_, g, a, _)| contains_crashlytics(g) || contains_crashlytics(a))
    {
        return true;
    }
    if plugins
        .aars
        .iter()
        .chain(plugins.direct_jars.iter())
        .chain(plugins.jars.iter())
        .any(|p| contains_crashlytics(&p.to_string_lossy()))
    {
        return true;
    }
    plugins.androidlibs.iter().any(|lib| {
        contains_crashlytics(&lib.module_name)
            || lib
                .aars
                .iter()
                .chain(lib.jars.iter())
                .any(|p| contains_crashlytics(&p.to_string_lossy()))
    })
}

/// Generates fallback Android string resources required by Firebase Crashlytics (`FirebaseInitProvider`
/// -> `CrashlyticsCore.onPreExecute`) when the Crashlytics Gradle plugin is not applied. Emitted
/// into `:unbound_compat` (ordered last in `:app` dependencies) so any project-provided
/// `crashlytics_build_id.xml` takes AGP resource-merge precedence.
fn generate_crashlytics_build_id_xml(
    package_name: &str,
    version_name: &str,
    version_code: i32,
    unity_version: &str,
) -> String {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-crashlytics-build-id-v1:");
    hasher.update(package_name.as_bytes());
    hasher.update(b":");
    hasher.update(version_name.as_bytes());
    hasher.update(b":");
    hasher.update(&version_code.to_le_bytes());
    let hex = hasher.finalize().to_hex();
    let h = hex.as_str();
    let uuid = format!(
        "{}-{}-{}-{}-{}",
        &h[0..8],
        &h[8..12],
        &h[12..16],
        &h[16..20],
        &h[20..32]
    );
    let mut xml = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<resources>\n");
    xml.push_str(&format!(
        "    <string name=\"com.crashlytics.android.build_id\" translatable=\"false\">{}</string>\n",
        xml_escape(&uuid),
    ));
    xml.push_str(&format!(
        "    <string name=\"com.google.firebase.crashlytics.mapping_file_id\" translatable=\"false\">{}</string>\n",
        xml_escape(&uuid),
    ));
    if !unity_version.is_empty() {
        xml.push_str(&format!(
            "    <string name=\"com.google.firebase.crashlytics.unity_version\" translatable=\"false\">{}</string>\n",
            xml_escape(unity_version),
        ));
    }
    xml.push_str("</resources>\n");
    xml
}

fn substitute_unity_template_tokens(template: &str, cfg: &GradleProjectConfig<'_>) -> String {
    let mut deps_block = String::new();
    for pkg in cfg.plugins.edm.packages.values() {
        deps_block.push_str(&format!(
            "    implementation(\"{}\")\n",
            groovy_escape(&pkg.coordinate())
        ));
    }
    let mut repos_block = String::new();
    for repo in &cfg.plugins.edm.repositories {
        repos_block.push_str(&format!(
            "        maven {{ url \"{}\" }}\n",
            groovy_escape(repo)
        ));
    }
    template
        .replace("**APPLICATIONID**", cfg.package_name)
        .replace("**MINSDKVERSION**", &cfg.min_sdk.to_string())
        .replace("**MINSDK**", &cfg.min_sdk.to_string())
        .replace("**TARGETSDKVERSION**", &cfg.target_sdk.to_string())
        .replace("**TARGETSDK**", &cfg.target_sdk.to_string())
        .replace("**COMPILESDKVERSION**", &cfg.target_sdk.to_string())
        .replace("**VERSIONCODE**", &cfg.version_code.to_string())
        .replace("**VERSIONNAME**", cfg.version_name)
        .replace("**JVM_HEAP_SIZE**", "4096")
        .replace("**STREAMING_ASSETS**", "")
        .replace("**DEPS**", &deps_block)
        .replace("**REPOSITORIES**", &repos_block)
        .replace("**INCLUDES**", "")
        .replace("**ADDITIONAL_PROPERTIES**", "")
}

fn sanitize_gradle_properties(content: &str) -> String {
    let mut lines: Vec<&str> = content
        .lines()
        .filter(|line| !line.contains("**"))
        .collect();
    if !lines
        .iter()
        .any(|l| l.trim().starts_with("android.useAndroidX"))
    {
        lines.push("android.useAndroidX=true");
    }
    if !lines
        .iter()
        .any(|l| l.trim().starts_with("android.enableJetifier"))
    {
        lines.push("android.enableJetifier=true");
    }
    let mut out = lines.join("\n");
    out.push('\n');
    out
}

/// Runs Gradle (`assembleRelease`/`assembleDebug` or `bundleRelease`/`bundleDebug`) on the
/// generated Gradle project and copies the resulting `.apk` or `.aab` to `out_path`.
pub fn invoke_gradle_build(
    gradle_dir: &Path,
    toolchain: &AndroidToolchain,
    release: bool,
    build_aab: bool,
    out_path: &Path,
) -> Result<()> {
    let gradle_bin = toolchain
        .gradle
        .clone()
        .or_else(find_gradle_executable)
        .ok_or_else(|| {
            anyhow!(
                "Gradle executable not found. Install Gradle, set GRADLE_HOME/UNBOUND_GRADLE, \
                 or use a machine with a cached Gradle distribution in ~/.gradle/wrapper/dists."
            )
        })?;

    let variant = if release { "Release" } else { "Debug" };
    let task = if build_aab {
        format!(":app:bundle{variant}")
    } else {
        format!(":app:assemble{variant}")
    };

    println!("Running Gradle ({}) task {task}...", gradle_bin.display());

    let java_home = resolve_java_home_for_gradle(toolchain.java_home.as_deref());
    let mut cmd = build_gradle_command(&gradle_bin, java_home.as_deref());
    cmd.current_dir(gradle_dir)
        .args([&task, "--no-daemon", "--console=plain"])
        .env("ANDROID_HOME", &toolchain.sdk_root)
        .env("ANDROID_SDK_ROOT", &toolchain.sdk_root);
    if let Some(ref java_home) = java_home {
        cmd.env("JAVA_HOME", java_home);
    }

    let output = cmd
        .output()
        .with_context(|| format!("invoking Gradle at {}", gradle_bin.display()))?;
    if !output.status.success() {
        let stdout = String::from_utf8_lossy(&output.stdout);
        let stderr = String::from_utf8_lossy(&output.stderr);
        bail!(
            "Gradle {task} failed (exit {:?}):\n{stdout}{stderr}",
            output.status.code()
        );
    }

    let variant_dir = if release { "release" } else { "debug" };
    let search_dir = if build_aab {
        gradle_dir
            .join("app/build/outputs/bundle")
            .join(variant_dir)
    } else {
        gradle_dir.join("app/build/outputs/apk").join(variant_dir)
    };
    let wanted_ext = if build_aab { "aab" } else { "apk" };

    let built = find_built_artifact(&search_dir, wanted_ext).ok_or_else(|| {
        anyhow!(
            "Gradle {task} succeeded but no .{wanted_ext} artifact was found under {}",
            search_dir.display()
        )
    })?;

    if let Some(parent) = out_path.parent()
        && !parent.as_os_str().is_empty()
    {
        fs::create_dir_all(parent)?;
    }
    fs::copy(&built, out_path)
        .with_context(|| format!("copying {} -> {}", built.display(), out_path.display()))?;

    // Verify signed APK with `apksigner verify`.
    if !build_aab {
        let mut verify = Command::new(&toolchain.apksigner);
        verify.arg("verify").arg(out_path);
        if let Some(ref java_home) = java_home {
            verify.env("JAVA_HOME", java_home);
        }
        let vout = verify.output().context("invoking apksigner verify")?;
        if !vout.status.success() {
            let stdout = String::from_utf8_lossy(&vout.stdout);
            let stderr = String::from_utf8_lossy(&vout.stderr);
            bail!(
                "apksigner verify failed for Gradle APK {}:\n{stdout}{stderr}",
                out_path.display()
            );
        }
    }

    Ok(())
}

fn find_built_artifact(dir: &Path, ext: &str) -> Option<PathBuf> {
    let mut candidates: Vec<PathBuf> = WalkDir::new(dir)
        .into_iter()
        .filter_map(|e| e.ok())
        .filter(|e| e.file_type().is_file())
        .map(|e| e.path().to_path_buf())
        .filter(|p| {
            p.extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case(ext))
        })
        .collect();
    candidates.sort();
    // Prefer signed (`!unsigned`) over unsigned if both exist.
    candidates
        .iter()
        .find(|p| {
            !p.file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("")
                .contains("unsigned")
        })
        .cloned()
        .or_else(|| candidates.into_iter().next())
}

// =============================================================================
// Minimal XML & String Utilities (Zero Extra Crate Dependencies)
// =============================================================================

pub(crate) fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

fn groovy_escape(s: &str) -> String {
    s.replace('\\', "\\\\").replace('"', "\\\"")
}

fn indent_xml(xml: &str, prefix: &str) -> String {
    xml.lines()
        .map(|line| {
            if line.trim().is_empty() {
                String::new()
            } else {
                format!("{prefix}{line}")
            }
        })
        .collect::<Vec<_>>()
        .join("\n")
}

pub(crate) fn strip_xml_comments(xml: &str) -> String {
    let mut out = String::with_capacity(xml.len());
    let mut rest = xml;
    while let Some(start) = rest.find("<!--") {
        out.push_str(&rest[..start]);
        match rest[start + 4..].find("-->") {
            Some(end) => rest = &rest[start + 4 + end + 3..],
            None => return out,
        }
    }
    out.push_str(rest);
    out
}

pub(crate) fn opening_tag_slice(element_xml: &str) -> &str {
    match element_xml.find('>') {
        Some(idx) => &element_xml[..=idx],
        None => element_xml,
    }
}

fn strip_outer_tag(element_xml: &str) -> String {
    let trimmed = element_xml.trim();
    let Some(open_end) = trimmed.find('>') else {
        return String::new();
    };
    if trimmed[..open_end].ends_with('/') {
        return String::new();
    }
    let Some(close_start) = trimmed.rfind("</") else {
        return String::new();
    };
    if close_start <= open_end {
        return String::new();
    }
    trimmed[open_end + 1..close_start].to_string()
}

pub(crate) fn inner_xml_text(element_xml: &str) -> String {
    strip_outer_tag(element_xml)
}

fn extract_first_tag_text(xml: &str, tag: &str) -> Option<String> {
    let els = extract_xml_elements(xml, tag);
    els.first()
        .map(|e| inner_xml_text(e).trim().to_string())
        .filter(|s| !s.is_empty())
}

pub(crate) fn extract_xml_attrs(tag_header: &str) -> Vec<(String, String)> {
    let bytes = tag_header.as_bytes();
    let mut attrs = Vec::new();
    let mut i = 0;
    // Skip `<tagname`.
    while i < bytes.len() && bytes[i] != b'<' {
        i += 1;
    }
    if i < bytes.len() {
        i += 1;
        while i < bytes.len()
            && !bytes[i].is_ascii_whitespace()
            && bytes[i] != b'>'
            && bytes[i] != b'/'
        {
            i += 1;
        }
    }
    while i < bytes.len() {
        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        if i >= bytes.len() || bytes[i] == b'>' || bytes[i] == b'/' {
            break;
        }
        let name_start = i;
        while i < bytes.len()
            && !bytes[i].is_ascii_whitespace()
            && bytes[i] != b'='
            && bytes[i] != b'>'
            && bytes[i] != b'/'
        {
            i += 1;
        }
        let name = &tag_header[name_start..i];
        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        if i < bytes.len() && bytes[i] == b'=' {
            i += 1;
            while i < bytes.len() && bytes[i].is_ascii_whitespace() {
                i += 1;
            }
            if i < bytes.len() && (bytes[i] == b'"' || bytes[i] == b'\'') {
                let quote = bytes[i];
                i += 1;
                let val_start = i;
                while i < bytes.len() && bytes[i] != quote {
                    i += 1;
                }
                if !name.is_empty() {
                    attrs.push((name.to_string(), tag_header[val_start..i].to_string()));
                }
                if i < bytes.len() {
                    i += 1;
                }
            }
        }
    }
    attrs
}

pub(crate) fn extract_xml_attr(tag_header: &str, attr_name: &str) -> Option<String> {
    let bytes = tag_header.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        if (i == 0 || bytes[i - 1].is_ascii_whitespace()) && tag_header[i..].starts_with(attr_name)
        {
            let mut j = i + attr_name.len();
            while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                j += 1;
            }
            if j < bytes.len() && bytes[j] == b'=' {
                j += 1;
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
                if j < bytes.len() && (bytes[j] == b'"' || bytes[j] == b'\'') {
                    let quote = bytes[j];
                    j += 1;
                    let val_start = j;
                    while j < bytes.len() && bytes[j] != quote {
                        j += 1;
                    }
                    return Some(tag_header[val_start..j].to_string());
                }
            }
        }
        i += 1;
    }
    None
}

/// Extracts all top-level occurrences of `<tag .../>` or `<tag ...>...</tag>` from `xml`.
pub(crate) fn extract_xml_elements(xml: &str, tag: &str) -> Vec<String> {
    let mut results = Vec::new();
    let open_pat = format!("<{tag}");
    let close_pat = format!("</{tag}>");
    let mut pos = 0;
    while let Some(rel) = xml[pos..].find(&open_pat) {
        let start = pos + rel;
        let after_name = start + open_pat.len();
        let next_ch = xml[after_name..].chars().next();
        if !matches!(next_ch, Some(' ' | '\t' | '\r' | '\n' | '/' | '>')) {
            pos = after_name;
            continue;
        }
        let Some(tag_close_rel) = find_tag_end(&xml[start..]) else {
            break;
        };
        let open_end = start + tag_close_rel;
        if xml[start..open_end].trim_end().ends_with('/') {
            results.push(xml[start..=open_end].to_string());
            pos = open_end + 1;
            continue;
        }
        // Match nested tags of the same name.
        let mut depth = 1usize;
        let mut scan = open_end + 1;
        while depth > 0 && scan < xml.len() {
            let next_open = xml[scan..].find(&open_pat).and_then(|o| {
                let abs = scan + o;
                let ch = xml[abs + open_pat.len()..].chars().next();
                matches!(ch, Some(' ' | '\t' | '\r' | '\n' | '/' | '>')).then_some(abs)
            });
            let next_close = xml[scan..].find(&close_pat).map(|c| scan + c);
            match (next_open, next_close) {
                (Some(o), Some(c)) if o < c => {
                    if let Some(e) = find_tag_end(&xml[o..]) {
                        if !xml[o..o + e].trim_end().ends_with('/') {
                            depth += 1;
                        }
                        scan = o + e + 1;
                    } else {
                        break;
                    }
                }
                (_, Some(c)) => {
                    depth -= 1;
                    scan = c + close_pat.len();
                }
                _ => break,
            }
        }
        if depth == 0 {
            results.push(xml[start..scan].to_string());
            pos = scan;
        } else {
            pos = open_end + 1;
        }
    }
    results
}

struct XmlChild {
    tag: String,
    raw: String,
}

/// Extracts direct child XML elements inside an element body (used for `<application>`).
fn extract_direct_child_elements(inner: &str) -> Vec<XmlChild> {
    let mut children = Vec::new();
    let bytes = inner.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        let Some(rel) = inner[i..].find('<') else {
            break;
        };
        let start = i + rel;
        if inner[start..].starts_with("</")
            || inner[start..].starts_with("<?")
            || inner[start..].starts_with("<!")
        {
            match find_tag_end(&inner[start..]) {
                Some(e) => {
                    i = start + e + 1;
                    continue;
                }
                None => break,
            }
        }
        // Parse tag name
        let name_start = start + 1;
        let mut name_end = name_start;
        while name_end < bytes.len()
            && !bytes[name_end].is_ascii_whitespace()
            && bytes[name_end] != b'/'
            && bytes[name_end] != b'>'
        {
            name_end += 1;
        }
        let tag = inner[name_start..name_end].to_string();
        let Some(open_end_rel) = find_tag_end(&inner[start..]) else {
            break;
        };
        let open_end = start + open_end_rel;
        if inner[start..open_end].trim_end().ends_with('/') {
            children.push(XmlChild {
                tag,
                raw: inner[start..=open_end].to_string(),
            });
            i = open_end + 1;
            continue;
        }
        // Scan until matching closing `</tag>`
        let close_pat = format!("</{tag}>");
        let open_pat = format!("<{tag}");
        let mut depth = 1usize;
        let mut scan = open_end + 1;
        while depth > 0 && scan < inner.len() {
            let next_open = inner[scan..].find(&open_pat).and_then(|o| {
                let abs = scan + o;
                let ch = inner[abs + open_pat.len()..].chars().next();
                matches!(ch, Some(' ' | '\t' | '\r' | '\n' | '/' | '>')).then_some(abs)
            });
            let next_close = inner[scan..].find(&close_pat).map(|c| scan + c);
            match (next_open, next_close) {
                (Some(o), Some(c)) if o < c => {
                    if let Some(e) = find_tag_end(&inner[o..]) {
                        if !inner[o..o + e].trim_end().ends_with('/') {
                            depth += 1;
                        }
                        scan = o + e + 1;
                    } else {
                        break;
                    }
                }
                (_, Some(c)) => {
                    depth -= 1;
                    scan = c + close_pat.len();
                }
                _ => break,
            }
        }
        if depth == 0 {
            children.push(XmlChild {
                tag,
                raw: inner[start..scan].to_string(),
            });
            i = scan;
        } else {
            i = open_end + 1;
        }
    }
    children
}

fn find_tag_end(slice: &str) -> Option<usize> {
    let bytes = slice.as_bytes();
    let mut in_quote: Option<u8> = None;
    for (i, &b) in bytes.iter().enumerate() {
        match in_quote {
            Some(q) if b == q => in_quote = None,
            Some(_) => {}
            None if b == b'"' || b == b'\'' => in_quote = Some(b),
            None if b == b'>' => return Some(i),
            None => {}
        }
    }
    None
}

fn copy_dir_recursive(src: &Path, dst: &Path) -> Result<()> {
    copy_dir_recursive_excluding(src, dst, &[])
}

fn copy_dir_recursive_excluding(src: &Path, dst: &Path, excluded_rel: &[&str]) -> Result<()> {
    if !src.is_dir() {
        return Ok(());
    }
    for entry in WalkDir::new(src).into_iter().filter_map(|e| e.ok()) {
        if let Some(name) = entry.file_name().to_str()
            && (name.ends_with(".meta") || name == ".DS_Store")
        {
            continue;
        }
        let rel = entry.path().strip_prefix(src)?;
        let rel_norm = rel.to_string_lossy().replace('\\', "/");
        if excluded_rel.iter().any(|ex| *ex == rel_norm) {
            continue;
        }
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

// =============================================================================
// Unit Tests
// =============================================================================

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn edm4u_xml_parses_repos_packages_exclusions_and_dedupes() {
        let xml = r#"
        <dependencies>
          <androidPackages>
            <repositories>
              <repository>https://maven.google.com</repository>
              <repository>Assets/GeneratedLocalRepo/Firebase/m2repository</repository>
            </repositories>
            <androidPackage spec="com.google.firebase:firebase-analytics:22.0.0">
              <repositories>
                <repository>https://artifacts.applovin.com/android</repository>
              </repositories>
              <exclude>
                <group>com.android.support</group>
                <module>support-v4</module>
              </exclude>
            </androidPackage>
            <androidPackage spec="com.google.firebase:firebase-analytics:[22.1.2]" />
            <androidPackage spec="com.appsflyer:af-android-sdk:6.15.0" />
          </androidPackages>
        </dependencies>
        "#;
        let project_root = Path::new("/tmp/test-unity-proj");
        let mut res = EdmResolution::default();
        parse_edm4u_xml_into(xml, project_root, &mut res).unwrap();

        assert!(res.repositories.contains("https://maven.google.com"));
        assert!(
            res.repositories
                .contains("https://artifacts.applovin.com/android")
        );
        assert!(res.repositories.iter().any(|r| {
            r.starts_with("file://")
                && r.ends_with("Assets/GeneratedLocalRepo/Firebase/m2repository")
        }));

        let fb = res
            .packages
            .get("com.google.firebase:firebase-analytics")
            .expect("firebase package");
        assert_eq!(fb.version, "22.1.2");
        assert!(fb.exclusions.contains(&EdmExclusion {
            group: Some("com.android.support".into()),
            module: Some("support-v4".into()),
        }));
        let af = res
            .packages
            .get("com.appsflyer:af-android-sdk")
            .expect("appsflyer package");
        assert_eq!(af.version, "6.15.0");
    }

    #[test]
    fn google_services_json_generates_firebase_values_xml() {
        let sample = r#"{
            "project_info": {
                "project_number": "1234567890",
                "firebase_url": "https://demo-app.firebaseio.com",
                "project_id": "demo-app-id",
                "storage_bucket": "demo-app.appspot.com"
            },
            "client": [
                {
                    "client_info": {
                        "mobilesdk_app_id": "1:1234567890:android:abcdef123456",
                        "android_client_info": {
                            "package_name": "com.example.other"
                        }
                    },
                    "api_key": [{ "current_key": "OTHER_KEY" }]
                },
                {
                    "client_info": {
                        "mobilesdk_app_id": "1:1234567890:android:999999888888",
                        "android_client_info": {
                            "package_name": "com.example.sdkcompat"
                        }
                    },
                    "oauth_client": [
                        { "client_id": "web-client-123.apps.googleusercontent.com", "client_type": 3 }
                    ],
                    "api_key": [{ "current_key": "AIzaSyTestApiKey&1" }]
                }
            ]
        }"#;
        let xml = generate_google_services_xml_from_str(sample, "com.example.sdkcompat").unwrap();
        assert!(xml.contains(
            "<string name=\"google_app_id\" translatable=\"false\">1:1234567890:android:999999888888</string>"
        ));
        assert!(xml.contains(
            "<string name=\"gcm_defaultSenderId\" translatable=\"false\">1234567890</string>"
        ));
        assert!(
            xml.contains("<string name=\"project_id\" translatable=\"false\">demo-app-id</string>")
        );
        assert!(xml.contains(
            "<string name=\"google_api_key\" translatable=\"false\">AIzaSyTestApiKey&amp;1</string>"
        ));
        assert!(xml.contains(
            "<string name=\"default_web_client_id\" translatable=\"false\">web-client-123.apps.googleusercontent.com</string>"
        ));
    }

    #[test]
    fn manifest_merger_handles_multiline_providers_deeplinks_and_placeholders() {
        let sdk_manifest = r#"<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android"
    package="com.example.sdk">
    <uses-permission android:name="android.permission.INTERNET" />
    <queries>
        <intent>
            <action android:name="android.intent.action.VIEW" />
        </intent>
    </queries>
    <application>
        <meta-data android:name="applovin.sdk.key" android:value="TEST_KEY" />
        <provider
            android:name="com.example.MockInitProvider"
            android:authorities="${applicationId}.mockinitprovider"
            android:exported="false">
            <meta-data android:name="init.mode" android:value="auto" />
        </provider>
        <activity android:name="com.example.DeepLinkActivity" android:exported="true">
            <intent-filter>
                <action android:name="android.intent.action.VIEW" />
                <category android:name="android.intent.category.DEFAULT" />
                <data android:scheme="myapp" android:host="open" />
            </intent-filter>
        </activity>
        <receiver android:name="com.example.InstallReceiver" android:exported="true" />
        <service android:name="com.example.PushService" android:exported="false" />
    </application>
</manifest>
"#;
        let direct_opts = ManifestMergeOptions {
            package_name: "com.studio.demo",
            version_name: "1.2.3",
            version_code: 42,
            min_sdk: 24,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            for_gradle_agp8: false,
            plugin_manifests: &[],
        };
        let direct = merge_manifest_strings(&direct_opts, &[sdk_manifest.to_string()]).unwrap();
        assert!(direct.contains("android:authorities=\"com.studio.demo.mockinitprovider\""));
        assert!(direct.contains("<queries>"));
        assert!(direct.contains("com.example.DeepLinkActivity"));
        assert!(direct.contains("android:scheme=\"myapp\""));
        assert!(direct.contains("com.example.InstallReceiver"));
        assert!(direct.contains("com.example.PushService"));
        assert!(direct.contains("applovin.sdk.key"));
        assert!(direct.contains("package=\"com.studio.demo\""));

        let gradle_opts = ManifestMergeOptions {
            for_gradle_agp8: true,
            ..direct_opts
        };
        let gradle = merge_manifest_strings(&gradle_opts, &[sdk_manifest.to_string()]).unwrap();
        assert!(gradle.contains("android:authorities=\"${applicationId}.mockinitprovider\""));
        assert!(!gradle.contains("package=\"com.studio.demo\""));
        assert!(!gradle.contains("<uses-sdk"));
    }

    #[test]
    fn strip_manifest_package_attr_removes_only_package() {
        let xml = "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"\n    package=\"com.example.lib\">\n    <application />\n</manifest>";
        assert_eq!(
            extract_manifest_package(xml).as_deref(),
            Some("com.example.lib")
        );
        let stripped = strip_manifest_package_attr(xml);
        assert!(!stripped.contains("package="));
        assert!(stripped.contains("xmlns:android="));
    }

    #[test]
    fn plugin_importer_meta_filters_android_abi_and_preload() {
        let dir =
            std::env::temp_dir().join(format!("unbound-android-meta-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let plugins_dir = dir.join("Assets/Plugins/Android");
        fs::create_dir_all(&plugins_dir).unwrap();

        let arm64_so = plugins_dir.join("libcustom_arm64.so");
        fs::write(&arm64_so, b"\x7fELF").unwrap();
        fs::write(
            plugins_dir.join("libcustom_arm64.so.meta"),
            r#"fileFormatVersion: 2
guid: 11111111111111111111111111111111
PluginImporter:
  isPreloaded: 1
  platformData:
    Any:
      enabled: 0
    Android:
      enabled: 1
      settings:
        CPU: ARM64
"#,
        )
        .unwrap();

        let disabled_so = plugins_dir.join("libdisabled.so");
        fs::write(&disabled_so, b"\x7fELF").unwrap();
        fs::write(
            plugins_dir.join("libdisabled.so.meta"),
            r#"fileFormatVersion: 2
guid: 22222222222222222222222222222222
PluginImporter:
  isPreloaded: 0
  platformData:
    Any:
      enabled: 0
    Android:
      enabled: 0
      settings:
        CPU: ARM64
"#,
        )
        .unwrap();

        let armv7_so = plugins_dir.join("libarmv7.so");
        fs::write(&armv7_so, b"\x7fELF").unwrap();
        fs::write(
            plugins_dir.join("libarmv7.so.meta"),
            r#"fileFormatVersion: 2
guid: 33333333333333333333333333333333
PluginImporter:
  isPreloaded: 0
  platformData:
    Any:
      enabled: 0
    Android:
      enabled: 1
      settings:
        CPU: ARMv7
"#,
        )
        .unwrap();

        assert_eq!(
            inspect_native_so_for_android(&dir, &arm64_so),
            Some(("arm64-v8a", true))
        );
        assert_eq!(inspect_native_so_for_android(&dir, &disabled_so), None);
        assert_eq!(
            inspect_native_so_for_android(&dir, &armv7_so),
            Some(("armeabi-v7a", false))
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn androidlib_collection_discovers_namespace_manifest_and_sources() {
        let dir =
            std::env::temp_dir().join(format!("unbound-androidlib-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let lib_dir = dir.join("Assets/Plugins/Android/MockFirebase.androidlib");
        fs::create_dir_all(lib_dir.join("res/values")).unwrap();
        fs::create_dir_all(lib_dir.join("libs/arm64-v8a")).unwrap();
        fs::write(
            lib_dir.join("AndroidManifest.xml"),
            r#"<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="com.mock.firebase">
    <application>
        <provider android:name="com.mock.firebase.InitProvider"
            android:authorities="${applicationId}.mockfirebaseinitprovider"
            android:exported="false" />
    </application>
</manifest>"#,
        )
        .unwrap();
        fs::write(
            lib_dir.join("res/values/mock.xml"),
            "<resources><string name=\"mock_key\">ok</string></resources>",
        )
        .unwrap();
        fs::write(lib_dir.join("libs/arm64-v8a/libfbmock.so"), b"\x7fELF").unwrap();

        let wanted: BTreeSet<&str> = ["arm64-v8a"].into_iter().collect();
        let lib = collect_androidlib_module(&dir, &lib_dir, &wanted, &dir.join("tmp"), 0).unwrap();
        assert_eq!(lib.namespace, "com.mock.firebase");
        assert!(lib.manifest.is_some());
        assert!(lib.res_dir.is_some());
        assert_eq!(lib.native_libs.get("arm64-v8a").map(Vec::len), Some(1));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn copy_dir_recursive_skips_unity_meta_files() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-android-copydir-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let src = dir.join("src/values");
        let dst = dir.join("dst");
        fs::create_dir_all(&src).unwrap();
        fs::write(src.join("strings.xml"), "<resources/>").unwrap();
        fs::write(src.join("strings.xml.meta"), "guid: 1234").unwrap();
        fs::write(src.join(".DS_Store"), "junk").unwrap();

        copy_dir_recursive(&dir.join("src"), &dst).unwrap();
        assert!(dst.join("values/strings.xml").is_file());
        assert!(!dst.join("values/strings.xml.meta").exists());
        assert!(!dst.join("values/.DS_Store").exists());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn stage_local_maven_repositories_converts_srcaar_to_aar() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-android-srcaar-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let m2 = dir.join("m2repository/com/example/sdk/1.0.0");
        fs::create_dir_all(&m2).unwrap();
        fs::write(m2.join("sdk-1.0.0.srcaar"), b"PK\x03\x04dummy").unwrap();
        fs::write(m2.join("sdk-1.0.0.srcaar.meta"), "guid: abcd").unwrap();
        fs::write(
            m2.join("sdk-1.0.0.pom"),
            "\u{feff}<?xml version=\"1.0\"?><project><packaging>srcaar</packaging></project>",
        )
        .unwrap();

        let gradle_out = dir.join("gradle");
        fs::create_dir_all(&gradle_out).unwrap();
        let mut repos = BTreeSet::new();
        repos.insert(format!(
            "file://{}",
            dir.join("m2repository").to_string_lossy()
        ));
        repos.insert("https://maven.google.com".to_string());

        let ordered = stage_local_maven_repositories(&gradle_out, &repos).unwrap();
        assert_eq!(ordered.len(), 2);
        assert!(ordered[0].contains("local-m2repository"));
        assert_eq!(ordered[1], "https://maven.google.com");

        let staged_aar = gradle_out.join("local-m2repository/com/example/sdk/1.0.0/sdk-1.0.0.aar");
        let staged_pom = gradle_out.join("local-m2repository/com/example/sdk/1.0.0/sdk-1.0.0.pom");
        assert!(staged_aar.is_file());
        assert!(
            !gradle_out
                .join("local-m2repository/com/example/sdk/1.0.0/sdk-1.0.0.srcaar.meta")
                .exists()
        );
        let pom_text = fs::read_to_string(staged_pom).unwrap();
        assert!(pom_text.contains("<packaging>aar</packaging>"));
        assert!(!pom_text.starts_with('\u{feff}'));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn manifest_merger_preserves_property_and_adds_exported_on_launcher() {
        let project_manifest = "\u{feff}<?xml version=\"1.0\" encoding=\"utf-8\"?>
<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\" xmlns:tools=\"http://schemas.android.com/tools\">
  <uses-permission android:name=\"android.permission.INTERNET\" />
  <application>
    <activity android:name=\"com.unity3d.player.UnityPlayerActivity\">
      <intent-filter>
        <action android:name=\"android.intent.action.MAIN\" />
        <category android:name=\"android.intent.category.LAUNCHER\" />
      </intent-filter>
    </activity>
    <property android:name=\"android.adservices.AD_SERVICES_CONFIG\" android:resource=\"@xml/ga_ad_services_config\" tools:replace=\"android:resource\" />
  </application>
</manifest>";
        let opts = ManifestMergeOptions {
            package_name: "com.example.game",
            version_name: "1.0",
            version_code: 1,
            min_sdk: 24,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            for_gradle_agp8: true,
            plugin_manifests: &[],
        };
        let merged = merge_manifest_strings(&opts, &[project_manifest.to_string()]).unwrap();
        assert!(merged.contains("android.permission.INTERNET"));
        assert!(merged.contains("android:exported=\"true\""));
        assert!(merged.contains("android.app.lib_name"));
        assert!(merged.contains("android.adservices.AD_SERVICES_CONFIG"));
        assert!(merged.contains("tools:replace=\"android:resource\""));
    }

    #[test]
    fn legacy_plugin_importer_v2_platform_data_detects_android_enabled() {
        let meta = r#"fileFormatVersion: 2
guid: 44f4150f398dc4f22b230f8c74866383
PluginImporter:
  serializedVersion: 2
  platformData:
    data:
      first:
        '': Any
      second:
        enabled: 0
        settings: {}
    data:
      first:
        Android: Android
      second:
        enabled: 1
        settings:
          CPU: ARM64
    data:
      first:
        iPhone: iOS
      second:
        enabled: 0
        settings: {}
"#;
        assert_eq!(
            parse_legacy_plugin_platform_enabled(meta, "Android"),
            Some(true)
        );
    }

    #[test]
    fn android_app_icon_mipmap_resizing_and_manifest_icon_wiring() {
        let dir =
            std::env::temp_dir().join(format!("unbound-android-icon-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets/Icons");
        let res_stage = dir.join("stage/res");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&res_stage).unwrap();

        // Create a 256x256 RGBA PNG with a transparent corner to verify RGBA preservation.
        let src_png = assets.join("launcher.png");
        let mut rgba = image::RgbaImage::from_pixel(256, 256, image::Rgba([40, 140, 240, 255]));
        rgba.put_pixel(0, 0, image::Rgba([0, 0, 0, 0]));
        rgba.save_with_format(&src_png, image::ImageFormat::Png)
            .unwrap();
        let guid = "1234567890abcdef1234567890abcdef";
        fs::write(
            assets.join("launcher.png.meta"),
            format!("fileFormatVersion: 2\nguid: {guid}\n"),
        )
        .unwrap();

        assert_eq!(
            resolve_icon_path_by_guid(&dir, guid).as_deref(),
            Some(src_png.as_path())
        );
        stage_android_app_icons_from_file(&src_png, &res_stage).unwrap();
        for &(bucket, expected_px) in ANDROID_MIPMAP_SIZES {
            let icon_path = res_stage.join(bucket).join("ic_launcher.png");
            assert!(icon_path.is_file(), "missing {bucket}/ic_launcher.png");
            let decoded = image::open(&icon_path).unwrap();
            assert_eq!(decoded.width(), expected_px);
            assert_eq!(decoded.height(), expected_px);
            assert!(decoded.color().has_alpha());
        }

        // Manifest emits android:icon="@mipmap/ic_launcher", VIBRATE permission, version, orientation.
        let with_icon = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.ux",
                version_name: "2.1.0",
                version_code: 19,
                min_sdk: 24,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: AndroidDisplayManifestConfig::default(),
                has_app_icon: true,
                for_gradle_agp8: false,
                plugin_manifests: &[],
            },
            &[],
        )
        .unwrap();
        assert!(with_icon.contains("android:icon=\"@mipmap/ic_launcher\""));
        assert!(with_icon.contains("android:screenOrientation=\"sensorLandscape\""));
        assert!(with_icon.contains("android:versionCode=\"19\""));
        assert!(with_icon.contains("android:versionName=\"2.1.0\""));
        assert!(with_icon.contains("android.permission.VIBRATE"));
        assert!(with_icon.contains("android.permission.ACCESS_NETWORK_STATE"));

        // Control: when no app icon is configured, manifest omits android:icon cleanly
        // (even if a legacy Unity template manifest referenced `@drawable/app_icon`).
        let legacy_template = r#"<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application android:icon="@drawable/app_icon" />
</manifest>"#;
        let without_icon = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.ux",
                version_name: "2.1.0",
                version_code: 19,
                min_sdk: 24,
                target_sdk: 35,
                screen_orientation: "portrait",
                is_game: true,
                display: AndroidDisplayManifestConfig::default(),
                has_app_icon: false,
                for_gradle_agp8: false,
                plugin_manifests: &[],
            },
            &[legacy_template.to_string()],
        )
        .unwrap();
        assert!(!without_icon.contains("android:icon="));

        let with_icon_override = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.ux",
                version_name: "2.1.0",
                version_code: 19,
                min_sdk: 24,
                target_sdk: 35,
                screen_orientation: "portrait",
                is_game: true,
                display: AndroidDisplayManifestConfig::default(),
                has_app_icon: true,
                for_gradle_agp8: false,
                plugin_manifests: &[],
            },
            &[legacy_template.to_string()],
        )
        .unwrap();
        assert!(with_icon_override.contains("android:icon=\"@mipmap/ic_launcher\""));
        assert!(!with_icon_override.contains("@drawable/app_icon"));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn android_scan_roots_deduplicates_embedded_packages_under_packages_dir() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-android-scan-roots-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let embedded_pkg = dir.join("Packages/com.example.embedded@1.0.0");
        let cached_pkg = dir.join("Library/PackageCache/com.example.cached@1.0.0");
        let nested_child = dir.join("External/Group/Child");
        let nested_parent = dir.join("External/Group");
        let builtin_pkg = dir.join("ExternalBuiltin/com.unity.modules.ai");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&embedded_pkg).unwrap();
        fs::create_dir_all(&cached_pkg).unwrap();
        fs::create_dir_all(&nested_child).unwrap();
        fs::create_dir_all(&builtin_pkg).unwrap();

        let mk_pkg = |name: &str,
                      root: PathBuf,
                      source: unbound_project::packages::PackageSource|
         -> unbound_project::packages::Package {
            unbound_project::packages::Package {
                name: name.to_string(),
                version: "1.0.0".to_string(),
                root,
                source,
                testable: false,
                replaces: None,
                replaced_requested_version: None,
                compat_version: None,
                compat: None,
            }
        };

        let packages = vec![
            mk_pkg(
                "com.example.embedded",
                embedded_pkg.clone(),
                unbound_project::packages::PackageSource::Embedded,
            ),
            mk_pkg(
                "com.example.cached",
                cached_pkg.clone(),
                unbound_project::packages::PackageSource::Registry,
            ),
            // Child listed before ancestor: ancestor must replace child cleanly.
            mk_pkg(
                "com.example.child",
                nested_child.clone(),
                unbound_project::packages::PackageSource::Local,
            ),
            mk_pkg(
                "com.example.parent",
                nested_parent.clone(),
                unbound_project::packages::PackageSource::Local,
            ),
            mk_pkg(
                "com.unity.modules.ai",
                builtin_pkg.clone(),
                unbound_project::packages::PackageSource::BuiltIn,
            ),
        ];

        let roots = collect_android_scan_roots(&dir, &packages);
        let canon_roots: Vec<PathBuf> =
            roots.iter().map(|r| fs::canonicalize(r).unwrap()).collect();
        assert_eq!(canon_roots.len(), 4);
        assert!(canon_roots.contains(&fs::canonicalize(&assets).unwrap()));
        assert!(canon_roots.contains(&fs::canonicalize(dir.join("Packages")).unwrap()));
        assert!(canon_roots.contains(&fs::canonicalize(&cached_pkg).unwrap()));
        assert!(canon_roots.contains(&fs::canonicalize(&nested_parent).unwrap()));
        assert!(!canon_roots.contains(&fs::canonicalize(&embedded_pkg).unwrap()));
        assert!(!canon_roots.contains(&fs::canonicalize(&nested_child).unwrap()));
        assert!(!canon_roots.contains(&fs::canonicalize(&builtin_pkg).unwrap()));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn unity_theme_selector_styles_xml_and_partial_or_qualified_overrides() {
        let defaults = default_unity_android_styles_xml();
        assert!(defaults.contains("name=\"BaseUnityTheme\""));
        assert!(defaults.contains("name=\"UnityThemeSelector\""));
        assert!(defaults.contains("name=\"UnityThemeSelector.Translucent\""));

        let dir = std::env::temp_dir().join(format!(
            "unbound-android-styles-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let values = dir.join("res/values");
        let values_v28 = dir.join("res/values-v28");
        fs::create_dir_all(&values).unwrap();
        fs::create_dir_all(&values_v28).unwrap();

        // Commented-out style and qualified values-v28 override must not suppress base values defaults.
        fs::write(
            values.join("strings.xml"),
            "<resources><!-- <style name=\"UnityThemeSelector\" parent=\"BaseUnityTheme\" /> --><string name=\"UnityThemeSelector\">not a style</string></resources>",
        )
        .unwrap();
        fs::write(
            values_v28.join("styles.xml"),
            "<resources><style name=\"UnityThemeSelector\" parent=\"BaseUnityTheme\" /></resources>",
        )
        .unwrap();
        let all_missing = generate_missing_unity_android_styles_xml(&[dir.join("res")]).unwrap();
        assert!(all_missing.contains("name=\"BaseUnityTheme\""));
        assert!(all_missing.contains("name=\"UnityThemeSelector\""));
        assert!(all_missing.contains("name=\"UnityThemeSelector.Translucent\""));

        // Partial override with whitespace around '=' emits only the remaining missing styles.
        fs::write(
            values.join("custom_styles.xml"),
            "<resources><style name = 'BaseUnityTheme' parent=\"android:Theme.Black\" /></resources>",
        )
        .unwrap();
        let partial = generate_missing_unity_android_styles_xml(&[dir.join("res")]).unwrap();
        assert!(!partial.contains("name=\"BaseUnityTheme\""));
        assert!(partial.contains("name=\"UnityThemeSelector\""));
        assert!(partial.contains("name=\"UnityThemeSelector.Translucent\""));

        // Defining all three in base values/ suppresses generation completely.
        fs::write(values.join("custom_styles.xml"), defaults).unwrap();
        assert!(generate_missing_unity_android_styles_xml(&[dir.join("res")]).is_none());

        // Verify Gradle project generation emits `:unbound_compat` fallback styles and orders
        // `:unbound_compat` after `.androidlib` subprojects and EDM4U dependencies.
        let gradle_out = dir.join("gradle-out");
        let stage_assets = dir.join("stage/assets");
        let stage_java = dir.join("stage/java");
        let stage_libs = dir.join("stage/libs");
        let stage_res = dir.join("stage/res");
        fs::create_dir_all(&stage_assets).unwrap();
        fs::create_dir_all(&stage_java).unwrap();
        fs::create_dir_all(&stage_libs).unwrap();
        fs::create_dir_all(&stage_res).unwrap();
        let toolchain = AndroidToolchain {
            sdk_root: dir.clone(),
            ndk_root: PathBuf::new(),
            ndk_llvm_bin: PathBuf::new(),
            build_tools: PathBuf::new(),
            aapt2: PathBuf::new(),
            d8: PathBuf::new(),
            zipalign: PathBuf::new(),
            apksigner: PathBuf::new(),
            android_jar: PathBuf::new(),
            target_sdk: 35,
            javac: PathBuf::new(),
            java: PathBuf::new(),
            keytool: PathBuf::new(),
            java_home: None,
            bundletool_jar: None,
            gradle: None,
        };
        let mut plugins = AndroidSdkPlugins::default();
        plugins.androidlibs.push(AndroidLibModule {
            module_name: "androidlib_0_Custom".to_string(),
            namespace: "com.example.custom".to_string(),
            manifest: None,
            res_dir: None,
            assets_dir: None,
            jars: Vec::new(),
            aars: Vec::new(),
            java_sources: Vec::new(),
            kotlin_sources: Vec::new(),
            native_libs: BTreeMap::new(),
        });
        plugins.edm.packages.insert(
            "com.example:sdk".to_string(),
            EdmAndroidPackage {
                group: "com.example".to_string(),
                artifact: "sdk".to_string(),
                version: "1.0.0".to_string(),
                exclusions: BTreeSet::new(),
                repositories: BTreeSet::new(),
            },
        );
        generate_gradle_project(&GradleProjectConfig {
            out_dir: &gradle_out,
            package_name: "com.example.demo",
            product_name: "Demo",
            version_name: "1.0",
            version_code: 1,
            unity_version: "6000.0.71f1",
            min_sdk: 24,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            abis: &[AndroidAbi::Arm64V8a],
            toolchain: &toolchain,
            res_stage: &stage_res,
            java_stage: &stage_java,
            lib_stage: &stage_libs,
            assets_stage: &stage_assets,
            plugins: &plugins,
            signing: None,
        })
        .unwrap();
        let compat_styles =
            fs::read_to_string(gradle_out.join("unbound_compat/src/main/res/values/styles.xml"))
                .unwrap();
        assert!(compat_styles.contains("name=\"UnityThemeSelector\""));
        let app_gradle = fs::read_to_string(gradle_out.join("app/build.gradle")).unwrap();
        let sub_pos = app_gradle
            .find("implementation project(':androidlib_0_Custom')")
            .unwrap();
        let edm_pos = app_gradle
            .find("implementation(\"com.example:sdk:1.0.0\")")
            .unwrap();
        let compat_pos = app_gradle
            .find("implementation project(':unbound_compat')")
            .unwrap();
        assert!(compat_pos > sub_pos);
        assert!(compat_pos > edm_pos);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn android_plugin_rescan_reflects_meta_activation_and_deactivation() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-android-plugin-rescan-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let debug_dir = dir.join("Assets/Audio/Plugins/Android/arm64-v8a/Debug");
        let profile_dir = dir.join("Assets/Audio/Plugins/Android/arm64-v8a/Profile");
        let aar_extract = dir.join("aar-extract");
        fs::create_dir_all(&debug_dir).unwrap();
        fs::create_dir_all(&profile_dir).unwrap();

        let debug_so = debug_dir.join("libSoundEngine.so");
        let profile_so = profile_dir.join("libSoundEngine.so");
        fs::write(&debug_so, b"\x7fELF").unwrap();
        fs::write(&profile_so, b"\x7fELF").unwrap();

        let meta_for = |guid: &str, enabled: u8| {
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
                    "    Android:\n",
                    "      enabled: {enabled}\n",
                    "      settings:\n",
                    "        CPU: ARM64\n",
                    "    Any:\n",
                    "      enabled: 0\n",
                    "      settings: {{}}\n",
                    "  userData: \n",
                    "  assetBundleName: \n",
                    "  assetBundleVariant: \n",
                ),
                guid = guid,
                enabled = enabled,
            )
        };

        fs::write(
            format!("{}.meta", debug_so.display()),
            meta_for("11111111111111111111111111111111", 1),
        )
        .unwrap();
        fs::write(
            format!("{}.meta", profile_so.display()),
            meta_for("22222222222222222222222222222222", 0),
        )
        .unwrap();

        let before =
            collect_android_sdk_plugins_for_roots(&dir, &[], &[AndroidAbi::Arm64V8a], &aar_extract)
                .unwrap();
        let before_libs = before.direct_native_libs.get("arm64-v8a").unwrap();
        assert_eq!(before_libs, &vec![debug_so.clone()]);

        // Simulate preprocess PluginImporter.SaveAndReimport() activating Profile and deactivating Debug.
        fs::write(
            format!("{}.meta", debug_so.display()),
            meta_for("11111111111111111111111111111111", 0),
        )
        .unwrap();
        fs::write(
            format!("{}.meta", profile_so.display()),
            meta_for("22222222222222222222222222222222", 1),
        )
        .unwrap();

        let after =
            collect_android_sdk_plugins_for_roots(&dir, &[], &[AndroidAbi::Arm64V8a], &aar_extract)
                .unwrap();
        let after_libs = after.direct_native_libs.get("arm64-v8a").unwrap();
        assert_eq!(after_libs, &vec![profile_so.clone()]);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn gradle_launcher_jar_discovery_and_command_construction() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_gradle_launcher_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let lib_dir = dir.join("lib");
        let java_bin_dir = dir.join("jdk/bin");
        fs::create_dir_all(&lib_dir).unwrap();
        fs::create_dir_all(&java_bin_dir).unwrap();

        let jar_old = lib_dir.join("gradle-launcher-8.7.jar");
        let jar_new = lib_dir.join("gradle-launcher-8.13.jar");
        let unrelated = lib_dir.join("gradle-core-8.13.jar");
        fs::write(&jar_old, b"old").unwrap();
        fs::write(&jar_new, b"new").unwrap();
        fs::write(&unrelated, b"core").unwrap();

        let found = find_gradle_launcher_jar(&lib_dir).expect("should find gradle-launcher jar");
        assert_eq!(found, jar_new);

        let java_name = if cfg!(windows) { "java.exe" } else { "java" };
        let fake_java = java_bin_dir.join(java_name);
        fs::write(&fake_java, b"").unwrap();
        let jar_cmd = build_gradle_command(&found, Some(&dir.join("jdk")));
        assert_eq!(jar_cmd.get_program(), fake_java.as_os_str());
        let args: Vec<String> = jar_cmd
            .get_args()
            .map(|a| a.to_string_lossy().into_owned())
            .collect();
        assert_eq!(
            args,
            vec![
                "-Xmx4096m".to_string(),
                "-classpath".to_string(),
                found.to_string_lossy().into_owned(),
                "org.gradle.launcher.GradleMain".to_string(),
            ]
        );

        let bin_path = dir.join("bin/gradle");
        let bin_cmd = build_gradle_command(&bin_path, Some(&dir.join("jdk")));
        assert_eq!(bin_cmd.get_program(), bin_path.as_os_str());
        assert_eq!(bin_cmd.get_args().count(), 0);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn main_template_extra_dependencies_preserve_configs_and_skip_resolver_block() {
        let template = r#"
buildscript {
    dependencies {
        classpath 'com.android.tools.build:gradle:8.7.2'
    }
}
dependencies {
    implementation fileTree(dir: 'libs', include: ['*.jar'])
    implementation 'androidx.work:work-runtime:2.9.0'
    api("com.example:api-lib:1.2.3")
    compileOnly 'com.example:compile-only:0.5.0'
    runtimeOnly "com.example:runtime-only:3.0.1"
    implementation "com.example:interpolated:${someVar}"
    // Android Resolver Dependencies Start
    implementation 'com.resolved:by-edm:4.0.0'
    // Android Resolver Dependencies End
    // implementation 'com.commented:out:1.0.0'
    /* implementation 'com.block.inline:ignored:1.0.0' */
    /*
     * implementation 'com.google.firebase:firebase-crashlytics-unity:12.10.1'
     * }
     */
    /* active after inline comment */ implementation 'com.example:after-block-comment:2.0.0'
    implementation 'androidx.work:work-runtime:2.9.1'
}
"#;
        let deps = extract_main_template_extra_dependencies(template);
        assert_eq!(
            deps,
            vec![
                (
                    "implementation".to_string(),
                    "androidx.work".to_string(),
                    "work-runtime".to_string(),
                    "2.9.0".to_string(),
                ),
                (
                    "implementation".to_string(),
                    "com.example".to_string(),
                    "api-lib".to_string(),
                    "1.2.3".to_string(),
                ),
                (
                    "compileOnly".to_string(),
                    "com.example".to_string(),
                    "compile-only".to_string(),
                    "0.5.0".to_string(),
                ),
                (
                    "runtimeOnly".to_string(),
                    "com.example".to_string(),
                    "runtime-only".to_string(),
                    "3.0.1".to_string(),
                ),
                (
                    "implementation".to_string(),
                    "com.example".to_string(),
                    "after-block-comment".to_string(),
                    "2.0.0".to_string(),
                ),
            ]
        );
        assert!(!has_firebase_crashlytics(
            &AndroidSdkPlugins::default(),
            &deps
        ));
    }

    #[test]
    fn crashlytics_fallback_build_id_xml_is_emitted_only_when_crashlytics_is_present() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_crashlytics_build_id_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let stage_res = dir.join("stage_res");
        let stage_java = dir.join("stage_java");
        let stage_libs = dir.join("stage_libs");
        let stage_assets = dir.join("stage_assets");
        fs::create_dir_all(&stage_res).unwrap();
        fs::create_dir_all(&stage_java).unwrap();
        fs::create_dir_all(&stage_libs).unwrap();
        fs::create_dir_all(&stage_assets).unwrap();
        let toolchain = AndroidToolchain {
            sdk_root: dir.join("sdk"),
            ndk_root: PathBuf::new(),
            ndk_llvm_bin: PathBuf::new(),
            build_tools: PathBuf::new(),
            aapt2: PathBuf::new(),
            d8: PathBuf::new(),
            zipalign: PathBuf::new(),
            apksigner: PathBuf::new(),
            android_jar: PathBuf::new(),
            target_sdk: 35,
            javac: PathBuf::new(),
            java: PathBuf::new(),
            keytool: PathBuf::new(),
            java_home: None,
            bundletool_jar: None,
            gradle: None,
        };

        // Control: project without Crashlytics does not emit crashlytics_build_id.xml.
        let out_plain = dir.join("gradle_plain");
        let plain_plugins = AndroidSdkPlugins::default();
        generate_gradle_project(&GradleProjectConfig {
            out_dir: &out_plain,
            package_name: "com.example.plain",
            product_name: "Plain",
            version_name: "1.0.0",
            version_code: 1,
            unity_version: "6000.0.71f1",
            min_sdk: 24,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            abis: &[AndroidAbi::Arm64V8a],
            toolchain: &toolchain,
            res_stage: &stage_res,
            java_stage: &stage_java,
            lib_stage: &stage_libs,
            assets_stage: &stage_assets,
            plugins: &plain_plugins,
            signing: None,
        })
        .unwrap();
        assert!(
            !out_plain
                .join("unbound_compat/src/main/res/values/crashlytics_build_id.xml")
                .exists()
        );

        // Project with Crashlytics in EDM4U emits fallback strings in `:unbound_compat`.
        let out_crash = dir.join("gradle_crashlytics");
        let mut crash_plugins = AndroidSdkPlugins::default();
        crash_plugins.edm.packages.insert(
            "com.google.firebase:firebase-crashlytics-unity".to_string(),
            EdmAndroidPackage {
                group: "com.google.firebase".to_string(),
                artifact: "firebase-crashlytics-unity".to_string(),
                version: "12.10.1".to_string(),
                exclusions: BTreeSet::new(),
                repositories: BTreeSet::new(),
            },
        );
        generate_gradle_project(&GradleProjectConfig {
            out_dir: &out_crash,
            package_name: "com.example.crash",
            product_name: "Crash",
            version_name: "2.1.0",
            version_code: 42,
            unity_version: "6000.0.71f1",
            min_sdk: 24,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            abis: &[AndroidAbi::Arm64V8a],
            toolchain: &toolchain,
            res_stage: &stage_res,
            java_stage: &stage_java,
            lib_stage: &stage_libs,
            assets_stage: &stage_assets,
            plugins: &crash_plugins,
            signing: None,
        })
        .unwrap();
        let xml = fs::read_to_string(
            out_crash.join("unbound_compat/src/main/res/values/crashlytics_build_id.xml"),
        )
        .unwrap();
        assert!(xml.contains("name=\"com.crashlytics.android.build_id\""));
        assert!(xml.contains("name=\"com.google.firebase.crashlytics.mapping_file_id\""));
        assert!(xml.contains("name=\"com.google.firebase.crashlytics.unity_version\""));
        assert!(xml.contains(">6000.0.71f1</string>"));
        // Deterministic across identical inputs.
        assert_eq!(
            xml,
            generate_crashlytics_build_id_xml("com.example.crash", "2.1.0", 42, "6000.0.71f1")
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn gradle_android_resources_preserves_underscore_asset_directories() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_ignore_assets_pattern_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let stage_res = dir.join("stage_res");
        let stage_java = dir.join("stage_java");
        let stage_libs = dir.join("stage_libs");
        let stage_assets = dir.join("stage_assets");
        fs::create_dir_all(stage_assets.join("unbound/assets/Assets/_Project/Resources")).unwrap();
        fs::write(
            stage_assets.join("unbound/assets/Assets/_Project/Resources/data.txt"),
            "ok",
        )
        .unwrap();
        fs::create_dir_all(&stage_res).unwrap();
        fs::create_dir_all(&stage_java).unwrap();
        fs::create_dir_all(&stage_libs).unwrap();

        let lib_src = dir.join("Sample.androidlib");
        fs::create_dir_all(lib_src.join("assets/_Data")).unwrap();
        fs::write(lib_src.join("assets/_Data/item.txt"), "ok").unwrap();
        fs::write(
            lib_src.join("AndroidManifest.xml"),
            "<manifest package=\"com.example.samplelib\" />",
        )
        .unwrap();

        let mut plugins = AndroidSdkPlugins::default();
        plugins.androidlibs.push(AndroidLibModule {
            module_name: "androidlib_sample".to_string(),
            namespace: "com.example.samplelib".to_string(),
            manifest: Some(lib_src.join("AndroidManifest.xml")),
            res_dir: None,
            assets_dir: Some(lib_src.join("assets")),
            java_sources: Vec::new(),
            kotlin_sources: Vec::new(),
            jars: Vec::new(),
            aars: Vec::new(),
            native_libs: BTreeMap::new(),
        });

        let toolchain = AndroidToolchain {
            sdk_root: dir.join("sdk"),
            ndk_root: PathBuf::new(),
            ndk_llvm_bin: PathBuf::new(),
            build_tools: PathBuf::new(),
            aapt2: PathBuf::new(),
            d8: PathBuf::new(),
            zipalign: PathBuf::new(),
            apksigner: PathBuf::new(),
            android_jar: PathBuf::new(),
            target_sdk: 35,
            javac: PathBuf::new(),
            java: PathBuf::new(),
            keytool: PathBuf::new(),
            java_home: None,
            bundletool_jar: None,
            gradle: None,
        };

        let out = dir.join("gradle_out");
        generate_gradle_project(&GradleProjectConfig {
            out_dir: &out,
            package_name: "com.example.app",
            product_name: "App",
            version_name: "1.0.0",
            version_code: 1,
            unity_version: "6000.0.71f1",
            min_sdk: 24,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            abis: &[AndroidAbi::Arm64V8a],
            toolchain: &toolchain,
            res_stage: &stage_res,
            java_stage: &stage_java,
            lib_stage: &stage_libs,
            assets_stage: &stage_assets,
            plugins: &plugins,
            signing: None,
        })
        .unwrap();

        let expected = format!("ignoreAssetsPattern = \"{ANDROID_IGNORE_ASSETS_PATTERN}\"");
        for gradle_path in [
            out.join("app/build.gradle"),
            out.join("androidlib_sample/build.gradle"),
        ] {
            let text = fs::read_to_string(&gradle_path).unwrap();
            assert!(
                text.contains(&expected),
                "{} missing expected ignoreAssetsPattern:\n{text}",
                gradle_path.display()
            );
            assert!(
                !text.contains("<dir>_*"),
                "{} must not exclude underscore directories",
                gradle_path.display()
            );
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn launcher_activity_replaces_default_full_sensor_with_player_settings_orientation() {
        let activity = r#"<activity android:name="com.example.CustomActivity" android:screenOrientation="fullSensor"><intent-filter><action android:name="android.intent.action.MAIN" /></intent-filter></activity>"#;
        let display = AndroidDisplayManifestConfig::default();
        let updated = ensure_lib_name_meta(activity, "sensorLandscape", display, 35);
        assert!(updated.contains("android:screenOrientation=\"sensorLandscape\""));
        assert!(!updated.contains("android:screenOrientation=\"fullSensor\""));

        // Explicit non-default orientation (e.g. portrait) in a project manifest is preserved.
        let explicit = r#"<activity android:name="com.example.CustomActivity" android:screenOrientation="portrait"></activity>"#;
        let kept = ensure_lib_name_meta(explicit, "sensorLandscape", display, 35);
        assert!(kept.contains("android:screenOrientation=\"portrait\""));

        // Single-quoted screenOrientation attributes are handled without duplication.
        let single_default = r#"<activity android:name="com.example.CustomActivity" android:screenOrientation='fullSensor'></activity>"#;
        let single_updated = ensure_lib_name_meta(single_default, "sensorLandscape", display, 35);
        assert!(single_updated.contains("android:screenOrientation='sensorLandscape'"));
        assert_eq!(
            single_updated.matches("android:screenOrientation=").count(),
            1
        );

        let single_explicit = r#"<activity android:name="com.example.CustomActivity" android:screenOrientation='portrait'></activity>"#;
        let single_kept = ensure_lib_name_meta(single_explicit, "sensorLandscape", display, 35);
        assert!(single_kept.contains("android:screenOrientation='portrait'"));
        assert_eq!(single_kept.matches("android:screenOrientation=").count(), 1);
    }

    #[test]
    fn settings_template_preserves_custom_authenticated_maven_repos() {
        let tpl = r#"
pluginManagement {
    repositories {
        **ARTIFACTORYREPOSITORY**
        gradlePluginPortal()
        google()
        mavenCentral()
        maven {
            url 'https://plugin-only.example.com/maven'
        }
    }
}

include ':launcher', ':unityLibrary'
**INCLUDES**

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.PREFER_SETTINGS)
    repositories {
        **ARTIFACTORYREPOSITORY**
        google()
        mavenCentral()
        maven {
            /** doc comment with ** markers */
            url 'https://private.example.com/security/maven' /* multi-line
               comment closing on its own line */
            credentials(HttpHeaderCredentials) {
                name = 'Authorization'
                value = 'Bearer ' + 'test-token'
            }
            authentication {
                header(HttpHeaderAuthentication)
            }
            content {
                includeGroup "com.example.security"
            }
        }
        maven {
            url '**CUSTOM_UNEXPANDED_REPO**'
        }
// Android Resolver Repos Start
        def unityProjectPath = $/file:///**DIR_UNITYPROJECT**/$.replace("\\", "/")
        maven {
            url "https://resolver.example.com/maven"
        }
        maven {
            url (unityProjectPath + "/Assets/GeneratedLocalRepo/Firebase/m2repository")
        }
        mavenLocal()
// Android Resolver Repos End
        maven { url "https://inline.example.com/repo" } // trailing ** comment
        flatDir {
            dirs "${project(':unityLibrary').projectDir}/libs"
        }
    }
}
"#;
        let blocks = extract_settings_template_extra_maven_blocks(tpl);
        assert_eq!(blocks.len(), 2, "got blocks: {blocks:#?}");
        assert!(blocks[0].contains("https://private.example.com/security/maven"));
        assert!(blocks[0].contains("credentials(HttpHeaderCredentials)"));
        assert!(blocks[0].contains("includeGroup \"com.example.security\""));
        assert!(
            !blocks[0].contains("/*"),
            "comments must be stripped: {}",
            blocks[0]
        );
        assert_eq!(
            blocks[1],
            "maven { url \"https://inline.example.com/repo\" }"
        );
        // Must not copy pluginManagement repos, Android Resolver repos, or template macros.
        assert!(!blocks.iter().any(|b| b.contains("plugin-only.example.com")));
        assert!(!blocks.iter().any(|b| b.contains("resolver.example.com")));
        assert!(!blocks.iter().any(|b| b.contains("unityProjectPath")));
        assert!(!blocks.iter().any(|b| b.contains("CUSTOM_UNEXPANDED_REPO")));
    }

    #[test]
    fn template_compile_sdk_override_applies_to_gradle_modules_without_changing_target_sdk() {
        assert_eq!(
            extract_template_compile_sdk(
                r#"
android {
    // compileSdk 99
    /* compileSdkVersion 98 */
    compileSdk **APIVERSION**
    compileSdkPreview "UpsideDownCake"
    compileSdkExtension 12
    defaultConfig {
        compileSdk 97
        targetSdk **TARGETSDK**
    }
}
"#
            ),
            None
        );
        assert_eq!(
            extract_template_compile_sdk("android { compileSdk 36 }"),
            Some(36)
        );
        assert_eq!(
            extract_template_compile_sdk("android {\n    compileSdk = 36\n}\n"),
            Some(36)
        );
        assert_eq!(
            extract_template_compile_sdk("android {\n    compileSdkVersion 'android-36'\n}\n"),
            Some(36)
        );
        assert_eq!(
            extract_template_compile_sdk("android {\n    compileSdkVersion(36);\n}\n"),
            Some(36)
        );
        assert_eq!(
            extract_template_compile_sdk(
                "android {\n    compileSdkVersion \"\n    compileSdkVersion '\n}\n"
            ),
            None
        );

        let dir = std::env::temp_dir().join(format!(
            "unbound_compile_sdk_override_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let stage_res = dir.join("stage_res");
        let stage_java = dir.join("stage_java");
        let stage_libs = dir.join("stage_libs");
        let stage_assets = dir.join("stage_assets");
        let lib_src = dir.join("sample_lib");
        for d in [
            &stage_res,
            &stage_java,
            &stage_libs,
            &stage_assets,
            &lib_src,
        ] {
            fs::create_dir_all(d).unwrap();
        }
        fs::write(
            lib_src.join("AndroidManifest.xml"),
            "<manifest package=\"com.example.samplelib\" />",
        )
        .unwrap();
        let launcher_tpl = dir.join("launcherTemplate.gradle");
        fs::write(
            &launcher_tpl,
            r#"
apply plugin: 'com.android.application'
android {
    compileSdk 36
    defaultConfig {
        targetSdk **TARGETSDK**
    }
}
"#,
        )
        .unwrap();

        let mut plugins = AndroidSdkPlugins::default();
        plugins.launcher_template_gradle = Some(launcher_tpl);
        plugins.androidlibs.push(AndroidLibModule {
            module_name: "androidlib_sample".to_string(),
            namespace: "com.example.samplelib".to_string(),
            manifest: Some(lib_src.join("AndroidManifest.xml")),
            res_dir: None,
            assets_dir: None,
            java_sources: Vec::new(),
            kotlin_sources: Vec::new(),
            jars: Vec::new(),
            aars: Vec::new(),
            native_libs: BTreeMap::new(),
        });

        let toolchain = AndroidToolchain {
            sdk_root: dir.join("sdk"),
            ndk_root: PathBuf::new(),
            ndk_llvm_bin: PathBuf::new(),
            build_tools: PathBuf::new(),
            aapt2: PathBuf::new(),
            d8: PathBuf::new(),
            zipalign: PathBuf::new(),
            apksigner: PathBuf::new(),
            android_jar: PathBuf::new(),
            target_sdk: 35,
            javac: PathBuf::new(),
            java: PathBuf::new(),
            keytool: PathBuf::new(),
            java_home: None,
            bundletool_jar: None,
            gradle: None,
        };

        let out = dir.join("gradle_out");
        generate_gradle_project(&GradleProjectConfig {
            out_dir: &out,
            package_name: "com.example.app",
            product_name: "App",
            version_name: "1.0.0",
            version_code: 1,
            unity_version: "6000.0.71f1",
            min_sdk: 26,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: false,
            abis: &[AndroidAbi::Arm64V8a],
            toolchain: &toolchain,
            res_stage: &stage_res,
            java_stage: &stage_java,
            lib_stage: &stage_libs,
            assets_stage: &stage_assets,
            plugins: &plugins,
            signing: None,
        })
        .unwrap();

        let app_gradle = fs::read_to_string(out.join("app/build.gradle")).unwrap();
        assert!(app_gradle.contains("compileSdk 36"), "{app_gradle}");
        assert!(app_gradle.contains("targetSdk 35"), "{app_gradle}");
        for sub in [
            "unbound_compat/build.gradle",
            "androidlib_sample/build.gradle",
        ] {
            let sub_gradle = fs::read_to_string(out.join(sub)).unwrap();
            assert!(sub_gradle.contains("compileSdk 36"), "{sub}:\n{sub_gradle}");
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn merged_manifest_preserves_application_attributes_and_aar_deps_follow_maven_deps() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_manifest_attrs_and_aar_order_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let stage_res = dir.join("stage_res");
        let stage_java = dir.join("stage_java");
        let stage_libs = dir.join("stage_libs");
        let stage_assets = dir.join("stage_assets");
        for d in [&stage_res, &stage_java, &stage_libs, &stage_assets] {
            fs::create_dir_all(d).unwrap();
        }
        let manifest_path = dir.join("AndroidManifest.xml");
        fs::write(
            &manifest_path,
            r#"<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android" xmlns:tools="http://schemas.android.com/tools">
  <application
      android:icon="@drawable/app_icon"
      android:label="@string/app_name"
      android:debuggable="false"
      android:networkSecurityConfig="@xml/network_security_config"
      android:fullBackupContent="@xml/merged_backup_rules"
      tools:replace="android:fullBackupContent">
    <activity android:name="com.unity3d.player.UnityPlayerActivity">
      <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
      </intent-filter>
    </activity>
  </application>
</manifest>"#,
        )
        .unwrap();

        let sample_aar = dir.join("sample-plugin.aar");
        fs::write(
            &sample_aar,
            b"PK\x05\x06\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0",
        )
        .unwrap();
        let mut plugins = AndroidSdkPlugins::default();
        plugins.project_manifests.push(manifest_path);
        plugins.aars.push(sample_aar);
        plugins.edm.packages.insert(
            "com.example:sdk".to_string(),
            EdmAndroidPackage {
                group: "com.example".to_string(),
                artifact: "sdk".to_string(),
                version: "1.0.0".to_string(),
                exclusions: BTreeSet::new(),
                repositories: BTreeSet::new(),
            },
        );

        let toolchain = AndroidToolchain {
            sdk_root: dir.join("sdk"),
            ndk_root: PathBuf::new(),
            ndk_llvm_bin: PathBuf::new(),
            build_tools: PathBuf::new(),
            aapt2: PathBuf::new(),
            d8: PathBuf::new(),
            zipalign: PathBuf::new(),
            apksigner: PathBuf::new(),
            android_jar: PathBuf::new(),
            target_sdk: 35,
            javac: PathBuf::new(),
            java: PathBuf::new(),
            keytool: PathBuf::new(),
            java_home: None,
            bundletool_jar: None,
            gradle: None,
        };

        let out = dir.join("gradle_out");
        generate_gradle_project(&GradleProjectConfig {
            out_dir: &out,
            package_name: "com.example.app",
            product_name: "App",
            version_name: "1.0.0",
            version_code: 1,
            unity_version: "6000.0.71f1",
            min_sdk: 26,
            target_sdk: 35,
            screen_orientation: "portrait",
            is_game: true,
            display: AndroidDisplayManifestConfig::default(),
            has_app_icon: true,
            abis: &[AndroidAbi::Arm64V8a],
            toolchain: &toolchain,
            res_stage: &stage_res,
            java_stage: &stage_java,
            lib_stage: &stage_libs,
            assets_stage: &stage_assets,
            plugins: &plugins,
            signing: None,
        })
        .unwrap();

        let merged = fs::read_to_string(out.join("app/src/main/AndroidManifest.xml")).unwrap();
        assert!(
            merged.contains(r#"android:networkSecurityConfig="@xml/network_security_config""#),
            "{merged}"
        );
        assert!(
            merged.contains(r#"android:fullBackupContent="@xml/merged_backup_rules""#),
            "{merged}"
        );
        assert!(
            merged.contains(r#"tools:replace="android:fullBackupContent""#),
            "{merged}"
        );
        assert!(!merged.contains("android:debuggable"), "{merged}");

        let app_gradle = fs::read_to_string(out.join("app/build.gradle")).unwrap();
        let jar_pos = app_gradle
            .find("implementation fileTree(dir: 'libs', include: ['*.jar'])")
            .unwrap();
        let maven_pos = app_gradle
            .find(r#"implementation("com.example:sdk:1.0.0")"#)
            .unwrap();
        let aar_pos = app_gradle
            .find("implementation(name: 'sample-plugin', ext: 'aar')")
            .unwrap();
        let compat_pos = app_gradle
            .find("implementation project(':unbound_compat')")
            .unwrap();
        assert!(
            jar_pos < maven_pos && maven_pos < aar_pos && aar_pos < compat_pos,
            "{app_gradle}"
        );
        assert!(
            !app_gradle.contains("include: ['*.aar']"),
            "AARs must use named flatDir deps so AGP preserves declaration order:\n{app_gradle}"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn unity_player_activity_exposes_update_command_line_arguments() {
        assert!(
            UNITY_PLAYER_ACTIVITY_JAVA
                .contains("protected String updateUnityCommandLineArguments(String cmdLine)"),
            "UnityPlayerActivity.java must expose overridable updateUnityCommandLineArguments(String)"
        );
        assert!(
            UNITY_PLAYER_ACTIVITY_JAVA.contains(
                "updateUnityCommandLineArguments(launchIntent.getStringExtra(\"unity\"))"
            ),
            "UnityPlayerActivity.onCreate must pass launch intent's unity extra through updateUnityCommandLineArguments"
        );
        assert!(
            UNITY_PLAYER_ACTIVITY_JAVA.contains("unity.render-outside-safearea"),
            "UnityPlayerActivity.java must read unity.render-outside-safearea metadata for display cutout mode"
        );
    }

    #[test]
    fn manifest_emits_resizeable_activity_aspect_ratios_and_safe_area_metadata() {
        // 1) Custom launcher activity without resizeableActivity + NativeAspect (mode 1) +
        //    plugin-declared android.max_aspect="2.1": must emit resizeableActivity="false"
        //    and unity.render-outside-safearea="false" while keeping the plugin's max_aspect.
        let project_manifest = r#"<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application>
    <activity android:name="com.example.CustomActivity" android:exported="true" android:screenOrientation="fullSensor">
      <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
      </intent-filter>
    </activity>
    <meta-data android:name="android.max_aspect" android:value="2.1" />
  </application>
</manifest>"#;
        let mut settings = unbound_project::Settings::default();
        settings.android_resizeable_activity = false;
        settings.android_supported_aspect_ratio = 1; // NativeAspect
        settings.android_max_aspect_ratio = 2.4;
        settings.android_min_aspect_ratio = 1.0;
        settings.android_render_outside_safe_area = false;
        let display_native = AndroidDisplayManifestConfig::from_settings(&settings);
        assert_eq!(display_native.max_aspect_ratio, None);
        assert_eq!(display_native.min_aspect_ratio, None);

        let merged_native = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_native,
                has_app_icon: false,
                for_gradle_agp8: true,
                plugin_manifests: &[],
            },
            &[project_manifest.to_string()],
        )
        .unwrap();
        assert!(
            merged_native.contains(r#"android:resizeableActivity="false""#),
            "{merged_native}"
        );
        assert!(
            !merged_native.contains("android:maxAspectRatio="),
            "NativeAspect mode must not inject android:maxAspectRatio:\n{merged_native}"
        );
        assert!(
            merged_native.contains(r#"android:name="android.max_aspect" android:value="2.1""#),
            "Plugin android.max_aspect metadata must be preserved:\n{merged_native}"
        );
        assert!(
            merged_native.contains(
                r#"<meta-data android:name="unity.render-outside-safearea" android:value="false" />"#
            ),
            "{merged_native}"
        );

        // 2) LegacyWideScreen (mode 0) emits 1.86 cap on default launcher & metadata.
        settings.android_supported_aspect_ratio = 0;
        let display_legacy = AndroidDisplayManifestConfig::from_settings(&settings);
        let merged_legacy = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_legacy,
                has_app_icon: false,
                for_gradle_agp8: false,
                plugin_manifests: &[],
            },
            &[],
        )
        .unwrap();
        assert!(
            merged_legacy.contains(r#"android:maxAspectRatio="1.86""#),
            "{merged_legacy}"
        );
        assert!(
            merged_legacy.contains(
                r#"<meta-data android:name="android.max_aspect" android:value="1.86" />"#
            ),
            "{merged_legacy}"
        );

        // 3) Custom (mode 2) emits both maxAspectRatio and minAspectRatio (on API >= 29).
        settings.android_supported_aspect_ratio = 2;
        settings.android_max_aspect_ratio = 2.1;
        settings.android_min_aspect_ratio = 1.33;
        settings.android_render_outside_safe_area = true;
        let display_custom = AndroidDisplayManifestConfig::from_settings(&settings);
        let merged_custom = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_custom,
                has_app_icon: false,
                for_gradle_agp8: false,
                plugin_manifests: &[],
            },
            &[],
        )
        .unwrap();
        assert!(
            merged_custom.contains(r#"android:maxAspectRatio="2.1""#),
            "{merged_custom}"
        );
        assert!(
            merged_custom.contains(r#"android:minAspectRatio="1.33""#),
            "{merged_custom}"
        );
        assert!(
            merged_custom.contains(
                r#"<meta-data android:name="unity.render-outside-safearea" android:value="true" />"#
            ),
            "{merged_custom}"
        );

        // 4) Control: explicit plugin overrides on launcher activity / metadata are preserved.
        let override_manifest = r#"<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application>
    <activity android:name="com.example.OverrideActivity" android:resizeableActivity="true" android:maxAspectRatio="2.3">
      <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
      </intent-filter>
    </activity>
    <meta-data android:name="unity.render-outside-safearea" android:value="false" />
  </application>
</manifest>"#;
        let merged_override = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_custom,
                has_app_icon: false,
                for_gradle_agp8: true,
                plugin_manifests: &[],
            },
            &[override_manifest.to_string()],
        )
        .unwrap();
        assert!(
            merged_override.contains(r#"android:resizeableActivity="true""#),
            "{merged_override}"
        );
        assert!(
            !merged_override.contains(r#"android:resizeableActivity="false""#),
            "{merged_override}"
        );
        assert!(
            merged_override.contains(r#"android:maxAspectRatio="2.3""#),
            "{merged_override}"
        );
        assert!(
            merged_override.contains(
                r#"<meta-data android:name="unity.render-outside-safearea" android:value="false" />"#
            ),
            "{merged_override}"
        );

        // 5) Control: target_sdk < 29 omits android:minAspectRatio while keeping maxAspectRatio.
        let merged_api28 = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 28,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_custom,
                has_app_icon: false,
                for_gradle_agp8: false,
                plugin_manifests: &[],
            },
            &[],
        )
        .unwrap();
        assert!(
            merged_api28.contains(r#"android:maxAspectRatio="2.1""#),
            "{merged_api28}"
        );
        assert!(
            !merged_api28.contains("android:minAspectRatio="),
            "{merged_api28}"
        );

        // 6) Control: XML whitespace around '=' does not produce duplicate attributes, and
        //    <activity-alias> launchers do not receive <activity>-only display attributes.
        let spaced_override = r#"<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application>
    <activity android:name="com.example.SpacedActivity" android:resizeableActivity = "true" android:maxAspectRatio = "2.2">
      <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
      </intent-filter>
    </activity>
  </application>
</manifest>"#;
        let merged_spaced = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_custom,
                has_app_icon: false,
                for_gradle_agp8: true,
                plugin_manifests: &[],
            },
            &[spaced_override.to_string()],
        )
        .unwrap();
        assert_eq!(
            merged_spaced.matches("android:resizeableActivity").count(),
            1,
            "{merged_spaced}"
        );
        assert_eq!(
            merged_spaced.matches("android:maxAspectRatio").count(),
            1,
            "{merged_spaced}"
        );

        let alias_manifest = r#"<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application>
    <activity-alias android:name="com.example.LauncherAlias" android:targetActivity="com.example.Main">
      <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
      </intent-filter>
    </activity-alias>
  </application>
</manifest>"#;
        let merged_alias = merge_manifest_strings(
            &ManifestMergeOptions {
                package_name: "com.example.demo",
                version_name: "1.0",
                version_code: 1,
                min_sdk: 26,
                target_sdk: 35,
                screen_orientation: "sensorLandscape",
                is_game: true,
                display: display_custom,
                has_app_icon: false,
                for_gradle_agp8: true,
                plugin_manifests: &[],
            },
            &[alias_manifest.to_string()],
        )
        .unwrap();
        assert!(
            !merged_alias.contains("android:resizeableActivity"),
            "{merged_alias}"
        );
        assert!(
            !merged_alias.contains("android:maxAspectRatio"),
            "{merged_alias}"
        );
        assert!(
            !merged_alias.contains("android:minAspectRatio"),
            "{merged_alias}"
        );
    }
}
