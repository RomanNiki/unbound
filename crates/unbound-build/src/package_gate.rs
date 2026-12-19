//! Strict publication gate and readiness audit for `--package-provider=unbound`.
//!
//! Ensures that player builds created under `--package-provider=unbound` contain no active
//! non-module `com.unity.*` runtime packages and that no compiled script source, managed plugin,
//! or bundled resource originates from Unity's `BuiltInPackages`, `Library/PackageCache/com.unity.*`,
//! or `<cache>/packages/com.unity.*`.

use anyhow::Result;
use serde::Serialize;
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
};
use unbound_project::{
    PackageProvider, PackageSource, Project,
    packages::{UnboundPackageIndex, is_replaceable_unity_package, major_minor_of},
};

/// Whether a package contributes runtime artifacts to player builds or is verified strictly
/// editor-only (or metadata-only, such as a feature bundle).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum PackageBuildRole {
    Runtime,
    EditorOnly,
}

/// One non-module `com.unity.*` package flagged by the strict gate or readiness audit.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct OffendingPackage {
    pub name: String,
    pub requested_version: String,
    pub requested_major_minor: String,
    pub role: PackageBuildRole,
    pub reason: String,
}

/// Summary of how ready a project is for `--package-provider=unbound`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UnboundReadinessReport {
    pub provider: String,
    pub replaced: Vec<ReplacedPackageSummary>,
    pub missing_runtime: Vec<OffendingPackage>,
    pub missing_editor_only: Vec<OffendingPackage>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ReplacedPackageSummary {
    pub unity_name: String,
    pub requested_version: String,
    pub unbound_name: String,
    pub unbound_version: String,
}

/// Verifies whether a package directory is strictly editor-only (zero runtime DLLs, `.cs`,
/// shaders, native libraries, or runtime assets). Fails closed (`Runtime`) if the directory does
/// not exist or contains any file that cannot be proven editor-only.
pub fn classify_package_role(root: &Path) -> PackageBuildRole {
    if !root.is_dir() {
        return PackageBuildRole::Runtime;
    }

    let mut asmdef_editor_only: BTreeMap<PathBuf, bool> = BTreeMap::new();
    let mut files: Vec<PathBuf> = Vec::new();

    let walker = walkdir::WalkDir::new(root)
        .follow_links(false)
        .into_iter()
        .filter_entry(|e| {
            e.depth() == 0 || !unbound_project::assetdb::is_hidden(&e.file_name().to_string_lossy())
        });

    for entry in walker {
        let Ok(entry) = entry else {
            return PackageBuildRole::Runtime;
        };
        if !entry.file_type().is_file() {
            continue;
        }
        let path = entry.path().to_path_buf();
        if path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("asmdef"))
            && let Some(dir) = path.parent()
        {
            let is_ed = is_editor_only_asmdef(&path);
            asmdef_editor_only
                .entry(dir.to_path_buf())
                .and_modify(|v| *v &= is_ed)
                .or_insert(is_ed);
        }
        files.push(path);
    }

    for file in &files {
        let Ok(rel) = file.strip_prefix(root) else {
            continue;
        };
        // Only skip hidden Unity `~` documentation/samples folders, which Unity never imports.
        // Do NOT blindly skip `Editor/` or `Tests/`: `.asmdef` platform filters and `.dll`
        // PluginImporter settings apply regardless of folder name.
        if has_ignored_tilde_folder_component(rel) {
            continue;
        }
        let ext = file
            .extension()
            .and_then(|e| e.to_str())
            .map(str::to_ascii_lowercase)
            .unwrap_or_default();
        if ext == "meta" {
            continue;
        }
        if is_package_metadata_file(rel) {
            continue;
        }

        let in_editor_folder = has_folder_component(rel, "Editor");
        // Anything inside a `Resources/` folder outside `Editor/` is bundled into player builds.
        if !in_editor_folder && has_folder_component(rel, "Resources") {
            return PackageBuildRole::Runtime;
        }

        match ext.as_str() {
            "asmdef" => {
                if let Some(dir) = file.parent()
                    && !asmdef_editor_only.get(dir).copied().unwrap_or(false)
                {
                    return PackageBuildRole::Runtime;
                }
            }
            "asmref" => {
                // Conservatively treat `.asmref` as runtime unless strictly inside an `Editor/`
                // folder with no non-editor `.asmdef` owner.
                if !in_editor_folder || owned_by_non_editor_asmdef(file, root, &asmdef_editor_only)
                {
                    return PackageBuildRole::Runtime;
                }
            }
            "cs" => {
                let is_ed_cs = match owning_asmdef_editor_only(file, root, &asmdef_editor_only) {
                    Some(is_ed) => is_ed,
                    None => in_editor_folder,
                };
                if !is_ed_cs {
                    return PackageBuildRole::Runtime;
                }
            }
            "dll" => {
                if !is_editor_only_dll_plugin(file) {
                    return PackageBuildRole::Runtime;
                }
            }
            _ => {
                // Strict allowlist outside `Editor/`: any unrecognized file (such as
                // `Runtime/Config.json`, `Runtime/link.xml`, `Runtime/Bridge.jslib`, `.java`,
                // `.txt`, `.shader`, assets) fails closed to `Runtime`.
                if !in_editor_folder && !is_proven_non_runtime_file(rel, &ext) {
                    return PackageBuildRole::Runtime;
                }
            }
        }
    }

    PackageBuildRole::EditorOnly
}

fn is_package_metadata_file(rel: &Path) -> bool {
    let mut comps = rel.components();
    let Some(first) = comps.next() else {
        return false;
    };
    if comps.next().is_some() {
        return false;
    }
    let name = first.as_os_str().to_string_lossy();
    let lower = name.to_ascii_lowercase();
    lower == "package.json"
        || lower == "unbound-compat.json"
        || lower.ends_with(".md")
        || lower.starts_with("license")
        || lower.starts_with("third party notices")
        || lower.starts_with("changelog")
        || lower.starts_with("readme")
}

fn is_proven_non_runtime_file(rel: &Path, ext: &str) -> bool {
    if ext == "md" {
        return true;
    }
    if let Some(name) = rel.file_name().and_then(|n| n.to_str()) {
        let lower = name.to_ascii_lowercase();
        if lower.starts_with("license")
            || lower.starts_with("third party notices")
            || lower.starts_with("changelog")
            || lower.starts_with("readme")
        {
            return true;
        }
    }
    false
}

fn has_folder_component(rel: &Path, target: &str) -> bool {
    rel.parent().is_some_and(|parent| {
        parent
            .components()
            .any(|c| c.as_os_str().to_string_lossy().eq_ignore_ascii_case(target))
    })
}

fn has_ignored_tilde_folder_component(rel: &Path) -> bool {
    rel.parent().is_some_and(|parent| {
        parent
            .components()
            .any(|c| c.as_os_str().to_string_lossy().ends_with('~'))
    })
}

fn is_editor_only_asmdef(path: &Path) -> bool {
    let Ok(text) = std::fs::read_to_string(path) else {
        return false;
    };
    let text = text.strip_prefix('\u{FEFF}').unwrap_or(&text);
    let Ok(val) = serde_json::from_str::<serde_json::Value>(text) else {
        return false;
    };
    let Some(include) = val.get("includePlatforms").and_then(|v| v.as_array()) else {
        return false;
    };
    !include.is_empty()
        && include
            .iter()
            .all(|v| v.as_str().is_some_and(|p| p == "Editor"))
}

fn owning_asmdef_editor_only(
    file: &Path,
    root: &Path,
    asmdef_editor_only: &BTreeMap<PathBuf, bool>,
) -> Option<bool> {
    let mut cur = file.parent();
    while let Some(dir) = cur {
        if let Some(&is_ed) = asmdef_editor_only.get(dir) {
            return Some(is_ed);
        }
        if dir == root {
            break;
        }
        cur = dir.parent();
    }
    None
}

fn owned_by_non_editor_asmdef(
    file: &Path,
    root: &Path,
    asmdef_editor_only: &BTreeMap<PathBuf, bool>,
) -> bool {
    owning_asmdef_editor_only(file, root, asmdef_editor_only) == Some(false)
}

fn is_editor_only_dll_plugin(file: &Path) -> bool {
    let Some(plugin) =
        unbound_project::plugins::read_plugin(file, file.to_string_lossy().into_owned(), false)
    else {
        return false;
    };
    // Strictly editor-only only when enabled for no runtime player platform.
    const RUNTIME_PLATFORMS: &[&str] = &[
        "Android",
        "iOS",
        "WebGL",
        "Win",
        "Win64",
        "OSXUniversal",
        "Linux64",
    ];
    !RUNTIME_PLATFORMS
        .iter()
        .any(|platform| plugin.compatible_with(platform))
}

/// Audits a project's readiness for `--package-provider=unbound`, splitting unreplaced non-module
/// `com.unity.*` packages into runtime vs editor-only.
pub fn audit_unbound_readiness(project: &Project) -> UnboundReadinessReport {
    let mut replaced = Vec::new();
    let mut missing_runtime = Vec::new();
    let mut missing_editor_only = Vec::new();
    let unbound_index = UnboundPackageIndex::scan(&project.package_policy.unbound_package_dirs);

    for pkg in &project.packages {
        if let Some(orig) = &pkg.replaces {
            replaced.push(ReplacedPackageSummary {
                unity_name: orig.clone(),
                requested_version: pkg
                    .replaced_requested_version
                    .clone()
                    .unwrap_or_else(|| pkg.compat_version_or_version().to_string()),
                unbound_name: pkg.name.clone(),
                unbound_version: pkg.version.clone(),
            });
            continue;
        }
        if !is_replaceable_unity_package(&pkg.name) || pkg.source == PackageSource::Unbound {
            continue;
        }
        if let Err(reason) = unbound_index.find_replacement(&pkg.name, &pkg.version) {
            let role = classify_package_role(&pkg.root);
            let entry = OffendingPackage {
                name: pkg.name.clone(),
                requested_major_minor: major_minor_of(&pkg.version),
                requested_version: pkg.version.clone(),
                role,
                reason,
            };
            match role {
                PackageBuildRole::Runtime => missing_runtime.push(entry),
                PackageBuildRole::EditorOnly => missing_editor_only.push(entry),
            }
        }
    }

    for unreplaced in &project.unreplaced_unity_packages {
        let role = unreplaced
            .inspected_unity_root
            .as_deref()
            .map(classify_package_role)
            .unwrap_or(PackageBuildRole::Runtime);
        let entry = OffendingPackage {
            name: unreplaced.name.clone(),
            requested_version: unreplaced.requested_version.clone(),
            requested_major_minor: unreplaced.requested_major_minor.clone(),
            role,
            reason: unreplaced.reason.clone(),
        };
        match role {
            PackageBuildRole::Runtime => missing_runtime.push(entry),
            PackageBuildRole::EditorOnly => missing_editor_only.push(entry),
        }
    }

    replaced.sort_by(|a, b| a.unity_name.cmp(&b.unity_name));
    missing_runtime.sort_by(|a, b| a.name.cmp(&b.name));
    missing_editor_only.sort_by(|a, b| a.name.cmp(&b.name));

    UnboundReadinessReport {
        provider: project.package_policy.provider.as_str().to_string(),
        replaced,
        missing_runtime,
        missing_editor_only,
    }
}

/// Enforces the strict publication package gate before building a player.
///
/// - Always fails if an explicit `--package-override <PKG>=unbound` failed to resolve.
/// - When `provider == PackageProvider::Unbound`, rejects the build if any active non-module
///   `com.unity.*` runtime package remains unreplaced or resolved from a Unity source (allowing
///   `com.unity.modules.*` built-in engine modules and verified editor-only packages that
///   contribute zero runtime artifacts).
pub fn enforce_strict_package_gate(project: &Project) -> Result<()> {
    let explicit_failures: Vec<_> = project
        .unreplaced_unity_packages
        .iter()
        .filter(|u| u.explicit_override)
        .cloned()
        .collect();
    if !explicit_failures.is_empty() {
        anyhow::bail!(
            "{}",
            unbound_project::packages::format_unreplaced_unity_error(&explicit_failures)
        );
    }

    if project.package_policy.provider != PackageProvider::Unbound {
        return Ok(());
    }

    let mut offending: Vec<OffendingPackage> = Vec::new();
    for unreplaced in &project.unreplaced_unity_packages {
        let role = unreplaced
            .inspected_unity_root
            .as_deref()
            .map(classify_package_role)
            .unwrap_or(PackageBuildRole::Runtime);
        if role == PackageBuildRole::Runtime {
            offending.push(OffendingPackage {
                name: unreplaced.name.clone(),
                requested_version: unreplaced.requested_version.clone(),
                requested_major_minor: unreplaced.requested_major_minor.clone(),
                role,
                reason: unreplaced.reason.clone(),
            });
        }
    }

    for pkg in &project.packages {
        if !is_replaceable_unity_package(&pkg.name) || pkg.source == PackageSource::Unbound {
            continue;
        }
        let role = classify_package_role(&pkg.root);
        if role == PackageBuildRole::Runtime {
            offending.push(OffendingPackage {
                name: pkg.name.clone(),
                requested_major_minor: major_minor_of(&pkg.version),
                requested_version: pkg.version.clone(),
                role,
                reason: format!(
                    "resolved from Unity source '{}' instead of com.unbound.*",
                    pkg.source.as_str()
                ),
            });
        }
    }

    if offending.is_empty() {
        return Ok(());
    }

    offending.sort_by(|a, b| a.name.cmp(&b.name));
    anyhow::bail!("{}", format_gate_failure_table(&offending));
}

/// Formats a diagnostic table listing every offending `com.unity.*` package and requested
/// `major.minor`.
pub fn format_gate_failure_table(offending: &[OffendingPackage]) -> String {
    let mut out = format!(
        "strict --package-provider=unbound publication gate failed: {} non-module com.unity.* runtime package(s) remain:\n",
        offending.len()
    );
    out.push_str(&format!(
        "  {:<44} {:<14} {:<12} {}\n",
        "PACKAGE", "REQUESTED", "MAJOR.MINOR", "REASON"
    ));
    out.push_str(&format!("  {}\n", "-".repeat(96)));
    for entry in offending {
        out.push_str(&format!(
            "  {:<44} {:<14} {:<12} {}\n",
            entry.name, entry.requested_version, entry.requested_major_minor, entry.reason
        ));
    }
    out
}

/// Collects all runtime assembly source files and plugin DLL paths from `graph` for origin
/// verification via [`verify_player_outputs`].
pub fn collect_graph_source_paths(graph: &unbound_project::Graph) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for asm in &graph.assemblies {
        if asm.editor_only {
            continue;
        }
        for src in &asm.sources {
            out.push(src.file.clone());
        }
        for plugin in &asm.plugins {
            out.push(plugin.clone());
        }
    }
    out
}

/// Collects bundled scene, shader, and reachable asset file paths from [`DiscoveredAssets`] for
/// origin verification via [`verify_player_outputs`].
pub fn collect_discovered_asset_paths(
    discovered: &crate::asset_discovery::DiscoveredAssets,
) -> Vec<PathBuf> {
    let mut out = Vec::new();
    out.extend(discovered.scenes.iter().map(|(_, p)| p.clone()));
    out.extend(discovered.shader_files.iter().cloned());
    match &discovered.reachable_files {
        Some(files) => out.extend(files.iter().cloned()),
        None => out.extend(discovered.path_to_unity.keys().cloned()),
    }
    out
}

/// Verifies that no player build artifact source (output DLL, compiled script assembly input,
/// plugin, or bundled resource) originates from Unity's `BuiltInPackages`,
/// `Library/PackageCache/com.unity.*`, or `<cache>/packages/com.unity.*` when
/// `provider == PackageProvider::Unbound`.
pub fn verify_player_outputs(project: &Project, artifact_sources: &[PathBuf]) -> Result<()> {
    if project.package_policy.provider != PackageProvider::Unbound {
        return Ok(());
    }

    let builtin_dir = normalize_for_prefix(&project.install.builtin_packages_dir());
    let project_pkg_cache =
        normalize_for_prefix(&project.packages_root.join("Library/PackageCache"));
    let unbound_pkg_cache = normalize_for_prefix(&unbound_project::cache_root().join("packages"));
    let allowed_unbound_dirs: BTreeSet<PathBuf> = project
        .package_policy
        .unbound_package_dirs
        .iter()
        .map(|d| normalize_for_prefix(d))
        .collect();
    let user_unity_dirs: Vec<PathBuf> = unbound_project::packages::user_package_dirs()
        .into_iter()
        .map(|d| normalize_for_prefix(&d))
        .filter(|d| !allowed_unbound_dirs.contains(d))
        .collect();

    let mut violations: BTreeSet<(String, String)> = BTreeSet::new();
    for path in artifact_sources {
        let norm = normalize_for_prefix(path);
        if let Some(origin) = forbidden_unity_origin(
            &norm,
            &builtin_dir,
            &project_pkg_cache,
            &unbound_pkg_cache,
            &user_unity_dirs,
        ) {
            violations.insert((path.display().to_string(), origin));
        }
    }

    if violations.is_empty() {
        return Ok(());
    }

    let mut out = format!(
        "strict --package-provider=unbound output gate failed: {} artifact(s) originate from Unity package stores:\n",
        violations.len()
    );
    for (path, origin) in violations {
        out.push_str(&format!("  - {path} ({origin})\n"));
    }
    anyhow::bail!("{out}");
}

fn normalize_for_prefix(path: &Path) -> PathBuf {
    unbound_project::landing(path)
}

fn forbidden_unity_origin(
    path: &Path,
    builtin_dir: &Path,
    project_pkg_cache: &Path,
    unbound_pkg_cache: &Path,
    user_unity_dirs: &[PathBuf],
) -> Option<String> {
    if let Ok(rel) = path.strip_prefix(builtin_dir)
        && let Some(pkg_folder) = first_folder_name(rel)
        && !is_module_folder(&pkg_folder)
    {
        return Some(format!("Unity BuiltInPackages/{pkg_folder}"));
    }
    if let Ok(rel) = path.strip_prefix(project_pkg_cache)
        && let Some(pkg_folder) = first_folder_name(rel)
        && is_non_module_unity_folder(&pkg_folder)
    {
        return Some(format!("Library/PackageCache/{pkg_folder}"));
    }
    if let Ok(rel) = path.strip_prefix(unbound_pkg_cache)
        && let Some(pkg_folder) = first_folder_name(rel)
        && is_non_module_unity_folder(&pkg_folder)
    {
        return Some(format!("unbound cache packages/{pkg_folder}"));
    }
    for user_dir in user_unity_dirs {
        if let Ok(rel) = path.strip_prefix(user_dir)
            && let Some(pkg_folder) = first_folder_name(rel)
            && is_non_module_unity_folder(&pkg_folder)
        {
            return Some(format!("user package dir/{pkg_folder}"));
        }
    }

    // Fallback structural check in case a path came through an alternate mount/symlink spelling.
    let parts: Vec<String> = path
        .components()
        .map(|c| c.as_os_str().to_string_lossy().into_owned())
        .collect();
    for (i, part) in parts.iter().enumerate() {
        let Some(next) = parts.get(i + 1) else {
            continue;
        };
        if part == "BuiltInPackages" && !is_module_folder(next) {
            return Some(format!("Unity BuiltInPackages/{next}"));
        }
        if part == "PackageCache"
            && i > 0
            && parts[i - 1] == "Library"
            && is_non_module_unity_folder(next)
        {
            return Some(format!("Library/PackageCache/{next}"));
        }
        if part == "packages" && is_non_module_unity_folder(next) {
            return Some(format!("package cache/{next}"));
        }
    }
    None
}

fn first_folder_name(rel: &Path) -> Option<String> {
    rel.components()
        .next()
        .map(|c| c.as_os_str().to_string_lossy().into_owned())
}

fn is_module_folder(folder: &str) -> bool {
    let base = folder.split('@').next().unwrap_or(folder);
    unbound_project::packages::is_builtin_engine_module(base)
}

fn is_non_module_unity_folder(folder: &str) -> bool {
    let base = folder.split('@').next().unwrap_or(folder);
    is_replaceable_unity_package(base)
}

#[cfg(test)]
mod tests {
    use super::*;
    use unbound_compat::{Profile, UnityVersion};
    use unbound_project::{
        OpenOptions, Package, PackagePolicy, Settings, UnboundCompat, UnityInstall,
        UnreplacedUnityPackage, packages::FeatureLock,
    };

    fn scratch_dir(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "unbound-pkg-gate-{label}-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn make_project(
        root: &Path,
        policy: PackagePolicy,
        packages: Vec<Package>,
        unreplaced: Vec<UnreplacedUnityPackage>,
    ) -> Project {
        let version: UnityVersion = "6000.0.71f1".parse().unwrap();
        Project {
            root: root.to_path_buf(),
            assets: root.join("Assets"),
            packages_root: root.to_path_buf(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: UnityInstall {
                data: root.join("UnityEditor/Data"),
                version,
            },
            settings: Settings::default(),
            packages,
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: policy,
            unreplaced_unity_packages: unreplaced,
            package_feature_lock: FeatureLock::default(),
        }
    }

    #[test]
    fn strict_gate_rejects_unreplaced_runtime_unity_and_allows_modules_and_editor_only() {
        let dir = scratch_dir("strict");
        let editor_only_root = dir.join("unity-editor-pkg");
        std::fs::create_dir_all(editor_only_root.join("Editor")).unwrap();
        std::fs::write(
            editor_only_root.join("package.json"),
            r#"{"name":"com.unity.ide.sample","version":"1.0.0"}"#,
        )
        .unwrap();
        std::fs::write(
            editor_only_root.join("Editor/Sample.Editor.asmdef"),
            r#"{"name":"Sample.Editor","includePlatforms":["Editor"]}"#,
        )
        .unwrap();
        std::fs::write(
            editor_only_root.join("Editor/Tool.cs"),
            "public class Tool {}\n",
        )
        .unwrap();
        assert_eq!(
            classify_package_role(&editor_only_root),
            PackageBuildRole::EditorOnly
        );

        let runtime_root = dir.join("unity-runtime-pkg");
        std::fs::create_dir_all(runtime_root.join("Runtime")).unwrap();
        std::fs::write(
            runtime_root.join("package.json"),
            r#"{"name":"com.unity.sample","version":"2.3.1"}"#,
        )
        .unwrap();
        std::fs::write(
            runtime_root.join("Runtime/Sample.cs"),
            "public class Sample {}\n",
        )
        .unwrap();
        assert_eq!(
            classify_package_role(&runtime_root),
            PackageBuildRole::Runtime
        );

        let unbound_root = dir.join("com.unbound.sample");
        std::fs::create_dir_all(&unbound_root).unwrap();

        let policy = PackagePolicy {
            provider: PackageProvider::Unbound,
            ..Default::default()
        };

        // 1. Fails when a runtime com.unity.* package is unreplaced.
        let failing = make_project(
            &dir,
            policy.clone(),
            vec![Package {
                name: "com.unity.modules.core".into(),
                version: "1.0.0".into(),
                source: PackageSource::BuiltIn,
                root: dir.join("UnityEditor/Data/Resources/PackageManager/BuiltInPackages/com.unity.modules.core"),
                testable: false,
                replaces: None,
                replaced_requested_version: None,
                compat_version: None,
                compat: None,
            }],
            vec![UnreplacedUnityPackage {
                name: "com.unity.sample".into(),
                requested_version: "2.3.1".into(),
                requested_major_minor: "2.3".into(),
                reason: "no com.unbound.* replacement found for com.unity.sample".into(),
                explicit_override: false,
                inspected_unity_root: Some(runtime_root),
            }],
        );
        let err = enforce_strict_package_gate(&failing)
            .unwrap_err()
            .to_string();
        assert!(err.contains("com.unity.sample"), "{err}");
        assert!(err.contains("2.3"), "{err}");

        // 2. Passes once replaced with com.unbound.sample, with com.unity.modules.* and verified
        //    editor-only package allowed.
        let passing = make_project(
            &dir,
            policy,
            vec![
                Package {
                    name: "com.unity.modules.core".into(),
                    version: "1.0.0".into(),
                    source: PackageSource::BuiltIn,
                    root: dir.join("UnityEditor/Data/Resources/PackageManager/BuiltInPackages/com.unity.modules.core"),
                    testable: false,
                    replaces: None,
                    replaced_requested_version: None,
                    compat_version: None,
                    compat: None,
                },
                Package {
                    name: "com.unbound.sample".into(),
                    version: "2.3.0".into(),
                    source: PackageSource::Unbound,
                    root: unbound_root.clone(),
                    testable: false,
                    replaces: Some("com.unity.sample".into()),
                    replaced_requested_version: Some("2.3.1".into()),
                    compat_version: Some("2.3.0".into()),
                    compat: Some(UnboundCompat {
                        schema_version: 1,
                        replaces: "com.unity.sample".into(),
                        compat_version: "2.3.0".into(),
                        supported_versions: ">=2.0.0 <3.0.0".into(),
                        virtual_path_alias: true,
                        asmdef_guid_map: BTreeMap::new(),
                        guid_map: BTreeMap::new(),
                    }),
                },
            ],
            vec![UnreplacedUnityPackage {
                name: "com.unity.ide.sample".into(),
                requested_version: "1.0.0".into(),
                requested_major_minor: "1.0".into(),
                reason: "no replacement".into(),
                explicit_override: false,
                inspected_unity_root: Some(editor_only_root),
            }],
        );
        enforce_strict_package_gate(&passing).unwrap();

        // 3. Output artifact origin check rejects Unity BuiltInPackages / PackageCache / cache
        //    packages while allowing Assets and com.unbound.* outputs.
        verify_player_outputs(
            &passing,
            &[
                dir.join("Assets/Scripts/Game.cs"),
                unbound_root.join("Runtime/Sample.cs"),
            ],
        )
        .unwrap();

        let bad_cache = dir.join("Library/PackageCache/com.unity.ugui@2.0.0/Runtime/Image.cs");
        let out_err = verify_player_outputs(&passing, &[bad_cache])
            .unwrap_err()
            .to_string();
        assert!(
            out_err.contains("Library/PackageCache/com.unity.ugui@2.0.0"),
            "{out_err}"
        );

        let bad_builtin = dir.join(
            "UnityEditor/Data/Resources/PackageManager/BuiltInPackages/com.unity.ugui/Runtime/Image.cs",
        );
        assert!(verify_player_outputs(&passing, &[bad_builtin]).is_err());

        let bad_unbound_cache = unbound_project::cache_root()
            .join("packages/com.unity.addressables@2.0.0/Runtime/A.cs");
        assert!(verify_player_outputs(&passing, &[bad_unbound_cache]).is_err());

        // 4. Readiness audit splits runtime vs editor-only packages cleanly.
        let audit = audit_unbound_readiness(&failing);
        assert_eq!(audit.missing_runtime.len(), 1);
        assert_eq!(audit.missing_runtime[0].name, "com.unity.sample");
        assert!(audit.missing_editor_only.is_empty());

        let audit_passing = audit_unbound_readiness(&passing);
        assert_eq!(audit_passing.replaced.len(), 1);
        assert!(audit_passing.missing_runtime.is_empty());
        assert_eq!(audit_passing.missing_editor_only.len(), 1);
        assert_eq!(
            audit_passing.missing_editor_only[0].name,
            "com.unity.ide.sample"
        );

        // 5. Explicit `=unbound` override failure is rejected even in `hybrid` mode.
        let hybrid_explicit_fail = make_project(
            &dir,
            PackagePolicy {
                provider: PackageProvider::Hybrid,
                ..Default::default()
            },
            Vec::new(),
            vec![UnreplacedUnityPackage {
                name: "com.unity.missing".into(),
                requested_version: "1.0.0".into(),
                requested_major_minor: "1.0".into(),
                reason: "no com.unbound.* replacement found".into(),
                explicit_override: true,
                inspected_unity_root: None,
            }],
        );
        assert!(enforce_strict_package_gate(&hybrid_explicit_fail).is_err());

        // 6. Negative controls for `classify_package_role`: fail closed on runtime JSON/jslib,
        //    and on non-editor-only `.asmdef` inside `Tests/` or `Editor/`.
        let json_pkg = dir.join("pkg-runtime-json");
        std::fs::create_dir_all(json_pkg.join("Runtime")).unwrap();
        std::fs::write(
            json_pkg.join("package.json"),
            r#"{"name":"com.unity.j","version":"1.0.0"}"#,
        )
        .unwrap();
        std::fs::write(json_pkg.join("Runtime/Config.json"), "{}").unwrap();
        assert_eq!(classify_package_role(&json_pkg), PackageBuildRole::Runtime);

        let jslib_pkg = dir.join("pkg-runtime-jslib");
        std::fs::create_dir_all(jslib_pkg.join("Runtime")).unwrap();
        std::fs::write(
            jslib_pkg.join("package.json"),
            r#"{"name":"com.unity.js","version":"1.0.0"}"#,
        )
        .unwrap();
        std::fs::write(
            jslib_pkg.join("Runtime/Bridge.jslib"),
            "mergeInto(LibraryManager.library, {});",
        )
        .unwrap();
        assert_eq!(classify_package_role(&jslib_pkg), PackageBuildRole::Runtime);

        let tests_runtime_pkg = dir.join("pkg-tests-runtime-asmdef");
        std::fs::create_dir_all(tests_runtime_pkg.join("Tests/Runtime")).unwrap();
        std::fs::write(
            tests_runtime_pkg.join("package.json"),
            r#"{"name":"com.unity.t","version":"1.0.0"}"#,
        )
        .unwrap();
        std::fs::write(
            tests_runtime_pkg.join("Tests/Runtime/PlayTests.asmdef"),
            r#"{"name":"PlayTests","includePlatforms":[]}"#,
        )
        .unwrap();
        assert_eq!(
            classify_package_role(&tests_runtime_pkg),
            PackageBuildRole::Runtime
        );

        let bad_editor_asmdef_pkg = dir.join("pkg-editor-bad-asmdef");
        std::fs::create_dir_all(bad_editor_asmdef_pkg.join("Editor")).unwrap();
        std::fs::write(
            bad_editor_asmdef_pkg.join("package.json"),
            r#"{"name":"com.unity.e","version":"1.0.0"}"#,
        )
        .unwrap();
        std::fs::write(
            bad_editor_asmdef_pkg.join("Editor/Bad.asmdef"),
            r#"{"name":"Bad","includePlatforms":[]}"#,
        )
        .unwrap();
        assert_eq!(
            classify_package_role(&bad_editor_asmdef_pkg),
            PackageBuildRole::Runtime
        );

        // 7. Extra user Unity package directory (`--packages`) is also caught by forbidden_unity_origin.
        let user_unity_dir = dir.join("extra-user-unity-pkgs");
        let bad_user_file = user_unity_dir.join("com.unity.ugui@2.0.0/Runtime/Image.cs");
        assert!(
            forbidden_unity_origin(
                &bad_user_file,
                &dir.join("UnityEditor/Data/Resources/PackageManager/BuiltInPackages"),
                &dir.join("Library/PackageCache"),
                &unbound_project::cache_root().join("packages"),
                std::slice::from_ref(&user_unity_dir),
            )
            .is_some()
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}
