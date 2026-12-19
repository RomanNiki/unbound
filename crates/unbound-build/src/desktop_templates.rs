//! Cross-platform desktop PlaybackEngine template resolution, verification, caching,
//! and on-demand download from GitHub Releases.
//!
//! Each target platform (`linux-x86_64`, `windows-x86_64`, `macos-arm64`) uses a self-contained
//! PlaybackEngine template directory with the layout:
//!
//! ```text
//! <template-root>/
//!   bin/unbound-player[.exe]
//!   managed/              # Unbound.Host.dll, UnityEngine.*.dll, native libs
//!   dotnet/               # Self-contained .NET 10 CoreCLR runtime for the target OS/arch
//!   VERSION               # Workspace version string, e.g. "6.0.5"
//!   manifest.json         # { "platform", "version", "format": "unbound-playback-engine-v1" }
//! ```
//!
//! Resolution order:
//! 1. Explicit override: `--playback-engine <dir>` or `UNBOUND_PLAYBACK_ENGINES`
//!    (`<dir>/<platform>/` or `<dir>` directly).
//! 2. Adjacent installed templates next to `current_exe()` (`<install>/playback-engines/<platform>/`,
//!    `<exe_dir>/playback-engines/<platform>/`, `<exe_dir>/../Resources/playback-engines/<platform>/`),
//!    or a local Cargo dev target directory when `target == host`.
//! 3. Global cache: `<cache>/unbound/playback-engines/v1/<version>/<platform>/`.
//! 4. On-demand download from GitHub Releases with `.sha256` verification, honoring
//!    `UNBOUND_OFFLINE` and interactive terminal consent / `UNBOUND_ACCEPT_PLAYBACK_DOWNLOAD=1`.

use crate::build_desktop::DesktopTarget;
use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::fmt;
use std::fs::{self, File};
use std::io::{self, Cursor, IsTerminal, Read, Write};
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

/// Current format identifier written to and expected in template `manifest.json`.
pub const PLAYBACK_ENGINE_FORMAT: &str = "unbound-playback-engine-v1";

/// Cache layout version directory (`v1`). Bump whenever the unpacked cache layout changes.
pub const CACHE_FORMAT_VERSION: u32 = 1;

/// Environment variable naming a local directory of PlaybackEngine templates
/// (either `<dir>/<platform>/` or a single template directory).
pub const PLAYBACK_ENGINES_ENV: &str = "UNBOUND_PLAYBACK_ENGINES";

/// Environment variable accepting on-demand PlaybackEngine downloads without a terminal prompt
/// (set to any non-empty value other than `"0"`).
pub const ACCEPT_PLAYBACK_DOWNLOAD_ENV: &str = "UNBOUND_ACCEPT_PLAYBACK_DOWNLOAD";

/// Environment variable forbidding network downloads.
pub const OFFLINE_ENV: &str = "UNBOUND_OFFLINE";

/// Default GitHub Releases base URL for official Unbound PlaybackEngine archives.
pub const DEFAULT_RELEASE_BASE_URL: &str =
    "https://github.com/ShayperCool/unbound/releases/download";

/// Hard upper bound on a single downloaded PlaybackEngine archive (1 GiB).
const MAX_ARCHIVE_BYTES: u64 = 1 << 30;

/// Hard upper bound on total extracted bytes across an archive (4 GiB, guards against decompression bombs).
const MAX_EXTRACTED_BYTES: u64 = 4 << 30;

/// Hard upper bound on total entries in a PlaybackEngine archive (guards against inode-exhaustion bombs).
const MAX_ARCHIVE_ENTRIES: usize = 65_536;

/// Hard upper bound on a `.sha256` sidecar file (64 KiB).
const MAX_SHA256_FILE_BYTES: u64 = 64 << 10;

/// Minimum required managed runtime files inside a PlaybackEngine template's `managed/` directory.
///
/// Modern slim PlaybackEngine templates (`managed-player/`) ship `Unbound.PlayerHost.dll` +
/// `Unbound.PlayerHost.runtimeconfig.json`, while legacy v1 templates ship `Unbound.Host.dll` +
/// `Unbound.Host.runtimeconfig.json`. Both require `UnityEngine.CoreModule.dll`.
const REQUIRED_TEMPLATE_MANAGED_FILES: &[&str] = &[
    "Unbound.Host.dll",
    "Unbound.Host.runtimeconfig.json",
    "UnityEngine.CoreModule.dll",
];

const REQUIRED_PLAYER_HOST_MANAGED_FILES: &[&str] = &[
    "Unbound.PlayerHost.dll",
    "Unbound.PlayerHost.runtimeconfig.json",
    "UnityEngine.CoreModule.dll",
];

fn has_valid_template_managed_dir(dir: &Path) -> bool {
    if !dir.is_dir() {
        return false;
    }
    REQUIRED_PLAYER_HOST_MANAGED_FILES
        .iter()
        .all(|f| dir.join(f).is_file())
        || REQUIRED_TEMPLATE_MANAGED_FILES
            .iter()
            .all(|f| dir.join(f).is_file())
}

/// Supported cross-platform desktop PlaybackEngine target platforms, matching `release.yml`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum PlaybackPlatform {
    LinuxX86_64,
    WindowsX86_64,
    MacosArm64,
}

impl PlaybackPlatform {
    pub const ALL: &'static [Self] = &[Self::LinuxX86_64, Self::WindowsX86_64, Self::MacosArm64];

    /// Parses a platform string (canonical `release.yml` names and common aliases).
    pub fn parse(raw: &str) -> Result<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "linux-x86_64" | "linux-x64" | "linux" => Ok(Self::LinuxX86_64),
            "windows-x86_64" | "win-x64" | "win64" | "windows" | "win" => Ok(Self::WindowsX86_64),
            "macos-arm64" | "osx-arm64" | "darwin-arm64" | "macos" | "darwin" | "osx" | "mac" => {
                Ok(Self::MacosArm64)
            }
            other => bail!(
                "unsupported desktop playback platform '{other}': expected one of linux-x86_64, windows-x86_64, macos-arm64"
            ),
        }
    }

    /// Maps a [`DesktopTarget`] to its canonical [`PlaybackPlatform`].
    pub fn from_desktop_target(target: DesktopTarget) -> Self {
        match target {
            DesktopTarget::Linux => Self::LinuxX86_64,
            DesktopTarget::Windows => Self::WindowsX86_64,
            DesktopTarget::Macos => Self::MacosArm64,
        }
    }

    /// Canonical platform identifier matching `.github/workflows/release.yml`.
    pub fn as_str(self) -> &'static str {
        match self {
            Self::LinuxX86_64 => "linux-x86_64",
            Self::WindowsX86_64 => "windows-x86_64",
            Self::MacosArm64 => "macos-arm64",
        }
    }

    /// Archive file extension (`tar.gz` on Unix, `zip` on Windows).
    pub fn archive_ext(self) -> &'static str {
        match self {
            Self::LinuxX86_64 | Self::MacosArm64 => "tar.gz",
            Self::WindowsX86_64 => "zip",
        }
    }

    /// Canonical GitHub Release archive filename (`unbound-player-<platform>.<ext>`).
    pub fn archive_filename(self) -> String {
        format!("unbound-player-{}.{}", self.as_str(), self.archive_ext())
    }

    /// Player binary filename inside `bin/`.
    pub fn player_binary_name(self) -> &'static str {
        match self {
            Self::LinuxX86_64 | Self::MacosArm64 => "unbound-player",
            Self::WindowsX86_64 => "unbound-player.exe",
        }
    }

    /// .NET Runtime Identifier (RID) for the bundled CoreCLR runtime.
    pub fn dotnet_rid(self) -> &'static str {
        match self {
            Self::LinuxX86_64 => "linux-x64",
            Self::WindowsX86_64 => "win-x64",
            Self::MacosArm64 => "osx-arm64",
        }
    }

    /// Expected `hostfxr` shared library filename for this platform.
    pub fn hostfxr_filename(self) -> &'static str {
        match self {
            Self::LinuxX86_64 => "libhostfxr.so",
            Self::WindowsX86_64 => "hostfxr.dll",
            Self::MacosArm64 => "libhostfxr.dylib",
        }
    }

    /// Returns the matching [`PlaybackPlatform`] for the current host OS and CPU architecture.
    pub fn current_host() -> Option<Self> {
        Self::from_os_arch(std::env::consts::OS, std::env::consts::ARCH)
    }

    /// Maps an `(os, arch)` pair (as in `std::env::consts::{OS, ARCH}`) to a [`PlaybackPlatform`].
    pub fn from_os_arch(os: &str, arch: &str) -> Option<Self> {
        match (os, arch) {
            ("linux", "x86_64") => Some(Self::LinuxX86_64),
            ("windows", "x86_64") => Some(Self::WindowsX86_64),
            ("macos", "aarch64") => Some(Self::MacosArm64),
            _ => None,
        }
    }

    /// Download URL for the PlaybackEngine archive of `version`.
    pub fn release_archive_url(self, base_url: &str, version: &str) -> String {
        let base = base_url.trim_end_matches('/');
        format!("{base}/v{version}/{}", self.archive_filename())
    }

    /// Download URL for the `.sha256` sidecar file of `version`.
    pub fn release_sha256_url(self, base_url: &str, version: &str) -> String {
        format!("{}.sha256", self.release_archive_url(base_url, version))
    }
}

impl fmt::Display for PlaybackPlatform {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

/// JSON metadata written to `<template>/manifest.json`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackEngineManifest {
    pub platform: String,
    pub version: String,
    pub format: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dotnet_rid: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dotnet_runtime_version: Option<String>,
}

/// Where a resolved [`PlaybackEngineTemplate`] was found.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TemplateSource {
    /// Explicit `--playback-engine <dir>` or `UNBOUND_PLAYBACK_ENGINES` override.
    ExplicitOverride,
    /// Installed adjacent to the `unbound` executable (`playback-engines/<platform>/`).
    InstalledAdjacent,
    /// Local Cargo build target directory on the matching host OS/arch.
    DevTargetDir,
    /// Already present in `<cache>/unbound/playback-engines/v1/<version>/<platform>/`.
    GlobalCache,
    /// Newly downloaded from GitHub Releases and verified into the global cache.
    Downloaded,
}

/// A validated PlaybackEngine template ready to package a standalone desktop player.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PlaybackEngineTemplate {
    pub platform: PlaybackPlatform,
    pub version: String,
    pub root: PathBuf,
    pub player_binary: PathBuf,
    pub managed_dir: PathBuf,
    pub dotnet_dir: Option<PathBuf>,
    pub source: TemplateSource,
}

/// Caller options for resolving a PlaybackEngine template.
#[derive(Debug, Clone)]
pub struct TemplateResolveOptions {
    /// Target platform to resolve.
    pub platform: PlaybackPlatform,
    /// Unbound engine version (defaults to `env!("CARGO_PKG_VERSION")`).
    pub version: String,
    /// Explicit `--playback-engine <dir>` CLI override (takes precedence over `UNBOUND_PLAYBACK_ENGINES`).
    pub override_dir: Option<PathBuf>,
    /// Release download base URL (defaults to [`DEFAULT_RELEASE_BASE_URL`]).
    pub release_base_url: String,
}

impl TemplateResolveOptions {
    pub fn for_platform(platform: PlaybackPlatform) -> Self {
        Self {
            platform,
            version: env!("CARGO_PKG_VERSION").to_string(),
            override_dir: None,
            release_base_url: DEFAULT_RELEASE_BASE_URL.to_string(),
        }
    }
}

/// Returns the global cache directory for a PlaybackEngine template:
/// `<cache_root>/playback-engines/v1/<version>/<platform>`.
pub fn cache_template_dir(cache_root: &Path, version: &str, platform: PlaybackPlatform) -> PathBuf {
    cache_root
        .join("playback-engines")
        .join(format!("v{CACHE_FORMAT_VERSION}"))
        .join(version)
        .join(platform.as_str())
}

/// Validates a complete PlaybackEngine template directory on disk.
///
/// Checks `manifest.json` (platform, format, optional expected version), `VERSION`,
/// `bin/unbound-player[.exe]`, required files in `managed/`, and a self-contained CoreCLR
/// runtime layout under `dotnet/`.
pub fn validate_template_dir(
    root: &Path,
    expected_platform: PlaybackPlatform,
    expected_version: Option<&str>,
    source: TemplateSource,
) -> Result<PlaybackEngineTemplate> {
    if !root.is_dir() {
        bail!(
            "PlaybackEngine template directory does not exist: {}",
            root.display()
        );
    }

    let manifest_path = root.join("manifest.json");
    let manifest_text = fs::read_to_string(&manifest_path).with_context(|| {
        format!(
            "PlaybackEngine template {} is missing manifest.json",
            root.display()
        )
    })?;
    let manifest: PlaybackEngineManifest =
        serde_json::from_str(&manifest_text).with_context(|| {
            format!(
                "invalid PlaybackEngine manifest {}",
                manifest_path.display()
            )
        })?;

    if manifest.format != PLAYBACK_ENGINE_FORMAT {
        bail!(
            "unsupported PlaybackEngine format '{}' in {} (expected '{}')",
            manifest.format,
            manifest_path.display(),
            PLAYBACK_ENGINE_FORMAT
        );
    }
    if manifest.platform != expected_platform.as_str() {
        bail!(
            "PlaybackEngine platform mismatch in {}: found '{}', expected '{}'",
            manifest_path.display(),
            manifest.platform,
            expected_platform.as_str()
        );
    }
    if manifest.version.trim().is_empty() {
        bail!(
            "PlaybackEngine manifest {} has an empty version",
            manifest_path.display()
        );
    }
    if let Some(expected) = expected_version
        && manifest.version != expected
    {
        bail!(
            "PlaybackEngine version mismatch in {}: found '{}', expected '{}'",
            manifest_path.display(),
            manifest.version,
            expected
        );
    }

    let version_path = root.join("VERSION");
    let version_file = fs::read_to_string(&version_path).with_context(|| {
        format!(
            "PlaybackEngine template {} is missing VERSION file",
            root.display()
        )
    })?;
    if version_file.trim() != manifest.version {
        bail!(
            "PlaybackEngine VERSION ('{}') does not match manifest.json version ('{}') in {}",
            version_file.trim(),
            manifest.version,
            root.display()
        );
    }

    let player_binary = root
        .join("bin")
        .join(expected_platform.player_binary_name());
    if !player_binary.is_file() {
        bail!(
            "PlaybackEngine template {} is missing player binary {}",
            root.display(),
            player_binary.display()
        );
    }

    let managed_dir = root.join("managed");
    if !managed_dir.is_dir() {
        bail!(
            "PlaybackEngine template {} is missing managed/ directory",
            root.display()
        );
    }
    if !managed_dir.join("UnityEngine.CoreModule.dll").is_file() {
        bail!(
            "PlaybackEngine template {} is missing managed/UnityEngine.CoreModule.dll",
            root.display()
        );
    }
    let has_player_host = managed_dir.join("Unbound.PlayerHost.dll").is_file()
        && managed_dir
            .join("Unbound.PlayerHost.runtimeconfig.json")
            .is_file();
    let has_legacy_host = managed_dir.join("Unbound.Host.dll").is_file()
        && managed_dir
            .join("Unbound.Host.runtimeconfig.json")
            .is_file();
    if !has_player_host && !has_legacy_host {
        bail!(
            "PlaybackEngine template {} is missing managed/Unbound.PlayerHost.dll \
             (and Unbound.PlayerHost.runtimeconfig.json) or legacy managed/Unbound.Host.dll",
            root.display()
        );
    }

    let dotnet_dir = root.join("dotnet");
    validate_dotnet_runtime_dir(&dotnet_dir, expected_platform).with_context(|| {
        format!(
            "invalid self-contained CoreCLR runtime under {}",
            dotnet_dir.display()
        )
    })?;

    Ok(PlaybackEngineTemplate {
        platform: expected_platform,
        version: manifest.version,
        root: root.to_path_buf(),
        player_binary,
        managed_dir,
        dotnet_dir: Some(dotnet_dir),
        source,
    })
}

/// Validates that `dotnet_dir` contains a self-contained CoreCLR runtime for `platform`:
/// `host/fxr/<ver>/<hostfxr>` and `shared/Microsoft.NETCore.App/<ver>/`.
pub fn validate_dotnet_runtime_dir(dotnet_dir: &Path, platform: PlaybackPlatform) -> Result<()> {
    if !dotnet_dir.is_dir() {
        bail!("missing dotnet/ directory at {}", dotnet_dir.display());
    }
    let fxr_dir = dotnet_dir.join("host/fxr");
    if !fxr_dir.is_dir() {
        bail!("missing dotnet/host/fxr directory");
    }
    let fxr_lib = platform.hostfxr_filename();
    let has_fxr = fs::read_dir(&fxr_dir)
        .with_context(|| format!("reading {}", fxr_dir.display()))?
        .flatten()
        .any(|entry| entry.path().is_dir() && entry.path().join(fxr_lib).is_file());
    if !has_fxr {
        bail!(
            "missing target {fxr_lib} under {} (required for {})",
            fxr_dir.display(),
            platform
        );
    }

    let shared_dir = dotnet_dir.join("shared/Microsoft.NETCore.App");
    if !shared_dir.is_dir() {
        bail!("missing dotnet/shared/Microsoft.NETCore.App directory");
    }
    let has_runtime = fs::read_dir(&shared_dir)
        .with_context(|| format!("reading {}", shared_dir.display()))?
        .flatten()
        .any(|entry| entry.path().is_dir());
    if !has_runtime {
        bail!(
            "no Microsoft.NETCore.App runtime version directory found under {}",
            shared_dir.display()
        );
    }
    Ok(())
}

/// Parses a standard `.sha256` sidecar text (`<64-hex-chars>  <filename>\n` or `<64-hex-chars>`)
/// and verifies the optional filename matches `expected_filename`.
pub fn parse_sha256_sidecar(text: &str, expected_filename: &str) -> Result<String> {
    let mut matched: Option<String> = None;
    let mut fallback: Option<String> = None;
    for raw_line in text.lines() {
        let line = raw_line.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let mut parts = line.split_whitespace();
        let Some(hex) = parts.next() else {
            continue;
        };
        if hex.len() != 64 || !hex.bytes().all(|b| b.is_ascii_hexdigit()) {
            bail!("invalid SHA-256 digest '{hex}' in checksum file");
        }
        let digest = hex.to_ascii_lowercase();
        if let Some(name) = parts.next() {
            // Strip optional binary-mode marker `*` (GNU sha256sum format).
            let clean_name = name.trim_start_matches('*');
            let base = Path::new(clean_name)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(clean_name);
            if base == expected_filename {
                matched = Some(digest);
                break;
            }
        } else if fallback.is_none() {
            fallback = Some(digest);
        }
    }
    matched
        .or(fallback)
        .ok_or_else(|| anyhow!("checksum file contains no SHA-256 entry for '{expected_filename}'"))
}

/// Computes lowercase hex SHA-256 of `bytes` and verifies it matches `expected_hex`.
pub fn verify_sha256(bytes: &[u8], expected_hex: &str, label: &str) -> Result<String> {
    let expected = expected_hex.trim().to_ascii_lowercase();
    if expected.len() != 64 || !expected.bytes().all(|b| b.is_ascii_hexdigit()) {
        bail!("{label}: invalid expected SHA-256 '{expected_hex}'");
    }
    let actual = format!("{:x}", Sha256::digest(bytes));
    if actual != expected {
        bail!("{label}: SHA-256 mismatch: got {actual}, expected {expected}");
    }
    Ok(actual)
}

/// Validates and normalizes an archive member path, stripping an optional single top-level
/// wrapper folder (`unbound-player-<platform>/` or `unbound-player/`) and rejecting any path
/// traversal (`..`), absolute paths, Windows drive/UNC prefixes, or NUL bytes.
fn sanitize_archive_entry_path(raw: &str, platform: PlaybackPlatform) -> Result<Option<PathBuf>> {
    if raw.contains('\0') {
        bail!("archive entry contains NUL byte");
    }
    let normalized = raw.replace('\\', "/");
    if normalized.starts_with('/') {
        bail!("archive entry '{raw}' is an absolute path");
    }
    let trimmed = normalized.trim_start_matches("./");
    if trimmed.is_empty() || trimmed == "." {
        return Ok(None);
    }

    let mut parts: Vec<&str> = Vec::new();
    for segment in trimmed.split('/') {
        if segment.is_empty() || segment == "." {
            continue;
        }
        if segment == ".." {
            bail!("archive entry '{raw}' attempts path traversal ('..')");
        }
        // Reject Windows drive prefixes (e.g. `C:foo`) on any OS.
        if segment.contains(':') && segment.as_bytes().get(1) == Some(&b':') {
            bail!("archive entry '{raw}' contains a drive prefix");
        }
        parts.push(segment);
    }

    if parts.is_empty() {
        return Ok(None);
    }

    // Strip a canonical top-level directory wrapper if present.
    let expected_top = format!("unbound-player-{}", platform.as_str());
    let slice = if parts[0] == expected_top || parts[0] == "unbound-player" {
        &parts[1..]
    } else {
        &parts[..]
    };

    if slice.is_empty() {
        return Ok(None);
    }

    let mut rel = PathBuf::new();
    for part in slice {
        rel.push(part);
    }
    if !rel.components().all(|c| matches!(c, Component::Normal(_))) {
        bail!("archive entry '{raw}' resolves outside the target directory");
    }
    Ok(Some(rel))
}

/// Ensures no existing ancestor of `dest_root.join(rel)` is a symlink, preventing write-through
/// symlink escapes where a pre-existing symlink redirects file writes outside `dest_root`.
fn ensure_no_symlink_ancestors(dest_root: &Path, rel: &Path) -> Result<()> {
    let mut cur = dest_root.to_path_buf();
    for comp in rel.components() {
        cur.push(comp);
        match fs::symlink_metadata(&cur) {
            Ok(meta) if meta.file_type().is_symlink() => {
                bail!(
                    "archive path '{}' traverses a symlink at '{}'",
                    rel.display(),
                    cur.display()
                );
            }
            Ok(_) => {}
            Err(e) if e.kind() == io::ErrorKind::NotFound => break,
            Err(e) => return Err(e).with_context(|| format!("inspecting {}", cur.display())),
        }
    }
    Ok(())
}

fn copy_limited(
    reader: &mut impl Read,
    writer: &mut impl Write,
    remaining: &mut u64,
    max_total: u64,
) -> Result<()> {
    let budget = *remaining;
    let copied = io::copy(&mut reader.take(budget.saturating_add(1)), writer)?;
    if copied > budget {
        bail!("archive extracted size exceeded safety limit of {max_total} bytes");
    }
    *remaining = budget - copied;
    Ok(())
}

/// Safely extracts a `.tar.gz` PlaybackEngine archive into `dest_dir`.
///
/// PlaybackEngine archives are portable across all host OSes and must contain only regular files
/// and directories; symlinks, hard links, path traversal, absolute paths, and decompression or
/// entry-count bombs are rejected.
pub fn extract_tar_gz_safe(
    archive_bytes: &[u8],
    dest_dir: &Path,
    platform: PlaybackPlatform,
) -> Result<usize> {
    extract_tar_gz_with_limits(
        archive_bytes,
        dest_dir,
        platform,
        MAX_EXTRACTED_BYTES,
        MAX_ARCHIVE_ENTRIES,
    )
}

fn extract_tar_gz_with_limits(
    archive_bytes: &[u8],
    dest_dir: &Path,
    platform: PlaybackPlatform,
    max_bytes: u64,
    max_entries: usize,
) -> Result<usize> {
    fs::create_dir_all(dest_dir)?;
    let gz = flate2::read::GzDecoder::new(Cursor::new(archive_bytes));
    let mut tar = tar::Archive::new(gz);
    let mut file_count = 0usize;
    let mut entry_count = 0usize;
    let mut remaining_bytes = max_bytes;

    for entry in tar.entries().context("reading tar.gz entries")? {
        let mut entry = entry.context("reading tar.gz entry header")?;
        let entry_type = entry.header().entry_type();
        if entry_type.is_pax_global_extensions() || entry_type.is_pax_local_extensions() {
            continue;
        }
        entry_count += 1;
        if entry_count > max_entries {
            bail!("archive entry count exceeded safety limit of {max_entries} entries");
        }
        let raw_path = entry
            .path()
            .context("reading tar.gz entry path")?
            .to_string_lossy()
            .into_owned();

        if entry_type.is_symlink() {
            bail!("archive entry '{raw_path}': symlinks are forbidden in playback archives");
        }
        if entry_type.is_hard_link() {
            bail!("archive entry '{raw_path}': hard links are forbidden in playback archives");
        }

        let Some(rel) = sanitize_archive_entry_path(&raw_path, platform)? else {
            continue;
        };

        ensure_no_symlink_ancestors(dest_dir, &rel)?;
        let out_path = dest_dir.join(&rel);

        if entry_type.is_dir() {
            fs::create_dir_all(&out_path)?;
        } else if entry_type.is_file() {
            if let Some(parent) = out_path.parent() {
                fs::create_dir_all(parent)?;
            }
            let mut out = File::create(&out_path)
                .with_context(|| format!("creating {}", out_path.display()))?;
            copy_limited(&mut entry, &mut out, &mut remaining_bytes, max_bytes)
                .with_context(|| format!("extracting {}", out_path.display()))?;
            #[cfg(unix)]
            if let Ok(mode) = entry.header().mode() {
                use std::os::unix::fs::PermissionsExt;
                // Preserve user/group/other rwx bits only (strip suid/sgid/sticky).
                let clean_mode = mode & 0o777;
                if clean_mode != 0 {
                    fs::set_permissions(&out_path, fs::Permissions::from_mode(clean_mode))?;
                }
            }
            file_count += 1;
        } else {
            bail!(
                "archive entry '{raw_path}': unsupported tar entry type {:?}",
                entry_type
            );
        }
    }
    Ok(file_count)
}

/// Safely extracts a `.zip` PlaybackEngine archive into `dest_dir`.
pub fn extract_zip_safe(
    archive_bytes: &[u8],
    dest_dir: &Path,
    platform: PlaybackPlatform,
) -> Result<usize> {
    extract_zip_with_limits(
        archive_bytes,
        dest_dir,
        platform,
        MAX_EXTRACTED_BYTES,
        MAX_ARCHIVE_ENTRIES,
    )
}

fn extract_zip_with_limits(
    archive_bytes: &[u8],
    dest_dir: &Path,
    platform: PlaybackPlatform,
    max_bytes: u64,
    max_entries: usize,
) -> Result<usize> {
    fs::create_dir_all(dest_dir)?;
    let mut zip =
        zip::ZipArchive::new(Cursor::new(archive_bytes)).context("opening zip archive")?;
    if zip.len() > max_entries {
        bail!(
            "zip archive contains {} entries, exceeding safety limit of {max_entries}",
            zip.len()
        );
    }
    let mut file_count = 0usize;
    let mut remaining_bytes = max_bytes;

    for idx in 0..zip.len() {
        let mut entry = zip
            .by_index(idx)
            .with_context(|| format!("reading zip entry #{idx}"))?;
        let raw_name = entry
            .name()
            .with_context(|| format!("reading zip entry #{idx} name"))?
            .into_owned();

        // Reject Unix symlink entries encoded in zip external file attributes (`S_IFLNK = 0o120000`).
        if entry.is_symlink()
            || entry
                .unix_mode()
                .is_some_and(|mode| (mode & 0o170000) == 0o120000)
        {
            bail!("zip entry '{raw_name}': symlinks are forbidden in playback zip archives");
        }

        let Some(rel) = sanitize_archive_entry_path(&raw_name, platform)? else {
            continue;
        };

        ensure_no_symlink_ancestors(dest_dir, &rel)?;
        let out_path = dest_dir.join(&rel);

        if entry.is_dir() || raw_name.ends_with('/') {
            fs::create_dir_all(&out_path)?;
            continue;
        }

        if let Some(parent) = out_path.parent() {
            fs::create_dir_all(parent)?;
        }
        let mut out =
            File::create(&out_path).with_context(|| format!("creating {}", out_path.display()))?;
        copy_limited(&mut entry, &mut out, &mut remaining_bytes, max_bytes)
            .with_context(|| format!("extracting {}", out_path.display()))?;
        #[cfg(unix)]
        if let Some(mode) = entry.unix_mode() {
            use std::os::unix::fs::PermissionsExt;
            let clean_mode = mode & 0o777;
            if clean_mode != 0 {
                fs::set_permissions(&out_path, fs::Permissions::from_mode(clean_mode))?;
            }
        }
        file_count += 1;
    }

    Ok(file_count)
}

/// Extracts a verified archive into `dest_dir` according to `platform.archive_ext()`.
pub fn extract_archive_safe(
    archive_bytes: &[u8],
    dest_dir: &Path,
    platform: PlaybackPlatform,
) -> Result<usize> {
    match platform.archive_ext() {
        "tar.gz" => extract_tar_gz_safe(archive_bytes, dest_dir, platform),
        "zip" => extract_zip_safe(archive_bytes, dest_dir, platform),
        other => bail!("unsupported archive extension '{other}'"),
    }
}

/// Decides whether an on-demand download is permitted given explicit consent, terminal
/// availability, and an interactive prompt closure.
fn decide_download(
    platform: PlaybackPlatform,
    version: &str,
    url: &str,
    dest: &Path,
    accepted: bool,
    interactive: bool,
    ask: impl FnOnce(&str) -> io::Result<String>,
) -> Result<()> {
    if accepted {
        return Ok(());
    }
    let instead = format!(
        "pass --playback-engine <dir>, set {PLAYBACK_ENGINES_ENV}, or set \
         {ACCEPT_PLAYBACK_DOWNLOAD_ENV}=1 to download it automatically"
    );
    if !interactive {
        bail!(
            "Unbound {version} playback engine for {platform} is not installed, and downloading \
             {url} needs your consent, which cannot be asked without a terminal: {instead}"
        );
    }
    let question = format!(
        "Unbound {version} playback engine for {platform} is not installed. Download {url} \
         into {}?",
        dest.display()
    );
    let answer = ask(&question).context("reading download confirmation")?;
    if matches!(answer.trim().to_ascii_lowercase().as_str(), "y" | "yes") {
        Ok(())
    } else {
        bail!("declined downloading playback engine for {platform}: {instead}")
    }
}

fn prompt_stderr_stdin(question: &str) -> io::Result<String> {
    let mut stderr = io::stderr();
    write!(stderr, "{question} [y/N] ")?;
    stderr.flush()?;
    let mut answer = String::new();
    io::stdin().read_line(&mut answer)?;
    Ok(answer)
}

/// Injectable environment/runtime hooks so resolution can be exhaustively unit-tested without
/// mutating global process state or contacting the network.
pub struct TemplateResolveEnv<'a> {
    pub env_override_dir: Option<PathBuf>,
    pub current_exe: Option<PathBuf>,
    pub host_platform: Option<PlaybackPlatform>,
    pub dev_target_dirs: Vec<PathBuf>,
    pub host_dotnet_root: Option<PathBuf>,
    pub cache_root: PathBuf,
    pub offline: bool,
    pub accept_download: bool,
    pub interactive: bool,
    pub prompt: &'a mut dyn FnMut(&str) -> io::Result<String>,
    /// Downloads `(url, max_bytes)` -> raw bytes.
    pub fetch_bytes: &'a mut dyn FnMut(&str, u64) -> Result<Vec<u8>>,
}

/// Resolves a PlaybackEngine template using the live process environment, cache root, and HTTP.
pub fn resolve_playback_engine(options: &TemplateResolveOptions) -> Result<PlaybackEngineTemplate> {
    let env_override_dir = std::env::var_os(PLAYBACK_ENGINES_ENV)
        .filter(|v| !v.is_empty())
        .map(PathBuf::from);
    let current_exe = std::env::current_exe()
        .ok()
        .map(|p| unbound_project::canonical(&p).unwrap_or(p));
    let mut dev_target_dirs = Vec::new();
    if let Some(target) = std::env::var_os("CARGO_TARGET_DIR").filter(|v| !v.is_empty()) {
        dev_target_dirs.push(PathBuf::from(target));
    }
    if let Some(exe) = &current_exe
        && let Some(profile_dir) = exe.parent()
        && let Some(target_dir) = profile_dir.parent()
        && (target_dir.join("managed-player").is_dir() || target_dir.join("managed").is_dir())
    {
        dev_target_dirs.push(target_dir.to_path_buf());
    }
    let host_dotnet_root = unbound_host::dotnet_root().ok();
    let offline = std::env::var_os(OFFLINE_ENV).is_some();
    let accept_download =
        std::env::var_os(ACCEPT_PLAYBACK_DOWNLOAD_ENV).is_some_and(|v| !v.is_empty() && v != "0");
    let interactive = io::stdin().is_terminal() && io::stderr().is_terminal();

    let mut prompt = prompt_stderr_stdin;
    let mut fetch_bytes = |url: &str, limit: u64| -> Result<Vec<u8>> {
        unbound_project::net::get(url, |mut response| {
            let mut buf = Vec::new();
            let reader = response.body_mut().as_reader();
            let mut limited = reader.take(limit.saturating_add(1));
            limited.read_to_end(&mut buf)?;
            if buf.len() as u64 > limit {
                bail!("{url}: response exceeded limit of {limit} bytes");
            }
            Ok(buf)
        })
        .with_context(|| format!("downloading {url}"))
    };

    let mut env = TemplateResolveEnv {
        env_override_dir,
        current_exe,
        host_platform: PlaybackPlatform::current_host(),
        dev_target_dirs,
        host_dotnet_root,
        cache_root: unbound_project::cache_root(),
        offline,
        accept_download,
        interactive,
        prompt: &mut prompt,
        fetch_bytes: &mut fetch_bytes,
    };

    resolve_playback_engine_with(options, &mut env)
}

/// Resolves a PlaybackEngine template using caller-provided hooks (`env`).
pub fn resolve_playback_engine_with(
    options: &TemplateResolveOptions,
    env: &mut TemplateResolveEnv<'_>,
) -> Result<PlaybackEngineTemplate> {
    let platform = options.platform;
    let version = options.version.as_str();

    // 1. Explicit override: `--playback-engine <dir>` takes precedence over `UNBOUND_PLAYBACK_ENGINES`.
    if let Some(override_dir) = options
        .override_dir
        .as_deref()
        .or(env.env_override_dir.as_deref())
    {
        let platform_sub = override_dir.join(platform.as_str());
        let candidate = if platform_sub.is_dir() {
            platform_sub
        } else {
            override_dir.to_path_buf()
        };
        return validate_template_dir(&candidate, platform, None, TemplateSource::ExplicitOverride)
            .with_context(|| {
                format!(
                    "explicit playback engine override '{}' is not a valid {} template",
                    override_dir.display(),
                    platform
                )
            });
    }

    // 2a. Adjacent installed templates next to `current_exe()`.
    if let Some(exe) = &env.current_exe
        && let Some(exe_dir) = exe.parent()
    {
        let adjacent_candidates = [
            exe_dir.join("playback-engines").join(platform.as_str()),
            exe_dir.join("../playback-engines").join(platform.as_str()),
            exe_dir
                .join("../Resources/playback-engines")
                .join(platform.as_str()),
        ];
        for candidate in &adjacent_candidates {
            if candidate.is_dir() {
                match validate_template_dir(
                    candidate,
                    platform,
                    Some(version),
                    TemplateSource::InstalledAdjacent,
                ) {
                    Ok(template) => return Ok(template),
                    Err(e) => {
                        tracing::debug!(
                            "skipping adjacent playback engine candidate {}: {e:#}",
                            candidate.display()
                        );
                    }
                }
            }
        }
    }

    // 2b. Local Cargo dev build target directory (only when target matches host OS/arch).
    if env.host_platform == Some(platform)
        && let Some(dev_template) = probe_dev_target_dirs(
            platform,
            version,
            &env.dev_target_dirs,
            env.current_exe.as_deref(),
            env.host_dotnet_root.as_deref(),
        )
    {
        return Ok(dev_template);
    }

    // 3. Global cache: `<cache>/unbound/playback-engines/v1/<version>/<platform>/`.
    let cached_root = cache_template_dir(&env.cache_root, version, platform);
    if cached_root.join(".complete").is_file() {
        return validate_template_dir(
            &cached_root,
            platform,
            Some(version),
            TemplateSource::GlobalCache,
        )
        .with_context(|| {
            format!(
                "cached playback engine at {} is corrupt; delete it to re-download",
                cached_root.display()
            )
        });
    }

    // 4. On-demand download from GitHub Releases.
    let archive_url = platform.release_archive_url(&options.release_base_url, version);
    let sha256_url = platform.release_sha256_url(&options.release_base_url, version);

    if env.offline {
        bail!(
            "Unbound {version} playback engine for {platform} is not cached ({} is missing) and \
             {OFFLINE_ENV} forbids downloading {archive_url}; unset {OFFLINE_ENV} to download it \
             once, or pass --playback-engine <dir> / {PLAYBACK_ENGINES_ENV}",
            cached_root.display()
        );
    }

    // Ask consent BEFORE locking or contacting the network.
    decide_download(
        platform,
        version,
        &archive_url,
        &cached_root,
        env.accept_download,
        env.interactive,
        |q| (env.prompt)(q),
    )?;

    let parent = cached_root
        .parent()
        .context("playback engine cache path has no parent")?;
    fs::create_dir_all(parent)?;

    let lock_path = parent.join(format!(".lock-{}", platform.as_str()));
    let lock = File::options()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(&lock_path)
        .with_context(|| format!("opening lock {}", lock_path.display()))?;
    lock.lock()
        .with_context(|| format!("locking {}", lock_path.display()))?;

    // Re-check after acquiring lock in case a concurrent build just published it.
    if cached_root.join(".complete").is_file() {
        return validate_template_dir(
            &cached_root,
            platform,
            Some(version),
            TemplateSource::GlobalCache,
        );
    }

    let sha_bytes = (env.fetch_bytes)(&sha256_url, MAX_SHA256_FILE_BYTES)
        .with_context(|| format!("fetching SHA-256 checksum from {sha256_url}"))?;
    let sha_text =
        String::from_utf8(sha_bytes).with_context(|| format!("{sha256_url} is not valid UTF-8"))?;
    let expected_sha = parse_sha256_sidecar(&sha_text, &platform.archive_filename())
        .with_context(|| format!("parsing {sha256_url}"))?;

    tracing::info!(
        "downloading Unbound {version} playback engine for {platform} from {archive_url}"
    );
    let archive_bytes = (env.fetch_bytes)(&archive_url, MAX_ARCHIVE_BYTES)
        .with_context(|| format!("fetching playback engine archive from {archive_url}"))?;
    verify_sha256(&archive_bytes, &expected_sha, &archive_url)?;

    static UNPACK_SEQ: AtomicU64 = AtomicU64::new(0);
    let temp = parent.join(format!(
        ".unpacking-{}-{}-{}",
        platform.as_str(),
        std::process::id(),
        UNPACK_SEQ.fetch_add(1, Ordering::Relaxed)
    ));
    if temp.exists() {
        fs::remove_dir_all(&temp)?;
    }

    let unpack_result = (|| -> Result<PlaybackEngineTemplate> {
        extract_archive_safe(&archive_bytes, &temp, platform)
            .with_context(|| format!("extracting {archive_url}"))?;
        let template =
            validate_template_dir(&temp, platform, Some(version), TemplateSource::Downloaded)
                .with_context(|| format!("validating extracted archive from {archive_url}"))?;
        fs::write(temp.join(".complete"), b"")?;
        Ok(template)
    })();

    if let Err(e) = unpack_result {
        let _ = fs::remove_dir_all(&temp);
        return Err(e);
    }

    if cached_root.exists() {
        // Incomplete leftover from an interrupted previous run.
        fs::remove_dir_all(&cached_root)?;
    }
    if let Err(e) = fs::rename(&temp, &cached_root) {
        let _ = fs::remove_dir_all(&temp);
        return Err(e)
            .with_context(|| format!("publishing playback engine to {}", cached_root.display()));
    }

    validate_template_dir(
        &cached_root,
        platform,
        Some(version),
        TemplateSource::Downloaded,
    )
}

fn probe_dev_target_dirs(
    platform: PlaybackPlatform,
    version: &str,
    dev_target_dirs: &[PathBuf],
    current_exe: Option<&Path>,
    host_dotnet_root: Option<&Path>,
) -> Option<PlaybackEngineTemplate> {
    let bin_name = platform.player_binary_name();

    for target_dir in dev_target_dirs {
        let managed_candidates = [
            target_dir.join("managed-player"),
            target_dir.join("managed"),
        ];
        let Some(managed) = managed_candidates
            .into_iter()
            .find(|d| has_valid_template_managed_dir(d))
        else {
            continue;
        };
        for profile in ["release", "debug"] {
            let bin = target_dir.join(profile).join(bin_name);
            if bin.is_file() {
                return Some(PlaybackEngineTemplate {
                    platform,
                    version: version.to_string(),
                    root: target_dir.clone(),
                    player_binary: bin,
                    managed_dir: managed,
                    dotnet_dir: host_dotnet_root.map(Path::to_path_buf),
                    source: TemplateSource::DevTargetDir,
                });
            }
        }
    }

    if let Some(exe) = current_exe
        && let Some(exe_dir) = exe.parent()
    {
        let bin = exe_dir.join(bin_name);
        if bin.is_file() {
            let managed_candidates = [
                exe_dir.join("managed-player"),
                exe_dir.join("../managed-player"),
                exe_dir.join("managed"),
                exe_dir.join("../managed"),
            ];
            if let Some(managed) = managed_candidates
                .into_iter()
                .find(|d| has_valid_template_managed_dir(d))
            {
                return Some(PlaybackEngineTemplate {
                    platform,
                    version: version.to_string(),
                    root: exe_dir.to_path_buf(),
                    player_binary: bin,
                    managed_dir: managed,
                    dotnet_dir: host_dotnet_root.map(Path::to_path_buf),
                    source: TemplateSource::DevTargetDir,
                });
            }
        }
    }

    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;
    use std::sync::atomic::AtomicUsize;

    fn test_temp_dir(label: &str) -> PathBuf {
        static SEQ: AtomicUsize = AtomicUsize::new(0);
        let dir = std::env::temp_dir().join(format!(
            "unbound-ds02-tpl-{label}-{}-{}",
            std::process::id(),
            SEQ.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn write_valid_template(dir: &Path, platform: PlaybackPlatform, version: &str) {
        fs::create_dir_all(dir.join("bin")).unwrap();
        fs::create_dir_all(dir.join("managed")).unwrap();
        fs::create_dir_all(dir.join("dotnet/host/fxr/10.0.12")).unwrap();
        fs::create_dir_all(dir.join("dotnet/shared/Microsoft.NETCore.App/10.0.12")).unwrap();
        fs::write(
            dir.join("bin").join(platform.player_binary_name()),
            b"PLAYER",
        )
        .unwrap();
        for f in REQUIRED_TEMPLATE_MANAGED_FILES {
            fs::write(dir.join("managed").join(f), b"DLL").unwrap();
        }
        fs::write(
            dir.join("dotnet/host/fxr/10.0.12")
                .join(platform.hostfxr_filename()),
            b"FXR",
        )
        .unwrap();
        fs::write(dir.join("VERSION"), format!("{version}\n")).unwrap();
        let manifest = PlaybackEngineManifest {
            platform: platform.as_str().to_string(),
            version: version.to_string(),
            format: PLAYBACK_ENGINE_FORMAT.to_string(),
            dotnet_rid: Some(platform.dotnet_rid().to_string()),
            dotnet_runtime_version: Some("10.0.12".to_string()),
        };
        fs::write(
            dir.join("manifest.json"),
            serde_json::to_string_pretty(&manifest).unwrap(),
        )
        .unwrap();
    }

    fn build_tar_gz_template(
        platform: PlaybackPlatform,
        version: &str,
        top_prefix: Option<&str>,
    ) -> Vec<u8> {
        let mut builder = tar::Builder::new(flate2::write::GzEncoder::new(
            Vec::new(),
            flate2::Compression::fast(),
        ));
        let manifest = serde_json::to_vec(&PlaybackEngineManifest {
            platform: platform.as_str().to_string(),
            version: version.to_string(),
            format: PLAYBACK_ENGINE_FORMAT.to_string(),
            dotnet_rid: Some(platform.dotnet_rid().to_string()),
            dotnet_runtime_version: Some("10.0.12".to_string()),
        })
        .unwrap();
        let entries: Vec<(String, Vec<u8>, u32)> = vec![
            (
                format!("bin/{}", platform.player_binary_name()),
                b"ELF_PLAYER".to_vec(),
                0o755,
            ),
            ("managed/Unbound.Host.dll".into(), b"HOST".to_vec(), 0o644),
            (
                "managed/Unbound.Host.runtimeconfig.json".into(),
                b"{}".to_vec(),
                0o644,
            ),
            (
                "managed/UnityEngine.CoreModule.dll".into(),
                b"CORE".to_vec(),
                0o644,
            ),
            (
                format!("dotnet/host/fxr/10.0.12/{}", platform.hostfxr_filename()),
                b"FXR".to_vec(),
                0o755,
            ),
            (
                "dotnet/shared/Microsoft.NETCore.App/10.0.12/System.Private.CoreLib.dll".into(),
                b"BCL".to_vec(),
                0o644,
            ),
            ("VERSION".into(), format!("{version}\n").into_bytes(), 0o644),
            ("manifest.json".into(), manifest, 0o644),
        ];
        for (rel, data, mode) in entries {
            let path = match top_prefix {
                Some(prefix) => format!("{prefix}/{rel}"),
                None => rel,
            };
            let mut header = tar::Header::new_gnu();
            header.set_size(data.len() as u64);
            header.set_mode(mode);
            header.set_cksum();
            builder
                .append_data(&mut header, path, data.as_slice())
                .unwrap();
        }
        builder.into_inner().unwrap().finish().unwrap()
    }

    fn build_zip_template(
        platform: PlaybackPlatform,
        version: &str,
        top_prefix: Option<&str>,
    ) -> Vec<u8> {
        let mut cursor = Cursor::new(Vec::new());
        {
            let mut writer = zip::ZipWriter::new(&mut cursor);
            let options = zip::write::SimpleFileOptions::default()
                .compression_method(zip::CompressionMethod::Deflated);
            let manifest = serde_json::to_vec(&PlaybackEngineManifest {
                platform: platform.as_str().to_string(),
                version: version.to_string(),
                format: PLAYBACK_ENGINE_FORMAT.to_string(),
                dotnet_rid: Some(platform.dotnet_rid().to_string()),
                dotnet_runtime_version: Some("10.0.12".to_string()),
            })
            .unwrap();
            let entries: Vec<(String, Vec<u8>)> = vec![
                (
                    format!("bin/{}", platform.player_binary_name()),
                    b"MZ_PLAYER".to_vec(),
                ),
                ("managed/Unbound.Host.dll".into(), b"HOST".to_vec()),
                (
                    "managed/Unbound.Host.runtimeconfig.json".into(),
                    b"{}".to_vec(),
                ),
                (
                    "managed/UnityEngine.CoreModule.dll".into(),
                    b"CORE".to_vec(),
                ),
                (
                    format!("dotnet/host/fxr/10.0.12/{}", platform.hostfxr_filename()),
                    b"FXR".to_vec(),
                ),
                (
                    "dotnet/shared/Microsoft.NETCore.App/10.0.12/System.Private.CoreLib.dll".into(),
                    b"BCL".to_vec(),
                ),
                ("VERSION".into(), format!("{version}\n").into_bytes()),
                ("manifest.json".into(), manifest),
            ];
            for (rel, data) in entries {
                let path = match top_prefix {
                    Some(prefix) => format!("{prefix}/{rel}"),
                    None => rel,
                };
                writer.start_file(path, options).unwrap();
                writer.write_all(&data).unwrap();
            }
            writer.finish().unwrap();
        }
        cursor.into_inner()
    }

    #[test]
    fn platform_parsing_and_metadata() {
        assert_eq!(
            PlaybackPlatform::parse("linux-x86_64").unwrap(),
            PlaybackPlatform::LinuxX86_64
        );
        assert_eq!(
            PlaybackPlatform::parse("windows-x86_64").unwrap(),
            PlaybackPlatform::WindowsX86_64
        );
        assert_eq!(
            PlaybackPlatform::parse("macos-arm64").unwrap(),
            PlaybackPlatform::MacosArm64
        );
        assert_eq!(
            PlaybackPlatform::from_desktop_target(DesktopTarget::Windows),
            PlaybackPlatform::WindowsX86_64
        );
        assert_eq!(
            PlaybackPlatform::WindowsX86_64.archive_filename(),
            "unbound-player-windows-x86_64.zip"
        );
        assert_eq!(
            PlaybackPlatform::MacosArm64.archive_filename(),
            "unbound-player-macos-arm64.tar.gz"
        );
        assert_eq!(
            PlaybackPlatform::LinuxX86_64.release_archive_url(DEFAULT_RELEASE_BASE_URL, "6.0.5"),
            "https://github.com/ShayperCool/unbound/releases/download/v6.0.5/unbound-player-linux-x86_64.tar.gz"
        );
        assert!(PlaybackPlatform::parse("solaris-sparc").is_err());
    }

    #[test]
    fn manifest_and_layout_validation_rejects_bad_templates() {
        let root = test_temp_dir("validate");
        write_valid_template(&root, PlaybackPlatform::LinuxX86_64, "6.0.5");

        let ok = validate_template_dir(
            &root,
            PlaybackPlatform::LinuxX86_64,
            Some("6.0.5"),
            TemplateSource::GlobalCache,
        )
        .unwrap();
        assert_eq!(ok.version, "6.0.5");
        assert_eq!(ok.platform, PlaybackPlatform::LinuxX86_64);

        // Wrong platform fails loudly.
        assert!(
            validate_template_dir(
                &root,
                PlaybackPlatform::WindowsX86_64,
                Some("6.0.5"),
                TemplateSource::GlobalCache,
            )
            .is_err()
        );

        // Wrong version fails loudly.
        assert!(
            validate_template_dir(
                &root,
                PlaybackPlatform::LinuxX86_64,
                Some("6.0.6"),
                TemplateSource::GlobalCache,
            )
            .is_err()
        );

        // Bad format string fails loudly.
        let bad_fmt = root.join("bad-fmt");
        write_valid_template(&bad_fmt, PlaybackPlatform::LinuxX86_64, "6.0.5");
        fs::write(
            bad_fmt.join("manifest.json"),
            r#"{"platform":"linux-x86_64","version":"6.0.5","format":"unbound-playback-engine-v99"}"#,
        )
        .unwrap();
        let err = validate_template_dir(
            &bad_fmt,
            PlaybackPlatform::LinuxX86_64,
            Some("6.0.5"),
            TemplateSource::GlobalCache,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("unsupported PlaybackEngine format"));

        // Mismatched VERSION file fails loudly.
        let bad_ver = root.join("bad-ver");
        write_valid_template(&bad_ver, PlaybackPlatform::LinuxX86_64, "6.0.5");
        fs::write(bad_ver.join("VERSION"), "6.0.4\n").unwrap();
        assert!(
            validate_template_dir(
                &bad_ver,
                PlaybackPlatform::LinuxX86_64,
                Some("6.0.5"),
                TemplateSource::GlobalCache,
            )
            .is_err()
        );

        // Missing hostfxr for target OS fails loudly (e.g. Linux .so inside Windows template).
        let wrong_fxr = root.join("wrong-fxr");
        write_valid_template(&wrong_fxr, PlaybackPlatform::WindowsX86_64, "6.0.5");
        fs::remove_file(wrong_fxr.join("dotnet/host/fxr/10.0.12/hostfxr.dll")).unwrap();
        fs::write(
            wrong_fxr.join("dotnet/host/fxr/10.0.12/libhostfxr.so"),
            b"WRONG",
        )
        .unwrap();
        let err = validate_template_dir(
            &wrong_fxr,
            PlaybackPlatform::WindowsX86_64,
            Some("6.0.5"),
            TemplateSource::GlobalCache,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("hostfxr.dll"));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn resolution_order_follows_override_adjacent_dev_cache_download() {
        let root = test_temp_dir("order");
        let version = "6.0.5";
        let platform = PlaybackPlatform::LinuxX86_64;

        // Prepare all 4 locations simultaneously.
        let override_multi = root.join("override");
        write_valid_template(&override_multi.join("linux-x86_64"), platform, version);

        let install_bin = root.join("install/bin/unbound");
        fs::create_dir_all(install_bin.parent().unwrap()).unwrap();
        fs::write(&install_bin, b"EXE").unwrap();
        write_valid_template(
            &root.join("install/playback-engines/linux-x86_64"),
            platform,
            version,
        );

        let dev_target = root.join("target");
        fs::create_dir_all(dev_target.join("release")).unwrap();
        fs::create_dir_all(dev_target.join("managed")).unwrap();
        fs::write(dev_target.join("release/unbound-player"), b"DEV").unwrap();
        for f in REQUIRED_TEMPLATE_MANAGED_FILES {
            fs::write(dev_target.join("managed").join(f), b"DLL").unwrap();
        }

        let cache_root = root.join("cache");
        let cached_dir = cache_template_dir(&cache_root, version, platform);
        write_valid_template(&cached_dir, platform, version);
        fs::write(cached_dir.join(".complete"), b"").unwrap();

        let mut no_prompt = |_: &str| -> io::Result<String> { panic!("unexpected prompt") };
        let mut no_fetch = |_: &str, _: u64| -> Result<Vec<u8>> { panic!("unexpected network") };

        // 1. Explicit CLI override wins over everything.
        let mut opts = TemplateResolveOptions::for_platform(platform);
        opts.version = version.to_string();
        opts.override_dir = Some(override_multi.clone());
        let mut env = TemplateResolveEnv {
            env_override_dir: None,
            current_exe: Some(install_bin.clone()),
            host_platform: Some(platform),
            dev_target_dirs: vec![dev_target.clone()],
            host_dotnet_root: None,
            cache_root: cache_root.clone(),
            offline: true,
            accept_download: false,
            interactive: false,
            prompt: &mut no_prompt,
            fetch_bytes: &mut no_fetch,
        };
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::ExplicitOverride);
        assert_eq!(resolved.root, override_multi.join("linux-x86_64"));

        // 1b. Direct template directory override (without <platform> subdir) also works.
        opts.override_dir = Some(override_multi.join("linux-x86_64"));
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::ExplicitOverride);

        // 1c. Invalid explicit override fails loudly instead of falling through.
        opts.override_dir = Some(root.join("nonexistent-override"));
        assert!(resolve_playback_engine_with(&opts, &mut env).is_err());

        // 1d. CLI `--playback-engine` takes precedence over `UNBOUND_PLAYBACK_ENGINES` env,
        // and `UNBOUND_PLAYBACK_ENGINES` takes precedence over adjacent/dev/cache when CLI is unset.
        let env_override_dir = root.join("env-override");
        write_valid_template(&env_override_dir.join("linux-x86_64"), platform, version);
        env.env_override_dir = Some(env_override_dir.clone());
        opts.override_dir = Some(override_multi.clone());
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::ExplicitOverride);
        assert_eq!(resolved.root, override_multi.join("linux-x86_64"));

        opts.override_dir = None;
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::ExplicitOverride);
        assert_eq!(resolved.root, env_override_dir.join("linux-x86_64"));
        env.env_override_dir = None;

        // 2a. Without override, adjacent installed template wins over dev target and cache.
        opts.override_dir = None;
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::InstalledAdjacent);

        // 2b. Without adjacent template, dev target dir wins when target == host.
        fs::remove_dir_all(root.join("install/playback-engines")).unwrap();
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::DevTargetDir);

        // Control: dev target dir is NOT used when cross-targeting (host != target).
        env.host_platform = Some(PlaybackPlatform::MacosArm64);
        let resolved = resolve_playback_engine_with(&opts, &mut env).unwrap();
        assert_eq!(resolved.source, TemplateSource::GlobalCache);
        assert_eq!(resolved.root, cached_dir);

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn offline_and_consent_and_sha256_download_flows() {
        let root = test_temp_dir("download");
        let version = "6.0.5";
        let platform = PlaybackPlatform::WindowsX86_64;
        let archive = build_zip_template(platform, version, Some("unbound-player-windows-x86_64"));
        let digest = format!("{:x}", Sha256::digest(&archive));
        let sidecar = format!("{digest}  {}\n", platform.archive_filename());

        let mut opts = TemplateResolveOptions::for_platform(platform);
        opts.version = version.to_string();
        let archive_url = platform.release_archive_url(&opts.release_base_url, version);
        let sha_url = platform.release_sha256_url(&opts.release_base_url, version);

        let mut responses: HashMap<String, Vec<u8>> = HashMap::new();
        responses.insert(sha_url.clone(), sidecar.into_bytes());
        responses.insert(archive_url.clone(), archive.clone());

        let cache_root = root.join("cache");

        // Offline must refuse before prompting or fetching.
        {
            let mut prompt = |_: &str| -> io::Result<String> { panic!("must not prompt offline") };
            let mut fetch =
                |_: &str, _: u64| -> Result<Vec<u8>> { panic!("must not fetch offline") };
            let mut env = TemplateResolveEnv {
                env_override_dir: None,
                current_exe: None,
                host_platform: Some(PlaybackPlatform::LinuxX86_64),
                dev_target_dirs: vec![],
                host_dotnet_root: None,
                cache_root: cache_root.clone(),
                offline: true,
                accept_download: true,
                interactive: false,
                prompt: &mut prompt,
                fetch_bytes: &mut fetch,
            };
            let err = resolve_playback_engine_with(&opts, &mut env).unwrap_err();
            assert!(format!("{err:#}").contains(OFFLINE_ENV));
        }

        // Non-interactive without ACCEPT_PLAYBACK_DOWNLOAD_ENV must refuse before fetching.
        {
            let mut prompt = |_: &str| -> io::Result<String> { panic!("must not prompt") };
            let mut fetch = |_: &str, _: u64| -> Result<Vec<u8>> { panic!("must not fetch") };
            let mut env = TemplateResolveEnv {
                env_override_dir: None,
                current_exe: None,
                host_platform: Some(PlaybackPlatform::LinuxX86_64),
                dev_target_dirs: vec![],
                host_dotnet_root: None,
                cache_root: cache_root.clone(),
                offline: false,
                accept_download: false,
                interactive: false,
                prompt: &mut prompt,
                fetch_bytes: &mut fetch,
            };
            let err = resolve_playback_engine_with(&opts, &mut env).unwrap_err();
            assert!(format!("{err:#}").contains(ACCEPT_PLAYBACK_DOWNLOAD_ENV));
        }

        // Interactive decline must refuse before fetching.
        {
            let mut prompt = |_: &str| -> io::Result<String> { Ok("n\n".to_string()) };
            let mut fetch = |_: &str, _: u64| -> Result<Vec<u8>> { panic!("must not fetch") };
            let mut env = TemplateResolveEnv {
                env_override_dir: None,
                current_exe: None,
                host_platform: Some(PlaybackPlatform::LinuxX86_64),
                dev_target_dirs: vec![],
                host_dotnet_root: None,
                cache_root: cache_root.clone(),
                offline: false,
                accept_download: false,
                interactive: true,
                prompt: &mut prompt,
                fetch_bytes: &mut fetch,
            };
            let err = resolve_playback_engine_with(&opts, &mut env).unwrap_err();
            assert!(format!("{err:#}").contains("declined"));
        }

        // SHA-256 mismatch must fail cleanly without leaving `.complete` in cache.
        {
            let mut bad_responses = responses.clone();
            bad_responses.insert(
                sha_url.clone(),
                format!("{}  {}\n", "0".repeat(64), platform.archive_filename()).into_bytes(),
            );
            let mut prompt = |_: &str| -> io::Result<String> { Ok("y\n".to_string()) };
            let mut fetch = |url: &str, _: u64| -> Result<Vec<u8>> {
                bad_responses
                    .get(url)
                    .cloned()
                    .ok_or_else(|| anyhow!("404 {url}"))
            };
            let mut env = TemplateResolveEnv {
                env_override_dir: None,
                current_exe: None,
                host_platform: Some(PlaybackPlatform::LinuxX86_64),
                dev_target_dirs: vec![],
                host_dotnet_root: None,
                cache_root: cache_root.clone(),
                offline: false,
                accept_download: false,
                interactive: true,
                prompt: &mut prompt,
                fetch_bytes: &mut fetch,
            };
            let err = resolve_playback_engine_with(&opts, &mut env).unwrap_err();
            assert!(format!("{err:#}").contains("SHA-256 mismatch"));
            assert!(
                !cache_template_dir(&cache_root, version, platform)
                    .join(".complete")
                    .exists()
            );
        }

        // Valid download with SHA-256 verification succeeds and populates global cache.
        {
            let mut prompt = |_: &str| -> io::Result<String> { Ok("yes\n".to_string()) };
            let mut fetch = |url: &str, _: u64| -> Result<Vec<u8>> {
                responses
                    .get(url)
                    .cloned()
                    .ok_or_else(|| anyhow!("404 {url}"))
            };
            let mut env = TemplateResolveEnv {
                env_override_dir: None,
                current_exe: None,
                host_platform: Some(PlaybackPlatform::LinuxX86_64),
                dev_target_dirs: vec![],
                host_dotnet_root: None,
                cache_root: cache_root.clone(),
                offline: false,
                accept_download: false,
                interactive: true,
                prompt: &mut prompt,
                fetch_bytes: &mut fetch,
            };
            let tpl = resolve_playback_engine_with(&opts, &mut env).unwrap();
            assert_eq!(tpl.source, TemplateSource::Downloaded);
            assert!(tpl.player_binary.is_file());
            assert!(tpl.root.join(".complete").is_file());
        }

        // Subsequent resolution hits GlobalCache with offline=true and zero network.
        {
            let mut prompt = |_: &str| -> io::Result<String> { panic!("unexpected prompt") };
            let mut fetch = |_: &str, _: u64| -> Result<Vec<u8>> { panic!("unexpected fetch") };
            let mut env = TemplateResolveEnv {
                env_override_dir: None,
                current_exe: None,
                host_platform: Some(PlaybackPlatform::LinuxX86_64),
                dev_target_dirs: vec![],
                host_dotnet_root: None,
                cache_root: cache_root.clone(),
                offline: true,
                accept_download: false,
                interactive: false,
                prompt: &mut prompt,
                fetch_bytes: &mut fetch,
            };
            let tpl = resolve_playback_engine_with(&opts, &mut env).unwrap();
            assert_eq!(tpl.source, TemplateSource::GlobalCache);
        }

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn tar_gz_and_zip_extraction_block_path_traversal_and_symlink_escapes() {
        let root = test_temp_dir("security");

        // 1. Valid tar.gz extraction preserves executable permissions on Unix.
        let valid_tar = build_tar_gz_template(
            PlaybackPlatform::MacosArm64,
            "6.0.5",
            Some("unbound-player-macos-arm64"),
        );
        let ok_dir = root.join("ok-tar");
        extract_tar_gz_safe(&valid_tar, &ok_dir, PlaybackPlatform::MacosArm64).unwrap();
        validate_template_dir(
            &ok_dir,
            PlaybackPlatform::MacosArm64,
            Some("6.0.5"),
            TemplateSource::Downloaded,
        )
        .unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = fs::metadata(ok_dir.join("bin/unbound-player"))
                .unwrap()
                .permissions()
                .mode();
            assert_ne!(mode & 0o111, 0, "player binary must retain executable bit");
        }

        // 2. Zip with `../escape.txt` is rejected.
        let bad_zip_traversal = {
            let mut c = Cursor::new(Vec::new());
            {
                let mut w = zip::ZipWriter::new(&mut c);
                let opts = zip::write::SimpleFileOptions::default();
                w.start_file("../escape.txt", opts).unwrap();
                w.write_all(b"evil").unwrap();
                w.finish().unwrap();
            }
            c.into_inner()
        };
        let err = extract_zip_safe(
            &bad_zip_traversal,
            &root.join("z1"),
            PlaybackPlatform::WindowsX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("path traversal"));
        assert!(!root.join("escape.txt").exists());

        // 3. Zip with absolute path `/etc/passwd` is rejected.
        let bad_zip_abs = {
            let mut c = Cursor::new(Vec::new());
            {
                let mut w = zip::ZipWriter::new(&mut c);
                let opts = zip::write::SimpleFileOptions::default();
                w.start_file("/etc/passwd", opts).unwrap();
                w.write_all(b"evil").unwrap();
                w.finish().unwrap();
            }
            c.into_inner()
        };
        let err = extract_zip_safe(
            &bad_zip_abs,
            &root.join("z2"),
            PlaybackPlatform::WindowsX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("absolute path"));

        // 4. Zip with Unix symlink attribute is rejected.
        let bad_zip_symlink = {
            let mut c = Cursor::new(Vec::new());
            {
                let mut w = zip::ZipWriter::new(&mut c);
                let opts = zip::write::SimpleFileOptions::default();
                w.add_symlink("bin/link", "../../outside", opts).unwrap();
                w.finish().unwrap();
            }
            c.into_inner()
        };
        let err = extract_zip_safe(
            &bad_zip_symlink,
            &root.join("z3"),
            PlaybackPlatform::WindowsX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("symlinks are forbidden"));

        // 5. Tar with `..` traversal (crafted raw tar header since tar::Builder guards `..`).
        let bad_tar_traversal = craft_raw_tar_gz_entry("foo/../../escape.txt", b"evil", b'0', "");
        let err = extract_tar_gz_safe(
            &bad_tar_traversal,
            &root.join("t1"),
            PlaybackPlatform::LinuxX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("path traversal"));

        // 6. Tar with absolute path is rejected.
        let bad_tar_abs = craft_raw_tar_gz_entry("/tmp/pwn", b"evil", b'0', "");
        let err = extract_tar_gz_safe(
            &bad_tar_abs,
            &root.join("t2"),
            PlaybackPlatform::LinuxX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("absolute path"));

        // 7. Tar with escaping or chained symlinks is rejected.
        let bad_tar_sym = craft_raw_tar_gz_entry("bin/badlink", b"", b'2', "../../outside");
        let err = extract_tar_gz_safe(
            &bad_tar_sym,
            &root.join("t3"),
            PlaybackPlatform::LinuxX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("symlinks are forbidden"));

        // Chained-symlink root escape attempt (`a/up -> ..`, `escape -> a/up/..`).
        let bad_tar_chained_sym = {
            let mut raw = Vec::new();
            append_raw_tar_block(&mut raw, "a/up", b"", b'2', "..");
            append_raw_tar_block(&mut raw, "escape", b"", b'2', "a/up/..");
            raw.extend_from_slice(&[0u8; 1024]);
            let mut gz = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::fast());
            gz.write_all(&raw).unwrap();
            gz.finish().unwrap()
        };
        let err = extract_tar_gz_safe(
            &bad_tar_chained_sym,
            &root.join("t3b"),
            PlaybackPlatform::LinuxX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("symlinks are forbidden"));

        // 8. Tar with absolute symlink target is rejected.
        let bad_tar_abs_sym = craft_raw_tar_gz_entry("bin/abslink", b"", b'2', "/etc/passwd");
        let err = extract_tar_gz_safe(
            &bad_tar_abs_sym,
            &root.join("t4"),
            PlaybackPlatform::LinuxX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("symlinks are forbidden"));

        // 9. Tar with hard link (`typeflag = '1'`) is rejected.
        let bad_tar_hardlink = craft_raw_tar_gz_entry("bin/hlink", b"", b'1', "bin/unbound-player");
        let err = extract_tar_gz_safe(
            &bad_tar_hardlink,
            &root.join("t5"),
            PlaybackPlatform::LinuxX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("hard links are forbidden"));

        // 10. Windows drive prefix (`C:foo`) is rejected.
        let bad_tar_drive = craft_raw_tar_gz_entry("C:evil.exe", b"x", b'0', "");
        let err = extract_tar_gz_safe(
            &bad_tar_drive,
            &root.join("t6"),
            PlaybackPlatform::WindowsX86_64,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("drive prefix"));

        // 11. Decompression bomb byte budget and entry-count limits are enforced.
        let big_payload = vec![b'A'; 4096];
        let tar_bomb = craft_raw_tar_gz_entry("bin/big", &big_payload, b'0', "");
        let err = extract_tar_gz_with_limits(
            &tar_bomb,
            &root.join("t7"),
            PlaybackPlatform::LinuxX86_64,
            1024,
            100,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("exceeded safety limit"));

        let err = extract_tar_gz_with_limits(
            &valid_tar,
            &root.join("t8"),
            PlaybackPlatform::MacosArm64,
            MAX_EXTRACTED_BYTES,
            2,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("entry count exceeded"));

        let zip_bomb = {
            let mut c = Cursor::new(Vec::new());
            {
                let mut w = zip::ZipWriter::new(&mut c);
                let opts = zip::write::SimpleFileOptions::default();
                w.start_file("bin/big", opts).unwrap();
                w.write_all(&big_payload).unwrap();
                w.finish().unwrap();
            }
            c.into_inner()
        };
        let err = extract_zip_with_limits(
            &zip_bomb,
            &root.join("z4"),
            PlaybackPlatform::WindowsX86_64,
            1024,
            100,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("exceeded safety limit"));

        let err = extract_zip_with_limits(
            &zip_bomb,
            &root.join("z5"),
            PlaybackPlatform::WindowsX86_64,
            MAX_EXTRACTED_BYTES,
            0,
        )
        .unwrap_err();
        assert!(format!("{err:#}").contains("exceeding safety limit"));

        let _ = fs::remove_dir_all(&root);
    }

    fn append_raw_tar_block(
        out: &mut Vec<u8>,
        name: &str,
        data: &[u8],
        typeflag: u8,
        linkname: &str,
    ) {
        let mut hdr = [0u8; 512];
        hdr[..name.len()].copy_from_slice(name.as_bytes());
        hdr[100..108].copy_from_slice(b"0000644\0");
        hdr[108..116].copy_from_slice(b"0000000\0");
        hdr[116..124].copy_from_slice(b"0000000\0");
        let size_oct = format!("{:011o}\0", data.len());
        hdr[124..136].copy_from_slice(size_oct.as_bytes());
        hdr[136..148].copy_from_slice(b"00000000000\0");
        hdr[148..156].copy_from_slice(b"        ");
        hdr[156] = typeflag;
        hdr[157..157 + linkname.len()].copy_from_slice(linkname.as_bytes());
        hdr[257..263].copy_from_slice(b"ustar\0");
        hdr[263..265].copy_from_slice(b"00");
        let cksum: u32 = hdr.iter().map(|&b| u32::from(b)).sum();
        let cksum_oct = format!("{cksum:06o}\0 ");
        hdr[148..156].copy_from_slice(cksum_oct.as_bytes());
        out.extend_from_slice(&hdr);
        out.extend_from_slice(data);
        let rem = data.len() % 512;
        if rem != 0 {
            out.extend(std::iter::repeat_n(0u8, 512 - rem));
        }
    }

    fn craft_raw_tar_gz_entry(name: &str, data: &[u8], typeflag: u8, linkname: &str) -> Vec<u8> {
        let mut raw = Vec::new();
        append_raw_tar_block(&mut raw, name, data, typeflag, linkname);
        raw.extend_from_slice(&[0u8; 1024]);
        let mut gz = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::fast());
        gz.write_all(&raw).unwrap();
        gz.finish().unwrap()
    }

    #[test]
    fn validate_template_dir_accepts_slim_player_host_managed_layout() {
        let root = test_temp_dir("player-host-managed");
        fs::create_dir_all(root.join("bin")).unwrap();
        fs::create_dir_all(root.join("managed")).unwrap();
        fs::create_dir_all(root.join("dotnet/host/fxr/10.0.12")).unwrap();
        fs::create_dir_all(root.join("dotnet/shared/Microsoft.NETCore.App/10.0.12")).unwrap();
        fs::write(root.join("bin/unbound-player.exe"), b"PE").unwrap();
        for f in REQUIRED_PLAYER_HOST_MANAGED_FILES {
            fs::write(root.join("managed").join(f), b"DLL").unwrap();
        }
        fs::write(root.join("dotnet/host/fxr/10.0.12/hostfxr.dll"), b"FXR").unwrap();
        fs::write(root.join("VERSION"), "6.0.5\n").unwrap();
        let manifest = PlaybackEngineManifest {
            platform: "windows-x86_64".into(),
            version: "6.0.5".into(),
            format: PLAYBACK_ENGINE_FORMAT.into(),
            dotnet_rid: Some("win-x64".into()),
            dotnet_runtime_version: Some("10.0.12".into()),
        };
        fs::write(
            root.join("manifest.json"),
            serde_json::to_string_pretty(&manifest).unwrap(),
        )
        .unwrap();

        let tpl = validate_template_dir(
            &root,
            PlaybackPlatform::WindowsX86_64,
            Some("6.0.5"),
            TemplateSource::ExplicitOverride,
        )
        .unwrap();
        assert_eq!(tpl.platform, PlaybackPlatform::WindowsX86_64);
        assert_eq!(tpl.managed_dir, root.join("managed"));

        let _ = fs::remove_dir_all(&root);
    }
}
