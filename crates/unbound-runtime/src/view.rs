//! The directory the game runs in. Unity's Mono maps `Packages/<name>/...` to each package's
//! files for plain file IO, so Editor code reads package files by those paths; .NET has no such
//! hook. The game runs instead in `Library/Unbound/ProjectView`, a directory of symbolic links:
//! every top-level entry of the project but Unbound's own directory and Unity's `Library/`,
//! `Packages/<name>` for every resolved package, and a `Library/` of Unbound's own.
use anyhow::{Context, Result};
use serde_json::{Value as Json, json};
use std::path::{Path, PathBuf};
use unbound_project::{Package, PackageSource, Project};

/// The project view's directory: `<project>/Library/Unbound/ProjectView`.
pub fn dir(project: &Project) -> PathBuf {
    project.unbound_dir().join("ProjectView")
}

/// The `Library/` the game sees (Editor code keeps its own files there, as in the Editor's
/// `Library/`): `<project>/Library/Unbound/Library`, which outlives the view's rebuilds. Unity's
/// own `Library/` is no part of the view: Unbound neither reads nor writes it.
pub fn library(project: &Project) -> PathBuf {
    project.unbound_dir().join("Library")
}

/// A project or package file as the game sees it through the view (its working directory):
/// `Path.GetFullPath("Assets/...")` and the paths Unbound reports for the same file agree.
/// A file's path as Unity names it: `Assets/...` or `Packages/<name>/...`.
pub fn unity_path(project: &Project, path: &Path) -> String {
    let view = to_view(project, path);
    view.strip_prefix(dir(project))
        .unwrap_or(&view)
        .to_string_lossy()
        .replace('\\', "/")
}

pub fn to_view(project: &Project, path: &Path) -> PathBuf {
    let view = dir(project);
    let unbound = project.unbound_dir();
    if let Some(mapped) = map_to_view(project, &view, &unbound, path) {
        return mapped;
    }
    let landed = unbound_project::landing(path);
    if landed != path
        && let Some(mapped) = map_to_view(project, &view, &unbound, &landed)
    {
        return mapped;
    }
    path.to_path_buf()
}

/// Prefix mappings from real project/package source directories into `ProjectView` for Roslyn
/// `/pathmap` so emitted PDBs and `[CallerFilePath]` match `Application.dataPath` (`<view>/Assets`)
/// and `<view>/Packages/<name>`. Ordered longest-prefix first so embedded packages under
/// `<project>/Packages/` win over `<project>`.
pub fn compile_path_map(project: &Project) -> Vec<unbound_project::compile::PathMapEntry> {
    let view = dir(project);
    let mut entries = Vec::new();
    let mut seen = std::collections::HashSet::new();
    let mut push_pair = |from: PathBuf, to: PathBuf| {
        if from != to && seen.insert(from.clone()) {
            entries.push(unbound_project::compile::PathMapEntry { from, to });
        }
    };

    // Sort packages deterministically first so packages win any exact-path tie over Assets.
    let mut packages: Vec<&Package> = project.packages.iter().collect();
    packages.sort_by(|a, b| a.name.cmp(&b.name));
    for package in packages {
        let target = view.join("Packages").join(&package.name);
        push_pair(package.root.clone(), target.clone());
        let landed = unbound_project::landing(&package.root);
        if landed != package.root {
            push_pair(landed, target);
        }
    }

    let assets_src = project.root.join("Assets");
    let assets_dst = view.join("Assets");
    push_pair(assets_src.clone(), assets_dst.clone());
    let landed_assets = unbound_project::landing(&assets_src);
    if landed_assets != assets_src {
        push_pair(landed_assets, assets_dst);
    }

    // Sort all collected prefixes longest-first (including symlink `landing()` paths) so a
    // shorter resolved prefix can never shadow a deeper package or nested prefix.
    entries.sort_by(|a, b| {
        b.from
            .components()
            .count()
            .cmp(&a.from.components().count())
            .then_with(|| a.from.cmp(&b.from))
            .then_with(|| a.to.cmp(&b.to))
    });

    entries
}

fn map_to_view(project: &Project, view: &Path, unbound: &Path, path: &Path) -> Option<PathBuf> {
    // Unbound's own files (compiled assemblies, caches) are no part of the view, wherever the
    // directory is: they keep their paths.
    if path.starts_with(unbound) {
        return Some(path.to_path_buf());
    }
    // Packages first: an embedded package lives under the project's Packages/ folder too.
    let mut best: Option<(&Package, usize)> = None;
    for package in &project.packages {
        if path.starts_with(&package.root) {
            let depth = package.root.components().count();
            if best.is_none_or(|(_, d)| depth > d) {
                best = Some((package, depth));
            }
        }
    }
    if let Some((package, _)) = best
        && let Ok(rest) = path.strip_prefix(&package.root)
    {
        return Some(view.join("Packages").join(&package.name).join(rest));
    }
    // Unity's Library/ and a former Unbound directory are no part of the view (the view's Library/
    // is Unbound's own).
    if let Ok(rest) = path.strip_prefix(&project.root)
        && !rest.starts_with("Packages")
        && !rest.starts_with("Library")
        && !rest.starts_with(unbound_project::FORMER_UNBOUND_DIR)
    {
        return Some(view.join(rest));
    }
    None
}

/// Builds (or rebuilds) the project view and returns its directory.
pub fn build(project: &Project) -> Result<PathBuf> {
    let view = dir(project);
    let library = library(project);
    if view.exists() {
        // When `ProjectView/Library` is a mirrored real directory (Windows fallback when neither
        // symlinks nor junctions are available), sync newly created or modified files back to
        // `view::library(project)` before clearing `ProjectView` so Editor-written state persists
        // across restarts.
        sync_mirrored_library(&view.join("Library"), &library)
            .with_context(|| format!("syncing mirrored {}", view.join("Library").display()))?;
        // Only links (or mirrored entries) live here: removing them leaves their targets alone.
        clear(&view).with_context(|| format!("clearing {}", view.display()))?;
    }
    let packages = view.join("Packages");
    std::fs::create_dir_all(&packages)?;
    let data = project.unbound_dir();
    let canonical_data = unbound_project::canonical(&data).ok();
    let canonical_project_library = unbound_project::canonical(&project.root.join("Library")).ok();
    let canonical_project_packages =
        unbound_project::canonical(&project.root.join("Packages")).ok();
    for entry in std::fs::read_dir(&project.root)?.flatten() {
        let name = entry.file_name();
        let entry_path = entry.path();
        let entry_canonical = unbound_project::canonical(&entry_path).ok();
        let reserved_name = if cfg!(windows) {
            let text = name.to_string_lossy();
            text.eq_ignore_ascii_case("Packages")
                || text.eq_ignore_ascii_case("Library")
                || text.eq_ignore_ascii_case(unbound_project::FORMER_UNBOUND_DIR)
        } else {
            name == "Packages" || name == "Library" || name == unbound_project::FORMER_UNBOUND_DIR
        };
        // Unbound's own directory (current or former) is no part of the project the game sees,
        // nor Unity's Library/ or Packages/ (matched canonically too so a case-variant folder on
        // a case-insensitive volume is never linked into a loop or collision).
        if reserved_name
            || entry_path == data
            || (entry_canonical.is_some()
                && (entry_canonical == canonical_data
                    || entry_canonical == canonical_project_library
                    || entry_canonical == canonical_project_packages))
        {
            continue;
        }
        link(&entry_path, &view.join(&name))?;
    }
    // The Editor always has a Library/ (it makes one when it opens a project); Editor code writes
    // its own files there.
    std::fs::create_dir_all(&library).with_context(|| format!("creating {}", library.display()))?;
    link(&library, &view.join("Library"))?;
    // A virtual project clone placed inside its redirected Library (e.g. Library/VP/<id> with
    // -library-redirect ../..) reads sibling files in its parent directory (such as
    // Library/VP/SystemData.json) via Path.Combine(Application.dataPath, "..", ".."). Because the
    // game runs inside <projectData>/ProjectView, its parent is <projectData>; link those sibling
    // files there so they stay live without touching Unity's Library/. Only link when the clone's
    // parent is inside the redirected Library, and never link Unbound's own data files.
    if let Some(redirect) = &project.library_redirect
        && let Some(parent) = project.root.parent()
        && parent.starts_with(redirect)
        && let Ok(entries) = std::fs::read_dir(parent)
    {
        for entry in entries.flatten() {
            let src = entry.path();
            if !src.is_file() {
                continue;
            }
            let name = entry.file_name();
            let name_str = name.to_string_lossy();
            if name == ".gitignore"
                || name == "VirtualPlayer.log"
                || name == "ImportRecord.json"
                || name == "ImportRecord.bin"
                || (name_str.starts_with("ImportRecord.bin.") && name_str.ends_with(".tmp"))
            {
                continue;
            }
            let dst = data.join(&name);
            if let Ok(meta) = std::fs::symlink_metadata(&dst) {
                if meta.file_type().is_symlink() {
                    let _ = std::fs::remove_file(&dst);
                } else {
                    continue;
                }
            }
            link(&src, &dst)?;
        }
    }
    // The manifest, the lock and anything else at the top of Packages/.
    if let Ok(entries) = std::fs::read_dir(project.packages_root.join("Packages")) {
        for entry in entries.flatten() {
            if entry.path().is_file() {
                link(&entry.path(), &packages.join(entry.file_name()))?;
            }
        }
    }
    for package in &project.packages {
        let target = packages.join(&package.name);
        if !target.exists() {
            link(&package.root, &target)?;
        }
        if package.virtual_path_alias()
            && let Some(orig) = &package.replaces
        {
            let alias_target = packages.join(orig);
            if !alias_target.exists() {
                link(&package.root, &alias_target)?;
            }
        }
    }
    // Preserve literal directory names for embedded packages inside Packages/ (for example
    // `Packages/com.example.pkg@1.0.0`) so Editor build scripts resolving paths relative to the
    // project root find them just as they do in Unity alongside the canonical `Packages/<name>` link.
    if let Ok(entries) = std::fs::read_dir(project.packages_root.join("Packages")) {
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                let target = packages.join(entry.file_name());
                if !target.exists() {
                    link(&path, &target)?;
                }
            }
        }
    }
    Ok(unbound_project::canonical(&view).unwrap_or(view))
}

/// Syncs newly created or modified files from a mirrored `ProjectView/Library` directory back into
/// the persistent `Library/Unbound/Library` directory before `ProjectView` is cleared.
///
/// No-op when `view_library` does not exist, is a symlink, or resolves to the same directory as
/// `persistent_library` (e.g. an NTFS junction).
fn sync_mirrored_library(view_library: &Path, persistent_library: &Path) -> std::io::Result<()> {
    let meta = match std::fs::symlink_metadata(view_library) {
        Ok(meta) => meta,
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(err) => return Err(err),
    };
    if meta.file_type().is_symlink() || !meta.is_dir() {
        return Ok(());
    }
    if let (Ok(view_canon), Ok(persistent_canon)) = (
        unbound_project::canonical(view_library),
        unbound_project::canonical(persistent_library),
    ) && view_canon == persistent_canon
    {
        return Ok(());
    }
    sync_dir_entries(view_library, persistent_library)
}

fn sync_dir_entries(src_dir: &Path, dst_dir: &Path) -> std::io::Result<()> {
    if let Ok(meta) = std::fs::symlink_metadata(dst_dir)
        && !meta.is_dir()
    {
        std::fs::remove_file(dst_dir)?;
    }
    std::fs::create_dir_all(dst_dir)?;
    for entry in std::fs::read_dir(src_dir)? {
        let entry = entry?;
        let src = entry.path();
        let dst = dst_dir.join(entry.file_name());
        let file_type = entry.file_type()?;
        if file_type.is_symlink() {
            continue;
        }
        if file_type.is_dir() {
            sync_dir_entries(&src, &dst)?;
        } else if file_type.is_file() {
            sync_file_back(&src, &dst)?;
        }
    }
    Ok(())
}

fn is_same_file(src: &Path, dst: &Path) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if let (Ok(a), Ok(b)) = (std::fs::metadata(src), std::fs::metadata(dst)) {
            return a.dev() == b.dev() && a.ino() == b.ino();
        }
        false
    }
    #[cfg(not(unix))]
    {
        let _ = (src, dst);
        false
    }
}

fn files_have_identical_bytes(src: &Path, dst: &Path) -> std::io::Result<bool> {
    use std::io::Read;
    let mut a = std::fs::File::open(src)?;
    let mut b = std::fs::File::open(dst)?;
    let mut buf_a = [0u8; 8192];
    let mut buf_b = [0u8; 8192];
    loop {
        let n_a = a.read(&mut buf_a)?;
        let n_b = b.read(&mut buf_b)?;
        if n_a != n_b || buf_a[..n_a] != buf_b[..n_b] {
            return Ok(false);
        }
        if n_a == 0 {
            return Ok(true);
        }
    }
}

fn sync_file_back(src: &Path, dst: &Path) -> std::io::Result<()> {
    let src_meta = std::fs::metadata(src)?;
    match std::fs::symlink_metadata(dst) {
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => {
            std::fs::hard_link(src, dst).or_else(|_| std::fs::copy(src, dst).map(|_| ()))
        }
        Err(err) => Err(err),
        Ok(dst_meta) => {
            if dst_meta.is_dir() {
                std::fs::remove_dir_all(dst)?;
                return std::fs::hard_link(src, dst)
                    .or_else(|_| std::fs::copy(src, dst).map(|_| ()));
            }
            if is_same_file(src, dst) {
                return Ok(());
            }
            let same_len = src_meta.len() == dst_meta.len();
            let same_mtime = match (src_meta.modified(), dst_meta.modified()) {
                (Ok(a), Ok(b)) => a == b,
                _ => false,
            };
            if same_len && same_mtime && files_have_identical_bytes(src, dst).unwrap_or(false) {
                return Ok(());
            }
            // Write via a fresh sibling file so even if `src` and `dst` were hardlinked, `src` is
            // never truncated while copying, and `dst` is replaced atomically without pre-deleting.
            let mut temp = dst.as_os_str().to_os_string();
            temp.push(format!(".{}.sync.tmp", std::process::id()));
            let temp = PathBuf::from(temp);
            if let Err(err) = std::fs::copy(src, &temp) {
                let _ = std::fs::remove_file(&temp);
                return Err(err);
            }
            let renamed = std::fs::rename(&temp, dst).or_else(|err| {
                if err.kind() == std::io::ErrorKind::PermissionDenied
                    && let Ok(mut perms) = std::fs::metadata(dst).map(|m| m.permissions())
                    && perms.readonly()
                {
                    perms.set_readonly(false);
                    let _ = std::fs::set_permissions(dst, perms);
                    return std::fs::rename(&temp, dst);
                }
                Err(err)
            });
            if let Err(err) = renamed {
                let _ = std::fs::remove_file(&temp);
                return Err(err);
            }
            Ok(())
        }
    }
}

#[cfg(not(windows))]
fn clear(view: &Path) -> std::io::Result<()> {
    std::fs::remove_dir_all(view)
}

#[cfg(any(windows, test))]
fn is_link_or_reparse_point(meta: &std::fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;
        // On Windows, `is_symlink()` is true for both symbolic links and directory junctions
        // (name-surrogate reparse points) and false for non-surrogate cloud/OneDrive directories
        // (`is_dir() == true`). Guarding with `!is_dir()` ensures real OneDrive folders are still
        // emptied while symlinks and junctions are never descended into.
        meta.file_type().is_symlink()
            || (!meta.file_type().is_dir()
                && (meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
    }
    #[cfg(not(windows))]
    {
        meta.file_type().is_symlink()
    }
}

#[cfg(any(windows, test))]
fn clear_readonly_if_real(path: &Path) {
    if let Ok(meta) = std::fs::symlink_metadata(path)
        && !is_link_or_reparse_point(&meta)
    {
        let mut perms = meta.permissions();
        if perms.readonly() {
            perms.set_readonly(false);
            let _ = std::fs::set_permissions(path, perms);
        }
    }
}

#[cfg(any(windows, test))]
fn is_transient_windows_remove_error(err: &std::io::Error) -> bool {
    #[cfg(windows)]
    {
        // ERROR_ACCESS_DENIED (5), ERROR_SHARING_VIOLATION (32), ERROR_DIR_NOT_EMPTY (145)
        matches!(err.raw_os_error(), Some(5 | 32 | 145))
    }
    #[cfg(not(windows))]
    {
        let _ = err;
        false
    }
}

#[cfg(any(windows, test))]
fn remove_with_retry(
    path: &Path,
    remove: impl Fn(&Path) -> std::io::Result<()>,
) -> std::io::Result<()> {
    const BACKOFF_MS: &[u64] = &[10, 25, 50, 100];
    let mut attempt = 0;
    loop {
        let err = match remove(path) {
            Ok(()) => return Ok(()),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(err) if err.kind() == std::io::ErrorKind::PermissionDenied => {
                clear_readonly_if_real(path);
                match remove(path) {
                    Ok(()) => return Ok(()),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
                    Err(e) => e,
                }
            }
            Err(err) => err,
        };
        if is_transient_windows_remove_error(&err) && attempt < BACKOFF_MS.len() {
            std::thread::sleep(std::time::Duration::from_millis(BACKOFF_MS[attempt]));
            attempt += 1;
            continue;
        }
        return Err(err);
    }
}

/// Removes one entry inside `ProjectView` without ever descending into a symbolic link or Windows
/// directory junction. Handles nested junctions inside real folders (such as `Packages/`),
/// read-only files/directories, OneDrive cloud folders, and transient Windows file-removal delays.
#[cfg(any(windows, test))]
fn remove_view_entry(path: &Path) -> std::io::Result<()> {
    let meta = match std::fs::symlink_metadata(path) {
        Ok(meta) => meta,
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(err) => return Err(err),
    };
    if is_link_or_reparse_point(&meta) {
        // A symlink or directory junction is unlinked directly so its target is never modified.
        #[cfg(windows)]
        {
            use std::os::windows::fs::MetadataExt;
            const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x0010;
            if (meta.file_attributes() & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                return remove_with_retry(path, |p| std::fs::remove_dir(p));
            }
        }
        return remove_with_retry(path, |p| std::fs::remove_file(p));
    }
    if meta.file_type().is_dir() {
        clear_readonly_if_real(path);
        for entry in std::fs::read_dir(path)? {
            remove_view_entry(&entry?.path())?;
        }
        return remove_with_retry(path, |p| std::fs::remove_dir(p));
    }
    remove_with_retry(path, |p| std::fs::remove_file(p))
}

#[cfg(any(windows, test))]
fn clear_entries(view: &Path) -> std::io::Result<()> {
    for entry in std::fs::read_dir(view)? {
        remove_view_entry(&entry?.path())?;
    }
    Ok(())
}

/// Windows: the view's entries, not the folder itself, which is the game's working directory when
/// it restarts (Windows does not remove a process's working directory). A link (junction or
/// symbolic link) is removed as a link, its target left alone.
#[cfg(windows)]
fn clear(view: &Path) -> std::io::Result<()> {
    clear_entries(view)
}

#[cfg(unix)]
fn link(target: &Path, at: &Path) -> Result<()> {
    std::os::unix::fs::symlink(target, at)
        .with_context(|| format!("linking {} to {}", at.display(), target.display()))
}

#[cfg(any(windows, test))]
fn verified_dir_link(at: &Path) -> bool {
    std::fs::metadata(at).is_ok_and(|m| m.is_dir()) && std::fs::read_dir(at).is_ok()
}

#[cfg(any(windows, test))]
fn verified_file_link(at: &Path) -> bool {
    std::fs::metadata(at).is_ok_and(|m| m.is_file())
}

#[cfg(any(windows, test))]
fn remove_unusable_entry(at: &Path) {
    if std::fs::symlink_metadata(at).is_ok() {
        let _ = std::fs::remove_dir(at).or_else(|_| std::fs::remove_file(at));
    }
}

#[cfg(any(windows, test))]
fn link_dir_with_fallback(
    target: &Path,
    at: &Path,
    try_symlink: impl FnOnce(&Path, &Path) -> std::io::Result<()>,
    try_junction: impl FnOnce(&Path, &Path) -> std::io::Result<()>,
) -> std::io::Result<()> {
    if try_symlink(target, at).is_ok() && verified_dir_link(at) {
        return Ok(());
    }
    remove_unusable_entry(at);
    if try_junction(target, at).is_ok() && verified_dir_link(at) {
        return Ok(());
    }
    remove_unusable_entry(at);
    mirror_dir_hardlink(target, at)
}

#[cfg(any(windows, test))]
fn mirror_file_entry(src: &Path, dst: &Path) -> std::io::Result<()> {
    // Copy read-only source files instead of hard-linking so clearing `ProjectView` never mutates
    // the read-only attribute on authored or VCS-managed source files.
    if std::fs::metadata(src).is_ok_and(|m| m.permissions().readonly()) {
        std::fs::copy(src, dst)?;
        clear_readonly_if_real(dst);
        return Ok(());
    }
    std::fs::hard_link(src, dst).or_else(|_| std::fs::copy(src, dst).map(|_| ()))
}

#[cfg(any(windows, test))]
fn link_file_with_fallback(
    target: &Path,
    at: &Path,
    try_symlink: impl FnOnce(&Path, &Path) -> std::io::Result<()>,
) -> std::io::Result<()> {
    if try_symlink(target, at).is_ok() && verified_file_link(at) {
        return Ok(());
    }
    remove_unusable_entry(at);
    mirror_file_entry(target, at)
}

/// Windows: a symbolic link where the account may make one (Developer Mode or elevation), else a
/// directory junction for a folder (or a hardlink-mirrored directory copy when neither symlinks
/// nor junctions work, e.g. on non-NTFS volumes or stubbed compatibility layers) and a hard link
/// (or, across volumes, a copy) for a file. Every symlink/junction attempt is verified on disk
/// before returning success.
#[cfg(windows)]
fn link(target: &Path, at: &Path) -> Result<()> {
    use std::os::windows::process::CommandExt;

    let context = || format!("linking {} to {}", at.display(), target.display());
    if target.is_dir() {
        link_dir_with_fallback(
            target,
            at,
            |src, dst| std::os::windows::fs::symlink_dir(src, dst),
            |src, dst| {
                // cmd's mklink takes neither verbatim (`\\?\`) paths nor forward slashes; pass
                // raw_arg so paths containing spaces are not double-mangled by cmd /C quote stripping.
                let plain = |path: &Path| {
                    let text = path.to_string_lossy().replace('/', "\\");
                    if let Some(unc) = text.strip_prefix(r"\\?\UNC\") {
                        format!(r"\\{unc}")
                    } else if let Some(rest) = text.strip_prefix(r"\\?\") {
                        rest.to_string()
                    } else {
                        text
                    }
                };
                let quote = |text: &str| format!("\"{}\"", text.replace('"', ""));
                const CREATE_NO_WINDOW: u32 = 0x0800_0000;
                let cmdline = format!("/C mklink /J {} {}", quote(&plain(dst)), quote(&plain(src)));
                let status = std::process::Command::new("cmd")
                    .raw_arg(&cmdline)
                    .creation_flags(CREATE_NO_WINDOW)
                    .stdout(std::process::Stdio::null())
                    .stderr(std::process::Stdio::null())
                    .status()?;
                if status.success() {
                    Ok(())
                } else {
                    Err(std::io::Error::other("mklink /J failed"))
                }
            },
        )
        .with_context(context)
    } else {
        link_file_with_fallback(target, at, |src, dst| {
            std::os::windows::fs::symlink_file(src, dst)
        })
        .with_context(context)
    }
}

#[cfg(any(windows, test))]
fn mirror_dir_hardlink(from: &Path, to: &Path) -> std::io::Result<()> {
    let mut visited = std::collections::HashSet::new();
    mirror_dir_hardlink_inner(from, to, &mut visited)
}

#[cfg(any(windows, test))]
fn mirror_dir_hardlink_inner(
    from: &Path,
    to: &Path,
    visited: &mut std::collections::HashSet<PathBuf>,
) -> std::io::Result<()> {
    let canonical = unbound_project::canonical(from).unwrap_or_else(|_| from.to_path_buf());
    if !visited.insert(canonical.clone()) {
        return Ok(());
    }
    std::fs::create_dir_all(to)?;
    let result = (|| -> std::io::Result<()> {
        for entry in std::fs::read_dir(from)? {
            let entry = entry?;
            let src = entry.path();
            let dst = to.join(entry.file_name());
            let file_type = entry.file_type()?;
            if file_type.is_symlink() {
                match std::fs::metadata(&src) {
                    Ok(meta) if meta.is_dir() => mirror_dir_hardlink_inner(&src, &dst, visited)?,
                    Ok(meta) if meta.is_file() => {
                        mirror_file_entry(&src, &dst)?;
                    }
                    _ => {}
                }
            } else if file_type.is_dir() {
                mirror_dir_hardlink_inner(&src, &dst, visited)?;
            } else {
                mirror_file_entry(&src, &dst)?;
            }
        }
        Ok(())
    })();
    visited.remove(&canonical);
    result
}

/// The packages as the Package Manager reports them (`PackageInfo`).
pub fn package_infos(project: &Project) -> Vec<Json> {
    let direct = direct_dependencies(&project.packages_root);
    project
        .packages
        .iter()
        // Embedded packages are the project's own: direct dependencies whether or not the
        // manifest lists them (tests/projects/packageresolve).
        .map(|p| {
            package_info(
                p,
                direct.contains(&p.name)
                    || p.replaces
                        .as_ref()
                        .is_some_and(|orig| direct.contains(orig))
                    || p.source == PackageSource::Embedded,
            )
        })
        .collect()
}

fn package_info(package: &Package, direct: bool) -> Json {
    let manifest: Json = std::fs::read_to_string(package.root.join("package.json"))
        .ok()
        // A byte order mark is legal for the Package Manager, not for serde_json.
        .and_then(|t| serde_json::from_str(t.trim_start_matches('\u{feff}')).ok())
        .unwrap_or(Json::Null);
    let text = |key: &str| {
        manifest
            .get(key)
            .and_then(Json::as_str)
            .unwrap_or("")
            .to_string()
    };
    let keywords: Vec<String> = manifest
        .get("keywords")
        .and_then(Json::as_array)
        .map(|k| {
            k.iter()
                .filter_map(|v| v.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default();
    // UnityEditor.PackageManager.PackageSource values.
    let source = match package.source {
        PackageSource::Registry | PackageSource::Unbound => 1,
        PackageSource::BuiltIn => 2,
        PackageSource::Embedded => 3,
        PackageSource::Local => 4,
        PackageSource::Git => 5,
        PackageSource::LocalTarball => 6,
    };
    json!({
        "name": package.name,
        "version": package.version,
        "source": source,
        "resolvedPath": package.root,
        "displayName": text("displayName"),
        "description": text("description"),
        "category": text("category"),
        "type": text("type"),
        "keywords": keywords,
        "isDirectDependency": direct,
    })
}

fn direct_dependencies(root: &Path) -> Vec<String> {
    std::fs::read_to_string(root.join("Packages/manifest.json"))
        .ok()
        .and_then(|t| serde_json::from_str::<Json>(&t).ok())
        .and_then(|m| m.get("dependencies").and_then(Json::as_object).cloned())
        .map(|d| d.keys().cloned().collect())
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;
    use unbound_project::OpenOptions;

    #[cfg(unix)]
    #[test]
    fn build_for_virtual_project_clone_links_main_packages_and_sibling_system_data() {
        let base =
            std::env::temp_dir().join(format!("unbound-view-clone-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let main = base.join("main");
        std::fs::create_dir_all(main.join("Assets")).unwrap();
        std::fs::create_dir_all(main.join("Packages")).unwrap();
        std::fs::create_dir_all(main.join("ProjectSettings")).unwrap();
        std::fs::write(
            main.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();
        std::fs::write(
            main.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();

        let vp = main.join("Library/Unbound/Library/VP");
        let clone = vp.join("mppm1234abcd");
        std::fs::create_dir_all(clone.join("Packages")).unwrap();
        std::fs::create_dir_all(clone.join("Temp")).unwrap();
        std::os::unix::fs::symlink(main.join("Assets"), clone.join("Assets")).unwrap();
        std::os::unix::fs::symlink(main.join("ProjectSettings"), clone.join("ProjectSettings"))
            .unwrap();
        std::fs::write(vp.join("SystemData.json"), r#"{"players":[]}"#).unwrap();
        std::fs::write(vp.join("ImportRecord.json"), r#"{"sentinel":true}"#).unwrap();
        std::fs::write(vp.join("ImportRecord.bin"), b"UBIMPREC").unwrap();

        let opts = OpenOptions {
            library_redirect: Some(PathBuf::from("../..")),
            read_only: true,
            ..Default::default()
        };
        let project = Project::open_with_options(&clone, &opts).unwrap();
        let view = build(&project).unwrap();

        // Main project's manifest is linked into the clone's ProjectView/Packages/.
        let manifest = std::fs::read_to_string(view.join("Packages/manifest.json")).unwrap();
        assert!(manifest.contains("dependencies"), "{manifest}");

        // In .NET, Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "SystemData.json"))
        // lexically collapses <projectData>/ProjectView/Assets/../.. to <projectData>/SystemData.json.
        let project_data = view.parent().expect("ProjectView sits inside project data");
        let sys_data_in_project_data = project_data.join("SystemData.json");
        assert!(
            std::fs::symlink_metadata(&sys_data_in_project_data)
                .unwrap()
                .file_type()
                .is_symlink()
        );
        // Unbound's own data files (ImportRecord.json / ImportRecord.bin) are never linked from the parent folder.
        assert!(!project_data.join("ImportRecord.json").exists());
        assert!(!project_data.join("ImportRecord.bin").exists());
        assert_eq!(
            std::fs::read_to_string(&sys_data_in_project_data).unwrap(),
            r#"{"players":[]}"#
        );
        // Live update to VP/SystemData.json is immediately visible through the symlink.
        std::fs::write(vp.join("SystemData.json"), r#"{"players":[1]}"#).unwrap();
        assert_eq!(
            std::fs::read_to_string(&sys_data_in_project_data).unwrap(),
            r#"{"players":[1]}"#
        );
        // Unity's own Library/ in the main project has only Unbound/ (no Unity VP/ folder).
        assert!(!main.join("Library/VP").exists());
        let lib_entries: Vec<_> = std::fs::read_dir(main.join("Library"))
            .unwrap()
            .map(|e| e.unwrap().file_name())
            .collect();
        assert_eq!(lib_entries, ["Unbound"]);

        // A standalone project with -library-redirect pointing outside its parent must not link
        // unrelated files from its parent directory into Library/Unbound/.
        let shared_lib = base.join("shared-lib");
        std::fs::create_dir_all(&shared_lib).unwrap();
        std::fs::write(base.join("unrelated.txt"), "do not link").unwrap();
        let standalone_opts = OpenOptions {
            library_redirect: Some(PathBuf::from("../shared-lib")),
            read_only: true,
            ..Default::default()
        };
        let standalone = Project::open_with_options(&main, &standalone_opts).unwrap();
        let standalone_view = build(&standalone).unwrap();
        assert!(
            !standalone_view
                .parent()
                .unwrap()
                .join("unrelated.txt")
                .exists()
        );

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn project_view_isolates_library_without_cycles_for_fresh_and_existing_projects() {
        let base = std::env::temp_dir().join(format!(
            "unbound-view-isolation-test-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&base);

        // (a) Fresh project with no Library/ folder yet.
        let fresh = base.join("fresh");
        std::fs::create_dir_all(fresh.join("Assets")).unwrap();
        std::fs::create_dir_all(fresh.join("Packages")).unwrap();
        std::fs::create_dir_all(fresh.join("ProjectSettings")).unwrap();
        std::fs::write(
            fresh.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();
        std::fs::write(
            fresh.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        let project = Project::open(&fresh).unwrap();
        let view = build(&project).unwrap();
        assert_eq!(
            project.unbound_dir(),
            fresh.canonicalize().unwrap().join("Library/Unbound")
        );
        assert!(!fresh.join("LibraryUnbound").exists());
        let view_lib = view.join("Library");
        #[cfg(unix)]
        assert!(std::fs::symlink_metadata(&view_lib).unwrap().is_symlink());
        assert_eq!(
            view_lib.canonicalize().unwrap(),
            fresh
                .join("Library/Unbound/Library")
                .canonicalize()
                .unwrap()
        );
        assert!(!view_lib.join("Unbound").exists());
        assert!(!view.join("LibraryUnbound").exists());
        let fresh_lib_entries: Vec<_> = std::fs::read_dir(fresh.join("Library"))
            .unwrap()
            .map(|e| e.unwrap().file_name())
            .collect();
        assert_eq!(fresh_lib_entries, ["Unbound"]);

        // (b) Project with an existing Unity Library/ and a symlinked leftover LibraryUnbound.
        let existing = base.join("existing");
        std::fs::create_dir_all(existing.join("Assets")).unwrap();
        std::fs::create_dir_all(existing.join("Packages")).unwrap();
        std::fs::create_dir_all(existing.join("ProjectSettings")).unwrap();
        std::fs::create_dir_all(existing.join("Library/PackageCache")).unwrap();
        std::fs::write(existing.join("Library/unity.txt"), "Unity's").unwrap();
        std::fs::write(
            existing.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();
        std::fs::write(
            existing.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        #[cfg(unix)]
        {
            let leftover = base.join("old-unbound");
            std::fs::create_dir_all(&leftover).unwrap();
            std::os::unix::fs::symlink(&leftover, existing.join("LibraryUnbound")).unwrap();
        }

        let project = Project::open(&existing).unwrap();
        let view = build(&project).unwrap();
        let view_lib = view.join("Library");
        assert_eq!(
            view_lib.canonicalize().unwrap(),
            existing
                .join("Library/Unbound/Library")
                .canonicalize()
                .unwrap()
        );
        assert!(!view_lib.join("Unbound").exists());
        assert!(!view_lib.join("unity.txt").exists());
        assert!(!view_lib.join("PackageCache").exists());
        assert!(!view.join("LibraryUnbound").exists());
        assert_eq!(
            std::fs::read_to_string(existing.join("Library/unity.txt")).unwrap(),
            "Unity's"
        );
        assert!(existing.join("Library/PackageCache").is_dir());

        // (c) On a case-insensitive volume, a lowercase `library/` folder is still skipped and
        // never linked into ProjectView as a cycle.
        if existing.join("ASSETS").exists() {
            let lower = base.join("lower");
            std::fs::create_dir_all(lower.join("Assets")).unwrap();
            std::fs::create_dir_all(lower.join("Packages")).unwrap();
            std::fs::create_dir_all(lower.join("ProjectSettings")).unwrap();
            std::fs::create_dir_all(lower.join("library")).unwrap();
            std::fs::write(lower.join("library/unity.txt"), "Unity's").unwrap();
            std::fs::write(
                lower.join("Packages/manifest.json"),
                r#"{"dependencies":{}}"#,
            )
            .unwrap();
            std::fs::write(
                lower.join("ProjectSettings/ProjectVersion.txt"),
                "m_EditorVersion: 6000.0.71f1\n",
            )
            .unwrap();
            let project = Project::open(&lower).unwrap();
            let view = build(&project).unwrap();
            let view_lib = view.join("Library");
            assert_eq!(
                view_lib.canonicalize().unwrap(),
                lower
                    .join("Library/Unbound/Library")
                    .canonicalize()
                    .unwrap()
            );
            assert!(!view_lib.join("Unbound").exists());
            assert!(!view_lib.join("unity.txt").exists());
        }

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn silent_stub_symlinks_fall_back_to_hardlink_mirror_and_leave_sources_intact() {
        let base =
            std::env::temp_dir().join(format!("unbound-view-fallback-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);

        let src_dir = base.join("src/Assets/Sub");
        std::fs::create_dir_all(&src_dir).unwrap();
        let src_asset = src_dir.join("hello.txt");
        std::fs::write(&src_asset, "asset-data").unwrap();
        let src_file = base.join("src/manifest.json");
        std::fs::write(&src_file, r#"{"ok":true}"#).unwrap();

        let view = base.join("view");
        std::fs::create_dir_all(&view).unwrap();
        let dst_dir = view.join("Assets");
        let dst_file = view.join("manifest.json");

        // Simulate a stubbed symlink API that returns Ok(()) without creating any file/dir,
        // and a junction command that fails with Unsupported.
        link_dir_with_fallback(
            &base.join("src/Assets"),
            &dst_dir,
            |_src, _dst| Ok(()),
            |_src, _dst| Err(std::io::Error::from(std::io::ErrorKind::Unsupported)),
        )
        .unwrap();
        link_file_with_fallback(&src_file, &dst_file, |_src, _dst| Ok(())).unwrap();

        assert!(verified_dir_link(&dst_dir));
        assert!(verified_file_link(&dst_file));
        assert_eq!(
            std::fs::read_to_string(dst_dir.join("Sub/hello.txt")).unwrap(),
            "asset-data"
        );
        assert_eq!(
            std::fs::read_to_string(&dst_file).unwrap(),
            r#"{"ok":true}"#
        );

        // Clearing the mirrored view removes only the view entries, never the source files.
        std::fs::remove_dir_all(&view).unwrap();
        assert_eq!(std::fs::read_to_string(&src_asset).unwrap(), "asset-data");
        assert_eq!(
            std::fs::read_to_string(&src_file).unwrap(),
            r#"{"ok":true}"#
        );

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn mirrored_library_files_persist_across_clear_and_rebuild() {
        let base =
            std::env::temp_dir().join(format!("unbound-view-lib-sync-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);

        let persistent_lib = base.join("Library/Unbound/Library");
        std::fs::create_dir_all(&persistent_lib).unwrap();
        std::fs::write(persistent_lib.join("existing.txt"), "v1").unwrap();

        let view = base.join("Library/Unbound/ProjectView");
        std::fs::create_dir_all(&view).unwrap();
        let view_lib = view.join("Library");
        mirror_dir_hardlink(&persistent_lib, &view_lib).unwrap();

        // Simulate Editor scripts writing new and updated state inside the mirrored ProjectView/Library.
        std::fs::write(view_lib.join("editor_recompiled_once.txt"), "1").unwrap();
        std::fs::create_dir_all(view_lib.join("nested")).unwrap();
        std::fs::write(view_lib.join("nested/state.json"), r#"{"done":true}"#).unwrap();
        std::fs::write(view_lib.join("existing.txt"), "v2-updated").unwrap();
        // Same-length atomic replacement (as happens within one NTFS mtime tick) must also sync.
        std::fs::write(persistent_lib.join("same_len.txt"), "aaaa").unwrap();
        let _ = std::fs::remove_file(view_lib.join("same_len.txt"));
        std::fs::write(view_lib.join("same_len.txt"), "bbbb").unwrap();

        sync_mirrored_library(&view_lib, &persistent_lib).unwrap();
        clear(&view).unwrap();
        std::fs::create_dir_all(&view).unwrap();
        mirror_dir_hardlink(&persistent_lib, &view_lib).unwrap();

        assert_eq!(
            std::fs::read_to_string(persistent_lib.join("editor_recompiled_once.txt")).unwrap(),
            "1"
        );
        assert_eq!(
            std::fs::read_to_string(view_lib.join("editor_recompiled_once.txt")).unwrap(),
            "1"
        );
        assert_eq!(
            std::fs::read_to_string(view_lib.join("nested/state.json")).unwrap(),
            r#"{"done":true}"#
        );
        assert_eq!(
            std::fs::read_to_string(view_lib.join("existing.txt")).unwrap(),
            "v2-updated"
        );
        assert_eq!(
            std::fs::read_to_string(view_lib.join("same_len.txt")).unwrap(),
            "bbbb"
        );

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn to_view_and_build_canonicalize_symlinked_project_paths() {
        let base =
            std::env::temp_dir().join(format!("unbound-view-symlink-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let real = base.join("real");
        let link = base.join("link");
        let proj_dir = real.join("project");
        std::fs::create_dir_all(proj_dir.join("Assets/Scripts")).unwrap();
        std::fs::create_dir_all(proj_dir.join("Packages")).unwrap();
        std::fs::create_dir_all(proj_dir.join("ProjectSettings")).unwrap();
        std::fs::write(
            proj_dir.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();
        std::fs::write(
            proj_dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        std::fs::write(proj_dir.join("Assets/Scripts/Test.cs"), "").unwrap();
        std::os::unix::fs::symlink(&real, &link).unwrap();

        // Open through the symlinked parent (analogous to macOS `/tmp` -> `/private/tmp`).
        let project = Project::open(&link.join("project")).unwrap();
        let built = build(&project).unwrap();
        let expected_view = dir(&project);
        assert_eq!(built, expected_view);
        assert_eq!(built, unbound_project::canonical(&built).unwrap());

        // Symlink-spelled asset path still maps cleanly into the canonical ProjectView.
        let symlinked_asset = link.join("project/Assets/Scripts/Test.cs");
        assert_eq!(
            to_view(&project, &symlinked_asset),
            built.join("Assets/Scripts/Test.cs")
        );
        assert_eq!(
            unity_path(&project, &symlinked_asset),
            "Assets/Scripts/Test.cs"
        );

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn compile_path_map_orders_packages_before_assets_and_maps_into_view() {
        let base = std::env::temp_dir().join(format!(
            "unbound-view-compile-path-map-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&base);
        let proj_dir = base.join("project");
        let embedded = proj_dir.join("Packages/com.example.embedded");
        std::fs::create_dir_all(proj_dir.join("Assets/Scripts")).unwrap();
        std::fs::create_dir_all(&embedded).unwrap();
        std::fs::create_dir_all(proj_dir.join("ProjectSettings")).unwrap();
        std::fs::write(
            proj_dir.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();
        std::fs::write(
            embedded.join("package.json"),
            r#"{"name":"com.example.embedded","version":"1.0.0"}"#,
        )
        .unwrap();
        std::fs::write(
            proj_dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();

        let project = Project::open(&proj_dir).unwrap();
        let map = compile_path_map(&project);
        let view = dir(&project);

        let pkg_idx = map
            .iter()
            .position(|e| {
                e.from == project.root.join("Packages/com.example.embedded")
                    && e.to == view.join("Packages/com.example.embedded")
            })
            .expect("embedded package mapping present");
        let assets_idx = map
            .iter()
            .position(|e| e.from == project.root.join("Assets") && e.to == view.join("Assets"))
            .expect("Assets mapping present");
        assert!(
            pkg_idx < assets_idx,
            "package prefixes must precede Assets: {map:?}"
        );

        #[cfg(unix)]
        {
            // A symlinked package whose landed path is shorter than a nested child package's root
            // must still be sorted after the deeper child package prefix.
            let short_target = base.join("pkg-parent");
            let nested_child = short_target.join("sub/pkg-child");
            std::fs::create_dir_all(&nested_child).unwrap();
            std::fs::write(
                short_target.join("package.json"),
                r#"{"name":"com.example.parent","version":"1.0.0"}"#,
            )
            .unwrap();
            std::fs::write(
                nested_child.join("package.json"),
                r#"{"name":"com.example.child","version":"1.0.0"}"#,
            )
            .unwrap();
            let deep_link_dir = proj_dir.join("Packages/com.example.parent");
            std::os::unix::fs::symlink(&short_target, &deep_link_dir).unwrap();
            std::fs::write(
                proj_dir.join("Packages/manifest.json"),
                format!(
                    r#"{{"dependencies":{{"com.example.child":"file:{}"}}}}"#,
                    nested_child.display()
                ),
            )
            .unwrap();

            let project = Project::open(&proj_dir).unwrap();
            let map = compile_path_map(&project);
            let child_canonical = unbound_project::landing(&nested_child);
            let parent_canonical = unbound_project::landing(&short_target);
            let child_idx = map
                .iter()
                .position(|e| e.from == child_canonical)
                .expect("child package entry");
            let parent_landed_idx = map
                .iter()
                .position(|e| e.from == parent_canonical)
                .expect("parent landed entry");
            assert!(
                child_idx < parent_landed_idx,
                "deeper child package must precede shorter landed parent prefix: {map:?}"
            );
        }

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn build_preserves_literal_embedded_package_directory_names() {
        let base =
            std::env::temp_dir().join(format!("unbound-view-embedded-pkg-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let proj_dir = base.join("project");
        let embedded = proj_dir.join("Packages/com.example.tool@1.2.3");
        std::fs::create_dir_all(proj_dir.join("Assets")).unwrap();
        std::fs::create_dir_all(&embedded).unwrap();
        std::fs::create_dir_all(proj_dir.join("ProjectSettings")).unwrap();
        std::fs::write(
            proj_dir.join("Packages/manifest.json"),
            r#"{"dependencies":{}}"#,
        )
        .unwrap();
        std::fs::write(
            embedded.join("package.json"),
            r#"{"name":"com.example.tool","version":"1.2.3"}"#,
        )
        .unwrap();
        std::fs::write(embedded.join("marker.txt"), "ok").unwrap();
        std::fs::write(
            proj_dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();

        let project = Project::open(&proj_dir).unwrap();
        let built = build(&project).unwrap();
        assert!(built.join("Packages/com.example.tool/marker.txt").is_file());
        assert!(
            built
                .join("Packages/com.example.tool@1.2.3/marker.txt")
                .is_file()
        );

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn clear_entries_removes_readonly_trees_and_preserves_link_targets() {
        let base =
            std::env::temp_dir().join(format!("unbound-view-clear-entries-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let outside_dir = base.join("outside_pkg");
        let outside_file = base.join("outside.txt");
        let view = base.join("ProjectView");
        std::fs::create_dir_all(&outside_dir).unwrap();
        std::fs::write(outside_dir.join("keep.txt"), "package").unwrap();
        std::fs::write(&outside_file, "file").unwrap();

        let nested = view.join("Packages/nested_dir");
        std::fs::create_dir_all(&nested).unwrap();
        let ro_file = nested.join("readonly.dat");
        std::fs::write(&ro_file, "locked").unwrap();
        let mut file_perms = std::fs::metadata(&ro_file).unwrap().permissions();
        file_perms.set_readonly(true);
        std::fs::set_permissions(&ro_file, file_perms).unwrap();

        let mut dir_perms = std::fs::metadata(&nested).unwrap().permissions();
        dir_perms.set_readonly(true);
        std::fs::set_permissions(&nested, dir_perms).unwrap();

        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(&outside_dir, view.join("Packages/linked_pkg")).unwrap();
            std::os::unix::fs::symlink(&outside_file, view.join("linked_file")).unwrap();
        }

        clear_entries(&view).unwrap();
        assert!(view.is_dir(), "view root itself must remain intact");
        assert_eq!(std::fs::read_dir(&view).unwrap().count(), 0);
        assert_eq!(
            std::fs::read_to_string(outside_dir.join("keep.txt")).unwrap(),
            "package"
        );
        assert_eq!(std::fs::read_to_string(&outside_file).unwrap(), "file");

        // Mirroring a read-only source file and clearing the view must keep the source read-only.
        let ro_source_dir = base.join("ro_source");
        std::fs::create_dir_all(&ro_source_dir).unwrap();
        let ro_source_file = ro_source_dir.join("authored.txt");
        std::fs::write(&ro_source_file, "authored").unwrap();
        let mut src_perms = std::fs::metadata(&ro_source_file).unwrap().permissions();
        src_perms.set_readonly(true);
        std::fs::set_permissions(&ro_source_file, src_perms).unwrap();

        mirror_dir_hardlink(&ro_source_dir, &view.join("Assets")).unwrap();
        clear_entries(&view).unwrap();
        assert!(
            std::fs::metadata(&ro_source_file)
                .unwrap()
                .permissions()
                .readonly(),
            "clearing a mirrored view must not mutate read-only source file permissions"
        );
        let mut restore = std::fs::metadata(&ro_source_file).unwrap().permissions();
        restore.set_readonly(false);
        std::fs::set_permissions(&ro_source_file, restore).unwrap();

        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn project_view_mounts_virtual_package_alias_and_rebuilds_cleanly_on_provider_switch() {
        let base = std::env::temp_dir().join(format!(
            "unbound-view-alias-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&base);
        let root = base.join("project");
        let unity_pkg = base.join("unity-pkg/com.unity.sample");
        let unbound_pkg = base.join("unbound-pkg/com.unbound.sample");
        std::fs::create_dir_all(root.join("Assets")).unwrap();
        std::fs::create_dir_all(root.join("Packages")).unwrap();
        std::fs::create_dir_all(&unity_pkg).unwrap();
        std::fs::create_dir_all(&unbound_pkg).unwrap();
        std::fs::write(
            root.join("Packages/manifest.json"),
            r#"{"dependencies":{"com.unity.sample":"2.0.0"}}"#,
        )
        .unwrap();
        std::fs::write(unity_pkg.join("Marker.txt"), "from-unity").unwrap();
        std::fs::write(unbound_pkg.join("Marker.txt"), "from-unbound").unwrap();

        let version = unbound_compat::UnityVersion::new(6000, 0, 71);
        let make_project = |pkg: Package| Project {
            root: root.clone(),
            assets: root.join("Assets"),
            packages_root: root.clone(),
            library_redirect: None,
            open_options: OpenOptions::default(),
            version,
            profile: unbound_compat::Profile::for_version(version).unwrap(),
            install: unbound_project::UnityInstall {
                data: base.join("install/Data"),
                version,
            },
            settings: unbound_project::Settings::default(),
            packages: vec![pkg],
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: unbound_project::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: Default::default(),
        };

        let unbound_proj = make_project(Package {
            name: "com.unbound.sample".into(),
            version: "2.1.0".into(),
            source: PackageSource::Unbound,
            root: unbound_pkg.clone(),
            testable: false,
            replaces: Some("com.unity.sample".into()),
            replaced_requested_version: Some("2.0.0".into()),
            compat_version: Some("2.1.0".into()),
            compat: Some(unbound_project::UnboundCompat {
                schema_version: 1,
                replaces: "com.unity.sample".into(),
                compat_version: "2.1.0".into(),
                supported_versions: ">=2.0.0 <3.0.0".into(),
                virtual_path_alias: true,
                asmdef_guid_map: Default::default(),
                guid_map: Default::default(),
            }),
        });

        let view = build(&unbound_proj).unwrap();
        assert_eq!(
            std::fs::read_to_string(view.join("Packages/com.unbound.sample/Marker.txt")).unwrap(),
            "from-unbound"
        );
        assert_eq!(
            std::fs::read_to_string(view.join("Packages/com.unity.sample/Marker.txt")).unwrap(),
            "from-unbound"
        );
        // Project's own Packages/ folder must stay clean (no com.unbound.* symlink there).
        assert!(!root.join("Packages/com.unbound.sample").exists());
        assert!(!root.join("Packages/com.unity.sample").exists());

        // Switching back to Unity rebuilds the view cleanly without stale com.unbound.sample links.
        let unity_proj = make_project(Package {
            name: "com.unity.sample".into(),
            version: "2.0.0".into(),
            source: PackageSource::Registry,
            root: unity_pkg.clone(),
            testable: false,
            replaces: None,
            replaced_requested_version: None,
            compat_version: None,
            compat: None,
        });
        let view2 = build(&unity_proj).unwrap();
        assert_eq!(
            std::fs::read_to_string(view2.join("Packages/com.unity.sample/Marker.txt")).unwrap(),
            "from-unity"
        );
        assert!(!view2.join("Packages/com.unbound.sample").exists());

        let _ = std::fs::remove_dir_all(&base);
    }
}
