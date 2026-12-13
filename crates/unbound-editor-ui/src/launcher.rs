//! Unbound Hub — Unity Hub–style Project Launcher when `unbound edit` starts without a project
//! (or when invoked from `File -> Open Project...` / `File -> New Project...`).

use crate::{
    theme::{Theme, ThemePreset, ThemeSpec},
    widgets::{self, IconKind},
};
use anyhow::{Context, Result};
use egui::{Color32, CornerRadius, Margin, RichText, Sense, Stroke, Ui, vec2};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use unbound_compat::UnityVersion;
use unbound_project::editor_archive::{DownloadPlan, DownloadProgress};
use winit::{
    application::ApplicationHandler,
    dpi::LogicalSize,
    event::WindowEvent,
    event_loop::{ActiveEventLoop, ControlFlow, EventLoop},
    window::{Window, WindowId},
};

/// Download page for the .NET 10 Runtime shown when preflight detects .NET 10 is missing.
pub const DOTNET_DOWNLOAD_URL: &str = "https://dotnet.microsoft.com/en-us/download/dotnet/10.0";

/// Outcome returned when the Unbound Hub window exits.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum LauncherOutcome {
    OpenProject {
        path: PathBuf,
        unity_override: Option<PathBuf>,
    },
}

/// Strips surrounding whitespace and matching quotes (such as from Windows Explorer "Copy as path")
/// and removes Windows verbatim prefixes (`\\?\C:\...` -> `C:\...`, `\\?\UNC\host\share` -> `\\host\share`).
pub fn sanitize_user_path(raw: &str) -> PathBuf {
    let trimmed = raw.trim();
    let unquoted = trimmed
        .strip_prefix('"')
        .and_then(|s| s.strip_suffix('"'))
        .or_else(|| {
            trimmed
                .strip_prefix('\'')
                .and_then(|s| s.strip_suffix('\''))
        })
        .unwrap_or(trimmed)
        .trim();
    strip_windows_verbatim(Path::new(unquoted))
}

/// Removes Windows verbatim UNC prefixes (`\\?\C:\...` -> `C:\...`,
/// `\\?\UNC\host\share` -> `\\host\share`) so stored and spawned paths work cleanly across
/// Rust, CoreCLR, Roslyn, and Unity APIs.
pub fn strip_windows_verbatim(path: &Path) -> PathBuf {
    let text = path.to_string_lossy();
    if let Some(unc) = text.strip_prefix(r"\\?\UNC\") {
        return PathBuf::from(format!(r"\\{unc}"));
    }
    if let Some(plain) = text.strip_prefix(r"\\?\")
        && plain.as_bytes().get(1) == Some(&b':')
    {
        return PathBuf::from(plain);
    }
    path.to_path_buf()
}

fn canonical_clean(path: &Path) -> PathBuf {
    unbound_project::canonical(path)
        .map(|p| strip_windows_verbatim(&p))
        .unwrap_or_else(|_| strip_windows_verbatim(path))
}

/// Built-in templates offered in the `New Project` screen.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ProjectTemplate {
    #[default]
    ThreeDBuiltIn,
    ThreeDUrp,
    TwoDBuiltIn,
    TwoDUrp,
    Empty,
}

impl ProjectTemplate {
    pub const ALL: [Self; 5] = [
        Self::ThreeDBuiltIn,
        Self::TwoDBuiltIn,
        Self::ThreeDUrp,
        Self::TwoDUrp,
        Self::Empty,
    ];

    pub const fn title(self) -> &'static str {
        match self {
            Self::ThreeDBuiltIn => "3D (Built-in)",
            Self::TwoDBuiltIn => "2D (Built-in)",
            Self::ThreeDUrp => "3D (URP)",
            Self::TwoDUrp => "2D (URP)",
            Self::Empty => "Empty",
        }
    }

    pub const fn description(self) -> &'static str {
        match self {
            Self::ThreeDBuiltIn => {
                "3D scene with perspective Main Camera and Directional Light on Built-in RP."
            }
            Self::TwoDBuiltIn => {
                "2D orthographic camera setup with Sprite workflow on Built-in RP."
            }
            Self::ThreeDUrp => {
                "3D Universal Render Pipeline project with URP packages and SampleScene."
            }
            Self::TwoDUrp => {
                "2D Universal Render Pipeline project with 2D Sprite and URP packages."
            }
            Self::Empty => {
                "Minimal Unity 6000.0 project with an empty SampleScene and default settings."
            }
        }
    }
}

/// A single entry in `projects.json`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ProjectEntry {
    pub name: String,
    pub path: PathBuf,
    pub unity_version: String,
    pub render_pipeline: String,
    pub last_opened_unix: u64,
    #[serde(default)]
    pub pinned: bool,
}

impl ProjectEntry {
    pub fn exists_on_disk(&self) -> bool {
        is_valid_unity_project(&self.path)
    }
}

/// Detected Unity Editor or cached Unbound reference installation.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct InstalledEditor {
    pub version: String,
    pub path: PathBuf,
    pub source: &'static str,
}

/// Persisted list of recent Unbound projects (`projects.json`).
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct ProjectsStore {
    #[serde(default)]
    pub projects: Vec<ProjectEntry>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub custom_unity_path: Option<PathBuf>,
}

impl ProjectsStore {
    /// Standard per-OS location for `projects.json`:
    /// - macOS: `~/Library/Application Support/unbound/projects.json`
    /// - Linux: `$XDG_CONFIG_HOME/unbound/projects.json` or `~/.config/unbound/projects.json`
    /// - Windows: `%APPDATA%\unbound\projects.json`
    pub fn default_path() -> PathBuf {
        #[cfg(target_os = "macos")]
        {
            if let Ok(home) = std::env::var("HOME")
                && !home.is_empty()
            {
                return PathBuf::from(home)
                    .join("Library")
                    .join("Application Support")
                    .join("unbound")
                    .join("projects.json");
            }
        }
        #[cfg(target_os = "windows")]
        {
            if let Ok(appdata) = std::env::var("APPDATA")
                && !appdata.is_empty()
            {
                return PathBuf::from(appdata).join("unbound").join("projects.json");
            }
        }
        if let Ok(xdg) = std::env::var("XDG_CONFIG_HOME")
            && !xdg.is_empty()
        {
            return PathBuf::from(xdg).join("unbound").join("projects.json");
        }
        if let Ok(home) = std::env::var("HOME")
            && !home.is_empty()
        {
            return PathBuf::from(home)
                .join(".config")
                .join("unbound")
                .join("projects.json");
        }
        std::env::temp_dir().join("unbound").join("projects.json")
    }

    pub fn load_from(path: &Path) -> Self {
        let mut store = std::fs::read_to_string(path)
            .ok()
            .and_then(|raw| serde_json::from_str::<Self>(&raw).ok())
            .unwrap_or_default();
        for proj in &mut store.projects {
            proj.path = strip_windows_verbatim(&proj.path);
        }
        if let Some(custom) = &mut store.custom_unity_path {
            *custom = strip_windows_verbatim(custom);
        }
        store
    }

    pub fn load_default() -> Self {
        Self::load_from(&Self::default_path())
    }

    pub fn save_to(&self, path: &Path) -> Result<()> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let body = serde_json::to_string_pretty(self)?;
        let tmp = path.with_extension(format!("json.{}.tmp", std::process::id()));
        std::fs::write(&tmp, body)?;
        #[cfg(windows)]
        if path.exists() {
            let _ = std::fs::remove_file(path);
        }
        std::fs::rename(&tmp, path).inspect_err(|_| {
            let _ = std::fs::remove_file(&tmp);
        })?;
        Ok(())
    }

    pub fn save_default(&self) -> Result<()> {
        self.save_to(&Self::default_path())
    }

    /// Inspects `project_dir`, updates or inserts its entry with the current timestamp, and saves.
    pub fn record_opened(&mut self, project_dir: &Path) -> Result<ProjectEntry, String> {
        let canonical = canonical_clean(project_dir);
        let mut entry = inspect_unity_project(&canonical)?;
        if let Some(existing) = self.projects.iter_mut().find(|p| p.path == canonical) {
            entry.pinned = existing.pinned;
            *existing = entry.clone();
        } else {
            self.projects.push(entry.clone());
        }
        self.sort_by_recent();
        Ok(entry)
    }

    pub fn remove_path(&mut self, project_dir: &Path) {
        let canonical = canonical_clean(project_dir);
        self.projects
            .retain(|p| p.path != project_dir && p.path != canonical);
    }

    pub fn toggle_pin(&mut self, project_dir: &Path) {
        let canonical = canonical_clean(project_dir);
        if let Some(entry) = self
            .projects
            .iter_mut()
            .find(|p| p.path == project_dir || p.path == canonical)
        {
            entry.pinned = !entry.pinned;
        }
    }

    pub fn sort_by_recent(&mut self) {
        self.projects.sort_by(|a, b| {
            b.pinned
                .cmp(&a.pinned)
                .then_with(|| b.last_opened_unix.cmp(&a.last_opened_unix))
                .then_with(|| {
                    a.name
                        .to_ascii_lowercase()
                        .cmp(&b.name.to_ascii_lowercase())
                })
        });
    }

    pub fn sort_by_name(&mut self) {
        self.projects.sort_by(|a, b| {
            b.pinned.cmp(&a.pinned).then_with(|| {
                a.name
                    .to_ascii_lowercase()
                    .cmp(&b.name.to_ascii_lowercase())
            })
        });
    }
}

/// Convenience helper for `unbound edit -p <dir>` to automatically record an opened project.
pub fn record_recent_project(project_dir: &Path) {
    let mut store = ProjectsStore::load_default();
    if store.record_opened(project_dir).is_ok() {
        let _ = store.save_default();
    }
}

/// Returns `true` if `dir` looks like a Unity project (`Assets/` and `ProjectSettings/`).
pub fn is_valid_unity_project(dir: &Path) -> bool {
    dir.join("Assets").is_dir() && dir.join("ProjectSettings").is_dir()
}

/// Validates and extracts metadata from an existing Unity project directory.
pub fn inspect_unity_project(dir: &Path) -> Result<ProjectEntry, String> {
    if !dir.exists() {
        return Err(format!("Directory does not exist: {}", dir.display()));
    }
    if !is_valid_unity_project(dir) {
        return Err(format!(
            "Not a valid Unity project (missing Assets/ or ProjectSettings/): {}",
            dir.display()
        ));
    }
    let name = dir
        .file_name()
        .and_then(|s| s.to_str())
        .filter(|s| !s.is_empty())
        .unwrap_or("Unity Project")
        .to_string();
    let unity_version =
        read_project_version(dir).unwrap_or_else(|| unbound_compat::DEFAULT_RELEASE.into());
    let render_pipeline = detect_render_pipeline(dir);
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0);
    Ok(ProjectEntry {
        name,
        path: dir.to_path_buf(),
        unity_version,
        render_pipeline,
        last_opened_unix: now,
        pinned: false,
    })
}

fn read_project_version(dir: &Path) -> Option<String> {
    let raw = std::fs::read_to_string(dir.join("ProjectSettings/ProjectVersion.txt")).ok()?;
    for line in raw.lines() {
        if let Some(rest) = line.trim().strip_prefix("m_EditorVersion:") {
            let v = rest.trim();
            if !v.is_empty() {
                return Some(v.to_string());
            }
        }
    }
    None
}

fn detect_render_pipeline(dir: &Path) -> String {
    let manifest = std::fs::read_to_string(dir.join("Packages/manifest.json")).unwrap_or_default();
    let has_urp = manifest.contains("com.unity.render-pipelines.universal");
    let has_hdrp = manifest.contains("com.unity.render-pipelines.high-definition");
    let has_2d = manifest.contains("com.unity.2d.sprite")
        || manifest.contains("com.unity.feature.2d")
        || manifest.contains("com.unity.2d.tilemap");
    if has_hdrp {
        "HDRP".into()
    } else if has_urp && has_2d {
        "URP · 2D".into()
    } else if has_urp {
        "URP".into()
    } else if has_2d {
        "2D".into()
    } else {
        "Built-in".into()
    }
}

/// Scans standard Unity Hub locations and the Unbound editor cache for available editor versions.
pub fn detect_installed_editors() -> Vec<InstalledEditor> {
    scan_installed_editors_in(
        &unbound_project::install::hub_dirs(),
        &unbound_project::cache_root().join("editors"),
    )
}

fn scan_installed_editors_in(
    hub_dirs: &[PathBuf],
    cache_editors_dir: &Path,
) -> Vec<InstalledEditor> {
    let mut found = Vec::new();
    let mut seen_roots = std::collections::HashSet::new();
    for dir in hub_dirs {
        let key = canonical_clean(dir);
        if !seen_roots.insert(key) {
            continue;
        }
        let Ok(entries) = std::fs::read_dir(dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let p = entry.path();
            if p.is_dir()
                && let Some(ver) = p.file_name().and_then(|s| s.to_str())
                && !ver.starts_with('.')
            {
                found.push(InstalledEditor {
                    version: ver.to_string(),
                    path: strip_windows_verbatim(&p),
                    source: "Unity Hub",
                });
            }
        }
    }

    for (ver, root_dir) in unbound_project::editor_archive::cached_versions_in(cache_editors_dir) {
        found.push(InstalledEditor {
            version: ver.to_string(),
            path: strip_windows_verbatim(&root_dir),
            source: "Unbound Cache",
        });
    }

    found.sort_by(|a, b| b.version.cmp(&a.version).then_with(|| a.path.cmp(&b.path)));
    found
}

/// Scaffolds a clean, valid Unity `6000.0.0f1` project at `parent_dir/name` using `template`.
pub fn scaffold_project(
    parent_dir: &Path,
    name: &str,
    unity_version: &str,
    template: ProjectTemplate,
) -> Result<PathBuf> {
    let trimmed = name.trim();
    if trimmed.is_empty() {
        anyhow::bail!("Project name must not be empty.");
    }
    if trimmed.contains('/') || trimmed.contains('\\') || trimmed == "." || trimmed == ".." {
        anyhow::bail!("Project name contains invalid path characters.");
    }
    let project_dir = parent_dir.join(trimmed);
    if project_dir.exists() {
        anyhow::bail!("Target directory already exists: {}", project_dir.display());
    }

    let version = if unity_version.trim().is_empty() {
        unbound_compat::DEFAULT_RELEASE
    } else {
        unity_version.trim()
    };

    let assets_scenes = project_dir.join("Assets/Scenes");
    let packages_dir = project_dir.join("Packages");
    let settings_dir = project_dir.join("ProjectSettings");
    std::fs::create_dir_all(&assets_scenes)?;
    std::fs::create_dir_all(&packages_dir)?;
    std::fs::create_dir_all(&settings_dir)?;

    // 1. ProjectVersion.txt
    std::fs::write(
        settings_dir.join("ProjectVersion.txt"),
        format!(
            "m_EditorVersion: {version}\nm_EditorVersionWithRevision: {version} (000000000000)\n"
        ),
    )?;

    // 2. Packages/manifest.json
    let manifest_deps = match template {
        ProjectTemplate::ThreeDBuiltIn => {
            r#"    "com.unity.ugui": "2.0.0",
    "com.unity.modules.animation": "1.0.0",
    "com.unity.modules.audio": "1.0.0",
    "com.unity.modules.imageconversion": "1.0.0",
    "com.unity.modules.imgui": "1.0.0",
    "com.unity.modules.jsonserialize": "1.0.0",
    "com.unity.modules.particlesystem": "1.0.0",
    "com.unity.modules.physics": "1.0.0",
    "com.unity.modules.physics2d": "1.0.0",
    "com.unity.modules.ui": "1.0.0",
    "com.unity.modules.uielements": "1.0.0""#
        }
        ProjectTemplate::TwoDBuiltIn => {
            r#"    "com.unity.2d.sprite": "1.0.0",
    "com.unity.ugui": "2.0.0",
    "com.unity.modules.animation": "1.0.0",
    "com.unity.modules.audio": "1.0.0",
    "com.unity.modules.imageconversion": "1.0.0",
    "com.unity.modules.imgui": "1.0.0",
    "com.unity.modules.jsonserialize": "1.0.0",
    "com.unity.modules.particlesystem": "1.0.0",
    "com.unity.modules.physics2d": "1.0.0",
    "com.unity.modules.ui": "1.0.0",
    "com.unity.modules.uielements": "1.0.0""#
        }
        ProjectTemplate::ThreeDUrp => {
            r#"    "com.unity.render-pipelines.universal": "17.0.4",
    "com.unity.ugui": "2.0.0",
    "com.unity.modules.animation": "1.0.0",
    "com.unity.modules.audio": "1.0.0",
    "com.unity.modules.imageconversion": "1.0.0",
    "com.unity.modules.imgui": "1.0.0",
    "com.unity.modules.jsonserialize": "1.0.0",
    "com.unity.modules.particlesystem": "1.0.0",
    "com.unity.modules.physics": "1.0.0",
    "com.unity.modules.ui": "1.0.0",
    "com.unity.modules.uielements": "1.0.0""#
        }
        ProjectTemplate::TwoDUrp => {
            r#"    "com.unity.render-pipelines.universal": "17.0.4",
    "com.unity.2d.sprite": "1.0.0",
    "com.unity.ugui": "2.0.0",
    "com.unity.modules.animation": "1.0.0",
    "com.unity.modules.audio": "1.0.0",
    "com.unity.modules.imageconversion": "1.0.0",
    "com.unity.modules.imgui": "1.0.0",
    "com.unity.modules.jsonserialize": "1.0.0",
    "com.unity.modules.particlesystem": "1.0.0",
    "com.unity.modules.physics2d": "1.0.0",
    "com.unity.modules.ui": "1.0.0",
    "com.unity.modules.uielements": "1.0.0""#
        }
        ProjectTemplate::Empty => {
            r#"    "com.unity.modules.audio": "1.0.0",
    "com.unity.modules.imageconversion": "1.0.0",
    "com.unity.modules.jsonserialize": "1.0.0""#
        }
    };
    std::fs::write(
        packages_dir.join("manifest.json"),
        format!("{{\n  \"dependencies\": {{\n{manifest_deps}\n  }}\n}}\n"),
    )?;

    // 3. ProjectSettings/ProjectSettings.asset
    let safe_name = trimmed.replace(['"', '\n', '\r', ':'], "");
    let product_guid = deterministic_hex_guid(&safe_name);
    let default_behavior_mode = if matches!(
        template,
        ProjectTemplate::TwoDBuiltIn | ProjectTemplate::TwoDUrp
    ) {
        1
    } else {
        0
    };
    std::fs::write(
        settings_dir.join("ProjectSettings.asset"),
        format!(
            "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!129 &1\n\
PlayerSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 28\n\
  productGUID: {product_guid}\n\
  defaultScreenOrientation: 4\n\
  companyName: DefaultCompany\n\
  productName: {safe_name}\n\
  bundleVersion: 0.1.0\n\
  defaultScreenWidth: 1280\n\
  defaultScreenHeight: 720\n\
  defaultScreenWidthWeb: 960\n\
  defaultScreenHeightWeb: 600\n\
  m_ActiveColorSpace: 1\n\
  allowedAutorotateToPortrait: 1\n\
  allowedAutorotateToPortraitUpsideDown: 1\n\
  allowedAutorotateToLandscapeRight: 1\n\
  allowedAutorotateToLandscapeLeft: 1\n\
  apiCompatibilityLevel: 6\n\
  activeInputHandler: 0\n\
  allowUnsafeCode: 0\n"
        ),
    )?;

    // 4. EditorSettings.asset
    std::fs::write(
        settings_dir.join("EditorSettings.asset"),
        format!(
            "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!159 &1\n\
EditorSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 15\n\
  m_SerializationMode: 2\n\
  m_LineEndingsForNewScripts: 1\n\
  m_DefaultBehaviorMode: {default_behavior_mode}\n\
  m_SpritePackerMode: 0\n\
  m_EnterPlayModeOptionsEnabled: 0\n\
  m_EnterPlayModeOptions: 0\n"
        ),
    )?;

    // 5. TagManager.asset
    std::fs::write(
        settings_dir.join("TagManager.asset"),
        "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!78 &1\n\
TagManager:\n\
  serializedVersion: 3\n\
  tags: []\n\
  layers:\n\
  - Default\n\
  - TransparentFX\n\
  - Ignore Raycast\n\
  - \n\
  - Water\n\
  - UI\n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  - \n\
  m_SortingLayers:\n\
  - name: Default\n\
    uniqueID: 0\n\
    locked: 0\n\
  m_RenderingLayers:\n\
  - Default\n",
    )?;

    // 6. EditorBuildSettings.asset
    let scene_guid = "a1b2c3d4e5f647890123456789abcdef";
    std::fs::write(
        settings_dir.join("EditorBuildSettings.asset"),
        format!(
            "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!1045 &1\n\
EditorBuildSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
  m_Scenes:\n\
  - enabled: 1\n\
    path: Assets/Scenes/SampleScene.unity\n\
    guid: {scene_guid}\n\
  m_configObjects: {{}}\n\
  m_UseUCBPForAssetBundles: 0\n"
        ),
    )?;

    // 7. QualitySettings.asset & GraphicsSettings.asset
    std::fs::write(
        settings_dir.join("QualitySettings.asset"),
        "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!47 &1\n\
QualitySettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 5\n\
  m_CurrentQuality: 0\n\
  m_QualitySettings:\n\
  - serializedVersion: 4\n\
    name: High\n\
    pixelLightCount: 4\n\
    shadows: 2\n\
    shadowResolution: 2\n\
    shadowProjection: 1\n\
    shadowCascades: 4\n\
    shadowDistance: 150\n\
    shadowNearPlaneOffset: 3\n\
    shadowCascade2Split: 0.33333334\n\
    shadowCascade4Split: {x: 0.06666667, y: 0.2, z: 0.46666667}\n\
    shadowmaskMode: 0\n\
    skinWeights: 4\n\
    globalTextureMipmapLimit: 0\n\
    textureMipmapLimitSettings: []\n\
    anisotropicTextures: 1\n\
    antiAliasing: 0\n\
    softParticles: 1\n\
    softVegetation: 1\n\
    realtimeReflectionProbes: 1\n\
    billboardsFaceCameraPosition: 1\n\
    vSyncCount: 1\n\
    realtimeGICPUUsage: 25\n\
    lodBias: 1.5\n\
    maximumLODLevel: 0\n\
    enableLODCrossFade: 1\n\
    customRenderPipeline: {fileID: 0}\n\
    excludedTargetPlatforms: []\n",
    )?;
    std::fs::write(
        settings_dir.join("GraphicsSettings.asset"),
        "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!30 &1\n\
GraphicsSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 16\n\
  m_Deferred:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 69, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_DeferredReflections:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 74, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_ScreenSpaceShadows:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 64, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_DepthNormals:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 62, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_MotionVectors:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 75, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_LightHalo:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 105, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_LensFlare:\n\
    m_Mode: 1\n\
    m_Shader: {fileID: 102, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_VideoShadersIncludeMode: 2\n\
  m_AlwaysIncludedShaders:\n\
  - {fileID: 7, guid: 0000000000000000f000000000000000, type: 0}\n\
  - {fileID: 15104, guid: 0000000000000000f000000000000000, type: 0}\n\
  - {fileID: 15105, guid: 0000000000000000f000000000000000, type: 0}\n\
  - {fileID: 15106, guid: 0000000000000000f000000000000000, type: 0}\n\
  - {fileID: 10753, guid: 0000000000000000f000000000000000, type: 0}\n\
  - {fileID: 10770, guid: 0000000000000000f000000000000000, type: 0}\n\
  - {fileID: 10783, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_PreloadedShaders: []\n\
  m_PreloadShadersBatchTimeLimit: -1\n\
  m_SpritesDefaultMaterial: {fileID: 10754, guid: 0000000000000000f000000000000000, type: 0}\n\
  m_CustomRenderPipeline: {fileID: 0}\n\
  m_TransparencySortMode: 0\n\
  m_TransparencySortAxis: {x: 0, y: 0, z: 1}\n\
  m_DefaultRenderingPath: 1\n\
  m_DefaultMobileRenderingPath: 1\n\
  m_TierSettings: []\n\
  m_LightmapStripping: 0\n\
  m_FogStripping: 0\n\
  m_InstancingStripping: 0\n\
  m_BrgStripping: 0\n\
  m_LightmapKeepPlain: 1\n\
  m_LightmapKeepDirCombined: 1\n\
  m_LightmapKeepDynamicPlain: 1\n\
  m_LightmapKeepDynamicDirCombined: 1\n\
  m_LightmapKeepShadowMask: 1\n\
  m_LightmapKeepSubtractive: 1\n\
  m_FogKeepLinear: 1\n\
  m_FogKeepExp: 1\n\
  m_FogKeepExp2: 1\n\
  m_AlbedoSwatchInfos: []\n\
  m_RenderPipelineGlobalSettingsMap: {}\n\
  m_LightsUseLinearIntensity: 0\n\
  m_LightsUseColorTemperature: 0\n\
  m_LogWhenShaderIsCompiled: 0\n\
  m_LightProbeOutsideHullStrategy: 1\n\
  m_CameraRelativeLightCulling: 0\n\
  m_CameraRelativeShadowCulling: 0\n",
    )?;

    // 8. InputManager.asset, DynamicsManager.asset, Physics2DSettings.asset, TimeManager.asset, AudioManager.asset
    std::fs::write(
        settings_dir.join("InputManager.asset"),
        build_default_input_manager_yaml(),
    )?;
    std::fs::write(
        settings_dir.join("DynamicsManager.asset"),
        DEFAULT_DYNAMICS_MANAGER_YAML,
    )?;
    std::fs::write(
        settings_dir.join("Physics2DSettings.asset"),
        DEFAULT_PHYSICS_2D_SETTINGS_YAML,
    )?;
    std::fs::write(
        settings_dir.join("TimeManager.asset"),
        DEFAULT_TIME_MANAGER_YAML,
    )?;
    std::fs::write(
        settings_dir.join("AudioManager.asset"),
        DEFAULT_AUDIO_MANAGER_YAML,
    )?;

    // 9. Assets/Scenes.meta + SampleScene.unity + SampleScene.unity.meta
    std::fs::write(
        project_dir.join("Assets/Scenes.meta"),
        "fileFormatVersion: 2\nguid: 11223344556677889900aabbccddeeff\nfolderAsset: yes\nDefaultImporter:\n  userData: \n",
    )?;
    let scene_yaml = build_sample_scene_yaml(template);
    std::fs::write(assets_scenes.join("SampleScene.unity"), scene_yaml)?;
    std::fs::write(
        assets_scenes.join("SampleScene.unity.meta"),
        format!("fileFormatVersion: 2\nguid: {scene_guid}\nDefaultImporter:\n  userData: \n"),
    )?;

    Ok(project_dir)
}

const DEFAULT_DYNAMICS_MANAGER_YAML: &str = "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!55 &1\n\
PhysicsManager:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 23\n\
  m_Gravity: {x: 0, y: -9.81, z: 0}\n\
  m_DefaultMaterial: {fileID: 0}\n\
  m_BounceThreshold: 2\n\
  m_DefaultMaxDepenetrationVelocity: 10\n\
  m_SleepThreshold: 0.005\n\
  m_DefaultContactOffset: 0.01\n\
  m_DefaultSolverIterations: 6\n\
  m_DefaultSolverVelocityIterations: 1\n\
  m_QueriesHitBackfaces: 0\n\
  m_QueriesHitTriggers: 1\n\
  m_EnableAdaptiveForce: 0\n\
  m_ClothInterCollisionDistance: 0.1\n\
  m_ClothInterCollisionStiffness: 0.2\n\
  m_LayerCollisionMatrix: ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff\n\
  m_SimulationMode: 0\n\
  m_AutoSyncTransforms: 0\n\
  m_ReuseCollisionCallbacks: 0\n\
  m_InvokeCollisionCallbacks: 1\n\
  m_ClothInterCollisionSettingsToggle: 0\n\
  m_ClothGravity: {x: 0, y: -9.81, z: 0}\n\
  m_ContactPairsMode: 0\n\
  m_BroadphaseType: 0\n\
  m_WorldBounds:\n\
    m_Center: {x: 0, y: 0, z: 0}\n\
    m_Extent: {x: 256, y: 256, z: 256}\n\
  m_WorldSubdivisions: 8\n\
  m_FrictionType: 0\n\
  m_EnableEnhancedDeterminism: 0\n\
  m_ImprovedPatchFriction: 0\n\
  m_GenerateOnTriggerStayEvents: 1\n\
  m_SolverType: 0\n\
  m_DefaultMaxAngularSpeed: 50\n\
  m_ScratchBufferChunkCount: 4\n\
  m_CurrentBackendId: 4072204805\n\
  m_FastMotionThreshold: 3.4028235e+38\n\
  m_SceneBuffersReleaseInterval: 0\n\
  m_ReleaseSceneBuffers: 0\n\
  m_LogVerbosity: 3\n\
  m_IncrementalStaticBroadphase: 1\n";

const DEFAULT_PHYSICS_2D_SETTINGS_YAML: &str = "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!19 &1\n\
Physics2DSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 6\n\
  m_Gravity: {x: 0, y: -9.81}\n\
  m_DefaultMaterial: {fileID: 0}\n\
  m_VelocityIterations: 8\n\
  m_PositionIterations: 3\n\
  m_BounceThreshold: 1\n\
  m_MaxLinearCorrection: 0.2\n\
  m_MaxAngularCorrection: 8\n\
  m_MaxTranslationSpeed: 100\n\
  m_MaxRotationSpeed: 360\n\
  m_BaumgarteScale: 0.2\n\
  m_BaumgarteTimeOfImpactScale: 0.75\n\
  m_TimeToSleep: 0.5\n\
  m_LinearSleepTolerance: 0.01\n\
  m_AngularSleepTolerance: 2\n\
  m_DefaultContactOffset: 0.01\n\
  m_ContactThreshold: 0\n\
  m_JobOptions:\n\
    serializedVersion: 2\n\
    useMultithreading: 0\n\
    useConsistencySorting: 0\n\
    m_InterpolationPosesPerJob: 100\n\
    m_NewContactsPerJob: 30\n\
    m_CollideContactsPerJob: 100\n\
    m_ClearFlagsPerJob: 200\n\
    m_ClearBodyForcesPerJob: 200\n\
    m_SyncDiscreteFixturesPerJob: 50\n\
    m_SyncContinuousFixturesPerJob: 50\n\
    m_FindNearestContactsPerJob: 100\n\
    m_UpdateTriggerContactsPerJob: 100\n\
    m_IslandSolverCostThreshold: 100\n\
    m_IslandSolverBodyCostScale: 1\n\
    m_IslandSolverContactCostScale: 10\n\
    m_IslandSolverJointCostScale: 10\n\
    m_IslandSolverBodiesPerJob: 50\n\
    m_IslandSolverContactsPerJob: 50\n\
  m_SimulationMode: 0\n\
  m_SimulationLayers:\n\
    serializedVersion: 2\n\
    m_Bits: 4294967295\n\
  m_MaxSubStepCount: 4\n\
  m_MinSubStepFPS: 30\n\
  m_UseSubStepping: 0\n\
  m_UseSubStepContacts: 0\n\
  m_QueriesHitTriggers: 1\n\
  m_QueriesStartInColliders: 1\n\
  m_CallbacksOnDisable: 1\n\
  m_ReuseCollisionCallbacks: 1\n\
  m_AutoSyncTransforms: 0\n\
  m_GizmoOptions: 10\n\
  m_LayerCollisionMatrix: ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff\n";

const DEFAULT_TIME_MANAGER_YAML: &str = "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!5 &1\n\
TimeManager:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
  Fixed Timestep:\n\
    m_Count: 2822399\n\
    m_Rate:\n\
      m_Denominator: 1\n\
      m_Numerator: 141120000\n\
  Maximum Allowed Timestep: 0.33333334\n\
  m_TimeScale: 1\n\
  Maximum Particle Timestep: 0.03\n";

const DEFAULT_AUDIO_MANAGER_YAML: &str = "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!11 &1\n\
AudioManager:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
  m_Volume: 1\n\
  Rolloff Scale: 1\n\
  Doppler Factor: 1\n\
  Default Speaker Mode: 2\n\
  m_SampleRate: 0\n\
  m_DSPBufferSize: 1024\n\
  m_VirtualVoiceCount: 512\n\
  m_RealVoiceCount: 32\n\
  m_EnableOutputSuspension: 1\n\
  m_SpatializerPlugin: \n\
  m_AmbisonicDecoderPlugin: \n\
  m_DisableAudio: 0\n\
  m_VirtualizeEffects: 1\n\
  m_RequestedDSPBufferSize: 0\n";

fn deterministic_hex_guid(seed: &str) -> String {
    let mut h1: u64 = 0xcbf2_9ce4_8422_2325;
    let mut h2: u64 = 0x9e37_79b9_7f4a_7c15;
    for b in seed.bytes() {
        h1 ^= u64::from(b);
        h1 = h1.wrapping_mul(0x0100_0000_01b3);
        h2 ^= u64::from(b).wrapping_mul(0x9e37);
        h2 = h2.rotate_left(7).wrapping_mul(0x0100_0000_01b3);
    }
    format!("{h1:016x}{h2:016x}")
}

fn build_default_input_manager_yaml() -> String {
    use std::fmt::Write as _;
    // Standard 18 Unity 6000.0 default input axes.
    const AXES: &[(&str, &str, &str, &str, &str, f32, f32, f32, u8, u8, u8, u8)] = &[
        (
            "Horizontal",
            "left",
            "right",
            "a",
            "d",
            3.0,
            0.001,
            3.0,
            1,
            0,
            0,
            0,
        ),
        (
            "Vertical", "down", "up", "s", "w", 3.0, 0.001, 3.0, 1, 0, 0, 0,
        ),
        (
            "Fire1",
            "",
            "left ctrl",
            "",
            "mouse 0",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Fire2", "", "left alt", "", "mouse 1", 1000.0, 0.001, 1000.0, 0, 0, 0, 0,
        ),
        (
            "Fire3",
            "",
            "left shift",
            "",
            "mouse 2",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Jump", "", "space", "", "", 1000.0, 0.001, 1000.0, 0, 0, 0, 0,
        ),
        ("Mouse X", "", "", "", "", 0.0, 0.0, 0.1, 0, 0, 1, 0),
        ("Mouse Y", "", "", "", "", 0.0, 0.0, 0.1, 0, 0, 1, 1),
        (
            "Mouse ScrollWheel",
            "",
            "",
            "",
            "",
            0.0,
            0.0,
            0.1,
            0,
            0,
            1,
            2,
        ),
        ("Horizontal", "", "", "", "", 0.0, 0.19, 1.0, 0, 0, 2, 0),
        ("Vertical", "", "", "", "", 0.0, 0.19, 1.0, 0, 1, 2, 1),
        (
            "Fire1",
            "",
            "joystick button 0",
            "",
            "",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Fire2",
            "",
            "joystick button 1",
            "",
            "",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Fire3",
            "",
            "joystick button 2",
            "",
            "",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Jump",
            "",
            "joystick button 3",
            "",
            "",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Submit",
            "",
            "return",
            "",
            "joystick button 0",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
        (
            "Submit", "", "enter", "", "space", 1000.0, 0.001, 1000.0, 0, 0, 0, 0,
        ),
        (
            "Cancel",
            "",
            "escape",
            "",
            "joystick button 1",
            1000.0,
            0.001,
            1000.0,
            0,
            0,
            0,
            0,
        ),
    ];
    let mut out = String::from(
        "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!13 &1\n\
InputManager:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
  m_Axes:\n",
    );
    for &(name, neg, pos, alt_neg, alt_pos, grav, dead, sens, snap, inv, ty, axis) in AXES {
        let _ = writeln!(out, "  - serializedVersion: 3");
        let _ = writeln!(out, "    m_Name: {name}");
        let _ = writeln!(out, "    descriptiveName: ");
        let _ = writeln!(out, "    descriptiveNegativeName: ");
        let _ = writeln!(out, "    negativeButton: {neg}");
        let _ = writeln!(out, "    positiveButton: {pos}");
        let _ = writeln!(out, "    altNegativeButton: {alt_neg}");
        let _ = writeln!(out, "    altPositiveButton: {alt_pos}");
        let _ = writeln!(out, "    gravity: {grav}");
        let _ = writeln!(out, "    dead: {dead}");
        let _ = writeln!(out, "    sensitivity: {sens}");
        let _ = writeln!(out, "    snap: {snap}");
        let _ = writeln!(out, "    invert: {inv}");
        let _ = writeln!(out, "    type: {ty}");
        let _ = writeln!(out, "    axis: {axis}");
        let _ = writeln!(out, "    joyNum: 0");
    }
    out.push_str("  m_UsePhysicalKeys: 1\n");
    out
}

fn build_sample_scene_yaml(template: ProjectTemplate) -> String {
    let is_2d = matches!(
        template,
        ProjectTemplate::TwoDBuiltIn | ProjectTemplate::TwoDUrp
    );
    let is_3d = matches!(
        template,
        ProjectTemplate::ThreeDBuiltIn | ProjectTemplate::ThreeDUrp
    );
    let has_camera = !matches!(template, ProjectTemplate::Empty);
    let ortho_flag = if is_2d { 1 } else { 0 };
    let clear_flags = if is_2d { 2 } else { 1 };
    let cam_y = if is_2d { 0.0 } else { 1.0 };
    let skybox_ref = if is_3d {
        "{fileID: 10304, guid: 0000000000000000f000000000000000, type: 0}"
    } else {
        "{fileID: 0}"
    };
    let sun_ref = if is_3d {
        "{fileID: 2002}"
    } else {
        "{fileID: 0}"
    };

    let mut out = format!(
        "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!29 &1\n\
OcclusionCullingSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
  m_OcclusionBakeSettings:\n\
    smallestOccluder: 5\n\
    smallestHole: 0.25\n\
    backfaceThreshold: 100\n\
  m_SceneGUID: 00000000000000000000000000000000\n\
  m_OcclusionCullingData: {{fileID: 0}}\n\
--- !u!104 &2\n\
RenderSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 10\n\
  m_Fog: 0\n\
  m_FogColor: {{r: 0.5, g: 0.5, b: 0.5, a: 1}}\n\
  m_FogMode: 3\n\
  m_FogDensity: 0.01\n\
  m_LinearFogStart: 0\n\
  m_LinearFogEnd: 300\n\
  m_AmbientSkyColor: {{r: 0.212, g: 0.227, b: 0.259, a: 1}}\n\
  m_AmbientEquatorColor: {{r: 0.114, g: 0.125, b: 0.133, a: 1}}\n\
  m_AmbientGroundColor: {{r: 0.047, g: 0.043, b: 0.035, a: 1}}\n\
  m_AmbientIntensity: 1\n\
  m_AmbientMode: 0\n\
  m_SubtractiveShadowColor: {{r: 0.42, g: 0.478, b: 0.627, a: 1}}\n\
  m_SkyboxMaterial: {skybox_ref}\n\
  m_HaloStrength: 0.5\n\
  m_FlareStrength: 1\n\
  m_FlareFadeSpeed: 3\n\
  m_HaloTexture: {{fileID: 0}}\n\
  m_SpotCookie: {{fileID: 10001, guid: 0000000000000000e000000000000000, type: 0}}\n\
  m_DefaultReflectionMode: 0\n\
  m_DefaultReflectionResolution: 128\n\
  m_ReflectionBounces: 1\n\
  m_ReflectionIntensity: 1\n\
  m_CustomReflection: {{fileID: 0}}\n\
  m_Sun: {sun_ref}\n\
  m_UseRadianceAmbientProbe: 0\n\
--- !u!157 &3\n\
LightmapSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 13\n\
  m_BakeOnSceneLoad: 0\n\
  m_GISettings:\n\
    serializedVersion: 2\n\
    m_BounceScale: 1\n\
    m_IndirectOutputScale: 1\n\
    m_AlbedoBoost: 1\n\
    m_EnvironmentLightingMode: 0\n\
    m_EnableBakedLightmaps: 1\n\
    m_EnableRealtimeLightmaps: 0\n\
  m_LightingDataAsset: {{fileID: 20201, guid: 0000000000000000f000000000000000, type: 0}}\n\
  m_LightingSettings: {{fileID: 0}}\n\
--- !u!196 &4\n\
NavMeshSettings:\n\
  serializedVersion: 2\n\
  m_ObjectHideFlags: 0\n\
  m_BuildSettings:\n\
    serializedVersion: 3\n\
    agentTypeID: 0\n\
    agentRadius: 0.5\n\
    agentHeight: 2\n\
    agentSlope: 45\n\
    agentClimb: 0.4\n\
    ledgeDropHeight: 0\n\
    maxJumpAcrossDistance: 0\n\
    minRegionArea: 2\n\
    manualCellSize: 0\n\
    cellSize: 0.16666667\n\
    manualTileSize: 0\n\
    tileSize: 256\n\
    buildHeightMesh: 0\n\
    maxJobWorkers: 0\n\
    preserveTilesOutsideBounds: 0\n\
    debug:\n\
      m_Flags: 0\n\
  m_NavMeshData: {{fileID: 0}}\n"
    );

    if has_camera {
        out.push_str(&format!(
            "--- !u!1 &1000\n\
GameObject:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {{fileID: 0}}\n\
  m_PrefabInstance: {{fileID: 0}}\n\
  m_PrefabAsset: {{fileID: 0}}\n\
  serializedVersion: 6\n\
  m_Component:\n\
  - component: {{fileID: 1001}}\n\
  - component: {{fileID: 1002}}\n\
  - component: {{fileID: 1003}}\n\
  m_Layer: 0\n\
  m_Name: Main Camera\n\
  m_TagString: MainCamera\n\
  m_Icon: {{fileID: 0}}\n\
  m_NavMeshLayer: 0\n\
  m_StaticEditorFlags: 0\n\
  m_IsActive: 1\n\
--- !u!4 &1001\n\
Transform:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {{fileID: 0}}\n\
  m_PrefabInstance: {{fileID: 0}}\n\
  m_PrefabAsset: {{fileID: 0}}\n\
  m_GameObject: {{fileID: 1000}}\n\
  serializedVersion: 2\n\
  m_LocalRotation: {{x: 0, y: 0, z: 0, w: 1}}\n\
  m_LocalPosition: {{x: 0, y: {cam_y}, z: -10}}\n\
  m_LocalScale: {{x: 1, y: 1, z: 1}}\n\
  m_ConstrainProportionsScale: 0\n\
  m_Children: []\n\
  m_Father: {{fileID: 0}}\n\
  m_LocalEulerAnglesHint: {{x: 0, y: 0, z: 0}}\n\
--- !u!20 &1002\n\
Camera:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {{fileID: 0}}\n\
  m_PrefabInstance: {{fileID: 0}}\n\
  m_PrefabAsset: {{fileID: 0}}\n\
  m_GameObject: {{fileID: 1000}}\n\
  m_Enabled: 1\n\
  serializedVersion: 2\n\
  m_ClearFlags: {clear_flags}\n\
  m_BackGroundColor: {{r: 0.19215687, g: 0.3019608, b: 0.4745098, a: 0}}\n\
  m_projectionMatrixMode: 1\n\
  m_GateFitMode: 2\n\
  m_FOVAxisMode: 0\n\
  m_SensorSize: {{x: 36, y: 24}}\n\
  m_LensShift: {{x: 0, y: 0}}\n\
  m_NormalizedViewPortRect:\n\
    serializedVersion: 2\n\
    x: 0\n\
    y: 0\n\
    width: 1\n\
    height: 1\n\
  near clip plane: 0.3\n\
  far clip plane: 1000\n\
  field of view: 60\n\
  orthographic: {ortho_flag}\n\
  orthographic size: 5\n\
  m_Depth: -1\n\
  m_CullingMask:\n\
    serializedVersion: 2\n\
    m_Bits: 4294967295\n\
  m_RenderingPath: -1\n\
  m_TargetTexture: {{fileID: 0}}\n\
  m_TargetDisplay: 0\n\
  m_TargetEye: 3\n\
  m_HDR: 1\n\
  m_AllowMSAA: 1\n\
  m_AllowDynamicResolution: 0\n\
  m_ForceIntoRT: 0\n\
  m_OcclusionCulling: 1\n\
  m_StereoConvergence: 10\n\
  m_StereoSeparation: 0.022\n\
--- !u!81 &1003\n\
AudioListener:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {{fileID: 0}}\n\
  m_PrefabInstance: {{fileID: 0}}\n\
  m_PrefabAsset: {{fileID: 0}}\n\
  m_GameObject: {{fileID: 1000}}\n\
  m_Enabled: 1\n"
        ));
    }

    if is_3d {
        out.push_str(
            "--- !u!1 &2000\n\
GameObject:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {fileID: 0}\n\
  m_PrefabInstance: {fileID: 0}\n\
  m_PrefabAsset: {fileID: 0}\n\
  serializedVersion: 6\n\
  m_Component:\n\
  - component: {fileID: 2001}\n\
  - component: {fileID: 2002}\n\
  m_Layer: 0\n\
  m_Name: Directional Light\n\
  m_TagString: Untagged\n\
  m_Icon: {fileID: 0}\n\
  m_NavMeshLayer: 0\n\
  m_StaticEditorFlags: 0\n\
  m_IsActive: 1\n\
--- !u!4 &2001\n\
Transform:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {fileID: 0}\n\
  m_PrefabInstance: {fileID: 0}\n\
  m_PrefabAsset: {fileID: 0}\n\
  m_GameObject: {fileID: 2000}\n\
  serializedVersion: 2\n\
  m_LocalRotation: {x: 0.40821788, y: -0.23456968, z: 0.10938163, w: 0.8754261}\n\
  m_LocalPosition: {x: 0, y: 3, z: 0}\n\
  m_LocalScale: {x: 1, y: 1, z: 1}\n\
  m_ConstrainProportionsScale: 0\n\
  m_Children: []\n\
  m_Father: {fileID: 0}\n\
  m_LocalEulerAnglesHint: {x: 50, y: -30, z: 0}\n\
--- !u!108 &2002\n\
Light:\n\
  m_ObjectHideFlags: 0\n\
  m_CorrespondingSourceObject: {fileID: 0}\n\
  m_PrefabInstance: {fileID: 0}\n\
  m_PrefabAsset: {fileID: 0}\n\
  m_GameObject: {fileID: 2000}\n\
  m_Enabled: 1\n\
  serializedVersion: 11\n\
  m_Type: 1\n\
  m_Color: {r: 1, g: 0.95686275, b: 0.8392157, a: 1}\n\
  m_Intensity: 1\n\
  m_Range: 10\n\
  m_SpotAngle: 30\n\
  m_InnerSpotAngle: 21.80208\n\
  m_CookieSize: 10\n\
  m_Shadows:\n\
    m_Type: 2\n\
    m_Resolution: -1\n\
    m_CustomResolution: -1\n\
    m_Strength: 1\n\
    m_Bias: 0.05\n\
    m_NormalBias: 0.4\n\
    m_NearPlane: 0.2\n\
    m_UseCullingMatrixOverride: 0\n\
  m_Cookie: {fileID: 0}\n\
  m_DrawHalo: 0\n\
  m_Flare: {fileID: 0}\n\
  m_RenderMode: 0\n\
  m_CullingMask:\n\
    serializedVersion: 2\n\
    m_Bits: 4294967295\n\
  m_RenderingLayerMask: 1\n\
  m_Lightmapping: 4\n\
  m_LightShadowCasterMode: 0\n\
  m_BounceIntensity: 1\n\
  m_ColorTemperature: 6570\n\
  m_UseColorTemperature: 0\n\
  m_BoundingSphereOverride: {x: 0, y: 0, z: 0, w: 0}\n\
  m_UseBoundingSphereOverride: 0\n\
  m_UseViewFrustumForShadowCasterCull: 1\n\
  m_ShadowRadius: 0\n\
  m_ShadowAngle: 0\n",
        );
    }

    out.push_str("--- !u!1660057539 &9223372036854775807\nSceneRoots:\n  m_ObjectHideFlags: 0\n");
    if is_3d {
        out.push_str("  m_Roots:\n  - {fileID: 1001}\n  - {fileID: 2001}\n");
    } else if has_camera {
        out.push_str("  m_Roots:\n  - {fileID: 1001}\n");
    } else {
        out.push_str("  m_Roots: []\n");
    }

    out
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
enum HubSection {
    #[default]
    Projects,
    NewProject,
    Installs,
    Appearance,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
enum SortMode {
    #[default]
    LastOpened,
    Name,
}

/// Optional callback checking whether the required .NET 10 runtime is installed.
pub type DotnetChecker = Arc<dyn Fn() -> Result<PathBuf, String> + Send + Sync>;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum FolderPickTarget {
    AddProject,
    NewProjectLocation,
    LocateUnity,
}

enum SetupModal {
    DotnetMissing {
        pending_project: Option<PathBuf>,
        error: String,
    },
    CheckingPlan {
        pending_project: Option<PathBuf>,
        release: UnityVersion,
        rx: mpsc::Receiver<Result<DownloadPlan, String>>,
    },
    UnityConsent {
        pending_project: Option<PathBuf>,
        plan: DownloadPlan,
        locate_error: Option<String>,
    },
    Downloading {
        pending_project: Option<PathBuf>,
        release: UnityVersion,
        plan: DownloadPlan,
        progress: Arc<Mutex<DownloadProgress>>,
        cancel: Arc<AtomicBool>,
        cancelling: bool,
        last_sample_at: Instant,
        last_sample_bytes: u64,
        speed_bps: f64,
        rx: mpsc::Receiver<Result<PathBuf, (bool, String)>>,
    },
    UnityError {
        pending_project: Option<PathBuf>,
        release: UnityVersion,
        message: String,
    },
}

/// Interactive state for the Unbound Hub launcher window.
pub struct LauncherState {
    pub theme: Theme,
    pub theme_dirty: bool,
    pub store: ProjectsStore,
    pub installs: Vec<InstalledEditor>,
    exists_cache: HashMap<PathBuf, bool>,
    unity_ready_cache: HashMap<PathBuf, bool>,
    custom_unity_valid: bool,
    section: HubSection,
    sort_mode: SortMode,
    search_query: String,
    // Add existing dialog
    add_modal_open: bool,
    add_path_input: String,
    add_error: Option<String>,
    // New project form
    new_template: ProjectTemplate,
    new_name: String,
    new_location: String,
    new_version: String,
    new_error: Option<String>,
    // Theme JSON path
    custom_theme_path: String,
    status_banner: Option<String>,
    // Background folder picker + Unity/.NET preflight & download modal
    dotnet_checker: Option<DotnetChecker>,
    folder_picker_rx: Option<(FolderPickTarget, mpsc::Receiver<Option<PathBuf>>)>,
    setup_modal: Option<SetupModal>,
    pub outcome: Option<LauncherOutcome>,
}

impl LauncherState {
    pub fn new(initial_theme: ThemePreset) -> Self {
        Self::new_with_dotnet_checker(initial_theme, None)
    }

    pub fn new_with_dotnet_checker(
        initial_theme: ThemePreset,
        dotnet_checker: Option<DotnetChecker>,
    ) -> Self {
        let mut store = ProjectsStore::load_default();
        store.sort_by_recent();
        let home = unbound_project::install::home();
        let default_loc = if !home.as_os_str().is_empty() && home != Path::new(".") {
            home.join("UnityProjects")
        } else {
            std::env::current_dir().unwrap_or_else(|_| PathBuf::from("."))
        };
        let mut state = Self {
            theme: Theme::from_preset(initial_theme),
            theme_dirty: true,
            store,
            installs: detect_installed_editors(),
            exists_cache: HashMap::new(),
            unity_ready_cache: HashMap::new(),
            custom_unity_valid: false,
            section: HubSection::Projects,
            sort_mode: SortMode::LastOpened,
            search_query: String::new(),
            add_modal_open: false,
            add_path_input: String::new(),
            add_error: None,
            new_template: ProjectTemplate::ThreeDBuiltIn,
            new_name: "NewUnboundProject".into(),
            new_location: default_loc.display().to_string(),
            new_version: unbound_compat::DEFAULT_RELEASE.into(),
            new_error: None,
            custom_theme_path: ThemeSpec::default_config_dir()
                .join("custom-theme.json")
                .display()
                .to_string(),
            status_banner: None,
            dotnet_checker,
            folder_picker_rx: None,
            setup_modal: None,
            outcome: None,
        };
        state.refresh_exists_cache();
        state
    }

    pub fn refresh_exists_cache(&mut self) {
        self.exists_cache.clear();
        for p in &self.store.projects {
            self.exists_cache.insert(p.path.clone(), p.exists_on_disk());
        }
        self.refresh_unity_ready_cache();
    }

    fn refresh_unity_ready_cache(&mut self) {
        self.unity_ready_cache.clear();
        let custom = self.store.custom_unity_path.as_deref();
        self.custom_unity_valid =
            custom.is_some_and(|p| unbound_project::install::data_dir(p).is_some());
        for p in &self.store.projects {
            let ready = check_project_unity_ready(&p.unity_version, custom);
            self.unity_ready_cache.insert(p.path.clone(), ready);
        }
    }

    fn has_active_background_work(&self) -> bool {
        self.folder_picker_rx.is_some()
            || matches!(
                self.setup_modal,
                Some(SetupModal::CheckingPlan { .. } | SetupModal::Downloading { .. })
            )
    }

    fn cancel_background_tasks(&mut self) {
        if let Some(SetupModal::Downloading { cancel, rx, .. }) = &self.setup_modal {
            cancel.store(true, Ordering::Relaxed);
            // Wait briefly for the worker to abort and delete any `.unpacking-*` temp directory
            // before the process exits.
            let _ = rx.recv_timeout(Duration::from_secs(2));
        }
    }

    fn start_folder_pick(&mut self, target: FolderPickTarget, prompt: &str) {
        if self.folder_picker_rx.is_some() {
            return;
        }
        let prompt = prompt.to_string();
        let (tx, rx) = mpsc::channel();
        let _ = std::thread::Builder::new()
            .name("unbound-hub-folder-picker".into())
            .spawn(move || {
                let picked = pick_folder_native(&prompt);
                let _ = tx.send(picked);
            });
        self.folder_picker_rx = Some((target, rx));
    }

    fn poll_background_tasks(&mut self) {
        // 1. Poll non-blocking native folder picker.
        let mut picker_result = None;
        if let Some((target, rx)) = &self.folder_picker_rx {
            match rx.try_recv() {
                Ok(picked) => picker_result = Some((*target, picked)),
                Err(mpsc::TryRecvError::Disconnected) => picker_result = Some((*target, None)),
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        if let Some((target, picked)) = picker_result {
            self.folder_picker_rx = None;
            if let Some(dir) = picked {
                let cleaned = strip_windows_verbatim(&dir);
                match target {
                    FolderPickTarget::AddProject => {
                        self.add_path_input = cleaned.display().to_string();
                        self.add_error = None;
                    }
                    FolderPickTarget::NewProjectLocation => {
                        self.new_location = cleaned.display().to_string();
                        self.new_error = None;
                    }
                    FolderPickTarget::LocateUnity => {
                        self.apply_located_unity(cleaned);
                    }
                }
            }
        }

        // 2. Poll plan check or active Unity download.
        let mut next_modal: Option<Option<SetupModal>> = None;
        let mut completed_open: Option<PathBuf> = None;
        let mut banner_update: Option<String> = None;
        let mut should_refresh_installs = false;

        match &mut self.setup_modal {
            Some(SetupModal::CheckingPlan {
                pending_project,
                release,
                rx,
            }) => match rx.try_recv() {
                Ok(Ok(plan)) => {
                    if plan.is_empty() {
                        should_refresh_installs = true;
                        completed_open = pending_project.clone();
                        next_modal = Some(None);
                        if completed_open.is_none() {
                            banner_update =
                                Some(format!("Unity {release} files are already ready."));
                        }
                    } else {
                        next_modal = Some(Some(SetupModal::UnityConsent {
                            pending_project: pending_project.clone(),
                            plan,
                            locate_error: None,
                        }));
                    }
                }
                Ok(Err(message)) => {
                    next_modal = Some(Some(SetupModal::UnityError {
                        pending_project: pending_project.clone(),
                        release: *release,
                        message,
                    }));
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    next_modal = Some(Some(SetupModal::UnityError {
                        pending_project: pending_project.clone(),
                        release: *release,
                        message: "Background package check stopped unexpectedly.".into(),
                    }));
                }
                Err(mpsc::TryRecvError::Empty) => {}
            },
            Some(SetupModal::Downloading {
                pending_project,
                release,
                progress,
                last_sample_at,
                last_sample_bytes,
                speed_bps,
                rx,
                ..
            }) => {
                // Smooth throughput estimate roughly every 400ms.
                let now = Instant::now();
                let elapsed = now.duration_since(*last_sample_at).as_secs_f64();
                if elapsed >= 0.4 {
                    let current_bytes = progress
                        .lock()
                        .map(|p| p.overall_bytes)
                        .unwrap_or(*last_sample_bytes);
                    let delta = current_bytes.saturating_sub(*last_sample_bytes);
                    let instant_bps = delta as f64 / elapsed;
                    *speed_bps = if *speed_bps <= 0.0 {
                        instant_bps
                    } else {
                        *speed_bps * 0.65 + instant_bps * 0.35
                    };
                    *last_sample_at = now;
                    *last_sample_bytes = current_bytes;
                }

                match rx.try_recv() {
                    Ok(Ok(_data_dir)) => {
                        should_refresh_installs = true;
                        completed_open = pending_project.clone();
                        next_modal = Some(None);
                        if completed_open.is_none() {
                            banner_update =
                                Some(format!("Unity {release} files downloaded and ready."));
                        }
                    }
                    Ok(Err((cancelled, message))) => {
                        if cancelled {
                            next_modal = Some(None);
                            banner_update = Some("Unity download cancelled.".into());
                        } else {
                            next_modal = Some(Some(SetupModal::UnityError {
                                pending_project: pending_project.clone(),
                                release: *release,
                                message,
                            }));
                        }
                    }
                    Err(mpsc::TryRecvError::Disconnected) => {
                        next_modal = Some(Some(SetupModal::UnityError {
                            pending_project: pending_project.clone(),
                            release: *release,
                            message: "Download worker stopped unexpectedly.".into(),
                        }));
                    }
                    Err(mpsc::TryRecvError::Empty) => {}
                }
            }
            _ => {}
        }

        if let Some(updated) = next_modal {
            self.setup_modal = updated;
        }
        if let Some(msg) = banner_update {
            self.status_banner = Some(msg);
        }
        if should_refresh_installs {
            self.installs = detect_installed_editors();
            self.refresh_unity_ready_cache();
        }
        if let Some(project_path) = completed_open {
            self.outcome = Some(LauncherOutcome::OpenProject {
                path: project_path,
                unity_override: None,
            });
        }
    }

    fn apply_located_unity(&mut self, picked: PathBuf) {
        self.apply_located_unity_inner(picked, true);
    }

    fn apply_located_unity_inner(&mut self, picked: PathBuf, persist: bool) {
        let cleaned = canonical_clean(&picked);
        let target_release = match &self.setup_modal {
            Some(SetupModal::UnityConsent { plan, .. }) => plan.release,
            Some(SetupModal::UnityError { release, .. }) => *release,
            _ => default_unity_version(),
        };
        match unbound_project::UnityInstall::at(&cleaned, target_release) {
            Ok(_) => {
                self.store.custom_unity_path = Some(cleaned.clone());
                if persist {
                    let _ = self.store.save_default();
                }
                self.installs = detect_installed_editors();
                self.refresh_unity_ready_cache();
                let pending = match self.setup_modal.take() {
                    Some(
                        SetupModal::UnityConsent {
                            pending_project, ..
                        }
                        | SetupModal::UnityError {
                            pending_project, ..
                        },
                    ) => pending_project,
                    _ => None,
                };
                if let Some(project_path) = pending {
                    self.outcome = Some(LauncherOutcome::OpenProject {
                        path: project_path,
                        unity_override: Some(cleaned),
                    });
                } else {
                    self.status_banner = Some(format!(
                        "Configured Unity installation at {}",
                        cleaned.display()
                    ));
                }
            }
            Err(err) => {
                let msg = format!("{err:#}");
                match &mut self.setup_modal {
                    Some(SetupModal::UnityConsent { locate_error, .. }) => {
                        *locate_error = Some(msg);
                    }
                    Some(SetupModal::UnityError { message, .. }) => {
                        *message = msg;
                    }
                    _ => {
                        self.status_banner = Some(format!("Invalid Unity folder: {msg}"));
                    }
                }
            }
        }
    }

    fn request_open_project(&mut self, project_path: PathBuf) {
        let project_path = canonical_clean(&project_path);

        // 1. Check .NET 10 Runtime availability (fast local check, never blocks).
        if let Some(checker) = &self.dotnet_checker
            && let Err(error) = checker()
        {
            self.setup_modal = Some(SetupModal::DotnetMissing {
                pending_project: Some(project_path),
                error,
            });
            return;
        }

        let (project_ver, profile_release) = resolve_project_versions(&project_path);

        // 2. Saved custom Unity path applies only when no explicit `UNBOUND_UNITY` / `--unity` override is set.
        if let Some(custom) = effective_custom_unity(
            self.store.custom_unity_path.as_deref(),
            has_explicit_unity_env(),
        )
        .map(Path::to_path_buf)
            && unbound_project::UnityInstall::at(&custom, project_ver).is_ok()
        {
            self.outcome = Some(LauncherOutcome::OpenProject {
                path: project_path,
                unity_override: Some(custom),
            });
            return;
        }

        // 3. Check `UNBOUND_UNITY`, standard Hub locations, and complete Unbound cache (non-blocking).
        match unbound_project::UnityInstall::find_existing(project_ver, profile_release) {
            Ok(Some(_)) => {
                self.outcome = Some(LauncherOutcome::OpenProject {
                    path: project_path,
                    unity_override: None,
                });
            }
            Ok(None) => {
                self.start_unity_plan_check(Some(project_path), profile_release);
            }
            Err(err) => {
                self.setup_modal = Some(SetupModal::UnityError {
                    pending_project: Some(project_path),
                    release: profile_release,
                    message: format!("{err:#}"),
                });
            }
        }
    }

    fn start_unity_plan_check(&mut self, pending_project: Option<PathBuf>, release: UnityVersion) {
        let (tx, rx) = mpsc::channel();
        let _ = std::thread::Builder::new()
            .name("unbound-hub-unity-plan".into())
            .spawn(move || {
                let res = unbound_project::editor_archive::plan_download(release)
                    .map_err(|e| format!("{e:#}"));
                let _ = tx.send(res);
            });
        self.setup_modal = Some(SetupModal::CheckingPlan {
            pending_project,
            release,
            rx,
        });
    }

    fn start_unity_download(&mut self, pending_project: Option<PathBuf>, plan: DownloadPlan) {
        let release = plan.release;
        let first_label = plan
            .parts
            .first()
            .map(|p| p.label.clone())
            .unwrap_or_else(|| format!("Unity {release} Editor archive"));
        let first_total = plan.parts.first().and_then(|p| p.size_bytes);
        let progress = Arc::new(Mutex::new(DownloadProgress {
            part_index: 0,
            part_count: plan.parts.len().max(1),
            part_label: first_label,
            part_bytes: 0,
            part_total_bytes: first_total,
            overall_bytes: 0,
            overall_total_bytes: plan.total_bytes,
            unpacked_files: 0,
            stage: "Starting download".into(),
        }));
        let cancel = Arc::new(AtomicBool::new(false));
        let (tx, rx) = mpsc::channel();
        let progress_bg = Arc::clone(&progress);
        let cancel_bg = Arc::clone(&cancel);
        let _ = std::thread::Builder::new()
            .name("unbound-hub-unity-download".into())
            .spawn(move || {
                let res = unbound_project::editor_archive::fetch_with_progress(
                    release,
                    |snapshot| {
                        if let Ok(mut guard) = progress_bg.lock() {
                            *guard = snapshot.clone();
                        }
                    },
                    &cancel_bg,
                )
                .map_err(|err| {
                    let cancelled = unbound_project::editor_archive::is_cancelled_error(&err)
                        || cancel_bg.load(Ordering::Relaxed);
                    (cancelled, format!("{err:#}"))
                });
                let _ = tx.send(res);
            });
        let now = Instant::now();
        self.setup_modal = Some(SetupModal::Downloading {
            pending_project,
            release,
            plan,
            progress,
            cancel,
            cancelling: false,
            last_sample_at: now,
            last_sample_bytes: 0,
            speed_bps: 0.0,
            rx,
        });
    }

    pub fn ui(&mut self, root_ui: &mut egui::Ui) {
        self.poll_background_tasks();
        let ctx = root_ui.ctx().clone();
        if self.has_active_background_work() {
            ctx.request_repaint_after(Duration::from_millis(100));
        }
        if self.theme_dirty {
            self.theme.apply_to_egui(&ctx);
            self.theme_dirty = false;
        }
        let theme = self.theme.clone();

        // Top Header Bar
        egui::Panel::top("hub_header")
            .exact_size(52.0)
            .frame(
                egui::Frame::NONE
                    .fill(theme.chrome)
                    .stroke(Stroke::new(1.0, theme.border))
                    .inner_margin(Margin::symmetric(16, 0)),
            )
            .show(root_ui, |ui| {
                ui.horizontal_centered(|ui| {
                    ui.spacing_mut().item_spacing.x = 8.0;
                    widgets::icon_widget(ui, 22.0, IconKind::Brand, theme.sem_prefab);
                    ui.label(
                        RichText::new("Unbound Hub")
                            .size(14.5)
                            .strong()
                            .color(theme.text),
                    );
                    widgets::pill_badge(
                        ui,
                        theme.input,
                        theme.text_2,
                        theme.border,
                        concat!("v", env!("CARGO_PKG_VERSION")),
                        true,
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.spacing_mut().item_spacing.x = 8.0;
                        ui.spacing_mut().button_padding = vec2(15., 8.);
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("+ New Project")
                                        .size(12.0)
                                        .strong()
                                        .color(Color32::WHITE),
                                )
                                .fill(theme.sem_play)
                                .stroke(Stroke::NONE)
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            self.section = HubSection::NewProject;
                            self.new_error = None;
                        }
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Add from Disk").size(12.0).color(theme.text),
                                )
                                .fill(theme.elevated)
                                .stroke(Stroke::new(1.0, theme.border_strong))
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            self.add_modal_open = true;
                            self.add_error = None;
                        }
                    });
                });
            });

        // Left Sidebar
        egui::Panel::left("hub_sidebar")
            .exact_size((root_ui.available_width() * 0.19).clamp(176., 250.))
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel)
                    .stroke(Stroke::new(1.0, theme.border))
                    .inner_margin(Margin::same(18)),
            )
            .show(root_ui, |ui| {
                ui.spacing_mut().item_spacing.y = 4.0;
                for (sec, label, icon) in [
                    (HubSection::Projects, "Projects", IconKind::Folder),
                    (HubSection::NewProject, "New Project", IconKind::Plus),
                    (HubSection::Installs, "Installs", IconKind::Download),
                    (HubSection::Appearance, "Appearance", IconKind::Settings),
                ] {
                    let active = self.section == sec;
                    let fill = if active {
                        theme.selected_strong
                    } else {
                        Color32::TRANSPARENT
                    };
                    let fg = if active { theme.text } else { theme.text_2 };
                    let resp = egui::Frame::NONE
                        .fill(fill)
                        .corner_radius(theme.small_radius())
                        .inner_margin(Margin::symmetric(12, 11))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 8.0;
                                widgets::icon_widget(ui, 16.0, icon, fg);
                                ui.label(RichText::new(label).size(13.5).color(fg));
                            });
                        })
                        .response
                        .interact(Sense::click());
                    if resp.hovered() && !active {
                        ui.painter()
                            .rect_filled(resp.rect, theme.small_radius(), theme.hover);
                    }
                    if resp.clicked() {
                        self.section = sec;
                    }
                }
            });

        // Main Body
        egui::CentralPanel::default()
            .frame(
                egui::Frame::NONE
                    .fill(theme.chrome)
                    .inner_margin(Margin::same(
                        if self.section == HubSection::Projects && root_ui.available_width() > 720.
                        {
                            40
                        } else {
                            22
                        },
                    )),
            )
            .show(root_ui, |ui| {
                if let Some(msg) = self.status_banner.clone() {
                    egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .stroke(Stroke::new(1.0, theme.border))
                        .corner_radius(theme.small_radius())
                        .inner_margin(Margin::symmetric(12, 8))
                        .show(ui, |ui| {
                            ui.horizontal(|ui| {
                                ui.label(RichText::new(&msg).size(11.5).color(theme.text_2));
                                ui.with_layout(
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        if ui.small_button("Dismiss").clicked() {
                                            self.status_banner = None;
                                        }
                                    },
                                );
                            });
                        });
                    ui.add_space(12.0);
                }

                match self.section {
                    HubSection::Projects => self.show_projects(ui, &theme),
                    HubSection::NewProject => self.show_new_project(ui, &theme),
                    HubSection::Installs => self.show_installs(ui, &theme),
                    HubSection::Appearance => self.show_appearance(ui, &theme),
                }
            });

        // Add Existing Project modal
        if self.add_modal_open {
            self.show_add_modal(&ctx, &theme);
        }

        // Preflight / Unity Download / .NET 10 setup modal
        if self.setup_modal.is_some() {
            self.show_setup_modal(&ctx, &theme);
        }
    }

    fn show_projects(&mut self, ui: &mut Ui, theme: &Theme) {
        let avail_w = ui.available_width().max(240.0);
        ui.set_max_width(avail_w);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new("Projects")
                    .size(24.0)
                    .strong()
                    .color(theme.text),
            );
            let search_w = (avail_w - 300.0).clamp(140.0, 280.0);
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                egui::ComboBox::from_id_salt("hub_sort")
                    .selected_text(match self.sort_mode {
                        SortMode::LastOpened => "Sort: Last Opened",
                        SortMode::Name => "Sort: Name",
                    })
                    .show_ui(ui, |ui| {
                        if ui
                            .selectable_value(
                                &mut self.sort_mode,
                                SortMode::LastOpened,
                                "Last Opened",
                            )
                            .clicked()
                        {
                            self.store.sort_by_recent();
                        }
                        if ui
                            .selectable_value(&mut self.sort_mode, SortMode::Name, "Name")
                            .clicked()
                        {
                            self.store.sort_by_name();
                        }
                    });
                ui.add_space(8.);
                ui.allocate_ui_with_layout(
                    vec2(search_w, 28.),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        widgets::search_field(ui, theme, &mut self.search_query, "Search projects");
                    },
                );
            });
        });
        ui.add_space(24.0);

        let needle = self.search_query.trim().to_ascii_lowercase();
        let entries: Vec<ProjectEntry> = self
            .store
            .projects
            .iter()
            .filter(|p| {
                needle.is_empty()
                    || p.name.to_ascii_lowercase().contains(&needle)
                    || p.path
                        .to_string_lossy()
                        .to_ascii_lowercase()
                        .contains(&needle)
            })
            .cloned()
            .collect();

        if entries.is_empty() {
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .stroke(Stroke::new(1.0, theme.border))
                .corner_radius(theme.corner_radius())
                .inner_margin(Margin::same(32))
                .show(ui, |ui| {
                    ui.set_width((avail_w - 64.0).max(160.0));
                    ui.vertical_centered(|ui| {
                        widgets::icon_widget(ui, 28.0, IconKind::Folder, theme.text_3);
                        ui.add_space(10.0);
                        ui.label(
                            RichText::new("No recent projects yet")
                                .size(14.5)
                                .strong()
                                .color(theme.text),
                        );
                        ui.add_space(6.0);
                        ui.add(
                            egui::Label::new(
                                RichText::new(
                                    "Create a new project from a template or add an existing Unity project from disk.",
                                )
                                .size(11.5)
                                .color(theme.text_2),
                            )
                            .wrap(),
                        );
                    });
                });
            return;
        }

        let mut open_target = None;
        let mut pin_target = None;
        let mut remove_target = None;
        let mut reveal_target = None;

        egui::ScrollArea::vertical()
            .auto_shrink([false, false])
            .show(ui, |ui| {
                let list_w = ui.available_width().max(240.0);
                ui.set_max_width(list_w);
                ui.spacing_mut().item_spacing.y = 0.;
                for proj in &entries {
                    let exists = *self
                        .exists_cache
                        .entry(proj.path.clone())
                        .or_insert_with(|| proj.exists_on_disk());
                    let card_inner_w = (list_w - 28.0).max(200.0);
                    let card = egui::Frame::NONE
                        .inner_margin(Margin::symmetric(14, 16))
                        .show(ui, |ui| {
                            ui.set_min_width(card_inner_w);
                            ui.set_max_width(card_inner_w);
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 10.0;
                                // Vector star pin toggle (zero missing font glyphs)
                                let star_resp = pin_star_button(ui, theme, proj.pinned)
                                    .on_hover_text(if proj.pinned {
                                        "Unpin project"
                                    } else {
                                        "Pin project"
                                    });
                                if star_resp.clicked() {
                                    pin_target = Some(proj.path.clone());
                                }

                                let wide = card_inner_w >= 620.;
                                if wide {
                                    widgets::icon_widget(
                                        ui,
                                        28.,
                                        IconKind::Prefab,
                                        theme.sem_prefab,
                                    );
                                }
                                let info_w =
                                    (card_inner_w - if wide { 340. } else { 150. }).max(100.);
                                ui.vertical(|ui| {
                                    ui.set_min_width(info_w);
                                    ui.set_max_width(info_w);
                                    ui.spacing_mut().item_spacing.y = 4.0;
                                    ui.horizontal(|ui| {
                                        ui.spacing_mut().item_spacing.x = 6.0;
                                        let title_resp = ui.add(
                                            egui::Label::new(
                                                RichText::new(&proj.name)
                                                    .size(14.0)
                                                    .strong()
                                                    .color(if exists {
                                                        theme.text
                                                    } else {
                                                        theme.text_3
                                                    }),
                                            )
                                            .truncate()
                                            .sense(Sense::click()),
                                        );
                                        if title_resp.clicked() && exists {
                                            open_target = Some(proj.path.clone());
                                        }
                                        widgets::pill_badge(
                                            ui,
                                            theme.elevated,
                                            theme.text_2,
                                            theme.border,
                                            &proj.render_pipeline,
                                            true,
                                        );
                                        if !exists {
                                            widgets::pill_badge(
                                                ui,
                                                theme.sem_err_bg,
                                                theme.sem_err,
                                                theme.sem_err,
                                                "Missing",
                                                true,
                                            );
                                        } else if !self
                                            .unity_ready_cache
                                            .get(&proj.path)
                                            .copied()
                                            .unwrap_or(true)
                                        {
                                            widgets::pill_badge(
                                                ui,
                                                theme.sem_warn_bg,
                                                theme.sem_warn,
                                                theme.sem_warn,
                                                "Setup needed",
                                                true,
                                            )
                                            .on_hover_text(
                                                "Unity reference files for this version are not installed yet — Unbound will prompt to download or locate them when opening.",
                                            );
                                        }
                                    });
                                    ui.horizontal(|ui| {
                                        ui.spacing_mut().item_spacing.x = 6.0;
                                        let rel = format_relative_time(proj.last_opened_unix);
                                        let path_str = proj.path.display().to_string();
                                        let meta = if wide {
                                            format!("{path_str}  ·  {rel}")
                                        } else {
                                            format!(
                                                "{}  ·  {rel}  ·  {path_str}",
                                                proj.unity_version
                                            )
                                        };
                                        ui.add(
                                            egui::Label::new(
                                                RichText::new(&meta).size(12.).color(theme.text_2),
                                            )
                                            .truncate(),
                                        )
                                        .on_hover_text(&path_str);
                                    });
                                });

                                if wide {
                                    ui.add_sized(
                                        vec2(132., 24.),
                                        egui::Label::new(
                                            RichText::new(&proj.unity_version).color(theme.text_2),
                                        )
                                        .truncate(),
                                    );
                                }
                                ui.with_layout(
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        ui.spacing_mut().item_spacing.x = 6.0;
                                        if ui
                                            .add_enabled(
                                                exists,
                                                egui::Button::new(
                                                    RichText::new("Open")
                                                        .size(13.0)
                                                        .strong()
                                                        .color(theme.text),
                                                )
                                                .min_size(vec2(68., 30.))
                                                .fill(theme.elevated)
                                                .stroke(Stroke::new(1.0, theme.border_strong))
                                                .corner_radius(theme.small_radius()),
                                            )
                                            .clicked()
                                        {
                                            open_target = Some(proj.path.clone());
                                        }
                                        widgets::icon_menu(
                                            ui,
                                            theme,
                                            IconKind::DotsVertical,
                                            "Project options",
                                            false,
                                            |ui| {
                                                if ui.button("Reveal").clicked() {
                                                    reveal_target = Some(proj.path.clone());
                                                    ui.close();
                                                }
                                                if ui.button("Remove from list").clicked() {
                                                    remove_target = Some(proj.path.clone());
                                                    ui.close();
                                                }
                                            },
                                        );
                                    },
                                );
                            });
                        });
                    let rect = card.response.rect;
                    ui.painter().line_segment(
                        [rect.left_bottom(), rect.right_bottom()],
                        Stroke::new(1., theme.border),
                    );
                    if card.response.hovered() {
                        ui.painter().rect_stroke(
                            card.response.rect,
                            theme.corner_radius(),
                            Stroke::new(1.0, theme.border_strong),
                            egui::StrokeKind::Inside,
                        );
                    }
                    if card.response.double_clicked() && exists {
                        open_target = Some(proj.path.clone());
                    }
                }
            });

        if let Some(p) = pin_target {
            self.store.toggle_pin(&p);
            let _ = self.store.save_default();
        }
        if let Some(p) = remove_target {
            self.store.remove_path(&p);
            self.exists_cache.remove(&p);
            let _ = self.store.save_default();
        }
        if let Some(p) = reveal_target {
            reveal_in_file_manager(&p);
        }
        if let Some(p) = open_target {
            let _ = self.store.record_opened(&p);
            let _ = self.store.save_default();
            self.request_open_project(p);
        }
    }

    fn show_new_project(&mut self, ui: &mut Ui, theme: &Theme) {
        egui::ScrollArea::vertical()
            .id_salt("hub_new_project_scroll")
            .auto_shrink([false, false])
            .show(ui, |ui| {
                let avail_w = ui.available_width().max(200.0);
                ui.set_max_width(avail_w);

                ui.label(
                    RichText::new("Create New Project")
                        .size(18.0)
                        .strong()
                        .color(theme.text),
                );
                ui.add_space(4.0);
                ui.label(
                    RichText::new(format!(
                        "Choose a project template for Unbound v{}.",
                        env!("CARGO_PKG_VERSION")
                    ))
                    .size(11.5)
                    .color(theme.text_2),
                );
                ui.add_space(14.0);

                // Responsive template cards grid strictly inside avail_w (zero right-edge clipping)
                ui.label(
                    RichText::new("Template")
                        .size(11.0)
                        .strong()
                        .color(theme.text_3),
                );
                ui.add_space(6.0);

                let cols = if avail_w >= 760.0 {
                    3
                } else if avail_w >= 460.0 {
                    2
                } else {
                    1
                };
                let gap = 12.0;
                let card_w = ((avail_w - gap * (cols as f32 - 1.0)) / cols as f32)
                    .floor()
                    .max(180.0);
                let inner_w = (card_w - 28.0).max(120.0);

                for (row_idx, row) in ProjectTemplate::ALL.chunks(cols).enumerate() {
                    if row_idx > 0 {
                        ui.add_space(gap);
                    }
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = gap;
                        for &tpl in row {
                            let selected = self.new_template == tpl;
                            let fill = if selected {
                                theme.selected_strong
                            } else {
                                theme.panel_alt
                            };
                            let stroke = Stroke::new(
                                if selected { 1.5 } else { 1.0 },
                                if selected {
                                    theme.sem_prefab
                                } else {
                                    theme.border
                                },
                            );
                            let description = ui.painter().layout(
                                tpl.description().into(),
                                egui::FontId::proportional(12.),
                                theme.text_2,
                                inner_w,
                            );
                            let (rect, resp) = ui.allocate_exact_size(
                                vec2(card_w, 112f32.max(62. + description.size().y)),
                                Sense::click(),
                            );
                            let resp = resp.on_hover_cursor(egui::CursorIcon::PointingHand);
                            let painter = ui.painter_at(rect);
                            painter.rect(
                                rect,
                                theme.corner_radius(),
                                fill,
                                stroke,
                                egui::StrokeKind::Inside,
                            );
                            let icon = match tpl {
                                ProjectTemplate::ThreeDBuiltIn => IconKind::Cube,
                                ProjectTemplate::TwoDBuiltIn => IconKind::Texture,
                                ProjectTemplate::ThreeDUrp => IconKind::Prefab,
                                ProjectTemplate::TwoDUrp => IconKind::Layers,
                                ProjectTemplate::Empty => IconKind::Asset,
                            };
                            widgets::paint_icon(
                                &painter,
                                egui::Rect::from_min_size(
                                    rect.min + vec2(14., 13.),
                                    vec2(22., 22.),
                                ),
                                icon,
                                if selected {
                                    theme.text
                                } else {
                                    theme.sem_prefab
                                },
                            );
                            painter.text(
                                rect.min + vec2(45., 24.),
                                egui::Align2::LEFT_CENTER,
                                tpl.title(),
                                egui::FontId::proportional(14.),
                                theme.text,
                            );
                            if selected {
                                widgets::paint_icon(
                                    &painter,
                                    egui::Rect::from_min_size(
                                        rect.right_top() + vec2(-30., 16.),
                                        vec2(16., 16.),
                                    ),
                                    IconKind::Check,
                                    theme.text,
                                );
                            }
                            painter.galley(rect.min + vec2(14., 47.), description, theme.text_2);
                            if resp.hovered() && !selected {
                                ui.painter().rect_stroke(
                                    resp.rect,
                                    theme.corner_radius(),
                                    Stroke::new(1.0, theme.border_strong),
                                    egui::StrokeKind::Inside,
                                );
                            }
                            if resp.clicked() {
                                self.new_template = tpl;
                            }
                        }
                    });
                }

                ui.add_space(18.0);
                let form_inner_w = (avail_w - 30.0).max(160.0);
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border))
                    .corner_radius(theme.corner_radius())
                    .inner_margin(Margin::same(14))
                    .show(ui, |ui| {
                        ui.set_min_width(form_inner_w);
                        ui.set_max_width(form_inner_w);
                        ui.spacing_mut().item_spacing.y = 8.0;
                        widgets::property_row(ui, theme, "Project Name", false, |ui| {
                            let w = ui.available_width().max(100.0);
                            ui.add(
                                egui::TextEdit::singleline(&mut self.new_name)
                                    .desired_width(w)
                                    .clip_text(true),
                            );
                        });
                        widgets::property_row(ui, theme, "Location", false, |ui| {
                            let w = (ui.available_width() - 84.0).max(80.0);
                            ui.add(
                                egui::TextEdit::singleline(&mut self.new_location)
                                    .desired_width(w)
                                    .clip_text(true),
                            );
                            let picker_busy = self.folder_picker_rx.is_some();
                            if ui
                                .add_enabled(
                                    !picker_busy,
                                    egui::Button::new(if picker_busy {
                                        "Opening..."
                                    } else {
                                        "Browse..."
                                    }),
                                )
                                .clicked()
                            {
                                self.start_folder_pick(
                                    FolderPickTarget::NewProjectLocation,
                                    "Select Project Parent Folder",
                                );
                            }
                        });
                        widgets::property_row(ui, theme, "Engine", false, |ui| {
                            ui.label(
                                RichText::new(format!("Unbound v{}", env!("CARGO_PKG_VERSION")))
                                    .size(12.0)
                                    .monospace()
                                    .color(theme.text),
                            );
                        });
                        let preview_path =
                            sanitize_user_path(&self.new_location).join(self.new_name.trim());
                        let preview_str = preview_path.display().to_string();
                        widgets::property_row(ui, theme, "Target Folder", false, |ui| {
                            ui.add(
                                egui::Label::new(
                                    RichText::new(&preview_str)
                                        .size(11.5)
                                        .monospace()
                                        .color(theme.text_3),
                                )
                                .truncate(),
                            )
                            .on_hover_text(&preview_str);
                        });
                    });

                if let Some(err) = &self.new_error {
                    ui.add_space(10.0);
                    ui.colored_label(theme.sem_err, err);
                }

                ui.add_space(14.0);
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 8.0;
                    if ui
                        .add(
                            egui::Button::new(
                                RichText::new("Create Project & Open")
                                    .size(12.5)
                                    .strong()
                                    .color(theme.bg),
                            )
                            .fill(theme.text)
                            .stroke(Stroke::NONE)
                            .corner_radius(theme.small_radius()),
                        )
                        .clicked()
                    {
                        let parent = sanitize_user_path(&self.new_location);
                        match scaffold_project(
                            &parent,
                            &self.new_name,
                            &self.new_version,
                            self.new_template,
                        ) {
                            Ok(created) => {
                                let _ = self.store.record_opened(&created);
                                let _ = self.store.save_default();
                                self.refresh_exists_cache();
                                self.request_open_project(created);
                            }
                            Err(e) => {
                                self.new_error = Some(e.to_string());
                            }
                        }
                    }
                    if ui.button("Cancel").clicked() {
                        self.section = HubSection::Projects;
                    }
                });
            });
    }

    fn show_installs(&mut self, ui: &mut Ui, theme: &Theme) {
        let picker_busy = self.folder_picker_rx.is_some();
        ui.horizontal(|ui| {
            ui.label(
                RichText::new("Detected Installs & Cached Releases")
                    .size(18.0)
                    .strong()
                    .color(theme.text),
            );
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.spacing_mut().item_spacing.x = 8.0;
                if ui.button("Refresh").clicked() {
                    self.installs = detect_installed_editors();
                    self.refresh_unity_ready_cache();
                }
                if ui
                    .add_enabled(
                        !picker_busy,
                        egui::Button::new(if picker_busy {
                            "Opening..."
                        } else {
                            "Locate Existing Unity..."
                        }),
                    )
                    .clicked()
                {
                    self.start_folder_pick(
                        FolderPickTarget::LocateUnity,
                        "Select Unity Editor Installation Folder",
                    );
                }
            });
        });
        ui.add_space(10.0);

        // Optional user-configured custom Unity path (validity cached in `refresh_unity_ready_cache`).
        let mut clear_custom = false;
        if let Some(custom_path) = self.store.custom_unity_path.clone() {
            let valid = self.custom_unity_valid;
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .stroke(Stroke::new(
                    1.0,
                    if valid { theme.border } else { theme.sem_err },
                ))
                .corner_radius(theme.corner_radius())
                .inner_margin(Margin::symmetric(12, 8))
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        ui.label(
                            RichText::new("Custom Unity Installation")
                                .size(13.0)
                                .strong()
                                .color(theme.text),
                        );
                        widgets::pill_badge(
                            ui,
                            if valid {
                                theme.elevated
                            } else {
                                theme.sem_err_bg
                            },
                            if valid { theme.text_2 } else { theme.sem_err },
                            if valid { theme.border } else { theme.sem_err },
                            if valid { "Custom Path" } else { "Invalid" },
                            true,
                        );
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            if ui.small_button("Clear").clicked() {
                                clear_custom = true;
                            }
                            ui.add(
                                egui::Label::new(
                                    RichText::new(custom_path.display().to_string())
                                        .size(10.5)
                                        .monospace()
                                        .color(theme.text_3),
                                )
                                .truncate(),
                            );
                        });
                    });
                });
            ui.add_space(8.0);
        }
        if clear_custom {
            self.store.custom_unity_path = None;
            let _ = self.store.save_default();
            self.refresh_unity_ready_cache();
        }

        // Offer a one-click download when no 6000.0 release is detected.
        let default_release = default_unity_version();
        let default_family_prefix = format!("{}.{}.", default_release.major, default_release.minor);
        let has_default_install = self
            .installs
            .iter()
            .any(|i| i.version.starts_with(&default_family_prefix))
            || self.custom_unity_valid;
        if !has_default_install {
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .stroke(Stroke::new(1.0, theme.border_strong))
                .corner_radius(theme.corner_radius())
                .inner_margin(Margin::same(16))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 10.0;
                        widgets::icon_widget(ui, 20.0, IconKind::Download, theme.sem_play);
                        ui.vertical(|ui| {
                            ui.label(
                                RichText::new(format!("Unity {default_release} Reference Files"))
                                    .size(13.5)
                                    .strong()
                                    .color(theme.text),
                            );
                            ui.add_space(2.0);
                            ui.add(
                                egui::Label::new(
                                    RichText::new(
                                        "No Unity 6000.0 installation was detected. Unbound reads Unity's reference assemblies, built-in packages, and default shaders (read-only; the Unity Editor is never executed).",
                                    )
                                    .size(11.5)
                                    .color(theme.text_2),
                                )
                                .wrap(),
                            );
                        });
                    });
                    ui.add_space(10.0);
                    ui.horizontal(|ui| {
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new(format!("Download Unity {default_release} Files"))
                                        .size(12.0)
                                        .strong()
                                        .color(Color32::WHITE),
                                )
                                .fill(theme.sem_play)
                                .stroke(Stroke::NONE)
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            self.start_unity_plan_check(None, default_release);
                        }
                        if ui
                            .add_enabled(!picker_busy, egui::Button::new("Locate Existing Unity..."))
                            .clicked()
                        {
                            self.start_folder_pick(
                                FolderPickTarget::LocateUnity,
                                "Select Unity Editor Installation Folder",
                            );
                        }
                    });
                });
            ui.add_space(12.0);
        }

        if self.installs.is_empty() {
            if has_default_install {
                ui.label(
                    RichText::new(
                        "No Unity Hub installs or cached Unbound reference releases detected.",
                    )
                    .color(theme.text_2),
                );
            }
            return;
        }
        egui::ScrollArea::vertical().show(ui, |ui| {
            for inst in &self.installs {
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border))
                    .corner_radius(theme.corner_radius())
                    .inner_margin(Margin::symmetric(12, 8))
                    .show(ui, |ui| {
                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new(&inst.version)
                                    .size(13.0)
                                    .strong()
                                    .color(theme.text),
                            );
                            widgets::pill_badge(
                                ui,
                                theme.elevated,
                                theme.text_2,
                                theme.border,
                                inst.source,
                                true,
                            );
                            ui.with_layout(
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    ui.add(
                                        egui::Label::new(
                                            RichText::new(inst.path.display().to_string())
                                                .size(10.5)
                                                .monospace()
                                                .color(theme.text_3),
                                        )
                                        .truncate(),
                                    );
                                },
                            );
                        });
                    });
                ui.add_space(6.0);
            }
        });
    }

    fn show_appearance(&mut self, ui: &mut Ui, theme: &Theme) {
        ui.label(
            RichText::new("Appearance & Themes")
                .size(18.0)
                .strong()
                .color(theme.text),
        );
        ui.add_space(10.0);
        ui.horizontal(|ui| {
            for preset in ThemePreset::ALL {
                let active = self.theme.preset == Some(preset);
                let btn = egui::Button::new(
                    RichText::new(preset.display_name())
                        .size(12.0)
                        .color(if active { theme.bg } else { theme.text }),
                )
                .fill(if active { theme.text } else { theme.elevated })
                .stroke(Stroke::new(1.0, theme.border_strong))
                .corner_radius(theme.small_radius());
                if ui.add(btn).clicked() {
                    self.theme = Theme::from_preset(preset);
                    self.theme_dirty = true;
                }
            }
        });

        ui.add_space(14.0);
        ui.label(
            RichText::new("Custom JSON Theme")
                .size(12.0)
                .strong()
                .color(theme.text),
        );
        ui.horizontal(|ui| {
            ui.add(egui::TextEdit::singleline(&mut self.custom_theme_path).desired_width(360.0));
            if ui.button("Load JSON").clicked() {
                match ThemeSpec::load_from_file(Path::new(&self.custom_theme_path)) {
                    Ok(spec) => {
                        self.theme = Theme::from_spec(spec);
                        self.theme_dirty = true;
                        self.status_banner = Some("Loaded custom JSON theme.".into());
                    }
                    Err(e) => {
                        self.status_banner = Some(format!("Failed to load theme: {e}"));
                    }
                }
            }
            if ui.button("Export Current").clicked() {
                match self
                    .theme
                    .spec
                    .save_to_file(Path::new(&self.custom_theme_path))
                {
                    Ok(()) => {
                        self.status_banner =
                            Some(format!("Exported theme to {}", self.custom_theme_path));
                    }
                    Err(e) => {
                        self.status_banner = Some(format!("Failed to export theme: {e}"));
                    }
                }
            }
        });
    }

    fn show_add_modal(&mut self, ctx: &egui::Context, theme: &Theme) {
        let mut open = self.add_modal_open;
        let picker_busy = self.folder_picker_rx.is_some();
        let mut trigger_browse = false;
        let mut add_only = false;
        let mut add_and_open = false;

        let screen = ctx.viewport_rect();
        egui::Area::new(egui::Id::NULL.with("hub_add_modal_backdrop"))
            .order(egui::Order::Foreground)
            .fade_in(false)
            .fixed_pos(screen.min)
            .show(ctx, |ui| {
                let (rect, resp) = ui.allocate_exact_size(screen.size(), Sense::click());
                ui.painter().rect_filled(
                    rect,
                    CornerRadius::ZERO,
                    Color32::from_black_alpha(if theme.dark_mode { 160 } else { 85 }),
                );
                if resp.clicked() {
                    open = false;
                }
            });

        let modal_w = (screen.width() - 64.0).clamp(360.0, 480.0);
        egui::Area::new(egui::Id::NULL.with("hub_add_modal_dialog"))
            .order(egui::Order::Tooltip)
            .fade_in(false)
            .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .show(ctx, |ui| {
                egui::Frame::NONE
                    .fill(theme.elevated)
                    .stroke(Stroke::new(1.0, theme.border_strong))
                    .corner_radius(CornerRadius::same(8))
                    .shadow(egui::Shadow {
                        offset: [0, 12],
                        blur: 32,
                        spread: 0,
                        color: Color32::from_black_alpha(if theme.dark_mode { 180 } else { 70 }),
                    })
                    .inner_margin(Margin::same(20))
                    .show(ui, |ui| {
                        ui.set_width(modal_w);
                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new("Add Project from Disk")
                                    .size(16.0)
                                    .strong()
                                    .color(theme.text),
                            );
                            ui.with_layout(
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    if ui.small_button("Close").clicked() {
                                        open = false;
                                    }
                                },
                            );
                        });
                        ui.add_space(8.0);
                        ui.label(
                            RichText::new(
                                "Select a folder containing Assets/ and ProjectSettings/:",
                            )
                            .size(11.5)
                            .color(theme.text_2),
                        );
                        ui.add_space(6.0);
                        ui.horizontal(|ui| {
                            let input_w = (modal_w - 104.0).max(180.0);
                            ui.add(
                                egui::TextEdit::singleline(&mut self.add_path_input)
                                    .desired_width(input_w),
                            );
                            if ui
                                .add_enabled(
                                    !picker_busy,
                                    egui::Button::new(if picker_busy {
                                        "Opening..."
                                    } else {
                                        "Browse..."
                                    }),
                                )
                                .clicked()
                            {
                                trigger_browse = true;
                            }
                        });
                        if let Some(err) = &self.add_error {
                            ui.add_space(6.0);
                            ui.add(
                                egui::Label::new(
                                    RichText::new(err).size(11.5).color(theme.sem_err),
                                )
                                .wrap(),
                            );
                        }
                        ui.add_space(14.0);
                        ui.horizontal(|ui| {
                            ui.spacing_mut().item_spacing.x = 8.0;
                            ui.spacing_mut().button_padding = vec2(12., 6.);
                            if ui.button("Add Project").clicked() {
                                add_only = true;
                            }
                            if ui
                                .add(
                                    egui::Button::new(
                                        RichText::new("Add & Open")
                                            .size(12.0)
                                            .strong()
                                            .color(Color32::WHITE),
                                    )
                                    .fill(theme.sem_play)
                                    .stroke(Stroke::NONE)
                                    .corner_radius(theme.small_radius()),
                                )
                                .clicked()
                            {
                                add_and_open = true;
                            }
                        });
                    });
            });
        self.add_modal_open = open;

        if trigger_browse {
            self.start_folder_pick(FolderPickTarget::AddProject, "Add Existing Unity Project");
        }
        if add_only || add_and_open {
            let p = sanitize_user_path(&self.add_path_input);
            match self.store.record_opened(&p) {
                Ok(entry) => {
                    let _ = self.store.save_default();
                    self.refresh_exists_cache();
                    self.add_modal_open = false;
                    self.add_error = None;
                    if add_and_open {
                        self.request_open_project(entry.path);
                    }
                }
                Err(e) => {
                    self.add_error = Some(e);
                }
            }
        }
    }

    fn show_setup_modal(&mut self, ctx: &egui::Context, theme: &Theme) {
        enum ModalAction {
            None,
            Dismiss,
            OpenDotnetUrl,
            RecheckDotnet(Option<PathBuf>),
            StartDownload(Option<PathBuf>, DownloadPlan),
            LocateUnity,
            CancelDownload,
            RetryPlan(Option<PathBuf>, UnityVersion),
        }

        let picker_busy = self.folder_picker_rx.is_some();
        let mut action = ModalAction::None;

        let title = match self.setup_modal.as_ref() {
            Some(SetupModal::DotnetMissing { .. }) => ".NET 10 Runtime Required".to_string(),
            Some(SetupModal::CheckingPlan { release, .. }) => {
                format!("Checking Unity {release} Packages")
            }
            Some(SetupModal::UnityConsent { plan, .. }) => {
                format!("Unity {} Files Required", plan.release)
            }
            Some(SetupModal::Downloading { release, .. }) => {
                format!("Downloading Unity {release} Files")
            }
            Some(SetupModal::UnityError { .. }) => "Unity Setup Error".to_string(),
            None => return,
        };

        let screen = ctx.viewport_rect();
        egui::Area::new(egui::Id::NULL.with("hub_setup_modal_backdrop"))
            .order(egui::Order::Foreground)
            .fade_in(false)
            .fixed_pos(screen.min)
            .show(ctx, |ui| {
                let (rect, _) = ui.allocate_exact_size(screen.size(), Sense::click());
                ui.painter().rect_filled(
                    rect,
                    CornerRadius::ZERO,
                    Color32::from_black_alpha(if theme.dark_mode { 160 } else { 85 }),
                );
            });

        let modal_w = (screen.width() - 64.0).clamp(380.0, 540.0);
        egui::Area::new(egui::Id::NULL.with("hub_setup_modal_dialog"))
            .order(egui::Order::Tooltip)
            .fade_in(false)
            .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .show(ctx, |ui| {
                egui::Frame::NONE
                    .fill(theme.elevated)
                    .stroke(Stroke::new(1.0, theme.border_strong))
                    .corner_radius(CornerRadius::same(8))
                    .shadow(egui::Shadow {
                        offset: [0, 12],
                        blur: 32,
                        spread: 0,
                        color: Color32::from_black_alpha(if theme.dark_mode { 180 } else { 70 }),
                    })
                    .inner_margin(Margin::same(20))
                    .show(ui, |ui| {
                        ui.set_width(modal_w);
                        ui.label(
                            RichText::new(&title)
                                .size(16.0)
                                .strong()
                                .color(theme.text),
                        );
                        ui.add_space(10.0);
                        match self.setup_modal.as_mut() {
                Some(SetupModal::DotnetMissing {
                    pending_project,
                    error,
                }) => {
                    ui.horizontal(|ui| {
                        widgets::icon_widget(ui, 20.0, IconKind::Warning, theme.sem_warn);
                        ui.add(
                            egui::Label::new(
                                RichText::new(
                                    "Unbound requires the .NET 10 Runtime to compile and run Unity C# scripts.",
                                )
                                .size(13.0)
                                .strong()
                                .color(theme.text),
                            )
                            .wrap(),
                        );
                    });
                    ui.add_space(10.0);
                    egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .stroke(Stroke::new(1.0, theme.border))
                        .corner_radius(theme.small_radius())
                        .inner_margin(Margin::same(12))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.label(
                                RichText::new(DOTNET_DOWNLOAD_URL)
                                    .size(11.5)
                                    .monospace()
                                    .color(theme.sem_prefab),
                            );
                            ui.add_space(6.0);
                            ui.add(
                                egui::Label::new(
                                    RichText::new(error.as_str()).size(11.0).color(theme.text_3),
                                )
                                .wrap(),
                            );
                        });
                    ui.add_space(16.0);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 8.0;
                        ui.spacing_mut().button_padding = vec2(12., 6.);
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Open Download Page")
                                        .size(12.0)
                                        .strong()
                                        .color(Color32::WHITE),
                                )
                                .fill(theme.sem_play)
                                .stroke(Stroke::NONE)
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            action = ModalAction::OpenDotnetUrl;
                        }
                        if ui.button("Re-check").clicked() {
                            action = ModalAction::RecheckDotnet(pending_project.clone());
                        }
                        if ui.button("Cancel").clicked() {
                            action = ModalAction::Dismiss;
                        }
                    });
                }
                Some(SetupModal::CheckingPlan { release, .. }) => {
                    ui.horizontal(|ui| {
                        ui.spinner();
                        ui.add_space(8.0);
                        ui.label(
                            RichText::new(format!("Checking Unity {release} packages..."))
                                .size(13.0)
                                .color(theme.text),
                        );
                    });
                    ui.add_space(16.0);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().button_padding = vec2(12., 6.);
                        if ui.button("Cancel").clicked() {
                            action = ModalAction::Dismiss;
                        }
                    });
                }
                Some(SetupModal::UnityConsent {
                    pending_project,
                    plan,
                    locate_error,
                }) => {
                    ui.add(
                        egui::Label::new(
                            RichText::new(
                                "Unbound reads Unity's reference assemblies, built-in packages, resources, and default shaders (read-only; the Unity Editor is never executed).",
                            )
                            .size(12.5)
                            .color(theme.text_2),
                        )
                        .wrap(),
                    );
                    ui.add_space(12.0);
                    egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .stroke(Stroke::new(1.0, theme.border))
                        .corner_radius(theme.small_radius())
                        .inner_margin(Margin::same(12))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.label(
                                RichText::new("Packages to download")
                                    .size(11.0)
                                    .strong()
                                    .color(theme.text_3),
                            );
                            ui.add_space(6.0);
                            for part in &plan.parts {
                                ui.horizontal(|ui| {
                                    ui.label(
                                        RichText::new(&part.label).size(12.0).color(theme.text),
                                    );
                                    ui.with_layout(
                                        egui::Layout::right_to_left(egui::Align::Center),
                                        |ui| {
                                            let sz = part
                                                .size_bytes
                                                .map(format_bytes)
                                                .unwrap_or_else(|| "Unknown size".into());
                                            ui.label(
                                                RichText::new(sz)
                                                    .size(11.5)
                                                    .monospace()
                                                    .color(theme.text_2),
                                            );
                                        },
                                    );
                                });
                            }
                            if let Some(total) = plan.total_bytes
                                && total > 0
                            {
                                ui.add_space(4.0);
                                ui.separator();
                                ui.add_space(4.0);
                                ui.horizontal(|ui| {
                                    ui.label(
                                        RichText::new("Total download")
                                            .size(12.0)
                                            .strong()
                                            .color(theme.text),
                                    );
                                    ui.with_layout(
                                        egui::Layout::right_to_left(egui::Align::Center),
                                        |ui| {
                                            ui.label(
                                                RichText::new(format_bytes(total))
                                                    .size(12.0)
                                                    .strong()
                                                    .monospace()
                                                    .color(theme.text),
                                            );
                                        },
                                    );
                                });
                            }
                            ui.add_space(8.0);
                            ui.label(
                                RichText::new("Cache destination")
                                    .size(10.5)
                                    .color(theme.text_3),
                            );
                            let dest_str = plan.target_dir.display().to_string();
                            ui.add(
                                egui::Label::new(
                                    RichText::new(&dest_str)
                                        .size(10.5)
                                        .monospace()
                                        .color(theme.text_2),
                                )
                                .wrap(),
                            );
                        });
                    ui.add_space(10.0);
                    ui.add(
                        egui::Label::new(
                            RichText::new(
                                "Unity's files are downloaded directly from Unity's servers and remain subject to Unity's terms.",
                            )
                            .size(11.0)
                            .color(theme.text_3),
                        )
                        .wrap(),
                    );
                    if let Some(err) = locate_error {
                        ui.add_space(8.0);
                        ui.add(
                            egui::Label::new(
                                RichText::new(err.as_str()).size(11.5).color(theme.sem_err),
                            )
                            .wrap(),
                        );
                    }
                    ui.add_space(16.0);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 8.0;
                        ui.spacing_mut().button_padding = vec2(12., 6.);
                        let primary_label = if pending_project.is_some() {
                            "Download & Open"
                        } else {
                            "Download Files"
                        };
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new(primary_label)
                                        .size(12.5)
                                        .strong()
                                        .color(Color32::WHITE),
                                )
                                .fill(theme.sem_play)
                                .stroke(Stroke::NONE)
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            action =
                                ModalAction::StartDownload(pending_project.clone(), plan.clone());
                        }
                        if ui
                            .add_enabled(
                                !picker_busy,
                                egui::Button::new(if picker_busy {
                                    "Opening..."
                                } else {
                                    "Locate Existing Unity..."
                                }),
                            )
                            .clicked()
                        {
                            action = ModalAction::LocateUnity;
                        }
                        if ui.button("Cancel").clicked() {
                            action = ModalAction::Dismiss;
                        }
                    });
                }
                Some(SetupModal::Downloading {
                    plan,
                    progress,
                    cancelling,
                    speed_bps,
                    ..
                }) => {
                    let snap = progress.lock().ok().map(|p| p.clone());
                    let (
                        part_idx,
                        part_count,
                        part_label,
                        overall_bytes,
                        overall_total,
                        unpacked,
                        stage,
                    ) = match snap {
                        Some(p) => (
                            p.part_index + 1,
                            p.part_count.max(1),
                            p.part_label,
                            p.overall_bytes,
                            p.overall_total_bytes,
                            p.unpacked_files,
                            p.stage,
                        ),
                        None => (
                            1,
                            plan.parts.len().max(1),
                            format!("Unity {} Editor archive", plan.release),
                            0,
                            plan.total_bytes,
                            0,
                            "Downloading".into(),
                        ),
                    };

                    ui.label(
                        RichText::new(format!("{stage} {part_label} ({part_idx}/{part_count})"))
                            .size(12.5)
                            .strong()
                            .color(theme.text),
                    );
                    ui.add_space(10.0);

                    if let Some(total) = overall_total.filter(|&t| t > 0) {
                        let frac = (overall_bytes as f32 / total as f32).clamp(0.0, 1.0);
                        ui.add(
                            egui::ProgressBar::new(frac)
                                .desired_height(18.0)
                                .fill(theme.sem_play)
                                .corner_radius(theme.small_radius())
                                .text(format!("{:.0}%", frac * 100.0)),
                        );
                    } else {
                        ui.horizontal(|ui| {
                            ui.spinner();
                            ui.label(
                                RichText::new("Streaming archive...")
                                    .size(11.5)
                                    .color(theme.text_2),
                            );
                        });
                    }
                    ui.add_space(10.0);

                    let mut stats = Vec::new();
                    if let Some(total) = overall_total.filter(|&t| t > 0) {
                        stats.push(format!(
                            "{} / {}",
                            format_bytes(overall_bytes),
                            format_bytes(total)
                        ));
                    } else {
                        stats.push(format_bytes(overall_bytes));
                    }
                    if *speed_bps >= 1024.0 {
                        stats.push(format_speed(*speed_bps));
                    }
                    stats.push(format!("{unpacked} files unpacked"));

                    ui.label(
                        RichText::new(stats.join("  ·  "))
                            .size(11.5)
                            .monospace()
                            .color(theme.text_2),
                    );
                    ui.add_space(6.0);
                    ui.add(
                        egui::Label::new(
                            RichText::new(plan.target_dir.display().to_string())
                                .size(10.5)
                                .monospace()
                                .color(theme.text_3),
                        )
                        .truncate(),
                    );
                    ui.add_space(16.0);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().button_padding = vec2(12., 6.);
                        if ui
                            .add_enabled(
                                !*cancelling,
                                egui::Button::new(if *cancelling {
                                    "Cancelling..."
                                } else {
                                    "Cancel"
                                }),
                            )
                            .clicked()
                        {
                            action = ModalAction::CancelDownload;
                        }
                    });
                }
                Some(SetupModal::UnityError {
                    pending_project,
                    release,
                    message,
                }) => {
                    ui.horizontal(|ui| {
                        widgets::icon_widget(ui, 20.0, IconKind::Error, theme.sem_err);
                        ui.label(
                            RichText::new(format!("Could not prepare Unity {release} files"))
                                .size(13.0)
                                .strong()
                                .color(theme.text),
                        );
                    });
                    ui.add_space(10.0);
                    egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .stroke(Stroke::new(1.0, theme.border))
                        .corner_radius(theme.small_radius())
                        .inner_margin(Margin::same(12))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.add(
                                egui::Label::new(
                                    RichText::new(message.as_str())
                                        .size(11.5)
                                        .color(theme.sem_err),
                                )
                                .wrap(),
                            );
                        });
                    ui.add_space(16.0);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 8.0;
                        ui.spacing_mut().button_padding = vec2(12., 6.);
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Retry")
                                        .size(12.0)
                                        .strong()
                                        .color(Color32::WHITE),
                                )
                                .fill(theme.sem_play)
                                .stroke(Stroke::NONE)
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            action = ModalAction::RetryPlan(pending_project.clone(), *release);
                        }
                        if ui
                            .add_enabled(
                                !picker_busy,
                                egui::Button::new(if picker_busy {
                                    "Opening..."
                                } else {
                                    "Locate Existing Unity..."
                                }),
                            )
                            .clicked()
                        {
                            action = ModalAction::LocateUnity;
                        }
                        if ui.button("Cancel").clicked() {
                            action = ModalAction::Dismiss;
                        }
                    });
                }
                None => {}
                        }
                    });
            });

        match action {
            ModalAction::None => {}
            ModalAction::Dismiss => {
                self.setup_modal = None;
            }
            ModalAction::OpenDotnetUrl => {
                open_url_in_browser(DOTNET_DOWNLOAD_URL);
            }
            ModalAction::RecheckDotnet(pending_project) => {
                let check = self
                    .dotnet_checker
                    .as_ref()
                    .map(|f| f())
                    .unwrap_or_else(|| Ok(PathBuf::new()));
                match check {
                    Ok(_) => {
                        self.setup_modal = None;
                        if let Some(project_path) = pending_project {
                            self.request_open_project(project_path);
                        }
                    }
                    Err(error) => {
                        self.setup_modal = Some(SetupModal::DotnetMissing {
                            pending_project,
                            error,
                        });
                    }
                }
            }
            ModalAction::StartDownload(pending_project, plan) => {
                self.start_unity_download(pending_project, plan);
            }
            ModalAction::LocateUnity => {
                self.start_folder_pick(
                    FolderPickTarget::LocateUnity,
                    "Select Unity Editor Installation Folder",
                );
            }
            ModalAction::CancelDownload => {
                if let Some(SetupModal::Downloading {
                    cancel, cancelling, ..
                }) = &mut self.setup_modal
                {
                    cancel.store(true, Ordering::Relaxed);
                    *cancelling = true;
                }
            }
            ModalAction::RetryPlan(pending_project, release) => {
                self.start_unity_plan_check(pending_project, release);
            }
        }
    }
}

fn default_unity_version() -> UnityVersion {
    unbound_compat::DEFAULT_RELEASE
        .parse()
        .expect("DEFAULT_RELEASE is a valid UnityVersion")
}

fn resolve_project_versions(project_dir: &Path) -> (UnityVersion, UnityVersion) {
    let project_ver = read_project_version(project_dir)
        .and_then(|v| v.parse::<UnityVersion>().ok())
        .unwrap_or_else(default_unity_version);
    let profile_release = unbound_compat::Profile::for_version(project_ver)
        .map(|p| p.release())
        .unwrap_or_else(|_| default_unity_version());
    (project_ver, profile_release)
}

fn has_explicit_unity_env() -> bool {
    std::env::var_os("UNBOUND_UNITY").is_some_and(|v| !v.is_empty())
}

fn effective_custom_unity<'a>(
    custom_unity: Option<&'a Path>,
    explicit_unity_env: bool,
) -> Option<&'a Path> {
    if explicit_unity_env {
        None
    } else {
        custom_unity
    }
}

fn check_project_unity_ready(unity_version: &str, custom_unity: Option<&Path>) -> bool {
    let project_ver = unity_version
        .parse::<UnityVersion>()
        .unwrap_or_else(|_| default_unity_version());
    if let Some(custom) = effective_custom_unity(custom_unity, has_explicit_unity_env())
        && unbound_project::UnityInstall::at(custom, project_ver).is_ok()
    {
        return true;
    }
    let profile_release = unbound_compat::Profile::for_version(project_ver)
        .map(|p| p.release())
        .unwrap_or_else(|_| default_unity_version());
    unbound_project::UnityInstall::find_existing(project_ver, profile_release)
        .ok()
        .flatten()
        .is_some()
}

fn format_bytes(bytes: u64) -> String {
    if bytes >= 1_000_000_000 {
        format!("{:.2} GB", bytes as f64 / 1e9)
    } else if bytes >= 1_000_000 {
        format!("{:.1} MB", bytes as f64 / 1e6)
    } else if bytes >= 1_000 {
        format!("{:.0} KB", bytes as f64 / 1e3)
    } else {
        format!("{bytes} B")
    }
}

fn format_speed(bytes_per_sec: f64) -> String {
    if bytes_per_sec >= 1e6 {
        format!("{:.1} MB/s", bytes_per_sec / 1e6)
    } else if bytes_per_sec >= 1e3 {
        format!("{:.0} KB/s", bytes_per_sec / 1e3)
    } else {
        format!("{:.0} B/s", bytes_per_sec)
    }
}

/// Crisp vector 5-point star toggle button for pinning projects (zero missing font glyphs).
fn pin_star_button(ui: &mut Ui, theme: &Theme, pinned: bool) -> egui::Response {
    let (rect, resp) = ui.allocate_exact_size(vec2(22.0, 22.0), Sense::click());
    if ui.is_rect_visible(rect) {
        if resp.hovered() {
            ui.painter()
                .rect_filled(rect, CornerRadius::same(4), theme.hover);
        }
        widgets::paint_icon(
            ui.painter(),
            rect.shrink(3.),
            IconKind::Star,
            if pinned {
                theme.sem_warn
            } else if resp.hovered() {
                theme.text
            } else {
                theme.text_3
            },
        );
    }
    resp
}

fn pick_folder_native(prompt: &str) -> Option<PathBuf> {
    #[cfg(target_os = "windows")]
    {
        use windows::{
            Win32::{
                Foundation::RPC_E_CHANGED_MODE,
                System::Com::{
                    CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance,
                    CoInitializeEx, CoTaskMemFree, CoUninitialize,
                },
                UI::Shell::{
                    FOS_FORCEFILESYSTEM, FOS_PATHMUSTEXIST, FOS_PICKFOLDERS, FileOpenDialog,
                    IFileOpenDialog, SIGDN_FILESYSPATH,
                },
            },
            core::HSTRING,
        };
        unsafe {
            let hr = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
            let need_uninit = hr.is_ok();
            if hr.is_err() && hr != RPC_E_CHANGED_MODE {
                return None;
            }
            struct ComGuard(bool);
            impl Drop for ComGuard {
                fn drop(&mut self) {
                    if self.0 {
                        unsafe { CoUninitialize() };
                    }
                }
            }
            // Declared before all COM interfaces so Rust drops `dialog` and `item` before
            // `CoUninitialize` runs on every return path (success, cancel, or error).
            let _com_guard = ComGuard(need_uninit);

            let dialog: IFileOpenDialog =
                CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER).ok()?;
            let opts = dialog.GetOptions().ok()?;
            dialog
                .SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST)
                .ok()?;
            let title = HSTRING::from(prompt);
            let _ = dialog.SetTitle(&title);
            if dialog.Show(None).is_err() {
                return None;
            }
            let item = dialog.GetResult().ok()?;
            let raw = item.GetDisplayName(SIGDN_FILESYSPATH).ok()?;
            if raw.is_null() {
                return None;
            }
            let path_str = raw.to_string().ok();
            CoTaskMemFree(Some(raw.0 as *const core::ffi::c_void));
            let s = path_str?;
            if s.is_empty() {
                None
            } else {
                Some(sanitize_user_path(&s))
            }
        }
    }
    #[cfg(target_os = "macos")]
    {
        let escaped = prompt.replace('\\', "\\\\").replace('"', "\\\"");
        let script = format!("POSIX path of (choose folder with prompt \"{escaped}\")");
        let out = std::process::Command::new("osascript")
            .args(["-e", &script])
            .output()
            .ok()?;
        if out.status.success() {
            let s = String::from_utf8_lossy(&out.stdout).trim().to_string();
            if !s.is_empty() {
                return Some(PathBuf::from(s));
            }
        }
        None
    }
    #[cfg(target_os = "linux")]
    {
        match std::process::Command::new("zenity")
            .args(["--file-selection", "--directory", "--title", prompt])
            .output()
        {
            Ok(out) => {
                if out.status.success() {
                    let s = String::from_utf8_lossy(&out.stdout).trim().to_string();
                    if !s.is_empty() {
                        return Some(PathBuf::from(s));
                    }
                }
                None
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                let start = unbound_project::install::home();
                let out = std::process::Command::new("kdialog")
                    .arg("--getexistingdirectory")
                    .arg(start)
                    .args(["--title", prompt])
                    .output()
                    .ok()?;
                if out.status.success() {
                    let s = String::from_utf8_lossy(&out.stdout).trim().to_string();
                    if !s.is_empty() {
                        return Some(PathBuf::from(s));
                    }
                }
                None
            }
            Err(_) => None,
        }
    }
    #[cfg(not(any(target_os = "windows", target_os = "macos", target_os = "linux")))]
    {
        let _ = prompt;
        None
    }
}

fn open_url_in_browser(url: &str) {
    #[cfg(target_os = "macos")]
    {
        let _ = std::process::Command::new("open").arg(url).spawn();
    }
    #[cfg(target_os = "linux")]
    {
        let _ = std::process::Command::new("xdg-open").arg(url).spawn();
    }
    #[cfg(target_os = "windows")]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let _ = std::process::Command::new("cmd")
            .args(["/C", "start", "", url])
            .creation_flags(CREATE_NO_WINDOW)
            .spawn();
    }
}

fn format_relative_time(unix_secs: u64) -> String {
    if unix_secs == 0 {
        return "Never".into();
    }
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(unix_secs);
    let diff = now.saturating_sub(unix_secs);
    if diff < 60 {
        "Just now".into()
    } else if diff < 3600 {
        format!("{}m ago", diff / 60)
    } else if diff < 86400 {
        format!("{}h ago", diff / 3600)
    } else {
        format!("{}d ago", diff / 86400)
    }
}

fn reveal_in_file_manager(path: &Path) {
    #[cfg(target_os = "macos")]
    {
        let _ = std::process::Command::new("open").arg(path).spawn();
    }
    #[cfg(target_os = "linux")]
    {
        let _ = std::process::Command::new("xdg-open").arg(path).spawn();
    }
    #[cfg(target_os = "windows")]
    {
        let _ = std::process::Command::new("explorer").arg(path).spawn();
    }
}

/// Options for running the standalone Unbound Hub launcher window.
#[derive(Clone, Default)]
pub struct LauncherOptions {
    pub initial_theme: ThemePreset,
    pub screenshot: Option<PathBuf>,
    pub frames: Option<u32>,
    /// Optional runtime checker invoked before opening a project (wired to `unbound_host::dotnet_root`).
    pub dotnet_checker: Option<DotnetChecker>,
}

/// Runs the standalone native GPU Unbound Hub window and returns the chosen project (if any).
pub fn run_launcher(options: LauncherOptions) -> Result<Option<LauncherOutcome>> {
    let state = LauncherState::new_with_dotnet_checker(
        options.initial_theme,
        options.dotnet_checker.clone(),
    );
    run_launcher_with_state(options, state)
}

fn run_launcher_with_state(
    options: LauncherOptions,
    state: LauncherState,
) -> Result<Option<LauncherOutcome>> {
    let event_loop = EventLoop::new().context("creating Unbound Hub event loop")?;
    let mut app = LauncherWindowApp {
        options,
        state,
        ctx: egui::Context::default(),
        window: None,
        winit_state: None,
        gpu: None,
        frame_count: 0,
        screenshot_saved: false,
        next_repaint: Some(Instant::now()),
        exiting: false,
        error: None,
    };
    event_loop
        .run_app(&mut app)
        .context("running Unbound Hub event loop")?;
    if let Some(err) = app.error.take() {
        return Err(err);
    }
    Ok(app.state.outcome)
}

struct LauncherGpu {
    device: wgpu::Device,
    queue: wgpu::Queue,
    surface: wgpu::Surface<'static>,
    config: wgpu::SurfaceConfiguration,
    format: wgpu::TextureFormat,
    renderer: egui_wgpu::Renderer,
}

struct LauncherWindowApp {
    options: LauncherOptions,
    state: LauncherState,
    ctx: egui::Context,
    window: Option<Arc<Window>>,
    winit_state: Option<egui_winit::State>,
    gpu: Option<LauncherGpu>,
    frame_count: u32,
    screenshot_saved: bool,
    next_repaint: Option<Instant>,
    exiting: bool,
    error: Option<anyhow::Error>,
}

impl LauncherWindowApp {
    fn request_exit(&mut self, event_loop: &ActiveEventLoop) {
        self.exiting = true;
        event_loop.exit();
    }

    fn init_gpu(&mut self, window: Arc<Window>) -> Result<()> {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor::new_without_display_handle());
        let surface = instance
            .create_surface(window.clone())
            .context("creating Hub wgpu surface")?;
        let adapter = pollster_block(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            compatible_surface: Some(&surface),
            force_fallback_adapter: false,
            apply_limit_buckets: false,
        }))
        .or_else(|_| {
            pollster_block(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::LowPower,
                compatible_surface: Some(&surface),
                force_fallback_adapter: true,
                apply_limit_buckets: false,
            }))
        })
        .context("requesting GPU adapter for Unbound Hub")?;
        let (device, queue) = pollster_block(adapter.request_device(&wgpu::DeviceDescriptor {
            label: Some("unbound hub device"),
            ..Default::default()
        }))
        .context("creating GPU device for Unbound Hub")?;
        let caps = surface.get_capabilities(&adapter);
        let format = caps
            .formats
            .iter()
            .copied()
            .find(|f| {
                *f == wgpu::TextureFormat::Bgra8Unorm || *f == wgpu::TextureFormat::Rgba8Unorm
            })
            .or_else(|| caps.formats.first().copied())
            .context("no supported surface format for Unbound Hub")?;
        let size = window.inner_size();
        let config = wgpu::SurfaceConfiguration {
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
            format,
            width: size.width.max(1),
            height: size.height.max(1),
            present_mode: wgpu::PresentMode::Fifo,
            desired_maximum_frame_latency: 2,
            alpha_mode: wgpu::CompositeAlphaMode::Auto,
            view_formats: Vec::new(),
            color_space: wgpu::SurfaceColorSpace::Auto,
        };
        surface.configure(&device, &config);
        let renderer = egui_wgpu::Renderer::new(
            &device,
            format,
            egui_wgpu::RendererOptions {
                msaa_samples: 1,
                depth_stencil_format: None,
                dithering: false,
                predictable_texture_filtering: false,
            },
        );
        self.gpu = Some(LauncherGpu {
            device,
            queue,
            surface,
            config,
            format,
            renderer,
        });
        Ok(())
    }

    fn render_frame(&mut self, event_loop: &ActiveEventLoop) {
        if self.exiting {
            return;
        }
        let (Some(window), Some(ws), Some(gpu)) = (
            self.window.clone(),
            self.winit_state.as_mut(),
            self.gpu.as_mut(),
        ) else {
            return;
        };

        let raw_input = ws.take_egui_input(&window);
        let mut full_output = self.ctx.run_ui(raw_input, |ui| {
            self.state.ui(ui);
        });
        ws.handle_platform_output(&window, full_output.platform_output);

        let ppp = full_output.pixels_per_point;
        let tris = self.ctx.tessellate(full_output.shapes, ppp);
        let screen_desc = egui_wgpu::ScreenDescriptor {
            size_in_pixels: [gpu.config.width.max(1), gpu.config.height.max(1)],
            pixels_per_point: ppp,
        };

        for (id, deltas) in &full_output.textures_delta.set {
            for delta in deltas {
                gpu.renderer
                    .update_texture(&gpu.device, &gpu.queue, *id, delta);
            }
        }

        self.frame_count += 1;

        // Optional deterministic offscreen screenshot for Hub verification
        let want_shot = self.options.screenshot.is_some()
            && !self.screenshot_saved
            && self.frame_count >= self.options.frames.unwrap_or(3).max(2);

        if want_shot && let Some(shot_path) = self.options.screenshot.as_deref() {
            capture_hub_png(gpu, &tris, &screen_desc, self.state.theme.bg, shot_path);
            self.screenshot_saved = true;
        }

        let surface_tex = match gpu.surface.get_current_texture() {
            wgpu::CurrentSurfaceTexture::Success(f)
            | wgpu::CurrentSurfaceTexture::Suboptimal(f) => Some(f),
            wgpu::CurrentSurfaceTexture::Outdated | wgpu::CurrentSurfaceTexture::Lost => {
                gpu.surface.configure(&gpu.device, &gpu.config);
                match gpu.surface.get_current_texture() {
                    wgpu::CurrentSurfaceTexture::Success(f)
                    | wgpu::CurrentSurfaceTexture::Suboptimal(f) => Some(f),
                    _ => None,
                }
            }
            _ => None,
        };
        if let Some(frame) = surface_tex {
            let view = frame
                .texture
                .create_view(&wgpu::TextureViewDescriptor::default());
            let mut encoder = gpu
                .device
                .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                    label: Some("unbound hub render"),
                });
            let mut submits = gpu.renderer.update_buffers(
                &gpu.device,
                &gpu.queue,
                &mut encoder,
                &tris,
                &screen_desc,
            );
            {
                let bg = self.state.theme.bg;
                let pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                    label: Some("unbound hub pass"),
                    color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                        view: &view,
                        depth_slice: None,
                        resolve_target: None,
                        ops: wgpu::Operations {
                            load: wgpu::LoadOp::Clear(wgpu::Color {
                                r: f64::from(bg.r()) / 255.0,
                                g: f64::from(bg.g()) / 255.0,
                                b: f64::from(bg.b()) / 255.0,
                                a: 1.0,
                            }),
                            store: wgpu::StoreOp::Store,
                        },
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                    multiview_mask: None,
                });
                gpu.renderer
                    .render(&mut pass.forget_lifetime(), &tris, &screen_desc);
            }
            submits.push(encoder.finish());
            gpu.queue.submit(submits);
            window.pre_present_notify();
            gpu.queue.present(frame);
        }

        for id in &full_output.textures_delta.free {
            gpu.renderer.free_texture(id);
        }
        full_output.textures_delta.clear();

        let repaint_after = full_output
            .viewport_output
            .values()
            .map(|v| v.repaint_delay)
            .min()
            .unwrap_or(Duration::MAX);
        self.next_repaint = if self.options.frames.is_some() {
            Some(Instant::now())
        } else if repaint_after.is_zero() {
            Some(Instant::now())
        } else if repaint_after < Duration::from_secs(3600) {
            Some(Instant::now() + repaint_after)
        } else {
            None
        };

        let finished_frames = self
            .options
            .frames
            .is_some_and(|limit| self.frame_count >= limit)
            && (self.options.screenshot.is_none() || self.screenshot_saved);

        if self.state.outcome.is_some() || finished_frames {
            // Defer dropping `gpu`, `winit_state`, and `window` until `ApplicationHandler::exiting`
            // so Windows never calls `DestroyWindow` re-entrantly inside `WM_PAINT`.
            self.request_exit(event_loop);
        }
    }
}

impl ApplicationHandler for LauncherWindowApp {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        if self.exiting || self.window.is_some() {
            return;
        }
        let attrs = Window::default_attributes()
            .with_title("Unbound Hub")
            .with_inner_size(LogicalSize::new(1160.0, 760.0))
            .with_min_inner_size(LogicalSize::new(720.0, 480.0));
        let window = match event_loop.create_window(attrs) {
            Ok(w) => Arc::new(w),
            Err(e) => {
                self.error = Some(anyhow::anyhow!("creating Unbound Hub window: {e}"));
                self.request_exit(event_loop);
                return;
            }
        };
        let ws = egui_winit::State::new(
            self.ctx.clone(),
            self.ctx.viewport_id(),
            &window,
            Some(window.scale_factor() as f32),
            None,
            None,
        );
        self.window = Some(window.clone());
        self.winit_state = Some(ws);
        if let Err(e) = self.init_gpu(window) {
            self.error = Some(e);
            self.request_exit(event_loop);
        }
    }

    fn window_event(&mut self, event_loop: &ActiveEventLoop, _id: WindowId, event: WindowEvent) {
        if self.exiting {
            return;
        }
        if let (Some(w), Some(ws)) = (self.window.as_ref(), self.winit_state.as_mut()) {
            let _ = ws.on_window_event(w, &event);
        }
        match event {
            WindowEvent::CloseRequested => {
                self.request_exit(event_loop);
            }
            WindowEvent::Focused(true) => {
                self.state.refresh_exists_cache();
                self.next_repaint = Some(Instant::now());
            }
            WindowEvent::Resized(size) => {
                if size.width > 0
                    && size.height > 0
                    && let Some(gpu) = self.gpu.as_mut()
                {
                    gpu.config.width = size.width;
                    gpu.config.height = size.height;
                    gpu.surface.configure(&gpu.device, &gpu.config);
                }
                self.next_repaint = Some(Instant::now());
            }
            WindowEvent::ScaleFactorChanged { .. } => {
                if let (Some(w), Some(gpu)) = (self.window.as_ref(), self.gpu.as_mut()) {
                    let size = w.inner_size();
                    if size.width > 0
                        && size.height > 0
                        && (gpu.config.width != size.width || gpu.config.height != size.height)
                    {
                        gpu.config.width = size.width;
                        gpu.config.height = size.height;
                        gpu.surface.configure(&gpu.device, &gpu.config);
                    }
                }
                self.next_repaint = Some(Instant::now());
            }
            WindowEvent::RedrawRequested => {
                self.render_frame(event_loop);
            }
            _ => {
                self.next_repaint = Some(Instant::now());
            }
        }
    }

    fn about_to_wait(&mut self, event_loop: &ActiveEventLoop) {
        if self.exiting {
            return;
        }
        if self.state.has_active_background_work() {
            let poll_at = Instant::now() + Duration::from_millis(100);
            self.next_repaint = Some(match self.next_repaint {
                Some(existing) => existing.min(poll_at),
                None => poll_at,
            });
        }
        if let Some(deadline) = self.next_repaint {
            let now = Instant::now();
            if now >= deadline {
                self.next_repaint = None;
                if let Some(w) = self.window.as_ref() {
                    w.request_redraw();
                }
                event_loop.set_control_flow(ControlFlow::Wait);
            } else {
                event_loop.set_control_flow(ControlFlow::WaitUntil(deadline));
            }
        } else {
            event_loop.set_control_flow(ControlFlow::Wait);
        }
    }

    fn exiting(&mut self, _event_loop: &ActiveEventLoop) {
        self.state.cancel_background_tasks();
        // Drop wgpu Surface before egui_winit::State and winit::Window, all on the main thread
        // outside `window_event` (`WM_PAINT` / `WM_CLOSE`).
        self.gpu = None;
        self.winit_state = None;
        self.window = None;
    }
}

fn capture_hub_png(
    gpu: &mut LauncherGpu,
    tris: &[egui::ClippedPrimitive],
    screen_desc: &egui_wgpu::ScreenDescriptor,
    bg: Color32,
    path: &Path,
) {
    capture_hub_png_with_device(
        &gpu.device,
        &gpu.queue,
        gpu.format,
        &mut gpu.renderer,
        tris,
        screen_desc,
        bg,
        path,
    );
}

#[allow(clippy::too_many_arguments)]
fn capture_hub_png_with_device(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    format: wgpu::TextureFormat,
    renderer: &mut egui_wgpu::Renderer,
    tris: &[egui::ClippedPrimitive],
    screen_desc: &egui_wgpu::ScreenDescriptor,
    bg: Color32,
    path: &Path,
) {
    let w = screen_desc.size_in_pixels[0].max(1);
    let h = screen_desc.size_in_pixels[1].max(1);
    let extent = wgpu::Extent3d {
        width: w,
        height: h,
        depth_or_array_layers: 1,
    };
    let tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("unbound hub capture"),
        size: extent,
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = tex.create_view(&wgpu::TextureViewDescriptor::default());
    let row_bytes = (w * 4).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
    let buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound hub capture buf"),
        size: u64::from(row_bytes) * u64::from(h),
        usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
        label: Some("unbound hub capture enc"),
    });
    let mut submits = renderer.update_buffers(device, queue, &mut enc, tris, screen_desc);
    {
        let pass = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound hub capture pass"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color {
                        r: f64::from(bg.r()) / 255.0,
                        g: f64::from(bg.g()) / 255.0,
                        b: f64::from(bg.b()) / 255.0,
                        a: 1.0,
                    }),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        renderer.render(&mut pass.forget_lifetime(), tris, screen_desc);
    }
    enc.copy_texture_to_buffer(
        wgpu::TexelCopyTextureInfo {
            texture: &tex,
            mip_level: 0,
            origin: wgpu::Origin3d::ZERO,
            aspect: wgpu::TextureAspect::All,
        },
        wgpu::TexelCopyBufferInfo {
            buffer: &buf,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(row_bytes),
                rows_per_image: Some(h),
            },
        },
        extent,
    );
    submits.push(enc.finish());
    queue.submit(submits);
    let (tx, rx) = std::sync::mpsc::sync_channel(1);
    buf.slice(..).map_async(wgpu::MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
    if let Ok(Ok(())) = rx.recv() {
        if let Ok(mapped) = buf.slice(..).get_mapped_range() {
            let is_bgra = matches!(
                format,
                wgpu::TextureFormat::Bgra8Unorm | wgpu::TextureFormat::Bgra8UnormSrgb
            );
            let mut rgba = vec![0u8; (w * h * 4) as usize];
            for y in 0..h as usize {
                let src = &mapped[y * row_bytes as usize..y * row_bytes as usize + w as usize * 4];
                let dst = &mut rgba[y * w as usize * 4..(y + 1) * w as usize * 4];
                if is_bgra {
                    for (s, d) in src.chunks_exact(4).zip(dst.chunks_exact_mut(4)) {
                        d[0] = s[2];
                        d[1] = s[1];
                        d[2] = s[0];
                        d[3] = 255;
                    }
                } else {
                    dst.copy_from_slice(src);
                    for px in dst.chunks_exact_mut(4) {
                        px[3] = 255;
                    }
                }
            }
            if let Some(parent) = path.parent() {
                let _ = std::fs::create_dir_all(parent);
            }
            let _ = image::save_buffer(path, &rgba, w, h, image::ExtendedColorType::Rgba8);
        }
        buf.unmap();
    }
}

/// Minimal single-threaded future executor for synchronous wgpu adapter/device creation.
fn pollster_block<F: std::future::Future>(fut: F) -> F::Output {
    use std::task::{Context, Poll, Wake, Waker};
    struct NoopWake;
    impl Wake for NoopWake {
        fn wake(self: Arc<Self>) {}
    }
    let waker = Waker::from(Arc::new(NoopWake));
    let mut cx = Context::from_waker(&waker);
    let mut fut = std::pin::pin!(fut);
    loop {
        if let Poll::Ready(val) = fut.as_mut().poll(&mut cx) {
            return val;
        }
        std::thread::yield_now();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn projects_json_roundtrip_and_pin_sort() {
        let dir =
            std::env::temp_dir().join(format!("unbound-hub-store-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let p1 = scaffold_project(
            &dir,
            "AlphaGame",
            "6000.0.71f1",
            ProjectTemplate::ThreeDBuiltIn,
        )
        .unwrap();
        let p2 =
            scaffold_project(&dir, "BetaUrp", "6000.0.71f1", ProjectTemplate::ThreeDUrp).unwrap();

        let store_path = dir.join("projects.json");
        let mut store = ProjectsStore::default();
        store.record_opened(&p1).unwrap();
        store.record_opened(&p2).unwrap();
        store.toggle_pin(&p1);
        store.sort_by_recent();
        store.save_to(&store_path).unwrap();

        // Repeated save_to overwrites cleanly (including on Windows) and persists custom_unity_path.
        store.custom_unity_path = Some(PathBuf::from(r"\\?\C:\Unity\6000.0.71f1"));
        store.save_to(&store_path).unwrap();

        let loaded = ProjectsStore::load_from(&store_path);
        assert_eq!(loaded.projects.len(), 2);
        assert!(loaded.projects[0].pinned);
        assert_eq!(loaded.projects[0].name, "AlphaGame");
        assert_eq!(loaded.projects[1].render_pipeline, "URP");
        assert_eq!(
            loaded.custom_unity_path,
            Some(PathBuf::from(r"C:\Unity\6000.0.71f1"))
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn sanitize_user_path_strips_quotes_and_windows_verbatim_prefixes() {
        assert_eq!(
            sanitize_user_path(r#"  "C:\Users\Dev\My Project"  "#),
            PathBuf::from(r"C:\Users\Dev\My Project")
        );
        assert_eq!(
            sanitize_user_path(r"'/tmp/demo'"),
            PathBuf::from("/tmp/demo")
        );
        assert_eq!(
            sanitize_user_path(r"\\?\C:\Projects\Demo"),
            PathBuf::from(r"C:\Projects\Demo")
        );
        assert_eq!(
            sanitize_user_path(r"\\?\UNC\server\share\Demo"),
            PathBuf::from(r"\\server\share\Demo")
        );
    }

    #[test]
    fn all_templates_scaffold_valid_unity_projects() {
        let dir = std::env::temp_dir().join(format!("unbound-hub-tpl-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);

        for (i, tpl) in ProjectTemplate::ALL.iter().copied().enumerate() {
            let proj = scaffold_project(&dir, &format!("Proj_{i}"), "6000.0.0f1", tpl).unwrap();
            assert!(is_valid_unity_project(&proj));
            assert!(proj.join("Assets/Scenes/SampleScene.unity").is_file());
            assert!(proj.join("Assets/Scenes/SampleScene.unity.meta").is_file());
            assert!(proj.join("Packages/manifest.json").is_file());
            assert!(proj.join("ProjectSettings/ProjectVersion.txt").is_file());
            assert!(proj.join("ProjectSettings/ProjectSettings.asset").is_file());
            assert!(proj.join("ProjectSettings/EditorSettings.asset").is_file());
            assert!(proj.join("ProjectSettings/TagManager.asset").is_file());
            assert!(
                proj.join("ProjectSettings/EditorBuildSettings.asset")
                    .is_file()
            );
            assert!(
                proj.join("ProjectSettings/GraphicsSettings.asset")
                    .is_file()
            );
            assert!(proj.join("ProjectSettings/QualitySettings.asset").is_file());
            assert!(proj.join("ProjectSettings/InputManager.asset").is_file());
            assert!(proj.join("ProjectSettings/DynamicsManager.asset").is_file());
            assert!(
                proj.join("ProjectSettings/Physics2DSettings.asset")
                    .is_file()
            );
            assert!(proj.join("ProjectSettings/TimeManager.asset").is_file());
            assert!(proj.join("ProjectSettings/AudioManager.asset").is_file());
            let entry = inspect_unity_project(&proj).unwrap();
            assert_eq!(entry.unity_version, "6000.0.0f1");
        }

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn scan_installed_editors_scans_hub_and_cache_roots_without_duplicates() {
        let dir =
            std::env::temp_dir().join(format!("unbound-hub-editors-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let hub_a = dir.join("hub-a");
        let hub_b = dir.join("hub-b");
        let cache = dir.join("cache-editors");
        std::fs::create_dir_all(hub_a.join("6000.0.71f1")).unwrap();
        std::fs::create_dir_all(hub_a.join(".hidden")).unwrap();
        std::fs::create_dir_all(hub_b.join("6000.1.0f1")).unwrap();
        // Real cache layout: `<cache>/editors/v3/<release>/.complete`.
        let cached_rel = cache.join("v3/6000.0.50f1");
        std::fs::create_dir_all(&cached_rel).unwrap();
        std::fs::write(cached_rel.join(".complete"), b"").unwrap();

        let editors =
            scan_installed_editors_in(&[hub_a.clone(), hub_a.clone(), hub_b.clone()], &cache);
        let versions: Vec<(&str, &str)> = editors
            .iter()
            .map(|e| (e.version.as_str(), e.source))
            .collect();
        assert_eq!(
            versions,
            vec![
                ("6000.1.0f1", "Unity Hub"),
                ("6000.0.71f1", "Unity Hub"),
                ("6000.0.50f1", "Unbound Cache"),
            ]
        );
        assert!(!editors.iter().any(|e| e.version == "v3"));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn preflight_opens_dotnet_missing_modal_when_runtime_absent() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-hub-dotnet-preflight-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let proj = scaffold_project(&dir, "Demo", "6000.0.71f1", ProjectTemplate::Empty).unwrap();

        let checker: DotnetChecker = Arc::new(|| Err("no .NET 10 runtime found".into()));
        let mut state = LauncherState::new_with_dotnet_checker(ThemePreset::Noir, Some(checker));
        state.request_open_project(proj.clone());

        assert!(state.outcome.is_none());
        assert!(matches!(
            state.setup_modal,
            Some(SetupModal::DotnetMissing { .. })
        ));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn locate_unity_validates_and_sets_override_outcome() {
        let dir =
            std::env::temp_dir().join(format!("unbound-hub-locate-unity-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let proj = scaffold_project(&dir, "Demo", "6000.0.71f1", ProjectTemplate::Empty).unwrap();
        let bad_dir = dir.join("not-unity");
        std::fs::create_dir_all(&bad_dir).unwrap();
        let good_unity = dir.join("Unity6000");
        std::fs::create_dir_all(good_unity.join("Editor/Data/Managed")).unwrap();
        std::fs::create_dir_all(good_unity.join("Editor/Data/Resources")).unwrap();

        let release: UnityVersion = "6000.0.71f1".parse().unwrap();
        let mut state = LauncherState::new(ThemePreset::Noir);
        state.setup_modal = Some(SetupModal::UnityConsent {
            pending_project: Some(proj.clone()),
            plan: DownloadPlan {
                release,
                target_dir: dir.join("cache"),
                parts: Vec::new(),
                total_bytes: Some(0),
            },
            locate_error: None,
        });

        // Invalid folder keeps modal open and records locate_error.
        state.apply_located_unity_inner(bad_dir, false);
        assert!(state.outcome.is_none());
        assert!(matches!(
            &state.setup_modal,
            Some(SetupModal::UnityConsent {
                locate_error: Some(_),
                ..
            })
        ));

        // Valid folder sets custom_unity_path and launches with unity_override.
        state.apply_located_unity_inner(good_unity.clone(), false);
        let expected_unity = canonical_clean(&good_unity);
        assert_eq!(
            state.outcome,
            Some(LauncherOutcome::OpenProject {
                path: proj,
                unity_override: Some(expected_unity.clone()),
            })
        );
        assert!(state.setup_modal.is_none());
        assert_eq!(state.store.custom_unity_path, Some(expected_unity.clone()));
        assert!(state.custom_unity_valid);

        // Explicit `UNBOUND_UNITY` / `--unity` always takes precedence over persisted custom path.
        assert_eq!(
            effective_custom_unity(state.store.custom_unity_path.as_deref(), false),
            Some(expected_unity.as_path())
        );
        assert_eq!(
            effective_custom_unity(state.store.custom_unity_path.as_deref(), true),
            None
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn hub_setup_modals_layout_and_optional_gpu_capture() {
        let out_dir = std::env::var_os("UNBOUND_HUB_MODAL_OUT_DIR").map(PathBuf::from);
        if let Some(dir) = &out_dir {
            std::fs::create_dir_all(dir).unwrap();
        }
        let release: UnityVersion = "6000.0.71f1".parse().unwrap();
        let plan = DownloadPlan {
            release,
            target_dir: PathBuf::from(r"C:\Users\Dev\AppData\Local\unbound\editors\v3\6000.0.71f1"),
            parts: vec![
                unbound_project::editor_archive::DownloadPart {
                    id: "editor".into(),
                    label: "Unity 6000.0.71f1 Editor archive".into(),
                    cli_name: "its Editor archive".into(),
                    size_bytes: Some(2_650_000_000),
                },
                unbound_project::editor_archive::DownloadPart {
                    id: "android".into(),
                    label: "Android module".into(),
                    cli_name: "its android module".into(),
                    size_bytes: Some(420_000_000),
                },
                unbound_project::editor_archive::DownloadPart {
                    id: "ios".into(),
                    label: "iOS module".into(),
                    cli_name: "its ios module".into(),
                    size_bytes: Some(310_000_000),
                },
            ],
            total_bytes: Some(3_380_000_000),
        };

        let run_case = |state: &mut LauncherState, expected_texts: &[&str], png_name: &str| {
            let ctx = egui::Context::default();
            let raw_input = egui::RawInput {
                screen_rect: Some(egui::Rect::from_min_size(
                    egui::Pos2::ZERO,
                    vec2(1160.0, 760.0),
                )),
                ..Default::default()
            };
            // Run 3 frames so egui centers the modal cleanly after measuring its layout.
            let mut full_output = None;
            for _ in 0..3 {
                let mut frame_out = ctx.run_ui(raw_input.clone(), |ui| {
                    state.ui(ui);
                });
                frame_out.textures_delta.clear();
                full_output = Some(frame_out);
            }
            let output = full_output.unwrap();
            let texts: Vec<String> = output
                .shapes
                .iter()
                .filter_map(|s| match &s.shape {
                    egui::Shape::Text(t) => Some(t.galley.text().to_string()),
                    _ => None,
                })
                .collect();
            for needle in expected_texts {
                assert!(
                    texts.iter().any(|t| t.contains(needle)),
                    "modal `{png_name}` missing `{needle}`; texts={texts:?}"
                );
            }
            if let Some(dir) = &out_dir {
                let instance =
                    wgpu::Instance::new(wgpu::InstanceDescriptor::new_without_display_handle());
                let adapter =
                    pollster_block(instance.request_adapter(&wgpu::RequestAdapterOptions {
                        power_preference: wgpu::PowerPreference::HighPerformance,
                        compatible_surface: None,
                        force_fallback_adapter: false,
                        apply_limit_buckets: false,
                    }))
                    .or_else(|_| {
                        pollster_block(instance.request_adapter(&wgpu::RequestAdapterOptions {
                            power_preference: wgpu::PowerPreference::LowPower,
                            compatible_surface: None,
                            force_fallback_adapter: true,
                            apply_limit_buckets: false,
                        }))
                    })
                    .expect("GPU adapter for offscreen Hub screenshot");
                let (device, queue) = pollster_block(adapter.request_device(&Default::default()))
                    .expect("GPU device for offscreen Hub screenshot");
                let format = wgpu::TextureFormat::Rgba8Unorm;
                let mut renderer = egui_wgpu::Renderer::new(
                    &device,
                    format,
                    egui_wgpu::RendererOptions {
                        msaa_samples: 1,
                        depth_stencil_format: None,
                        dithering: false,
                        predictable_texture_filtering: false,
                    },
                );
                // Run 3 frames on a fresh context, uploading every texture delta so font/icon atlases are loaded.
                let fresh_ctx = egui::Context::default();
                let mut cap_out = None;
                for _ in 0..3 {
                    let mut frame_out = fresh_ctx.run_ui(raw_input.clone(), |ui| state.ui(ui));
                    for (id, deltas) in &frame_out.textures_delta.set {
                        for delta in deltas {
                            renderer.update_texture(&device, &queue, *id, delta);
                        }
                    }
                    for id in &frame_out.textures_delta.free {
                        renderer.free_texture(id);
                    }
                    frame_out.textures_delta.clear();
                    cap_out = Some(frame_out);
                }
                let cap_out = cap_out.unwrap();
                let tris = fresh_ctx.tessellate(cap_out.shapes, 1.0);
                let screen_desc = egui_wgpu::ScreenDescriptor {
                    size_in_pixels: [1160, 760],
                    pixels_per_point: 1.0,
                };
                capture_hub_png_with_device(
                    &device,
                    &queue,
                    format,
                    &mut renderer,
                    &tris,
                    &screen_desc,
                    state.theme.bg,
                    &dir.join(png_name),
                );
            }
        };

        let sample_state = || {
            let mut state = LauncherState::new(ThemePreset::Noir);
            state.store = ProjectsStore {
                projects: vec![ProjectEntry {
                    name: "SampleProject".into(),
                    path: PathBuf::from(r"C:\Projects\SampleProject"),
                    unity_version: "6000.0.71f1".into(),
                    render_pipeline: "Built-in".into(),
                    last_opened_unix: 0,
                    pinned: true,
                }],
                custom_unity_path: None,
            };
            state.exists_cache.clear();
            state
                .exists_cache
                .insert(PathBuf::from(r"C:\Projects\SampleProject"), true);
            state.unity_ready_cache.clear();
            state
                .unity_ready_cache
                .insert(PathBuf::from(r"C:\Projects\SampleProject"), false);
            state
        };

        // 1. Unity Files Required consent modal
        let mut state = sample_state();
        state.setup_modal = Some(SetupModal::UnityConsent {
            pending_project: Some(PathBuf::from(r"C:\Projects\SampleProject")),
            plan: plan.clone(),
            locate_error: None,
        });
        run_case(
            &mut state,
            &[
                "Unity 6000.0.71f1 Files Required",
                "Unity 6000.0.71f1 Editor archive",
                "Android module",
                "iOS module",
                "3.38 GB",
                "Download & Open",
                "Locate Existing Unity...",
                "Cancel",
            ],
            "hub-consent-modal.png",
        );

        // 2. Live download & unpack progress modal
        let mut state = sample_state();
        let (_tx, rx) = mpsc::channel();
        let progress = Arc::new(Mutex::new(DownloadProgress {
            part_index: 0,
            part_count: 3,
            part_label: "Unity 6000.0.71f1 Editor archive".into(),
            part_bytes: 1_420_000_000,
            part_total_bytes: Some(2_650_000_000),
            overall_bytes: 1_420_000_000,
            overall_total_bytes: Some(3_380_000_000),
            unpacked_files: 1_248,
            stage: "Downloading".into(),
        }));
        state.setup_modal = Some(SetupModal::Downloading {
            pending_project: Some(PathBuf::from(r"C:\Projects\SampleProject")),
            release,
            plan,
            progress,
            cancel: Arc::new(AtomicBool::new(false)),
            cancelling: false,
            last_sample_at: Instant::now(),
            last_sample_bytes: 1_420_000_000,
            speed_bps: 42_500_000.0,
            rx,
        });
        run_case(
            &mut state,
            &[
                "Downloading Unity 6000.0.71f1 Files",
                "Downloading Unity 6000.0.71f1 Editor archive (1/3)",
                "1.42 GB / 3.38 GB",
                "42.5 MB/s",
                "1248 files unpacked",
                "Cancel",
            ],
            "hub-progress-modal.png",
        );

        // 3. .NET 10 Runtime missing modal
        let mut state = sample_state();
        state.setup_modal = Some(SetupModal::DotnetMissing {
            pending_project: Some(PathBuf::from(r"C:\Projects\SampleProject")),
            error:
                "no .NET 10 runtime found: looked in DOTNET_ROOT, %ProgramFiles%\\dotnet and PATH"
                    .into(),
        });
        run_case(
            &mut state,
            &[
                ".NET 10 Runtime Required",
                DOTNET_DOWNLOAD_URL,
                "Open Download Page",
                "Re-check",
                "Cancel",
            ],
            "hub-dotnet-modal.png",
        );

        // 4. Installs tab with no 6000.0 installs detected (shows Download button)
        let mut state = sample_state();
        state.installs.clear();
        state.store.custom_unity_path = None;
        state.section = HubSection::Installs;
        run_case(
            &mut state,
            &[
                "Detected Installs & Cached Releases",
                "Download Unity 6000.0.71f1 Files",
                "Locate Existing Unity...",
            ],
            "hub-installs-empty.png",
        );
    }
}
