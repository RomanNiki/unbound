//! The model of a Unity project: release and compatibility profile, settings, packages, the asset
//! database and the script assembly graph.
pub mod assemblies;
pub mod assembly_identity;
pub mod assetdb;
pub mod builtin_shaders;
pub mod compile;
pub mod denoiser;
pub mod editor_archive;
pub mod git_packages;
pub mod install;
pub mod md4;
pub mod modules;
pub mod net;
pub mod packages;
pub mod plugin_defaults;
pub mod plugins;
pub mod releases;
pub mod response_files;
pub mod script_class;
pub mod semver;
pub mod settings;
pub mod upm_config;

use anyhow::{Context, Result};
use rayon::prelude::*;
use std::{
    collections::{BTreeMap, HashMap},
    ffi::OsString,
    path::{Path, PathBuf},
};
use unbound_compat::{CompileMode, Profile, UnityVersion};

pub use assemblies::{Graph, ScriptAssembly};
pub use assetdb::AssetDb;
pub use compile::CodeOptimization;
pub use install::UnityInstall;
pub use packages::{
    Package, PackagePolicy, PackageProvider, PackageSource, UnboundCompat, UnreplacedUnityPackage,
};
pub use settings::{PlayModeAtlases, Settings};

/// The global cache: `UNBOUND_CACHE`, else `UNBOUND_CACHE_DIR`, else `$XDG_CACHE_HOME/unbound`,
/// else `%LOCALAPPDATA%\unbound` on Windows and `~/.cache/unbound` elsewhere.
pub fn cache_root() -> PathBuf {
    cache_root_with(cfg!(windows), &install::home(), |key| {
        std::env::var_os(key)
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
    })
}

fn cache_root_with(
    is_windows: bool,
    home: &Path,
    mut env_path: impl FnMut(&str) -> Option<PathBuf>,
) -> PathBuf {
    if let Some(dir) = env_path("UNBOUND_CACHE") {
        return dir;
    }
    if let Some(dir) = env_path("UNBOUND_CACHE_DIR") {
        return dir;
    }
    if let Some(dir) = env_path("XDG_CACHE_HOME") {
        return dir.join("unbound");
    }
    if is_windows && let Some(local) = env_path("LOCALAPPDATA") {
        return local.join("unbound");
    }
    home.join(".cache/unbound")
}

/// Options affecting how a project is opened (from Editor command-line arguments).
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct OpenOptions {
    /// Relative path from the project root to a redirected `Library/` folder (`-library-redirect`),
    /// as Multiplayer Play Mode passes for virtual project clones (`-library-redirect ../..`).
    pub library_redirect: Option<PathBuf>,
    /// Read-only asset database (`-readonly`): do not create or modify `ProjectSettings/`,
    /// `Packages/` or asset `.meta` files.
    pub read_only: bool,
    /// Explicit package provider policy; when `None`, resolved from environment variables
    /// (`UNBOUND_PACKAGE_PROVIDER`, `UNBOUND_PACKAGE_OVERRIDES`, `UNBOUND_UNBOUND_PACKAGES`)
    /// and `<unbound_dir>/package-provider.toml`.
    pub package_policy: Option<packages::PackagePolicy>,
    /// When `true`, do not fail `Project::open_with_options` on unreplaced `com.unity.*` packages
    /// in strict `unbound` mode or explicit `=unbound` overrides (used by `unbound doctor`,
    /// `unbound info`, and player build gate diagnostics).
    pub allow_unreplaced_unity: bool,
}

impl OpenOptions {
    /// Parses Editor command-line arguments (`-library-redirect <rel>`, `-readonly`).
    pub fn from_command_line(args: &[String]) -> Result<Self> {
        let mut options = Self::default();
        let mut i = 0;
        while i < args.len() {
            if args[i].eq_ignore_ascii_case("-library-redirect") {
                let value = args.get(i + 1).ok_or_else(|| {
                    anyhow::anyhow!(
                        "invalid -library-redirect: missing relative path to an existing Library folder"
                    )
                })?;
                if value.is_empty() || Path::new(value).is_absolute() {
                    anyhow::bail!(
                        "invalid -library-redirect '{value}': expected a relative path to an existing Library folder"
                    );
                }
                options.library_redirect = Some(PathBuf::from(value));
                i += 2;
                continue;
            }
            if args[i].eq_ignore_ascii_case("-readonly") {
                options.read_only = true;
            }
            i += 1;
        }
        Ok(options)
    }
}

#[derive(Clone)]
pub struct Project {
    pub root: PathBuf,
    /// `<root>/Assets`
    pub assets: PathBuf,
    /// The project root whose `Packages/` holds `manifest.json` (equals `root` for normal projects,
    /// or the main project root for a virtual project clone whose own `Packages/` is empty).
    pub packages_root: PathBuf,
    /// Validated canonical directory named by `-library-redirect`, when opening a virtual project clone.
    pub library_redirect: Option<PathBuf>,
    /// Options this project was opened with.
    pub open_options: OpenOptions,
    pub version: UnityVersion,
    pub profile: Profile,
    pub install: UnityInstall,
    pub settings: Settings,
    pub packages: Vec<Package>,
    pub missing_packages: Vec<(String, String, String)>,
    /// Registry packages resolved at another version than asked for (`Resolution::inexact`).
    pub inexact_packages: Vec<(String, String)>,
    /// Active package provider policy used to resolve `packages`.
    pub package_policy: packages::PackagePolicy,
    /// Non-module `com.unity.*` packages that required `unbound` provider and lacked a compatible
    /// `com.unbound.*` replacement (only non-empty when opened with `allow_unreplaced_unity`).
    pub unreplaced_unity_packages: Vec<packages::UnreplacedUnityPackage>,
    pub package_feature_lock: packages::FeatureLock,
}

/// The path of Unbound's own directory in a project's root, where nothing else is asked for:
/// everything Unbound keeps per project (caches, the project view, logs, results). Isolated under
/// `Library/` so Unity projects' `.gitignore` rules ignore it while keeping Unity's own files in
/// `Library/` untouched.
pub const UNBOUND_DIR: &str = "Library/Unbound";

/// The environment variable that names another place for that directory (the command line's
/// `--project-data` sets it): relative to the project's root, or absolute.
pub const PROJECT_DATA_VARIABLE: &str = "UNBOUND_PROJECT_DATA";

/// Where Unbound kept its directory before moving it under `Library/`, relative to the project.
pub const FORMER_UNBOUND_DIR: &str = "LibraryUnbound";

/// The authored project folders Unbound's directory may not be, or be in.
const NOT_FOR_PROJECT_DATA: &[&str] = &["Assets", "Packages", "ProjectSettings"];

/// The place asked for, read once: the process works on one project.
fn asked_project_data() -> Option<&'static Path> {
    static ASKED: std::sync::OnceLock<Option<PathBuf>> = std::sync::OnceLock::new();
    ASKED
        .get_or_init(|| {
            std::env::var_os(PROJECT_DATA_VARIABLE)
                .filter(|v| !v.is_empty())
                .map(PathBuf::from)
        })
        .as_deref()
}

/// A path without its `.` and `..` components (no link is read).
fn lexical(path: &Path) -> PathBuf {
    let mut clean = PathBuf::new();
    for part in path.components() {
        match part {
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                clean.pop();
            }
            other => clean.push(other),
        }
    }
    clean
}

/// Unbound's directory for a project root and the place asked for (`None`: the default,
/// `<project>/Library/Unbound`): a relative place is in the project, an absolute one anywhere.
/// Existing ancestor symlinks (such as `/tmp` -> `/private/tmp` on macOS) are resolved via
/// [`landing`] so the returned path agrees with `Project::root` and `std::env::current_dir()`.
pub fn unbound_dir_at(project_root: &Path, asked: Option<&Path>) -> PathBuf {
    let path = match asked {
        None => project_root.join("Library").join("Unbound"),
        Some(asked) => lexical(&project_root.join(asked)),
    };
    landing(&path)
}

/// Unbound's directory of a project: the one place that names it. `<project>/Library/Unbound`
/// unless `--project-data` or `UNBOUND_PROJECT_DATA` asks for another.
pub fn unbound_dir(project_root: &Path) -> PathBuf {
    unbound_dir_at(project_root, asked_project_data())
}

/// `path` with its links resolved, as [`Path::canonicalize`], but without the verbatim prefix
/// Windows gives it (`\\?\C:\...` is `C:\...`, `\\?\UNC\host\share` is `\\host\share`): a verbatim
/// path takes no `/` separators, which Unity paths joined onto it use.
pub fn canonical(path: &Path) -> std::io::Result<PathBuf> {
    let resolved = path.canonicalize()?;
    #[cfg(windows)]
    {
        let text = resolved.to_string_lossy();
        if let Some(unc) = text.strip_prefix(r"\\?\UNC\") {
            return Ok(PathBuf::from(format!(r"\\{unc}")));
        }
        if let Some(plain) = text.strip_prefix(r"\\?\")
            && plain.as_bytes().get(1) == Some(&b':')
        {
            return Ok(PathBuf::from(plain));
        }
    }
    Ok(resolved)
}

/// A relative path as Unity spells it: `/` between its parts (Windows separates them with `\`).
pub fn unity_path(relative: &Path) -> String {
    let text = relative.to_string_lossy();
    if cfg!(windows) {
        text.replace('\\', "/")
    } else {
        text.into_owned()
    }
}

/// Where a path lands: the links of its longest existing part followed (which also gives that
/// part the case the volume has for it), the rest appended as spelled.
pub fn landing(path: &Path) -> PathBuf {
    let mut rest = Vec::new();
    let mut existing = path;
    loop {
        if let Ok(landed) = canonical(existing) {
            return rest.iter().rev().fold(landed, |path, part| path.join(part));
        }
        match (existing.parent(), existing.file_name()) {
            (Some(parent), Some(name)) => {
                rest.push(name.to_os_string());
                existing = parent;
            }
            _ => return path.to_path_buf(),
        }
    }
}

/// Whether the volume finds an existing directory under its name in another case.
fn ignores_case(directory: &Path) -> bool {
    let Some(name) = directory.file_name().and_then(|n| n.to_str()) else {
        return false;
    };
    let swapped: String = name
        .chars()
        .map(|c| {
            if c.is_uppercase() {
                c.to_lowercase().next().unwrap_or(c)
            } else {
                c.to_uppercase().next().unwrap_or(c)
            }
        })
        .collect();
    swapped != name && directory.with_file_name(swapped).exists()
}

/// Whether a directory is in a project's folder, by where both land.
fn in_project(project_root: &Path, dir: &Path) -> bool {
    landing(dir).starts_with(landing(project_root))
}

/// Why a directory cannot be Unbound's for this project (`None`: it can): the project's folder
/// itself or one that holds it, the authored folders or anything in them, and Unity's `Library/`
/// or anything in it other than `Library/Unbound` (and subdirectories under it). Decided on where
/// the path lands (the directory need not exist yet): through links, and in the case the volume
/// has for the folders.
pub fn refused_project_data(project_root: &Path, dir: &Path) -> Option<String> {
    let (root, candidate) = (landing(project_root), landing(dir));
    if root.starts_with(&candidate) {
        return Some(format!(
            "{} is the project's folder or holds it: Unbound's project data needs a directory of its own",
            dir.display()
        ));
    }
    // Where the volume ignores case, a folder that is not there yet is named in any case.
    let mut rest_parts = candidate
        .strip_prefix(&root)
        .ok()
        .into_iter()
        .flat_map(|rest| rest.components())
        .map(|part| part.as_os_str().to_string_lossy().into_owned());
    let first = rest_parts.next();
    let second = rest_parts.next();
    let case_insensitive = ignores_case(&root);
    for name in NOT_FOR_PROJECT_DATA {
        let same_name = case_insensitive
            && first
                .as_deref()
                .is_some_and(|first| first.eq_ignore_ascii_case(name));
        if same_name || candidate.starts_with(landing(&root.join(name))) {
            return Some(format!(
                "{} is in the project's {name}/ folder: Unbound's project data may not be in Assets/, Packages/, ProjectSettings/ or Unity's Library/ (other than Library/Unbound)",
                dir.display()
            ));
        }
    }
    let library_root = landing(&root.join("Library"));
    let in_library = (case_insensitive
        && first
            .as_deref()
            .is_some_and(|first| first.eq_ignore_ascii_case("Library")))
        || candidate.starts_with(&library_root);
    if in_library {
        // Resolve only up to Library/, not Library/Unbound itself, so a symlink at Library/Unbound
        // pointing into another Library/ folder is refused.
        let sub = candidate
            .strip_prefix(&library_root)
            .ok()
            .and_then(|rest| rest.components().next())
            .map(|part| part.as_os_str().to_string_lossy().into_owned());
        let lib_ignores_case = case_insensitive || ignores_case(&library_root);
        let under_unbound = sub.as_deref().is_some_and(|s| {
            s == "Unbound" || (lib_ignores_case && s.eq_ignore_ascii_case("Unbound"))
        });
        let same_unbound = case_insensitive
            && first
                .as_deref()
                .is_some_and(|first| first.eq_ignore_ascii_case("Library"))
            && second
                .as_deref()
                .is_some_and(|second| second.eq_ignore_ascii_case("Unbound"));
        if !same_unbound && !under_unbound {
            return Some(format!(
                "{} is in the project's Library/ folder: Unbound's project data may not be in Assets/, Packages/, ProjectSettings/ or Unity's Library/ (other than Library/Unbound)",
                dir.display()
            ));
        }
    }
    None
}

/// Whether a directory is the Unbound directory of some project in this process, by the place
/// asked for (`None`: the default `Library/Unbound`; a relative place: the path's end; an absolute
/// one: the path itself).
pub fn is_unbound_dir_at(dir: &Path, asked: Option<&Path>) -> bool {
    match asked {
        None => dir.ends_with(UNBOUND_DIR),
        Some(asked) if asked.is_absolute() => {
            let dir_clean = lexical(dir);
            let asked_clean = lexical(asked);
            dir_clean == asked_clean || landing(&dir_clean) == landing(&asked_clean)
        }
        Some(asked) => dir.ends_with(lexical(asked)),
    }
}

/// [`is_unbound_dir_at`] for the place this process was asked for.
pub fn is_unbound_dir(dir: &Path) -> bool {
    is_unbound_dir_at(dir, asked_project_data())
}

/// The caches of a former directory: made again, so removed with it. Everything else there
/// (logs, test results, the settings the game set, what a script or a tool put there) moves.
const CACHES_OF_FORMER: &[&str] = &[
    "Imports",
    "ScriptAssemblies",
    "AdaptedAssemblies",
    "GeneratedShaders",
    "ImportArtifacts",
    "ScriptedImporterCache",
    "VfxCompiledCache",
    "shader-declarations",
    "ProjectView",
    "Caching",
    "BakedGI",
    "RealtimeGI",
    "RealtimeUVs",
];

/// A file or folder copied (links as links), for a move between volumes.
fn copy_entry(from: &Path, to: &Path) -> std::io::Result<()> {
    let kind = std::fs::symlink_metadata(from)?.file_type();
    if kind.is_symlink() {
        let target = std::fs::read_link(from)?;
        #[cfg(unix)]
        return std::os::unix::fs::symlink(target, to);
        #[cfg(windows)]
        {
            if std::fs::metadata(from).is_ok_and(|m| m.is_dir()) {
                if std::os::windows::fs::symlink_dir(&target, to).is_ok()
                    && std::fs::metadata(to).is_ok_and(|m| m.is_dir())
                    && std::fs::read_dir(to).is_ok()
                {
                    return Ok(());
                }
                let _ = std::fs::remove_dir(to).or_else(|_| std::fs::remove_file(to));
                // Without working symlinks, fall back to copying the resolved directory.
                std::fs::create_dir_all(to)?;
                for entry in std::fs::read_dir(from)? {
                    let entry = entry?;
                    copy_entry(&entry.path(), &to.join(entry.file_name()))?;
                }
                return Ok(());
            }
            let source_exists = std::fs::metadata(from).is_ok();
            if std::os::windows::fs::symlink_file(&target, to).is_ok()
                && (if source_exists {
                    std::fs::metadata(to).is_ok_and(|m| m.is_file())
                } else {
                    std::fs::symlink_metadata(to).is_ok()
                })
            {
                return Ok(());
            }
            let _ = std::fs::remove_file(to);
            if !source_exists {
                return Ok(());
            }
            return std::fs::hard_link(from, to).or_else(|_| std::fs::copy(from, to).map(|_| ()));
        }
    } else if kind.is_dir() {
        std::fs::create_dir_all(to)?;
        for entry in std::fs::read_dir(from)? {
            let entry = entry?;
            copy_entry(&entry.path(), &to.join(entry.file_name()))?;
        }
        Ok(())
    } else {
        std::fs::copy(from, to).map(|_| ())
    }
}

/// Moves a file or folder: renamed where both are on one volume, else copied (the source goes
/// with its directory). The copy is made under another name and renamed into place when it is
/// whole, so a copy that fails or is cut short never counts as the entry.
fn move_entry(from: &Path, to: &Path) -> std::io::Result<()> {
    std::fs::rename(from, to).or_else(|_| copy_into_place(from, to))
}

/// A whole copy at `to`, or none: made beside it under another name and renamed when done.
fn copy_into_place(from: &Path, to: &Path) -> std::io::Result<()> {
    let mut partial = to.as_os_str().to_os_string();
    partial.push(format!(".{}.partial", std::process::id()));
    let partial = PathBuf::from(partial);
    let copied = copy_entry(from, &partial).and_then(|()| std::fs::rename(&partial, to));
    if copied.is_err() {
        let _ = if partial.is_dir() {
            std::fs::remove_dir_all(&partial)
        } else {
            std::fs::remove_file(&partial)
        };
    }
    copied
}

/// Makes a project's Unbound directory ready: creates it, in the project with a `.gitignore`
/// that ignores all of it (Unbound does not edit the project's own `.gitignore`), and retires a
/// former `LibraryUnbound`: its caches ([`CACHES_OF_FORMER`]) are removed, as they are made again;
/// everything else moves over where the new directory has no entry of that name. Nothing else of
/// `Library/` is touched. Answers what to say when a former directory was retired.
pub fn prepare_unbound_dir(project_root: &Path, dir: &Path) -> std::io::Result<Option<String>> {
    std::fs::create_dir_all(dir)?;
    // A directory outside the project is in no project's version control.
    let ignore = dir.join(".gitignore");
    if in_project(project_root, dir) && !ignore.exists() {
        std::fs::write(&ignore, "*\n")?;
    }
    let former = project_root.join(FORMER_UNBOUND_DIR);
    // Do not retire the former directory if the user explicitly asked for it (or a path inside it).
    if landing(dir).starts_with(landing(&former)) {
        return Ok(None);
    }
    // A link is not followed: only a directory of Unbound's own is retired.
    if !std::fs::symlink_metadata(&former).is_ok_and(|m| m.is_dir()) {
        return Ok(None);
    }
    let mut kept = Vec::new();
    let mut entries: Vec<_> = std::fs::read_dir(&former)?
        .filter_map(|entry| entry.ok().map(|entry| entry.file_name()))
        .collect();
    entries.sort();
    for name in entries {
        let to = dir.join(&name);
        let cache = CACHES_OF_FORMER.iter().any(|cache| name == *cache);
        if cache || name == ".gitignore" || std::fs::symlink_metadata(&to).is_ok() {
            continue;
        }
        move_entry(&former.join(&name), &to)?;
        kept.push(name.to_string_lossy().into_owned());
    }
    std::fs::remove_dir_all(&former)?;
    Ok(Some(format!(
        "{} removed: Unbound keeps its files in {} now and makes its caches again{}",
        former.display(),
        dir.display(),
        if kept.is_empty() {
            String::new()
        } else {
            format!(" (kept: {})", kept.join(", "))
        }
    )))
}

/// Combined result of a single filesystem walk over `Assets/` and resolved packages:
/// the asset database, precompiled managed plugins, authored GUID collision map, and
/// script-graph inputs (`.asmdef`, `.asmref`, `.cs`).
pub struct ProjectScan {
    pub db: AssetDb,
    pub plugins: Vec<plugins::Plugin>,
    pub authored_guids: BTreeMap<unbound_yaml::Guid, Vec<String>>,
    pub scripts: Vec<assemblies::ScannedScript>,
}

#[derive(Default)]
struct RootScanBatch {
    dlls: Vec<(PathBuf, String, bool)>,
    metas: Vec<(PathBuf, PathBuf, String, bool, Option<bool>)>,
    scripts: Vec<assemblies::ScannedScript>,
    has_symlinks: bool,
}

fn scan_root_dir(
    root_index: usize,
    root_dir: &Path,
    virtual_path: &str,
    mutable: bool,
    dir: &Path,
    inside_folder_plugin: bool,
    is_folder_plugin: fn(&Path) -> bool,
) -> RootScanBatch {
    let Ok(read_dir) = std::fs::read_dir(dir) else {
        return RootScanBatch::default();
    };
    let mut siblings: HashMap<OsString, bool> = HashMap::new();
    let mut raw_metas: Vec<PathBuf> = Vec::new();
    let mut batch = RootScanBatch::default();
    let mut subdirs: Vec<(PathBuf, bool)> = Vec::new();

    for entry in read_dir.flatten() {
        let name = entry.file_name();
        if assetdb::is_hidden(&name.to_string_lossy()) {
            continue;
        }
        let Ok(ft) = entry.file_type() else {
            continue;
        };
        let path = entry.path();
        let (is_dir, is_file) = if ft.is_symlink() {
            if mutable {
                batch.has_symlinks = true;
            }
            let Ok(meta) = std::fs::metadata(&path) else {
                continue;
            };
            let is_dir = meta.is_dir();
            if is_dir && assetdb::is_symlink_dir_cycle(root_dir, &path, &meta) {
                continue;
            }
            (is_dir, meta.is_file())
        } else {
            (ft.is_dir(), ft.is_file())
        };

        if is_file {
            if name.to_string_lossy().ends_with(".meta") {
                raw_metas.push(path);
                continue;
            }
            siblings.insert(name, false);
            let Some(ext) = path.extension().and_then(|e| e.to_str()) else {
                continue;
            };
            if ext.eq_ignore_ascii_case("dll") {
                let relative = path.strip_prefix(root_dir).unwrap_or(&path);
                let project_path = format!("{virtual_path}/{}", unity_path(relative));
                if !assetdb::is_special_default_imported_folder(&project_path) {
                    batch.dlls.push((path, project_path, mutable));
                }
            } else {
                let kind = match ext {
                    "asmdef" => Some(assemblies::ScannedScriptKind::Asmdef),
                    "asmref" => Some(assemblies::ScannedScriptKind::Asmref),
                    "cs" => Some(assemblies::ScannedScriptKind::Cs),
                    _ => None,
                };
                if let Some(kind) = kind {
                    let relative = path.strip_prefix(root_dir).unwrap_or(&path);
                    let script_virtual_path = if kind == assemblies::ScannedScriptKind::Cs {
                        format!("{virtual_path}/{}", unity_path(relative))
                    } else {
                        String::new()
                    };
                    batch.scripts.push(assemblies::ScannedScript {
                        root_index,
                        file: path.clone(),
                        relative: relative.to_path_buf(),
                        virtual_path: script_virtual_path,
                        kind,
                    });
                }
            }
        } else if is_dir {
            siblings.insert(name, true);
            let child_inside = inside_folder_plugin || is_folder_plugin(&path);
            subdirs.push((path, child_inside));
        }
    }

    let track_authored = !inside_folder_plugin;
    batch.metas.reserve(raw_metas.len());
    for meta_path in raw_metas {
        let file = meta_path.with_extension("");
        let sibling_is_dir = file
            .file_name()
            .and_then(|asset_name| siblings.get(asset_name).copied());
        let relative = file.strip_prefix(root_dir).unwrap_or(&file);
        let asset_path = format!("{virtual_path}/{}", unity_path(relative));
        batch
            .metas
            .push((meta_path, file, asset_path, track_authored, sibling_is_dir));
    }

    if subdirs.len() > 1 {
        let nested: Vec<RootScanBatch> = subdirs
            .into_par_iter()
            .map(|(sub, child_inside)| {
                scan_root_dir(
                    root_index,
                    root_dir,
                    virtual_path,
                    mutable,
                    &sub,
                    child_inside,
                    is_folder_plugin,
                )
            })
            .collect();
        for mut child in nested {
            batch.has_symlinks |= child.has_symlinks;
            batch.dlls.append(&mut child.dlls);
            batch.metas.append(&mut child.metas);
            batch.scripts.append(&mut child.scripts);
        }
    } else if let Some((sub, child_inside)) = subdirs.into_iter().next() {
        let mut child = scan_root_dir(
            root_index,
            root_dir,
            virtual_path,
            mutable,
            &sub,
            child_inside,
            is_folder_plugin,
        );
        batch.has_symlinks |= child.has_symlinks;
        batch.dlls.append(&mut child.dlls);
        batch.metas.append(&mut child.metas);
        batch.scripts.append(&mut child.scripts);
    }

    batch
}

impl Project {
    pub fn open(root: &Path) -> Result<Self> {
        Self::open_with_options(root, &OpenOptions::default())
    }

    pub fn open_with_options(root: &Path, options: &OpenOptions) -> Result<Self> {
        let root = canonical(root).with_context(|| format!("project {}", root.display()))?;
        let library_redirect = match &options.library_redirect {
            Some(rel) => {
                if rel.as_os_str().is_empty() || rel.is_absolute() {
                    anyhow::bail!(
                        "invalid -library-redirect '{}': expected a relative path to an existing Library folder",
                        rel.display()
                    );
                }
                let target = root.join(rel);
                if !target.is_dir() {
                    anyhow::bail!(
                        "invalid -library-redirect '{}': directory '{}' does not exist",
                        rel.display(),
                        target.display()
                    );
                }
                Some(
                    canonical(&target).with_context(|| {
                        format!("resolving -library-redirect '{}'", rel.display())
                    })?,
                )
            }
            None => None,
        };
        let packages_root = if root.join("Packages/manifest.json").exists() {
            root.clone()
        } else if let Some(ref redirect) = library_redirect {
            // Unity's layout: <main>/Library/VP/<id> with -library-redirect ../.. -> <main>/Library.
            // Unbound's project-view layout: <main>/Library/Unbound/Library/VP/<id> with Assets
            // symlinked to <main>/Library/Unbound/ProjectView/Assets -> <main>/Assets.
            let from_redirect = redirect
                .parent()
                .filter(|p| p.join("Packages/manifest.json").exists())
                .map(Path::to_path_buf);
            let from_assets = canonical(&root.join("Assets"))
                .ok()
                .and_then(|a| a.parent().map(Path::to_path_buf))
                .filter(|p| p.join("Packages/manifest.json").exists());
            let from_settings = canonical(&root.join("ProjectSettings"))
                .ok()
                .and_then(|s| s.parent().map(Path::to_path_buf))
                .filter(|p| p.join("Packages/manifest.json").exists());
            from_redirect
                .or(from_assets)
                .or(from_settings)
                .with_context(|| {
                format!(
                    "Packages/manifest.json is missing in '{}' and could not be located via -library-redirect '{}'",
                    root.display(),
                    options
                        .library_redirect
                        .as_deref()
                        .unwrap_or(Path::new(""))
                        .display()
                )
            })?
        } else {
            root.clone()
        };
        let version_txt = std::fs::read_to_string(root.join("ProjectSettings/ProjectVersion.txt"))
            .context("not a Unity project: ProjectSettings/ProjectVersion.txt is missing")?;
        let version = UnityVersion::from_project_version_txt(&version_txt)?;
        let profile = Profile::for_version(version)?;
        if profile.approximate {
            tracing::warn!(
                "no compatibility profile for Unity {}.{}; using {}",
                version.major,
                version.minor,
                profile.data.family
            );
        }
        let install = UnityInstall::find(version, profile.release())?;
        let data = unbound_dir(&root);
        if let Some(refused) = refused_project_data(&root, &data) {
            anyhow::bail!("--project-data / {PROJECT_DATA_VARIABLE}: {refused}");
        }
        match prepare_unbound_dir(&root, &data) {
            Ok(Some(retired)) => tracing::warn!("{retired}"),
            Ok(None) => {}
            Err(e) => tracing::warn!("{}: {e}", data.display()),
        }
        if !options.read_only {
            settings::write_missing_input_manager(&root, &profile);
        }
        let settings = Settings::read(&root)?;
        let package_policy = match &options.package_policy {
            Some(policy) => policy.clone(),
            None => packages::PackagePolicy::resolve_for_project(&data)?,
        };
        let resolution = packages::resolve_with_policy(
            &packages_root,
            &install,
            unbound_compat::PackageResolutionRules::for_version(version),
            &package_policy,
        )?;
        if !options.allow_unreplaced_unity && !resolution.unreplaced_unity.is_empty() {
            anyhow::bail!(
                "{}",
                packages::format_unreplaced_unity_error(&resolution.unreplaced_unity)
            );
        }
        Ok(Self {
            assets: root.join("Assets"),
            root,
            packages_root,
            library_redirect,
            open_options: options.clone(),
            version,
            profile,
            install,
            settings,
            packages: resolution.packages,
            missing_packages: resolution.missing,
            inexact_packages: resolution.inexact,
            package_policy,
            unreplaced_unity_packages: resolution.unreplaced_unity,
            package_feature_lock: resolution.feature_lock,
        })
    }

    /// Unity's built-in shader sources for the install's release (downloaded once).
    pub fn builtin_shaders(&self) -> Result<builtin_shaders::BuiltinShaders> {
        let txt =
            std::fs::read_to_string(self.root.join("ProjectSettings/ProjectVersion.txt")).ok();
        builtin_shaders::BuiltinShaders::find(&self.install, txt.as_deref())
    }

    /// `<project>/Library/Unbound`: everything Unbound keeps per project.
    pub fn unbound_dir(&self) -> PathBuf {
        unbound_dir(&self.root)
    }

    /// The asset folders the project holds itself: `Assets` and the packages embedded in
    /// `Packages/` or kept in a local folder. Packages from the registry, the installation or Git
    /// are immutable.
    pub fn project_roots(&self) -> Vec<&Path> {
        let mut roots = vec![self.assets.as_path()];
        roots.extend(
            self.packages
                .iter()
                .filter(|p| matches!(p.source, PackageSource::Embedded | PackageSource::Local))
                .map(|p| p.root.as_path()),
        );
        roots
    }

    /// The asset folders where the Editor may write (a new asset's `.meta` file, edited importer
    /// settings): empty when opened with `-readonly`, otherwise [`Self::project_roots`].
    pub fn editable_roots(&self) -> Vec<&Path> {
        if self.open_options.read_only {
            return Vec::new();
        }
        self.project_roots()
    }

    /// The directories of the asset database's roots with the paths Unity gives them
    /// (`Assets`, `Packages/<name>`).
    pub fn asset_root_dirs(&self) -> Vec<(&Path, String)> {
        self.asset_roots()
            .into_iter()
            .map(|root| (root.dir, root.virtual_path))
            .collect()
    }

    fn asset_roots(&self) -> Vec<assetdb::Root<'_>> {
        let mut roots = vec![assetdb::Root {
            dir: &self.assets,
            virtual_path: "Assets".into(),
        }];
        for package in &self.packages {
            roots.push(assetdb::Root {
                dir: &package.root,
                virtual_path: format!("Packages/{}", package.name),
            });
        }
        roots
    }

    /// What the Editor writes into `ProjectSettings/ProjectVersion.txt` when it opens a project of
    /// its own release whose file names the release without its build revision: the release and
    /// the release with its revision (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/projectwrites `exit.ProjectSettings/ProjectVersion.txt`). Returns whether it
    /// wrote. A project of another release is left as it is (the Editor would upgrade it).
    pub fn complete_version_file(&self) -> Result<bool> {
        let path = self.root.join("ProjectSettings/ProjectVersion.txt");
        let text = std::fs::read_to_string(&path)?;
        if self.version != self.install.version || text.contains("m_EditorVersionWithRevision:") {
            return Ok(false);
        }
        let Some(revision) = builtin_shaders::revision(&self.install, None) else {
            return Ok(false);
        };
        let version = self.version;
        std::fs::write(
            &path,
            format!(
                "m_EditorVersion: {version}\nm_EditorVersionWithRevision: {version} ({revision})\n"
            ),
        )?;
        Ok(true)
    }

    /// The build revision of the project's release (`907bc2d768b5`), as the Editor of that
    /// release knows it: the installation's when it is that release, else the one the project's
    /// version file states for it. None when neither tells it.
    pub fn revision(&self) -> Option<String> {
        let text =
            std::fs::read_to_string(self.root.join("ProjectSettings/ProjectVersion.txt")).ok();
        builtin_shaders::release_revision(&self.install, self.version, text.as_deref())
    }

    /// Package `(name, root)` mappings for shader `#include "Packages/<name>/..."` resolution.
    /// Includes each resolved package's own name plus, for replaced packages with
    /// `virtualPathAlias == true`, the original `com.unity.*` package name pointing to the same root.
    pub fn shader_include_packages(&self) -> Vec<(String, PathBuf)> {
        let mut out = Vec::with_capacity(self.packages.len());
        for p in &self.packages {
            out.push((p.name.clone(), p.root.clone()));
            if p.virtual_path_alias()
                && let Some(orig) = &p.replaces
            {
                out.push((orig.clone(), p.root.clone()));
            }
        }
        out
    }

    /// Builds a map from absolute file path (normalized via `landing`) to sorted lowercase alias
    /// GUID strings declared in `unbound-compat.json` `guidMap` across all resolved packages.
    /// Used by runtime config and mobile builders so `m_Script` and asset indices register original
    /// Unity GUIDs alongside each `com.unbound.*` file's own `.meta` GUID.
    pub fn compat_guid_aliases_by_file(&self) -> HashMap<PathBuf, Vec<String>> {
        let mut by_file: HashMap<PathBuf, Vec<String>> = HashMap::new();
        for pkg in &self.packages {
            let Some(compat) = &pkg.compat else {
                continue;
            };
            for (guid_str, rel_path) in &compat.guid_map {
                let Some(parsed) = unbound_yaml::Guid::parse(guid_str) else {
                    continue;
                };
                let rel_norm = rel_path.replace('\\', "/");
                let rel_norm = rel_norm.trim_start_matches('/');
                let file = pkg.root.join(rel_norm);
                let normalized = landing(&file);
                let guid_hex = parsed.to_string();
                let entry = by_file.entry(normalized.clone()).or_default();
                if !entry.contains(&guid_hex) {
                    entry.push(guid_hex.clone());
                }
                if file != normalized {
                    let raw_entry = by_file.entry(file).or_default();
                    if !raw_entry.contains(&guid_hex) {
                        raw_entry.push(guid_hex);
                    }
                }
            }
        }
        for list in by_file.values_mut() {
            list.sort();
        }
        by_file
    }

    pub fn asset_db(&self) -> AssetDb {
        let mut db = AssetDb::scan_with_cache(&self.asset_roots(), Some(&self.unbound_dir()));
        db.apply_package_aliases(&self.packages);
        db
    }

    /// The .NET Framework 4.8 class library the Editor compiles against: every Editor-only
    /// assembly, and runtime assemblies at that API compatibility level.
    pub fn framework_references(&self) -> Vec<PathBuf> {
        let bcl = self.install.data.join(&self.profile.data.bcl);
        let mut out = dll_files(&bcl.join("Facades"));
        out.extend(
            self.profile
                .data
                .bcl_assemblies
                .iter()
                .map(|name| bcl.join(name)),
        );
        out
    }

    /// The .NET Standard 2.1 class library of runtime assemblies at that API compatibility level:
    /// `netstandard.dll`, its facades, the .NET Framework shims and the extensions, as the Editor
    /// lists them.
    pub fn net_standard_references(&self) -> Vec<PathBuf> {
        let root = self.install.data.join("NetStandard");
        let mut out = Vec::new();
        for dir in [
            "ref/2.1.0",
            "compat/2.1.0/shims/netstandard",
            "compat/2.1.0/shims/netfx",
            "Extensions/2.0.0",
        ] {
            out.extend(dll_files(&root.join(dir)));
        }
        out
    }

    /// The class library a runtime assembly of the target compiles against.
    pub fn bcl_references(&self, target_group: &str) -> Vec<PathBuf> {
        if self.settings.uses_net_standard(target_group) {
            self.net_standard_references()
        } else {
            self.framework_references()
        }
    }

    /// Every managed plugin DLL of the project and its packages.
    pub fn plugins(&self) -> Vec<plugins::Plugin> {
        self.discover_plugins(None).0
    }

    /// Lists managed DLLs and the authored GUIDs in their asset namespace, using one walk.
    pub fn plugin_assets(
        &self,
        is_folder_plugin: fn(&Path) -> bool,
    ) -> (
        Vec<plugins::Plugin>,
        BTreeMap<unbound_yaml::Guid, Vec<String>>,
    ) {
        self.discover_plugins(Some(is_folder_plugin))
    }

    /// Scans `Assets/` and every resolved package in a single parallel walk, reusing the
    /// stamp-validated `.meta` header cache in `<unbound_dir>/asset-meta-cache-v3.bin` to build
    /// the [`AssetDb`], managed plugins, authored GUID collision map, and pre-walked script-graph
    /// entries (`.asmdef`, `.asmref`, `.cs`).
    pub fn scan_project(&self, is_folder_plugin: fn(&Path) -> bool) -> ProjectScan {
        let recorded_at_ns = assetdb::now_unix_ns();
        let asset_roots = self.asset_roots();

        let mut walk_roots = vec![(0usize, self.assets.as_path(), "Assets".to_string(), true)];
        walk_roots.extend(self.packages.iter().enumerate().map(|(idx, p)| {
            (
                idx + 1,
                p.root.as_path(),
                format!("Packages/{}", p.name),
                matches!(p.source, PackageSource::Embedded | PackageSource::Local),
            )
        }));

        let per_root: Vec<RootScanBatch> = walk_roots
            .par_iter()
            .map(|(root_index, dir, virtual_path, mutable)| {
                let root_is_symlink =
                    std::fs::symlink_metadata(dir).is_ok_and(|m| m.file_type().is_symlink());
                let mut batch = scan_root_dir(
                    *root_index,
                    dir,
                    virtual_path,
                    *mutable,
                    dir,
                    false,
                    is_folder_plugin,
                );
                batch.has_symlinks |= root_is_symlink;
                batch
            })
            .collect();

        let mut dlls = Vec::new();
        let mut metas = Vec::new();
        let mut scripts = Vec::new();
        let mut has_symlinks = false;
        for mut batch in per_root {
            has_symlinks |= batch.has_symlinks;
            dlls.append(&mut batch.dlls);
            metas.append(&mut batch.metas);
            scripts.append(&mut batch.scripts);
        }

        // Match `WalkDir::sort_by_file_name()` order per root.
        scripts.sort_by(|a, b| {
            a.root_index
                .cmp(&b.root_index)
                .then_with(|| a.relative.cmp(&b.relative))
        });

        let mut plugins: Vec<_> = dlls
            .into_par_iter()
            .filter_map(|(file, path, mutable)| plugins::read_plugin(&file, path, mutable))
            .collect();
        plugins.sort_by(|a, b| a.path.cmp(&b.path));
        if self.version.measured_family().is_none() && plugins.iter().any(|p| p.settings_defaulted)
        {
            plugins::warn_unmeasured_defaults(&self.version);
        }

        let need_authored_guids = plugins.iter().any(|plugin| plugin.guid.is_some());
        let mut meta_cache = assetdb::MetaHeaderCache::load(&self.unbound_dir());
        let scanned_metas: Vec<_> = metas
            .into_par_iter()
            .map(|(meta, file, path, track_authored, sibling_is_dir)| {
                let stamp = assetdb::meta_file_stamp(&meta);
                let key = meta.to_string_lossy();
                let cached = stamp.and_then(|st| {
                    meta_cache
                        .lookup(key.as_ref(), st)
                        .map(|(h, authored)| (h.clone(), authored))
                });
                let (header, cached_authored, miss) = match cached {
                    Some((header, authored)) => (header, authored, None),
                    None => {
                        let text = std::fs::read_to_string(&meta).ok();
                        let header = text
                            .as_deref()
                            .map(|t| assetdb::read_meta_header_from_text(&meta, t))
                            .unwrap_or_default();
                        let authored = text
                            .as_deref()
                            .and_then(assetdb::authored_meta_guid_from_text);
                        let update = stamp.map(|(mtime_ns, len, ino)| {
                            (
                                key.into_owned(),
                                assetdb::CachedMetaHeader {
                                    mtime_ns,
                                    len,
                                    ino,
                                    header: header.clone(),
                                    authored_guid: authored,
                                },
                            )
                        });
                        (header, authored, update)
                    }
                };
                let is_folder = if header.guid.is_some() || (need_authored_guids && track_authored)
                {
                    sibling_is_dir.or_else(|| std::fs::metadata(&file).ok().map(|m| m.is_dir()))
                } else {
                    None
                };
                let authored = if need_authored_guids && track_authored && is_folder.is_some() {
                    cached_authored
                } else {
                    None
                };
                (header, stamp, is_folder, file, path, authored, miss)
            })
            .collect();

        let mut authored_guids = BTreeMap::<_, Vec<_>>::new();
        let mut db_entries = Vec::with_capacity(scanned_metas.len());
        for (header, stamp, is_folder, file, path, authored, miss) in scanned_metas {
            if let Some((key, entry)) = miss {
                meta_cache.insert(key, entry);
            }
            if let Some(guid) = authored {
                authored_guids.entry(guid).or_default().push(path.clone());
            }
            db_entries.push((header, stamp, is_folder, file, path));
        }
        if let Err(err) = meta_cache.save() {
            tracing::debug!("cannot save asset meta header cache: {err}");
        }

        let mut db = AssetDb::from_scanned(&asset_roots, recorded_at_ns, db_entries);
        db.set_has_symlinks(has_symlinks);
        db.apply_package_aliases(&self.packages);
        ProjectScan {
            db,
            plugins,
            authored_guids,
            scripts,
        }
    }

    fn discover_plugins(
        &self,
        is_folder_plugin: Option<fn(&Path) -> bool>,
    ) -> (
        Vec<plugins::Plugin>,
        BTreeMap<unbound_yaml::Guid, Vec<String>>,
    ) {
        let mut dlls = Vec::new();
        let mut metas = Vec::new();
        // The Editor imports a file without a `.meta` (writing one) where files can change: the
        // project's Assets and embedded and local folder packages; in a package it keeps in its
        // cache such a file is ignored.
        let mut roots = vec![(self.assets.as_path(), "Assets".to_string(), true)];
        roots.extend(self.packages.iter().map(|p| {
            (
                p.root.as_path(),
                format!("Packages/{}", p.name),
                matches!(p.source, PackageSource::Embedded | PackageSource::Local),
            )
        }));
        for (dir, virtual_path, mutable) in roots {
            let walker = walkdir::WalkDir::new(dir)
                .follow_links(true)
                .into_iter()
                .filter_entry(|e| {
                    e.depth() == 0 || !assetdb::is_hidden(&e.file_name().to_string_lossy())
                });
            for entry in walker.flatten() {
                let path = entry.path();
                if !entry.file_type().is_file() {
                    continue;
                }
                let relative = path.strip_prefix(dir).unwrap_or(path);
                if path
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("dll"))
                {
                    let project_path = format!("{virtual_path}/{}", unity_path(relative));
                    // A file the Editor imports with the DefaultImporter (StreamingAssets, ...)
                    // is no plug-in.
                    if !assetdb::is_special_default_imported_folder(&project_path) {
                        dlls.push((path.to_path_buf(), project_path, mutable));
                    }
                } else if relative.extension().is_some_and(|ext| ext == "meta")
                    && is_folder_plugin.is_some_and(|test| !relative.ancestors().skip(1).any(test))
                    && path.with_extension("").exists()
                {
                    metas.push((
                        path.to_owned(),
                        format!("{virtual_path}/{}", relative.with_extension("").display()),
                    ));
                }
            }
        }
        let mut plugins: Vec<_> = dlls
            .into_par_iter()
            .filter_map(|(file, path, mutable)| plugins::read_plugin(&file, path, mutable))
            .collect();
        plugins.sort_by(|a, b| a.path.cmp(&b.path));
        if self.version.measured_family().is_none() && plugins.iter().any(|p| p.settings_defaulted)
        {
            plugins::warn_unmeasured_defaults(&self.version);
        }
        let mut guids = BTreeMap::<_, Vec<_>>::new();
        if plugins.iter().any(|plugin| plugin.guid.is_some()) {
            let authored: Vec<_> = metas
                .into_par_iter()
                .filter_map(|(file, path)| Some((assetdb::authored_meta_guid(&file)?, path)))
                .collect();
            for (guid, path) in authored {
                guids.entry(guid).or_default().push(path);
            }
        }
        (plugins, guids)
    }

    /// The native libraries the Editor would load on this machine (`.so`; `.bundle`, `.dylib` on
    /// macOS), by file: a bundle directory by its executable.
    pub fn native_plugins(&self) -> Vec<PathBuf> {
        self.native_plugin_libraries()
            .into_iter()
            .map(|(library, _)| library)
            .collect()
    }

    /// [`Self::native_plugins`] with whether each one's importer loads it on startup
    /// (`isPreloaded`).
    pub fn native_plugin_libraries(&self) -> Vec<(PathBuf, bool)> {
        let mut out = Vec::new();
        for root in self.asset_roots() {
            let mut walker = walkdir::WalkDir::new(root.dir)
                .follow_links(true)
                .into_iter()
                .filter_entry(|e| {
                    e.depth() == 0 || !assetdb::is_hidden(&e.file_name().to_string_lossy())
                });
            while let Some(entry) = walker.next() {
                let Ok(entry) = entry else { continue };
                let path = entry.path();
                let native = path
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| plugins::NATIVE_EXTENSIONS.contains(&e));
                if !native {
                    continue;
                }
                if entry.file_type().is_dir() {
                    // A bundle directory is one plugin, never searched inside.
                    walker.skip_current_dir();
                }
                let relative = path.strip_prefix(root.dir).unwrap_or(path);
                let project_path = format!("{}/{}", root.virtual_path, unity_path(relative));
                // A file the Editor imports with the DefaultImporter (StreamingAssets, ...) is no
                // plug-in.
                if assetdb::is_special_default_imported_folder(&project_path) {
                    continue;
                }
                let Some(plugin) = plugins::native_plugin(path, &project_path) else {
                    continue;
                };
                if plugin.settings_defaulted && self.version.measured_family().is_none() {
                    plugins::warn_unmeasured_defaults(&self.version);
                }
                if plugin.loads_in_editor()
                    && let Some(library) = plugins::native_library_file(path)
                {
                    out.push((library, plugin.is_preloaded()));
                }
            }
        }
        out.sort();
        out
    }

    /// [`Self::native_plugin_libraries`] answered from an already-scanned [`AssetDb`] without
    /// walking the project directories again.
    pub fn native_plugin_libraries_from_db(&self, db: &AssetDb) -> Vec<(PathBuf, bool)> {
        let mut out = Vec::new();
        for asset in db.iter() {
            if asset.is_root() {
                continue;
            }
            let path = asset.file.as_path();
            let native = path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| plugins::NATIVE_EXTENSIONS.contains(&e));
            if !native {
                continue;
            }
            // A bundle directory is one plugin, never searched inside (matching `skip_current_dir`).
            let inside_native_bundle = Path::new(&asset.path)
                .parent()
                .into_iter()
                .flat_map(Path::ancestors)
                .any(|ancestor| {
                    ancestor
                        .extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| plugins::NATIVE_EXTENSIONS.contains(&e))
                });
            if inside_native_bundle {
                continue;
            }
            if assetdb::is_special_default_imported_folder(&asset.path) {
                continue;
            }
            let Some(plugin) = plugins::native_plugin(path, &asset.path) else {
                continue;
            };
            if plugin.settings_defaulted && self.version.measured_family().is_none() {
                plugins::warn_unmeasured_defaults(&self.version);
            }
            if plugin.loads_in_editor()
                && let Some(library) = plugins::native_library_file(path)
            {
                out.push((library, plugin.is_preloaded()));
            }
        }
        out.sort();
        out
    }

    pub fn script_graph(&self, mode: CompileMode, target_group: &str) -> Result<Graph> {
        self.script_graph_with_plugins(mode, target_group, &self.plugins())
    }

    pub fn script_graph_with_plugins(
        &self,
        mode: CompileMode,
        target_group: &str,
        plugins: &[plugins::Plugin],
    ) -> Result<Graph> {
        self.script_graph_with_plugins_and_scan(mode, target_group, plugins, None, None)
    }

    /// Builds [`assemblies::ScannedScript`] entries for all mutable roots (`Assets/` and
    /// embedded/local packages) straight from an already-refreshed [`AssetDb`], avoiding a
    /// redundant directory walk on incremental script reloads.
    pub fn mutable_scripts_from_db(&self, db: &AssetDb) -> Vec<assemblies::ScannedScript> {
        let mut mutable_roots: Vec<(usize, String, &Path)> =
            vec![(0, "Assets/".to_string(), &self.assets)];
        for (i, package) in self.packages.iter().enumerate() {
            if matches!(
                package.source,
                PackageSource::Embedded | PackageSource::Local
            ) {
                mutable_roots.push((1 + i, format!("Packages/{}/", package.name), &package.root));
            }
        }
        let mut out = Vec::new();
        for asset in db.iter() {
            if asset.is_folder {
                continue;
            }
            let kind = match asset.file.extension().and_then(|e| e.to_str()) {
                Some("asmdef") => assemblies::ScannedScriptKind::Asmdef,
                Some("asmref") => assemblies::ScannedScriptKind::Asmref,
                Some("cs") => assemblies::ScannedScriptKind::Cs,
                _ => continue,
            };
            let Some(&(root_index, _, root_dir)) = mutable_roots
                .iter()
                .find(|(_, prefix, _)| asset.path.starts_with(prefix.as_str()))
            else {
                continue;
            };
            let relative = asset
                .file
                .strip_prefix(root_dir)
                .unwrap_or(&asset.file)
                .to_path_buf();
            if relative
                .components()
                .any(|c| assetdb::is_hidden(&c.as_os_str().to_string_lossy()))
            {
                continue;
            }
            let virtual_path = if kind == assemblies::ScannedScriptKind::Cs {
                asset.path.clone()
            } else {
                String::new()
            };
            out.push(assemblies::ScannedScript {
                root_index,
                file: asset.file.clone(),
                relative,
                virtual_path,
                kind,
            });
        }
        out
    }

    pub fn script_graph_with_plugins_and_scan(
        &self,
        mode: CompileMode,
        target_group: &str,
        plugins: &[plugins::Plugin],
        db: Option<&AssetDb>,
        scanned: Option<&[assemblies::ScannedScript]>,
    ) -> Result<Graph> {
        let mut roots = vec![assemblies::ScriptRoot {
            dir: self.root.join("Assets"),
            virtual_path: "Assets".into(),
            is_package: false,
            testable: true,
        }];
        for package in &self.packages {
            roots.push(assemblies::ScriptRoot {
                dir: package.root.clone(),
                virtual_path: format!("Packages/{}", package.name),
                is_package: true,
                testable: package.testable,
            });
        }
        let mut package_versions: BTreeMap<String, String> = BTreeMap::new();
        let mut asmdef_guid_aliases: Vec<(String, String)> = Vec::new();
        for p in &self.packages {
            package_versions.insert(p.name.clone(), p.version.clone());
            if let Some(orig) = &p.replaces {
                package_versions.insert(orig.clone(), p.compat_version_or_version().to_string());
            }
            if let Some(compat) = &p.compat {
                for (guid, rel_path) in &compat.asmdef_guid_map {
                    let rel_norm = rel_path.replace('\\', "/");
                    let rel_norm = rel_norm.trim_start_matches('/');
                    let target_vpath =
                        format!("packages/{}/{rel_norm}", p.name).to_ascii_lowercase();
                    asmdef_guid_aliases.push((guid.to_ascii_lowercase(), target_vpath));
                }
            }
        }
        let guid_of = |file: &Path| {
            if let Some(db) = db
                && let Some(virtual_path) = roots.iter().find_map(|root| {
                    let relative = file.strip_prefix(&root.dir).ok()?;
                    Some(format!("{}/{}", root.virtual_path, unity_path(relative)))
                })
                && let Some(asset) = db.by_path(&virtual_path)
            {
                return Some(asset.guid.to_string());
            }
            assetdb::read_meta_guid(Path::new(&format!("{}.meta", file.display())))
                .map(|g| g.to_string())
        };
        let net_standard = self.settings.uses_net_standard(target_group);
        let mut bcl = self.framework_references();
        if net_standard {
            bcl.extend(self.net_standard_references());
        }
        let bcl_names = bcl
            .iter()
            .filter_map(|p| Some(p.file_name()?.to_str()?.to_string()))
            .collect();
        let engine_modules = self.install.engine_module_names();
        let mut system_reference_dirs: Vec<PathBuf> = bcl
            .iter()
            .filter_map(|p| p.parent().map(Path::to_path_buf))
            .collect();
        system_reference_dirs.sort();
        system_reference_dirs.dedup();
        let mut graph = assemblies::build(&assemblies::GraphInput {
            system_reference_dirs: &system_reference_dirs,
            has_engine_module: &|name| engine_modules.contains(name),
            bcl_names: &bcl_names,
            net_standard,
            roots: &roots,
            scanned,
            profile: &self.profile,
            settings: &self.settings,
            mode,
            target_group,
            package_versions: &package_versions,
            plugins,
            asmdef_guid: &guid_of,
            asmdef_guid_aliases: &asmdef_guid_aliases,
        })?;
        (graph.excluded_modules, graph.disabled_modules) =
            self.excluded_modules(mode, target_group)?;
        Ok(graph)
    }

    /// The engine modules runtime script assemblies leave out for `target_group`: those its
    /// player's module list lacks and those whose built-in package the project does not have.
    /// Without a module list in the installation, none (with a warning).
    fn excluded_modules(
        &self,
        mode: CompileMode,
        target_group: &str,
    ) -> Result<(
        std::collections::BTreeSet<String>,
        Vec<modules::DisabledModule>,
    )> {
        let Some((list, _)) = modules::modules_for(&self.install, target_group)? else {
            tracing::warn!(
                "the Unity installation has no module list (Resources/modules.asset): script assemblies \
                 compile against every engine module, whatever the project's packages"
            );
            return Ok(Default::default());
        };
        let engine: Vec<String> = self
            .engine_references(mode)
            .iter()
            .filter_map(|p| Some(p.file_stem()?.to_str()?.to_string()))
            .collect();
        let packages =
            packages::module_packages(&self.packages_root, &self.install, &self.packages);
        let names: std::collections::BTreeSet<&str> = packages.iter().map(String::as_str).collect();
        let builtin = self.install.builtin_packages_dir();
        Ok(modules::excluded(&list, &engine, &names, &|package| {
            let json: serde_json::Value = serde_json::from_slice(
                &std::fs::read(builtin.join(package).join("package.json")).ok()?,
            )
            .ok()?;
            Some(json["displayName"].as_str()?.to_string())
        }))
    }
}

/// The DLLs of a directory, sorted.
fn dll_files(dir: &Path) -> Vec<PathBuf> {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut files: Vec<PathBuf> = entries
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.extension().is_some_and(|e| e == "dll"))
        .collect();
    files.sort();
    files
}

#[cfg(test)]
mod tests {
    fn scratch_project(name: &str) -> std::path::PathBuf {
        let root =
            std::env::temp_dir().join(format!("unbound-project-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        super::canonical(&root).unwrap_or(root)
    }

    #[test]
    fn the_unbound_directory_is_made_with_an_ignore_file_and_leaves_library_alone() {
        // Fresh project with no Library/ folder yet.
        let fresh = scratch_project("prepare-fresh");
        let fresh_dir = super::unbound_dir_at(&fresh, None);
        assert_eq!(fresh_dir, fresh.join("Library/Unbound"));
        assert_eq!(
            super::prepare_unbound_dir(&fresh, &fresh_dir).unwrap(),
            None
        );
        assert_eq!(
            std::fs::read_to_string(fresh_dir.join(".gitignore")).unwrap(),
            "*\n"
        );
        assert!(!fresh.join("LibraryUnbound").exists());
        assert!(!fresh.join("Library/.gitignore").exists());
        std::fs::remove_dir_all(&fresh).unwrap();

        // Existing Unity Library/ stays completely untouched outside Library/Unbound/.
        let root = scratch_project("prepare");
        std::fs::create_dir_all(root.join("Library/PackageCache")).unwrap();
        std::fs::write(root.join("Library/unity.txt"), "unity's").unwrap();
        let dir = super::unbound_dir_at(&root, None);
        assert_eq!(dir, root.join("Library/Unbound"));
        assert_eq!(super::prepare_unbound_dir(&root, &dir).unwrap(), None);
        assert_eq!(
            std::fs::read_to_string(dir.join(".gitignore")).unwrap(),
            "*\n"
        );
        assert!(root.join("Library/PackageCache").is_dir());
        assert_eq!(
            std::fs::read_to_string(root.join("Library/unity.txt")).unwrap(),
            "unity's"
        );
        assert!(!root.join("LibraryUnbound").exists());
        assert!(!root.join("Library/.gitignore").exists());
        // An ignore file the user changed stays as it is.
        std::fs::write(dir.join(".gitignore"), "*\n!keep\n").unwrap();
        assert_eq!(super::prepare_unbound_dir(&root, &dir).unwrap(), None);
        assert_eq!(
            std::fs::read_to_string(dir.join(".gitignore")).unwrap(),
            "*\n!keep\n"
        );
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_former_directory_is_retired_once_keeping_what_is_no_cache() {
        let root = scratch_project("retire");
        let former = root.join("LibraryUnbound");
        std::fs::create_dir_all(former.join("Imports")).unwrap();
        std::fs::create_dir_all(former.join("TestResults")).unwrap();
        std::fs::create_dir_all(former.join("ProjectView")).unwrap();
        std::fs::create_dir_all(root.join("Assets")).unwrap();
        std::fs::create_dir_all(root.join("Library")).unwrap();
        std::fs::write(root.join("Assets/kept.txt"), "asset").unwrap();
        // The view's links are removed, not what they name.
        #[cfg(unix)]
        std::os::unix::fs::symlink(root.join("Assets"), former.join("ProjectView/Assets")).unwrap();
        std::fs::write(former.join("Imports/entry.bin"), "cache").unwrap();
        std::fs::write(former.join("TestResults/EditMode.xml"), "<r/>").unwrap();
        std::fs::write(former.join("EditorUserSettings.asset"), "settings").unwrap();
        std::fs::write(former.join("Editor.log"), "old log").unwrap();
        std::fs::write(root.join("Library/Other.txt"), "unity's").unwrap();
        // A log the new directory has already is not replaced.
        let dir = super::unbound_dir_at(&root, None);
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("Editor.log"), "new log").unwrap();

        // What is no cache moves, also what Unbound does not know: a session's log under its
        // own name, a tool's folder.
        std::fs::write(former.join("session.log"), "a session").unwrap();
        std::fs::create_dir_all(former.join("Staged/deep")).unwrap();
        std::fs::write(former.join("Staged/deep/authored.mat"), "staged").unwrap();
        std::fs::create_dir_all(former.join("Caching/bundle")).unwrap();

        let said = super::prepare_unbound_dir(&root, &dir).unwrap().unwrap();
        assert!(
            said.contains("removed")
                && said
                    .contains("(kept: EditorUserSettings.asset, Staged, TestResults, session.log)"),
            "{said}"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("session.log")).unwrap(),
            "a session"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("Staged/deep/authored.mat")).unwrap(),
            "staged"
        );
        assert!(!dir.join("Caching").exists() && !dir.join("ProjectView").exists());
        assert!(!former.exists());
        assert_eq!(
            std::fs::read_to_string(root.join("Library/Other.txt")).unwrap(),
            "unity's"
        );
        assert_eq!(
            std::fs::read_to_string(root.join("Assets/kept.txt")).unwrap(),
            "asset"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("EditorUserSettings.asset")).unwrap(),
            "settings"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("TestResults/EditMode.xml")).unwrap(),
            "<r/>"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("Editor.log")).unwrap(),
            "new log"
        );
        assert!(!dir.join("Imports").exists());
        // Once: nothing is left to retire.
        assert_eq!(super::prepare_unbound_dir(&root, &dir).unwrap(), None);
        // Explicitly asking for the former directory leaves it intact instead of retiring itself.
        std::fs::create_dir_all(&former).unwrap();
        std::fs::write(former.join("explicit.txt"), "kept").unwrap();
        assert_eq!(super::prepare_unbound_dir(&root, &former).unwrap(), None);
        assert_eq!(
            std::fs::read_to_string(former.join("explicit.txt")).unwrap(),
            "kept"
        );
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn another_place_is_relative_to_the_project_or_absolute() {
        let root = scratch_project("place");
        let outside = scratch_project("place-outside").join("data");
        let relative = super::unbound_dir_at(&root, Some(Path::new("Build/./UnboundData")));
        assert_eq!(relative, root.join("Build/UnboundData"));
        assert_eq!(super::refused_project_data(&root, &relative), None);
        assert_eq!(super::prepare_unbound_dir(&root, &relative).unwrap(), None);
        assert_eq!(
            std::fs::read_to_string(relative.join(".gitignore")).unwrap(),
            "*\n"
        );

        let absolute = super::unbound_dir_at(&root, Some(&outside));
        assert_eq!(absolute, outside);
        assert_eq!(super::refused_project_data(&root, &absolute), None);
        // The former directory is retired whatever the place; outside the project no ignore
        // file is written.
        std::fs::create_dir_all(root.join("LibraryUnbound/Imports")).unwrap();
        assert!(
            super::prepare_unbound_dir(&root, &absolute)
                .unwrap()
                .is_some()
        );
        assert!(!root.join("LibraryUnbound").exists());
        assert!(absolute.is_dir() && !absolute.join(".gitignore").exists());
        assert!(!root.join("Library/Unbound").exists());
        std::fs::remove_dir_all(&root).unwrap();
        std::fs::remove_dir_all(outside.parent().unwrap()).unwrap();
    }

    #[test]
    fn the_authored_folders_library_and_the_project_itself_are_refused() {
        let root = scratch_project("refused");
        std::fs::create_dir_all(root.join("Assets")).unwrap();
        for asked in [
            "Assets",
            "Assets/Data",
            "Packages/x",
            "ProjectSettings",
            "Library",
            "Library/PackageCache",
            "Library/Other",
            ".",
            "Sub/..",
            "Sub/../Assets/Data",
            "..",
            "../..",
        ] {
            let dir = super::unbound_dir_at(&root, Some(Path::new(asked)));
            assert!(
                super::refused_project_data(&root, &dir).is_some(),
                "{asked}"
            );
        }
        let absolute = super::unbound_dir_at(&root, Some(&root.join("Assets/Deep")));
        assert!(super::refused_project_data(&root, &absolute).is_some());
        #[cfg(unix)]
        {
            let elsewhere = scratch_project("refused-elsewhere");
            // A link of the project's into an authored folder: what is asked for below it does
            // not exist yet.
            std::os::unix::fs::symlink(root.join("Assets"), root.join("Link")).unwrap();
            let linked_dir = super::unbound_dir_at(&root, Some(Path::new("Link/Data")));
            assert!(super::refused_project_data(&root, &linked_dir).is_some());
            // A link that leads into an authored folder is refused by where it lands.
            std::fs::create_dir_all(root.join("Assets/Real")).unwrap();
            std::os::unix::fs::symlink(root.join("Assets/Real"), elsewhere.join("link")).unwrap();
            assert!(super::refused_project_data(&root, &elsewhere.join("link")).is_some());
            // A link at Library/Unbound pointing into Unity's Library/ is refused.
            std::fs::create_dir_all(root.join("Library/PackageCache")).unwrap();
            std::os::unix::fs::symlink(
                root.join("Library/PackageCache"),
                root.join("Library/Unbound"),
            )
            .unwrap();
            assert!(super::refused_project_data(&root, &root.join("Library/Unbound")).is_some());
            std::fs::remove_file(root.join("Library/Unbound")).unwrap();
            // The project's folder spelled through a link to it, the place not there yet.
            std::os::unix::fs::symlink(&root, elsewhere.join("project")).unwrap();
            let aliased = elsewhere.join("project/Assets/New/Data");
            assert!(super::refused_project_data(&root, &aliased).is_some());
            // In the project by another spelling of its folder: the ignore file is written.
            let spelled = elsewhere.join("project/Build/Data");
            assert_eq!(super::refused_project_data(&root, &spelled), None);
            assert_eq!(super::prepare_unbound_dir(&root, &spelled).unwrap(), None);
            assert_eq!(
                std::fs::read_to_string(root.join("Build/Data/.gitignore")).unwrap(),
                "*\n"
            );
            std::fs::remove_dir_all(&elsewhere).unwrap();
        }
        // The folder's name in another case names the folder where the volume ignores case.
        if root.join("ASSETS").exists() {
            let other_case = super::unbound_dir_at(&root, Some(Path::new("assets/Data")));
            assert!(super::refused_project_data(&root, &other_case).is_some());
            // Other folders under Library/ stay refused regardless of case.
            let later = super::unbound_dir_at(&root, Some(Path::new("library/Data")));
            assert!(super::refused_project_data(&root, &later).is_some());
            // Library/Unbound itself is allowed in any case on a case-insensitive volume.
            let lower_unbound = super::unbound_dir_at(&root, Some(Path::new("library/unbound")));
            assert_eq!(super::refused_project_data(&root, &lower_unbound), None);
        }
        for asked in [
            "Library/Unbound",
            "Library/Unbound/sub",
            "LibraryUnbound",
            "AssetsData",
            "Build/Data",
        ] {
            let dir = super::unbound_dir_at(&root, Some(Path::new(asked)));
            assert_eq!(super::refused_project_data(&root, &dir), None, "{asked}");
        }
        std::fs::remove_dir_all(&root).unwrap();
    }

    /// No source spells the former place: every path into Unbound's directory goes through
    /// `unbound_dir` (Rust) or `ProjectInfo.UnboundDirectory` (managed), so nothing can make
    /// `LibraryUnbound` again. Allowed: this file (the constant that retires it and its tests),
    /// tests verifying the former directory is refused/skipped/not created, and skip lists that
    /// keep older checkouts clean.
    #[test]
    fn no_source_names_the_former_directory() {
        const ALLOWED: &[&str] = &[
            "crates/unbound-project/src/lib.rs",
            "crates/unbound-runtime/src/shader_declarations/tests.rs",
            "crates/unbound-runtime/src/view.rs",
            "crates/unbound/tests/fixture.rs",
            "managed/UnityEngine.Tests/ConsoleLogTests.cs",
            "managed/UnityEngine.Tests/FileUtilDeleteTests.cs",
            "tests/probe_paths.py",
            "tests/test_probe_paths.py",
            "tests/projects/appfacts/test_compare.py",
            "tests/projects/scenesave/run.py",
            "tools/agents/gate_paths.py",
            "tools/agents/test_probe_snapshots.py",
        ];
        const SPELLINGS: &[&str] = &["LibraryUnbound"];
        fn scan(dir: &Path, repo: &Path, found: &mut Vec<String>) {
            for entry in std::fs::read_dir(dir).unwrap().flatten() {
                let path = entry.path();
                let name = entry.file_name().to_string_lossy().into_owned();
                if entry.file_type().is_ok_and(|t| t.is_symlink()) {
                    continue;
                }
                if path.is_dir() {
                    if !matches!(
                        name.as_str(),
                        "target"
                            | "bin"
                            | "obj"
                            | "Generated"
                            | "Library"
                            | "LibraryUnbound"
                            | "Reference"
                    ) && !name.starts_with('.')
                    {
                        scan(&path, repo, found);
                    }
                    continue;
                }
                let source = matches!(
                    path.extension().and_then(|e| e.to_str()),
                    Some("rs" | "cs" | "py" | "sh" | "md" | "toml" | "json")
                );
                let relative = path
                    .strip_prefix(repo)
                    .unwrap()
                    .to_string_lossy()
                    .replace('\\', "/");
                if !source || ALLOWED.contains(&relative.as_str()) {
                    continue;
                }
                let Ok(text) = std::fs::read_to_string(&path) else {
                    continue;
                };
                if SPELLINGS.iter().any(|s| text.contains(s)) {
                    found.push(relative);
                }
            }
        }
        let repo = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../..")
            .canonicalize()
            .unwrap();
        let mut found = Vec::new();
        for part in ["crates", "managed", "tools", "tests", "docs"] {
            scan(&repo.join(part), &repo, &mut found);
        }
        // README.md is left out: it says what becomes of a directory an earlier version left.
        for file in ["AGENTS.md"] {
            let text = std::fs::read_to_string(repo.join(file)).unwrap();
            if SPELLINGS.iter().any(|s| text.contains(s)) {
                found.push(file.to_string());
            }
        }
        assert!(
            found.is_empty(),
            "the former LibraryUnbound is spelled in: {found:#?}"
        );
    }

    #[test]
    fn what_cannot_be_renamed_across_volumes_is_copied() {
        let root = scratch_project("copy");
        std::fs::create_dir_all(root.join("from/TestResults/deep")).unwrap();
        std::fs::write(root.join("from/TestResults/deep/EditMode.xml"), "<r/>").unwrap();
        std::fs::write(root.join("from/Editor.log"), "log").unwrap();
        #[cfg(unix)]
        std::os::unix::fs::symlink("Editor.log", root.join("from/TestResults/link")).unwrap();
        super::copy_entry(&root.join("from"), &root.join("to")).unwrap();
        assert_eq!(
            std::fs::read_to_string(root.join("to/Editor.log")).unwrap(),
            "log"
        );
        assert_eq!(
            std::fs::read_to_string(root.join("to/TestResults/deep/EditMode.xml")).unwrap(),
            "<r/>"
        );
        #[cfg(unix)]
        assert_eq!(
            std::fs::read_link(root.join("to/TestResults/link")).unwrap(),
            Path::new("Editor.log")
        );
        #[cfg(unix)]
        {
            // A copy that fails midway (a file that cannot be read) leaves no entry and nothing
            // beside it: what is there afterwards is whole or absent.
            std::fs::create_dir_all(root.join("broken/a")).unwrap();
            std::fs::write(root.join("broken/a/first.txt"), "1").unwrap();
            std::fs::write(root.join("broken/unreadable.txt"), "2").unwrap();
            std::fs::set_permissions(
                root.join("broken/unreadable.txt"),
                std::os::unix::fs::PermissionsExt::from_mode(0o000),
            )
            .unwrap();
            // (Root reads any file: there the copy is whole.)
            if super::copy_into_place(&root.join("broken"), &root.join("moved")).is_err() {
                assert!(!root.join("moved").exists());
                let left: Vec<_> = std::fs::read_dir(&root)
                    .unwrap()
                    .flatten()
                    .map(|entry| entry.file_name())
                    .filter(|name| name.to_string_lossy().contains("partial"))
                    .collect();
                assert!(left.is_empty(), "{left:?}");
            } else {
                assert!(root.join("moved/a/first.txt").is_file());
            }
            std::fs::set_permissions(
                root.join("broken/unreadable.txt"),
                std::os::unix::fs::PermissionsExt::from_mode(0o644),
            )
            .unwrap();
        }
        super::copy_into_place(&root.join("from"), &root.join("whole")).unwrap();
        assert_eq!(
            std::fs::read_to_string(root.join("whole/Editor.log")).unwrap(),
            "log"
        );
        // A destination whose folder is missing gets neither copy nor leftovers.
        assert!(
            super::move_entry(&root.join("from/Editor.log"), &root.join("none/Editor.log"))
                .is_err()
        );
        assert!(!root.join("none").exists());
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn the_directory_is_known_by_the_place_asked_for() {
        assert!(super::is_unbound_dir_at(
            Path::new("/p/Library/Unbound"),
            None
        ));
        assert!(!super::is_unbound_dir_at(
            Path::new("/p/Other/Unbound"),
            None
        ));
        assert!(!super::is_unbound_dir_at(
            Path::new("/p/LibraryUnbound"),
            None
        ));
        assert!(!super::is_unbound_dir_at(Path::new("/p/Build/Data"), None));
        let relative = Some(Path::new("Build/./Data"));
        assert!(super::is_unbound_dir_at(
            Path::new("/p/Build/Data"),
            relative
        ));
        assert!(!super::is_unbound_dir_at(
            Path::new("/p/Library/Unbound"),
            relative
        ));
        let absolute = Some(Path::new("/elsewhere/data"));
        assert!(super::is_unbound_dir_at(
            Path::new("/elsewhere/data"),
            absolute
        ));
        assert!(!super::is_unbound_dir_at(Path::new("/p/data"), absolute));
    }

    #[cfg(unix)]
    #[test]
    fn symlinked_project_data_and_root_canonicalize_consistently() {
        let base = scratch_project("symlink-canon");
        let real_root = base.join("real-project");
        let real_data_parent = base.join("real-data");
        std::fs::create_dir_all(&real_root).unwrap();
        std::fs::create_dir_all(&real_data_parent).unwrap();
        let link_root = base.join("link-project");
        let link_data_parent = base.join("link-data");
        std::os::unix::fs::symlink(&real_root, &link_root).unwrap();
        std::os::unix::fs::symlink(&real_data_parent, &link_data_parent).unwrap();

        // Non-existent target under a symlinked parent (like `--project-data /tmp/foo` on macOS).
        let asked_uncreated = link_data_parent.join("pdata-new");
        let expected_uncreated = real_data_parent.join("pdata-new");
        assert_eq!(
            super::unbound_dir_at(&real_root, Some(&asked_uncreated)),
            expected_uncreated
        );
        assert!(super::is_unbound_dir_at(
            &expected_uncreated,
            Some(&asked_uncreated)
        ));
        assert!(super::is_unbound_dir_at(
            &asked_uncreated,
            Some(&expected_uncreated)
        ));

        // Existing target under a symlinked parent.
        std::fs::create_dir_all(&expected_uncreated).unwrap();
        assert_eq!(
            super::unbound_dir_at(&real_root, Some(&asked_uncreated)),
            expected_uncreated
        );
        assert!(super::is_unbound_dir_at(
            &expected_uncreated,
            Some(&asked_uncreated)
        ));

        // Default unbound dir under a symlinked project root resolves to the physical root.
        assert_eq!(
            super::unbound_dir_at(&link_root, None),
            real_root.join("Library/Unbound")
        );

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn a_link_in_the_former_place_is_not_followed() {
        let root = scratch_project("retire-link");
        let elsewhere = scratch_project("retire-link-target");
        std::fs::write(elsewhere.join("file"), "theirs").unwrap();
        std::os::unix::fs::symlink(&elsewhere, root.join("LibraryUnbound")).unwrap();
        let dir = super::unbound_dir_at(&root, None);
        assert_eq!(super::prepare_unbound_dir(&root, &dir).unwrap(), None);
        assert_eq!(
            std::fs::read_to_string(elsewhere.join("file")).unwrap(),
            "theirs"
        );
        std::fs::remove_dir_all(&root).unwrap();
        std::fs::remove_dir_all(&elsewhere).unwrap();
    }

    use super::*;

    /// A project on an earlier 6000.0 patch compiles against its own installation, which may
    /// lack engine modules the profile's release has: their defines follow the installation.
    #[test]
    fn a_project_on_another_patch_than_its_installation_has_its_files_revision() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-revision-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        std::fs::create_dir_all(root.join("ProjectSettings")).unwrap();
        let version: UnityVersion = "6000.0.50f1".parse().unwrap();
        let project = Project {
            assets: root.join("Assets"),
            root: root.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            // The installation found is the profile's release, without a Hub record.
            install: UnityInstall {
                data: scratch.join("install/Editor/Data"),
                version: "6000.0.71f1".parse().unwrap(),
            },
            settings: Settings::default(),
            packages: Vec::new(),
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: packages::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };
        let file = root.join("ProjectSettings/ProjectVersion.txt");
        std::fs::write(
            &file,
            "m_EditorVersion: 6000.0.50f1\nm_EditorVersionWithRevision: 6000.0.50f1 (abcdef123456)\n",
        )
        .unwrap();
        assert_eq!(project.revision().as_deref(), Some("abcdef123456"));
        // A file stating another patch's revision gives none.
        std::fs::write(
            &file,
            "m_EditorVersion: 6000.0.49f1\nm_EditorVersionWithRevision: 6000.0.49f1 (0123456789ab)\n",
        )
        .unwrap();
        assert_eq!(project.revision(), None);
        let _ = std::fs::remove_dir_all(&scratch);
    }

    #[test]
    fn module_defines_follow_the_installation_the_project_compiles_against() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-module-defines-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        std::fs::create_dir_all(root.join("Assets")).unwrap();
        std::fs::write(root.join("Assets/A.cs"), "class A {}\n").unwrap();
        let defines_with = |modules: &[&str]| {
            let data = scratch.join(format!("install-{}/Editor/Data", modules.len()));
            let managed = data.join("Managed/UnityEngine");
            std::fs::create_dir_all(&managed).unwrap();
            for module in modules {
                std::fs::write(managed.join(format!("{module}.dll")), b"").unwrap();
            }
            let version: UnityVersion = "6000.0.67f1".parse().unwrap();
            let project = Project {
                assets: root.join("Assets"),
                root: root.clone(),
                packages_root: root.clone(),
                library_redirect: None,
                open_options: OpenOptions::default(),
                version,
                profile: Profile::for_version(version).unwrap(),
                install: UnityInstall { data, version },
                settings: Settings::default(),
                packages: Vec::new(),
                missing_packages: Vec::new(),
                inexact_packages: Vec::new(),
                package_policy: packages::PackagePolicy::default(),
                unreplaced_unity_packages: Vec::new(),
                package_feature_lock: packages::FeatureLock::default(),
            };
            let graph = project
                .script_graph(CompileMode::EditorPlayMode, "Android")
                .unwrap();
            let main = graph
                .assemblies
                .iter()
                .find(|a| a.name == "Assembly-CSharp")
                .expect("the predefined assembly builds");
            main.defines.clone()
        };
        let base = ["UnityEngine", "UnityEngine.CoreModule"];
        let without = defines_with(&base);
        let with = defines_with(&[
            base[0],
            base[1],
            "UnityEngine.UnityConsentModule",
            "UnityEngine.IdentifiersModule",
        ]);
        let _ = std::fs::remove_dir_all(&scratch);
        for define in ["ENABLE_UNITY_CONSENT", "ENABLE_UNITY_CLOUD_IDENTIFIERS"] {
            assert!(with.iter().any(|d| d == define), "{define}");
            assert!(!without.iter().any(|d| d == define), "{define}");
        }
        let removed: Vec<&String> = with.iter().filter(|d| !without.contains(d)).collect();
        assert_eq!(removed.len(), 2, "{removed:?}");
        assert!(without.iter().any(|d| d == "UNITY_6000_0_67"));
    }

    /// A plugin DLL without a `.meta` counts in the project's Assets and an embedded package, not
    /// in a package the Editor keeps in its cache.
    #[test]
    fn plugins_without_a_meta_count_where_the_editor_imports_them() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-plugins-no-meta-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        let dll = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/compilesetup/Assets/Plugins/Dup/ProbeDup.dll");
        let place = |dir: &Path| {
            std::fs::create_dir_all(dir).unwrap();
            std::fs::copy(&dll, dir.join("ProbeDup.dll")).unwrap();
        };
        place(&root.join("Assets/Libs"));
        let package = |name: &str, source: PackageSource| {
            let dir = scratch.join(name);
            place(&dir);
            Package {
                name: name.into(),
                version: "1.0.0".into(),
                source,
                root: dir,
                testable: false,
                replaces: None,
                replaced_requested_version: None,
                compat_version: None,
                compat: None,
            }
        };
        let data = scratch.join("install/Editor/Data");
        let version: UnityVersion = "6000.0.71f1".parse().unwrap();
        let project = Project {
            assets: root.join("Assets"),
            root: root.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: UnityInstall { data, version },
            settings: Settings::default(),
            packages: vec![
                package("com.example.embedded", PackageSource::Embedded),
                package("com.example.cached", PackageSource::Registry),
            ],
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: packages::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };
        let paths: Vec<String> = project.plugins().into_iter().map(|p| p.path).collect();
        let _ = std::fs::remove_dir_all(&scratch);
        assert_eq!(
            paths,
            [
                "Assets/Libs/ProbeDup.dll",
                "Packages/com.example.embedded/ProbeDup.dll"
            ]
        );
    }

    /// Unity 6000.0 Manual, Streaming Assets: ".dll and script files located in the StreamingAssets
    /// folder aren't included during script compilation"; the Editor imports what is there with
    /// the DefaultImporter (tests/projects/defaultasset). A StreamingAssets folder deeper down is
    /// an ordinary folder.
    #[test]
    fn libraries_in_streaming_assets_are_no_plugins() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-plugins-streaming-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        let dll = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/compilesetup/Assets/Plugins/Dup/ProbeDup.dll");
        let native = format!("libprobe.{}", plugins::NATIVE_EXTENSIONS[0]);
        for dir in ["Assets/StreamingAssets/Libs", "Assets/Data/StreamingAssets"] {
            let dir = root.join(dir);
            std::fs::create_dir_all(&dir).unwrap();
            std::fs::copy(&dll, dir.join("ProbeDup.dll")).unwrap();
            std::fs::write(dir.join(&native), b"native").unwrap();
            // A .meta of its GUID alone: the defaults put both on the Editor.
            for file in ["ProbeDup.dll", native.as_str()] {
                std::fs::write(
                    dir.join(format!("{file}.meta")),
                    "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef",
                )
                .unwrap();
            }
        }
        let data = scratch.join("install/Editor/Data");
        let version: UnityVersion = "6000.0.71f1".parse().unwrap();
        let project = Project {
            assets: root.join("Assets"),
            root: root.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: UnityInstall { data, version },
            settings: Settings::default(),
            packages: Vec::new(),
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: packages::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };
        let managed: Vec<String> = project.plugins().into_iter().map(|p| p.path).collect();
        let natives = project.native_plugins();
        let _ = std::fs::remove_dir_all(&scratch);
        assert_eq!(managed, ["Assets/Data/StreamingAssets/ProbeDup.dll"]);
        assert_eq!(
            natives,
            [root.join("Assets/Data/StreamingAssets").join(&native)]
        );
    }

    /// In the Editor the predefined assemblies reference the auto-referenced Editor-only
    /// assemblies too (runtime scripts use them under `#if UNITY_EDITOR`); a player build has none
    /// (Unity 6000.0.71f1, tests/projects/compilesetup `assembly.Assembly-CSharp.references`).
    #[test]
    fn predefined_assemblies_reference_editor_only_assemblies_in_the_editor() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-editor-only-refs-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        let write = |path: &str, text: &str| {
            let file = root.join(path);
            std::fs::create_dir_all(file.parent().unwrap()).unwrap();
            std::fs::write(file, text).unwrap();
        };
        write("Assets/A.cs", "class A {}\n");
        for (name, auto) in [("EditorAuto", true), ("EditorHidden", false)] {
            write(
                &format!("Assets/{name}/{name}.asmdef"),
                &format!(
                    r#"{{"name": "{name}", "includePlatforms": ["Editor"], "autoReferenced": {auto}}}"#
                ),
            );
            write(&format!("Assets/{name}/{name}.cs"), "class B {}\n");
        }
        write("Assets/Runtime/Runtime.asmdef", r#"{"name": "Runtime"}"#);
        write("Assets/Runtime/R.cs", "class R {}\n");
        let data = scratch.join("install/Editor/Data");
        std::fs::create_dir_all(data.join("Managed/UnityEngine")).unwrap();
        let version: UnityVersion = "6000.0.71f1".parse().unwrap();
        let project = Project {
            assets: root.join("Assets"),
            root: root.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: UnityInstall { data, version },
            settings: Settings::default(),
            packages: Vec::new(),
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: packages::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };
        let editor = project
            .script_graph(CompileMode::EditorPlayMode, "Standalone")
            .unwrap();
        let player = project
            .script_graph(CompileMode::Player, "Standalone")
            .unwrap();
        let _ = std::fs::remove_dir_all(&scratch);
        let references = |graph: &Graph| graph.get("Assembly-CSharp").unwrap().references.clone();
        assert_eq!(references(&editor), ["EditorAuto", "Runtime"]);
        assert_eq!(references(&player), ["Runtime"]);
        assert!(player.get("EditorAuto").is_none());
    }

    /// Plugins with one assembly name: of those with one file name an assembly references the
    /// highest version enabled for the platform; a lower version under another file name is still
    /// referenced by that name (Unity 6000.0.71f1, tests/projects/compilesetup `plugins.*`,
    /// `assembly.Probe.Explicit*.plugins`).
    #[test]
    fn plugins_of_one_file_name_bind_the_highest_version() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-plugin-versions-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        let probe = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/compilesetup");
        let v1 = probe.join("Assets/Plugins/Dup/ProbeDup.dll");
        let v2 = probe.join("Packages/com.probe.setup/Plugins/ProbeDup.dll");
        let any = "PluginImporter:\n  platformData:\n    Any:\n      enabled: 1\n";
        let explicit = "PluginImporter:\n  isExplicitlyReferenced: 1\n  platformData:\n    Any:\n      enabled: 1\n";
        let android = "PluginImporter:\n  platformData:\n    Any:\n      enabled: 0\n    Android:\n      enabled: 1\n";
        let place = |dir: &str, name: &str, from: &Path, importer: &str| {
            let file = root.join("Assets").join(dir).join(name);
            std::fs::create_dir_all(file.parent().unwrap()).unwrap();
            std::fs::copy(from, &file).unwrap();
            std::fs::write(
                format!("{}.meta", file.display()),
                format!("fileFormatVersion: 2\nguid: {:032x}\n{importer}", dir.len()),
            )
            .unwrap();
        };
        // The older version first by path.
        place("A", "ProbeDup.dll", &v1, any);
        place("C", "ProbeDup.dll", &v2, any);
        // The newest for Android only: in the Editor it is no candidate.
        place("D", "ProbeDup.dll", &v2, android);
        // The older version under another file name, referenced only by name.
        place("E", "Renamed.dll", &v1, explicit);
        // The same version as C's under another file name: referenced as well (two copies of one
        // assembly then fail to compile with CS1704, in the Editor too).
        place("F", "Other.dll", &v2, any);
        std::fs::write(root.join("Assets/A.cs"), "class A {}\n").unwrap();
        std::fs::create_dir_all(root.join("Assets/Explicit")).unwrap();
        std::fs::write(
            root.join("Assets/Explicit/Explicit.asmdef"),
            r#"{"name": "Explicit", "overrideReferences": true, "precompiledReferences": ["ProbeDup.dll", "Renamed.dll"]}"#,
        )
        .unwrap();
        std::fs::write(root.join("Assets/Explicit/E.cs"), "class E {}\n").unwrap();
        let data = scratch.join("install/Editor/Data");
        std::fs::create_dir_all(data.join("Managed/UnityEngine")).unwrap();
        let version: UnityVersion = "6000.0.71f1".parse().unwrap();
        let project = Project {
            assets: root.join("Assets"),
            root: root.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: UnityInstall { data, version },
            settings: Settings::default(),
            packages: Vec::new(),
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: packages::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };
        let editor = project
            .script_graph(CompileMode::EditorPlayMode, "Android")
            .unwrap();
        let player = project
            .script_graph(CompileMode::Player, "Android")
            .unwrap();
        let _ = std::fs::remove_dir_all(&scratch);
        let names = |graph: &Graph, assembly: &str| -> Vec<String> {
            let assembly = graph.get(assembly).unwrap();
            assembly
                .plugins
                .iter()
                .map(|p| p.strip_prefix(&root).unwrap().display().to_string())
                .collect()
        };
        assert_eq!(
            names(&editor, "Assembly-CSharp"),
            ["Assets/C/ProbeDup.dll", "Assets/F/Other.dll"]
        );
        assert_eq!(
            names(&editor, "Explicit"),
            ["Assets/C/ProbeDup.dll", "Assets/E/Renamed.dll"]
        );
        // For Android the platform's copy is a candidate too, of the same version as C's and
        // later by path.
        assert_eq!(
            names(&player, "Assembly-CSharp"),
            ["Assets/C/ProbeDup.dll", "Assets/F/Other.dll"]
        );
    }

    /// Each assembly takes its asmdef folder's csc.rsp, else the project's: the file's defines
    /// decide define constraints but are not the assembly's defines, its references compile the
    /// assembly but are not listed among its plugins, and its other arguments reach the compiler
    /// (Unity 6000.0.71f1, tests/projects/gameinterop rsp.*).
    #[test]
    fn response_files_apply_per_assembly() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-response-files-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let root = scratch.join("project");
        let assets = root.join("Assets");
        let write = |path: &str, text: &str| {
            let file = root.join(path);
            std::fs::create_dir_all(file.parent().unwrap()).unwrap();
            std::fs::write(file, text).unwrap();
        };
        write("Assets/A.cs", "class A {}\n");
        write("Assets/Libs/Ref.dll", "");
        write(
            "Assets/csc.rsp",
            "-define:RSP_GLOBAL\n-unsafe\n-r:Assets/Libs/Ref.dll\n-r:Missing.dll\n",
        );
        let asmdef = |dir: &str, name: &str, constraints: &str| {
            write(
                &format!("Assets/{dir}/{name}.asmdef"),
                &format!(r#"{{"name": "{name}", "defineConstraints": [{constraints}]}}"#),
            );
            write(&format!("Assets/{dir}/{name}.cs"), "class B {}\n");
        };
        asmdef("Local", "Local", "");
        write(
            "Assets/Local/csc.rsp",
            "-define:RSP_LOCAL\n-langversion:10\n",
        );
        asmdef("Inherit", "Inherit", "");
        asmdef("Constrained", "Constrained", r#""RSP_GLOBAL""#);
        asmdef("LocalOnly", "LocalOnly", r#""RSP_LOCAL""#);
        let data = scratch.join("install/Editor/Data");
        std::fs::create_dir_all(data.join("Managed/UnityEngine")).unwrap();
        let version: UnityVersion = "6000.0.71f1".parse().unwrap();
        let project = Project {
            assets: assets.clone(),
            root: root.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: UnityInstall { data, version },
            settings: Settings::default(),
            packages: Vec::new(),
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: packages::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };
        let graph = project
            .script_graph(CompileMode::EditorPlayMode, "Standalone")
            .unwrap();
        let _ = std::fs::remove_dir_all(&scratch);
        let get = |name: &str| graph.get(name);
        let main = get("Assembly-CSharp").expect("predefined");
        let rsp = main
            .response_file
            .as_ref()
            .expect("the project's response file");
        assert_eq!(rsp.path, assets.join("csc.rsp"));
        assert_eq!(rsp.arguments, ["-define:RSP_GLOBAL", "-unsafe"]);
        assert_eq!(rsp.references, [root.join("Assets/Libs/Ref.dll")]);
        assert!(!main.defines.iter().any(|d| d == "RSP_GLOBAL"));
        assert!(!main.plugins.iter().any(|p| p.ends_with("Ref.dll")));
        assert!(
            graph
                .warnings
                .iter()
                .any(|w| w.contains("Missing.dll could not be found"))
        );
        let local = get("Local").unwrap().response_file.as_ref().unwrap();
        assert_eq!(local.arguments, ["-define:RSP_LOCAL", "-langversion:10"]);
        assert!(local.references.is_empty());
        assert_eq!(
            get("Inherit").unwrap().response_file.as_ref().unwrap().path,
            assets.join("csc.rsp")
        );
        assert!(
            get("Constrained").is_some(),
            "the project's define satisfies the constraint"
        );
        assert!(
            get("LocalOnly").is_none(),
            "another assembly's response file does not"
        );
        let request = project.compile_request(
            &graph,
            CompileMode::EditorPlayMode,
            true,
            crate::compile::CodeOptimization::Debug,
        );
        let spec = request
            .assemblies
            .iter()
            .find(|a| a.name == "Assembly-CSharp")
            .unwrap();
        assert_eq!(spec.response_arguments, ["-define:RSP_GLOBAL", "-unsafe"]);
        assert!(spec.plugins.iter().any(|p| p.ends_with("Ref.dll")));
    }

    #[test]
    fn open_options_parses_library_redirect_and_read_only() {
        let args: Vec<String> = vec![
            "-projectPath",
            "/tmp/clone",
            "--virtual-project-clone",
            "-library-redirect",
            "../..",
            "-readonly",
        ]
        .into_iter()
        .map(String::from)
        .collect();
        let opts = OpenOptions::from_command_line(&args).unwrap();
        assert_eq!(opts.library_redirect.as_deref(), Some(Path::new("../..")));
        assert!(opts.read_only);

        let missing: Vec<String> = vec!["-library-redirect".into()];
        assert!(OpenOptions::from_command_line(&missing).is_err());

        let absolute: Vec<String> = vec!["-library-redirect".into(), "/tmp/lib".into()];
        assert!(OpenOptions::from_command_line(&absolute).is_err());
    }

    #[cfg(unix)]
    #[test]
    fn open_with_options_opens_virtual_project_clone_with_empty_packages() {
        let scratch = std::env::temp_dir().join(format!(
            "unbound-vp-clone-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&scratch);
        let main = scratch.join("main");
        std::fs::create_dir_all(main.join("Assets")).unwrap();
        std::fs::create_dir_all(main.join("ProjectSettings")).unwrap();
        std::fs::create_dir_all(main.join("Packages")).unwrap();
        std::fs::write(
            main.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        std::fs::write(
            main.join("Packages/manifest.json"),
            r#"{"dependencies": {}}"#,
        )
        .unwrap();

        // Simulate Unbound's ProjectView layout: <main>/Library/Unbound/Library/VP/mppm1234
        // with Assets and ProjectSettings symlinked via ProjectView, empty Packages/ and Temp/.
        let view = main.join("Library/Unbound/ProjectView");
        std::fs::create_dir_all(&view).unwrap();
        std::os::unix::fs::symlink(main.join("Assets"), view.join("Assets")).unwrap();
        std::os::unix::fs::symlink(main.join("ProjectSettings"), view.join("ProjectSettings"))
            .unwrap();
        let clone = main.join("Library/Unbound/Library/VP/mppm1234");
        std::fs::create_dir_all(clone.join("Packages")).unwrap();
        std::fs::create_dir_all(clone.join("Temp")).unwrap();
        std::os::unix::fs::symlink(view.join("Assets"), clone.join("Assets")).unwrap();
        std::os::unix::fs::symlink(view.join("ProjectSettings"), clone.join("ProjectSettings"))
            .unwrap();

        let opts = OpenOptions {
            library_redirect: Some(PathBuf::from("../..")),
            read_only: true,
            ..Default::default()
        };
        let opened = Project::open_with_options(&clone, &opts).unwrap();
        assert_eq!(opened.root, clone.canonicalize().unwrap());
        assert_eq!(opened.packages_root, main.canonicalize().unwrap());
        assert_eq!(
            opened.library_redirect,
            Some(main.join("Library/Unbound/Library").canonicalize().unwrap())
        );
        assert!(opened.open_options.read_only);
        assert!(opened.editable_roots().is_empty());
        assert!(!opened.project_roots().is_empty());
        // -readonly must not create ProjectSettings/InputManager.asset.
        assert!(!main.join("ProjectSettings/InputManager.asset").exists());

        // Missing redirect directory fails loudly.
        let bad = OpenOptions {
            library_redirect: Some(PathBuf::from("no/such/dir")),
            read_only: true,
            ..Default::default()
        };
        assert!(Project::open_with_options(&clone, &bad).is_err());

        let _ = std::fs::remove_dir_all(&scratch);
    }

    #[test]
    fn cache_root_honors_env_overrides_and_windows_localappdata() {
        let home = Path::new("/users/alice");
        assert_eq!(
            cache_root_with(true, home, |k| match k {
                "UNBOUND_CACHE" => Some(PathBuf::from("/explicit/cache")),
                "UNBOUND_CACHE_DIR" => Some(PathBuf::from("/ignored/dir")),
                "XDG_CACHE_HOME" => Some(PathBuf::from("/ignored/xdg")),
                "LOCALAPPDATA" => Some(PathBuf::from("/ignored/local")),
                _ => None,
            }),
            PathBuf::from("/explicit/cache")
        );
        assert_eq!(
            cache_root_with(true, home, |k| match k {
                "UNBOUND_CACHE_DIR" => Some(PathBuf::from("/override/cache")),
                "XDG_CACHE_HOME" => Some(PathBuf::from("/ignored/xdg")),
                "LOCALAPPDATA" => Some(PathBuf::from("/ignored/local")),
                _ => None,
            }),
            PathBuf::from("/override/cache")
        );
        assert_eq!(
            cache_root_with(true, home, |k| match k {
                "XDG_CACHE_HOME" => Some(PathBuf::from("/xdg")),
                "LOCALAPPDATA" => Some(PathBuf::from("/ignored/local")),
                _ => None,
            }),
            PathBuf::from("/xdg/unbound")
        );
        assert_eq!(
            cache_root_with(true, home, |k| match k {
                "LOCALAPPDATA" => Some(PathBuf::from("/users/alice/AppData/Local")),
                _ => None,
            }),
            PathBuf::from("/users/alice/AppData/Local/unbound")
        );
        assert_eq!(
            cache_root_with(true, home, |_| None),
            PathBuf::from("/users/alice/.cache/unbound")
        );
        assert_eq!(
            cache_root_with(false, home, |k| match k {
                "LOCALAPPDATA" => Some(PathBuf::from("/ignored/on/unix")),
                _ => None,
            }),
            PathBuf::from("/users/alice/.cache/unbound")
        );
    }

    #[test]
    fn scan_project_matches_separate_asset_db_plugin_and_native_walks() {
        use std::collections::BTreeMap;
        use std::path::Path;
        let root = scratch_project("single-walk-parity");
        let assets = root.join("Assets");
        std::fs::create_dir_all(assets.join("Scripts/Sub")).unwrap();
        std::fs::create_dir_all(assets.join("Plugins/Native")).unwrap();
        std::fs::create_dir_all(assets.join("Plugins/Outer.bundle/Contents/MacOS")).unwrap();
        std::fs::create_dir_all(assets.join("StreamingAssets")).unwrap();

        // Scripts + asmdef + asmref
        std::fs::write(assets.join("Scripts/Main.cs"), "class Main {}").unwrap();
        std::fs::write(
            assets.join("Scripts/Main.cs.meta"),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000011\nMonoImporter:\n  executionOrder: -50\n",
        )
        .unwrap();
        std::fs::write(
            assets.join("Scripts/Sub/MyAsm.asmdef"),
            r#"{"name":"MyAsm"}"#,
        )
        .unwrap();
        std::fs::write(
            assets.join("Scripts/Sub/MyAsm.asmdef.meta"),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000012\nAssemblyDefinitionImporter:\n",
        )
        .unwrap();
        std::fs::write(assets.join("Scripts/Sub/Helper.cs"), "class Helper {}").unwrap();
        std::fs::write(
            assets.join("Scripts/Sub/Helper.cs.meta"),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000013\nMonoImporter:\n  executionOrder: 0\n",
        )
        .unwrap();

        // Managed plugin DLL copied from existing probe fixture
        let probe_dll = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/compilesetup/Assets/Plugins/Dup/ProbeDup.dll");
        std::fs::copy(&probe_dll, assets.join("Plugins/ProbeDup.dll")).unwrap();
        std::fs::write(
            assets.join("Plugins/ProbeDup.dll.meta"),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000021\nPluginImporter:\n  platformData:\n    Any:\n      enabled: 1\n",
        )
        .unwrap();

        // Native plugin matching host extension + StreamingAssets control (ignored)
        let ext = super::plugins::NATIVE_EXTENSIONS[0];
        let native_name = format!("libprobe.{ext}");
        std::fs::write(assets.join("Plugins/Native").join(&native_name), b"bin").unwrap();
        std::fs::write(
            assets
                .join("Plugins/Native")
                .join(format!("{native_name}.meta")),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000031\nPluginImporter:\n  platformData:\n    Editor:\n      enabled: 1\n      settings:\n        OS: AnyOS\n        CPU: AnyCPU\n",
        )
        .unwrap();
        std::fs::write(
            assets.join("StreamingAssets").join(&native_name),
            b"ignored",
        )
        .unwrap();
        std::fs::write(
            assets
                .join("StreamingAssets")
                .join(format!("{native_name}.meta")),
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000032\nDefaultImporter:\n",
        )
        .unwrap();

        let version = unbound_compat::UnityVersion::new(6000, 0, 71);
        let project = super::Project {
            root: root.clone(),
            assets: assets.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: super::OpenOptions::default(),
            version,
            profile: unbound_compat::Profile::for_version(version).unwrap(),
            install: super::UnityInstall {
                version,
                data: root.clone(),
            },
            settings: super::Settings::default(),
            packages: Vec::new(),
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: Default::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: Default::default(),
        };

        let is_folder_plugin = |p: &Path| p.extension().is_some_and(|e| e == "bundle");
        let scan = project.scan_project(is_folder_plugin);
        let sep_db = project.asset_db();
        let (sep_plugins, sep_guids) = project.plugin_assets(is_folder_plugin);

        // AssetDb parity
        let db_map = |db: &super::AssetDb| -> BTreeMap<String, (unbound_yaml::Guid, i64)> {
            db.iter()
                .map(|a| (a.path.clone(), (a.guid, a.execution_order)))
                .collect()
        };
        assert_eq!(db_map(&scan.db), db_map(&sep_db));
        assert_eq!(
            scan.db
                .by_path("Assets/Scripts/Main.cs")
                .unwrap()
                .execution_order,
            -50
        );

        // Managed plugin + authored GUID map parity
        assert_eq!(
            scan.plugins
                .iter()
                .map(|p| (&p.path, p.guid))
                .collect::<Vec<_>>(),
            sep_plugins
                .iter()
                .map(|p| (&p.path, p.guid))
                .collect::<Vec<_>>()
        );
        assert_eq!(scan.authored_guids, sep_guids);

        // Native plugin libraries parity
        assert_eq!(
            project.native_plugin_libraries_from_db(&scan.db),
            project.native_plugin_libraries()
        );

        // Script graph parity (scanned vs fresh WalkDir)
        let g_scan = project
            .script_graph_with_plugins_and_scan(
                unbound_compat::CompileMode::EditorPlayMode,
                "Standalone",
                &scan.plugins,
                Some(&scan.db),
                Some(&scan.scripts),
            )
            .unwrap();
        let g_walk = project
            .script_graph_with_plugins(
                unbound_compat::CompileMode::EditorPlayMode,
                "Standalone",
                &sep_plugins,
            )
            .unwrap();
        let graph_sig = |g: &super::Graph| {
            g.assemblies
                .iter()
                .map(|a| {
                    (
                        a.name.clone(),
                        a.sources.iter().map(|s| s.path.clone()).collect::<Vec<_>>(),
                    )
                })
                .collect::<Vec<_>>()
        };
        assert_eq!(graph_sig(&g_scan), graph_sig(&g_walk));

        // Incremental mutable_scripts_from_db parity vs fresh WalkDir
        let mut from_db = project.mutable_scripts_from_db(&scan.db);
        for s in &scan.scripts {
            if s.root_index > 0
                && project.packages.get(s.root_index - 1).is_some_and(|p| {
                    !matches!(
                        p.source,
                        super::PackageSource::Embedded | super::PackageSource::Local
                    )
                })
            {
                from_db.push(s.clone());
            }
        }
        from_db.sort_by(|a, b| {
            a.root_index
                .cmp(&b.root_index)
                .then_with(|| a.relative.cmp(&b.relative))
        });
        let g_db = project
            .script_graph_with_plugins_and_scan(
                unbound_compat::CompileMode::EditorPlayMode,
                "Standalone",
                &scan.plugins,
                Some(&scan.db),
                Some(&from_db),
            )
            .unwrap();
        assert_eq!(graph_sig(&g_db), graph_sig(&g_walk));

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn unbound_replacement_wires_version_defines_asmdef_guids_assetdb_aliases_and_compile_fingerprint()
     {
        let root = scratch_project("unbound-compat-e2e");
        let assets = root.join("Assets");
        let unity_pkg_root = root.join("Library/PackageCache/com.unity.sample@2.7.6");
        let unbound_pkg_root = root.join("unbound-store/com.unbound.sample@2.9");

        let write = |path: &Path, text: &str| {
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, text).unwrap();
        };

        // Unity version of com.unity.sample (used as control before switching).
        write(
            &unity_pkg_root.join("package.json"),
            r#"{"name":"com.unity.sample","version":"2.7.6"}"#,
        );
        write(
            &unity_pkg_root.join("Runtime/Unity.Sample.asmdef"),
            r#"{"name":"Unity.Sample"}"#,
        );
        write(
            &unity_pkg_root.join("Runtime/Unity.Sample.asmdef.meta"),
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nAssemblyDefinitionImporter:\n",
        );
        write(
            &unity_pkg_root.join("Runtime/SampleComponent.cs"),
            "namespace SamplePkg { public class SampleComponent {} }\n",
        );
        write(
            &unity_pkg_root.join("Runtime/SampleComponent.cs.meta"),
            "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nMonoImporter:\n",
        );

        // Clean-room com.unbound.sample with distinct real GUIDs + unbound-compat.json mappings.
        write(
            &unbound_pkg_root.join("package.json"),
            r#"{"name":"com.unbound.sample","version":"2.9.0"}"#,
        );
        write(
            &unbound_pkg_root.join("unbound-compat.json"),
            r#"{
                "schemaVersion": 1,
                "replaces": "com.unity.sample",
                "compatVersion": "2.9.0",
                "supportedVersions": ">=2.0.0 <3.0.0",
                "virtualPathAlias": true,
                "asmdefGuidMap": {
                    "11111111111111111111111111111111": "Runtime/Unbound.Sample.asmdef"
                },
                "guidMap": {
                    "22222222222222222222222222222222": "Runtime/SampleComponent.cs",
                    "99999999999999999999999999999999": "Runtime/SampleComponent.cs"
                }
            }"#,
        );
        write(
            &unbound_pkg_root.join("Runtime/Unbound.Sample.asmdef"),
            r#"{"name":"Unity.Sample"}"#,
        );
        write(
            &unbound_pkg_root.join("Runtime/Unbound.Sample.asmdef.meta"),
            "fileFormatVersion: 2\nguid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\nAssemblyDefinitionImporter:\n",
        );
        write(
            &unbound_pkg_root.join("Runtime/SampleComponent.cs"),
            "namespace SamplePkg {\n  public class SampleComponent {}\n}\n",
        );
        write(
            &unbound_pkg_root.join("Runtime/SampleComponent.cs.meta"),
            "fileFormatVersion: 2\nguid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\nMonoImporter:\n",
        );

        // Game asmdef referencing Unity's asmdef GUID + versionDefines on `com.unity.sample`.
        write(
            &assets.join("Game/Game.asmdef"),
            r#"{
                "name": "Game",
                "references": ["GUID:11111111111111111111111111111111"],
                "versionDefines": [
                    { "name": "com.unity.sample", "expression": "2.0.0", "define": "HAS_SAMPLE_2" },
                    { "name": "com.unity.sample", "expression": "3.0.0", "define": "HAS_SAMPLE_3" }
                ]
            }"#,
        );
        write(
            &assets.join("Game/Game.asmdef.meta"),
            "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nAssemblyDefinitionImporter:\n",
        );
        write(&assets.join("Game/Player.cs"), "public class Player {}\n");
        write(
            &assets.join("Game/Player.cs.meta"),
            "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\nMonoImporter:\n",
        );
        // Real asset in Assets/ whose GUID intentionally collides with `9999...` in guidMap.
        write(&assets.join("Game/Collision.txt"), "real asset\n");
        write(
            &assets.join("Game/Collision.txt.meta"),
            "fileFormatVersion: 2\nguid: 99999999999999999999999999999999\nDefaultImporter:\n",
        );

        let version = UnityVersion::new(6000, 0, 71);
        let install = UnityInstall {
            version,
            data: root.join("UnityEditor/Data"),
        };
        std::fs::create_dir_all(install.data.join("Managed/UnityEngine")).unwrap();

        let compat: UnboundCompat = serde_json::from_slice(
            &std::fs::read(unbound_pkg_root.join("unbound-compat.json")).unwrap(),
        )
        .unwrap();

        let make_proj = |pkg: Package, provider: PackageProvider| Project {
            root: root.clone(),
            assets: assets.clone(),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: Profile::for_version(version).unwrap(),
            install: install.clone(),
            settings: Settings::default(),
            packages: vec![pkg],
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: PackagePolicy {
                provider,
                ..Default::default()
            },
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: packages::FeatureLock::default(),
        };

        let unity_proj = make_proj(
            Package {
                name: "com.unity.sample".into(),
                version: "2.7.6".into(),
                source: PackageSource::Registry,
                root: unity_pkg_root.clone(),
                testable: false,
                replaces: None,
                replaced_requested_version: None,
                compat_version: None,
                compat: None,
            },
            PackageProvider::Unity,
        );
        let unbound_proj = make_proj(
            Package {
                name: "com.unbound.sample".into(),
                version: "2.9.0".into(),
                source: PackageSource::Unbound,
                root: unbound_pkg_root.clone(),
                testable: false,
                replaces: Some("com.unity.sample".into()),
                replaced_requested_version: Some("2.7.6".into()),
                compat_version: Some("2.9.0".into()),
                compat: Some(compat),
            },
            PackageProvider::Unbound,
        );

        // 1. PackageSource::Unbound is immutable (never in project_roots).
        assert_eq!(unbound_proj.project_roots(), vec![assets.as_path()]);

        // 2. Script graph resolves `versionDefines` under `com.unity.sample` AND `GUID:` asmdef ref.
        let graph = unbound_proj
            .script_graph(CompileMode::Player, "Standalone")
            .unwrap();
        let game = graph.get("Game").expect("Game assembly");
        assert!(game.defines.iter().any(|d| d == "HAS_SAMPLE_2"));
        assert!(!game.defines.iter().any(|d| d == "HAS_SAMPLE_3"));
        assert!(
            game.references.iter().any(|r| r == "Unity.Sample"),
            "GUID: asmdef ref should resolve via asmdefGuidMap: {:?}",
            game.references
        );

        // 3. Switching unity -> unbound -> unity changes CompileRequest.package_fingerprint.
        let unity_graph = unity_proj
            .script_graph(CompileMode::Player, "Standalone")
            .unwrap();
        let req_unity = unity_proj.compile_request(
            &unity_graph,
            CompileMode::Player,
            false,
            CodeOptimization::Release,
        );
        let req_unbound = unbound_proj.compile_request(
            &graph,
            CompileMode::Player,
            false,
            CodeOptimization::Release,
        );
        assert!(!req_unity.package_fingerprint.is_empty());
        assert_ne!(
            req_unity.package_fingerprint, req_unbound.package_fingerprint,
            "toggling providers must produce distinct compile cache fingerprints"
        );
        assert_eq!(
            unity_proj.package_fingerprint(),
            req_unity.package_fingerprint,
            "fingerprint must be deterministic when toggling back"
        );

        // 4. AssetDb GUID alias resolves Unity script GUID + script_class resolves namespace/type,
        //    virtual path alias resolves `Packages/com.unity.sample/...`, and collision with a real
        //    Assets/ asset is reported in `db.problems` without overwriting the real asset.
        let mut db = unbound_proj.asset_db();
        let unity_script_guid =
            unbound_yaml::Guid::parse("22222222222222222222222222222222").unwrap();
        let script_asset = db
            .by_guid(unity_script_guid)
            .expect("Unity m_Script GUID must resolve via guidMap");
        assert_eq!(
            script_asset.path,
            "Packages/com.unbound.sample/Runtime/SampleComponent.cs"
        );
        let src_text = script_class::read_source_text(&script_asset.file).unwrap();
        let stem = script_asset.file.file_stem().unwrap().to_str().unwrap();
        assert_eq!(
            script_class::script_class(&src_text, stem),
            Some(("SamplePkg".into(), "SampleComponent".into()))
        );

        // Virtual path alias (including mixed case / Windows separators).
        let by_vpath = db
            .by_path(r"Packages\com.unity.sample\Runtime\SampleComponent.cs")
            .expect("virtualPathAlias must resolve com.unity.sample path");
        assert_eq!(by_vpath.file, script_asset.file);

        // Real Assets/ GUID wins over colliding guidMap entry and records a problem.
        let colliding_guid = unbound_yaml::Guid::parse("99999999999999999999999999999999").unwrap();
        assert_eq!(
            db.by_guid(colliding_guid).unwrap().path,
            "Assets/Game/Collision.txt"
        );
        assert!(
            db.problems
                .iter()
                .any(|p| p.contains("collides with existing asset")),
            "expected collision problem, got {:?}",
            db.problems
        );

        // Removing an unrelated asset (which swap_removes the last entry) preserves guid_aliases.
        db.remove_path("Assets/Game/Player.cs");
        assert_eq!(
            db.by_guid(unity_script_guid).unwrap().path,
            "Packages/com.unbound.sample/Runtime/SampleComponent.cs"
        );

        // 5. Shader include packages include both com.unbound.sample and aliased com.unity.sample.
        let shader_pkgs = unbound_proj.shader_include_packages();
        assert!(
            shader_pkgs
                .iter()
                .any(|(n, r)| n == "com.unbound.sample" && r == &unbound_pkg_root)
        );
        assert!(
            shader_pkgs
                .iter()
                .any(|(n, r)| n == "com.unity.sample" && r == &unbound_pkg_root)
        );

        let _ = std::fs::remove_dir_all(&root);
    }
}
