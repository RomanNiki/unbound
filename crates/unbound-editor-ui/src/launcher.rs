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
    sync::Arc,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use winit::{
    application::ApplicationHandler,
    dpi::LogicalSize,
    event::WindowEvent,
    event_loop::{ActiveEventLoop, ControlFlow, EventLoop},
    window::{Window, WindowId},
};

/// Outcome returned when the Unbound Hub window exits.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum LauncherOutcome {
    OpenProject(PathBuf),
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
        std::fs::read_to_string(path)
            .ok()
            .and_then(|raw| serde_json::from_str::<Self>(&raw).ok())
            .unwrap_or_default()
    }

    pub fn load_default() -> Self {
        Self::load_from(&Self::default_path())
    }

    pub fn save_to(&self, path: &Path) -> Result<()> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let body = serde_json::to_string_pretty(self)?;
        let tmp = path.with_extension("json.tmp");
        std::fs::write(&tmp, body)?;
        std::fs::rename(&tmp, path)?;
        Ok(())
    }

    pub fn save_default(&self) -> Result<()> {
        self.save_to(&Self::default_path())
    }

    /// Inspects `project_dir`, updates or inserts its entry with the current timestamp, and saves.
    pub fn record_opened(&mut self, project_dir: &Path) -> Result<ProjectEntry, String> {
        let canonical =
            std::fs::canonicalize(project_dir).unwrap_or_else(|_| project_dir.to_path_buf());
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
        let canonical =
            std::fs::canonicalize(project_dir).unwrap_or_else(|_| project_dir.to_path_buf());
        self.projects
            .retain(|p| p.path != project_dir && p.path != canonical);
    }

    pub fn toggle_pin(&mut self, project_dir: &Path) {
        let canonical =
            std::fs::canonicalize(project_dir).unwrap_or_else(|_| project_dir.to_path_buf());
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
    let mut scan_root = |root: &Path, source: &'static str| {
        let key = std::fs::canonicalize(root).unwrap_or_else(|_| root.to_path_buf());
        if !seen_roots.insert(key) {
            return;
        }
        let Ok(entries) = std::fs::read_dir(root) else {
            return;
        };
        for entry in entries.flatten() {
            let p = entry.path();
            if p.is_dir()
                && let Some(ver) = p.file_name().and_then(|s| s.to_str())
                && !ver.starts_with('.')
            {
                found.push(InstalledEditor {
                    version: ver.to_string(),
                    path: p,
                    source,
                });
            }
        }
    };

    for dir in hub_dirs {
        scan_root(dir, "Unity Hub");
    }
    scan_root(cache_editors_dir, "Unbound Cache");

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

/// Interactive state for the Unbound Hub launcher window.
pub struct LauncherState {
    pub theme: Theme,
    pub theme_dirty: bool,
    pub store: ProjectsStore,
    pub installs: Vec<InstalledEditor>,
    exists_cache: HashMap<PathBuf, bool>,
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
    pub outcome: Option<LauncherOutcome>,
}

impl LauncherState {
    pub fn new(initial_theme: ThemePreset) -> Self {
        let mut store = ProjectsStore::load_default();
        store.sort_by_recent();
        let exists_cache = store
            .projects
            .iter()
            .map(|p| (p.path.clone(), p.exists_on_disk()))
            .collect();
        let home = unbound_project::install::home();
        let default_loc = if !home.as_os_str().is_empty() && home != Path::new(".") {
            home.join("UnityProjects")
        } else {
            std::env::current_dir().unwrap_or_else(|_| PathBuf::from("."))
        };
        Self {
            theme: Theme::from_preset(initial_theme),
            theme_dirty: true,
            store,
            installs: detect_installed_editors(),
            exists_cache,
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
            outcome: None,
        }
    }

    pub fn refresh_exists_cache(&mut self) {
        self.exists_cache.clear();
        for p in &self.store.projects {
            self.exists_cache.insert(p.path.clone(), p.exists_on_disk());
        }
    }

    pub fn ui(&mut self, root_ui: &mut egui::Ui) {
        let ctx = root_ui.ctx().clone();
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
            self.outcome = Some(LauncherOutcome::OpenProject(p));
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
                            if ui.button("Browse...").clicked()
                                && let Some(picked) =
                                    pick_folder_native("Select Project Parent Folder")
                            {
                                self.new_location = picked.display().to_string();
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
                            PathBuf::from(self.new_location.trim()).join(self.new_name.trim());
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
                        let parent = PathBuf::from(self.new_location.trim());
                        match scaffold_project(
                            &parent,
                            &self.new_name,
                            &self.new_version,
                            self.new_template,
                        ) {
                            Ok(created) => {
                                let _ = self.store.record_opened(&created);
                                let _ = self.store.save_default();
                                self.outcome = Some(LauncherOutcome::OpenProject(created));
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
        ui.horizontal(|ui| {
            ui.label(
                RichText::new("Detected Installs & Cached Releases")
                    .size(18.0)
                    .strong()
                    .color(theme.text),
            );
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                if ui.button("Refresh").clicked() {
                    self.installs = detect_installed_editors();
                }
            });
        });
        ui.add_space(10.0);
        if self.installs.is_empty() {
            ui.label(
                RichText::new(
                    "No local Unity Hub installs or cached Unbound reference releases detected.",
                )
                .color(theme.text_2),
            );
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
                                    ui.label(
                                        RichText::new(inst.path.display().to_string())
                                            .size(10.5)
                                            .monospace()
                                            .color(theme.text_3),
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
        egui::Window::new("Add Project from Disk")
            .open(&mut open)
            .collapsible(false)
            .resizable(false)
            .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .show(ctx, |ui| {
                ui.set_min_width(440.0);
                ui.label(
                    RichText::new("Select a folder containing Assets/ and ProjectSettings/:")
                        .size(11.5)
                        .color(theme.text_2),
                );
                ui.add_space(6.0);
                ui.horizontal(|ui| {
                    ui.add(
                        egui::TextEdit::singleline(&mut self.add_path_input).desired_width(340.0),
                    );
                    if ui.button("Browse...").clicked()
                        && let Some(picked) = pick_folder_native("Add Existing Unity Project")
                    {
                        self.add_path_input = picked.display().to_string();
                    }
                });
                if let Some(err) = &self.add_error {
                    ui.add_space(6.0);
                    ui.colored_label(theme.sem_err, err);
                }
                ui.add_space(10.0);
                ui.horizontal(|ui| {
                    if ui.button("Add Project").clicked() {
                        let p = PathBuf::from(self.add_path_input.trim());
                        match self.store.record_opened(&p) {
                            Ok(_) => {
                                let _ = self.store.save_default();
                                self.add_modal_open = false;
                                self.add_error = None;
                            }
                            Err(e) => {
                                self.add_error = Some(e);
                            }
                        }
                    }
                    if ui.button("Add & Open").clicked() {
                        let p = PathBuf::from(self.add_path_input.trim());
                        match self.store.record_opened(&p) {
                            Ok(entry) => {
                                let _ = self.store.save_default();
                                self.add_modal_open = false;
                                self.outcome = Some(LauncherOutcome::OpenProject(entry.path));
                            }
                            Err(e) => {
                                self.add_error = Some(e);
                            }
                        }
                    }
                });
            });
        self.add_modal_open = open;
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
    #[cfg(target_os = "macos")]
    {
        let script = format!(
            "POSIX path of (choose folder with prompt \"{}\")",
            prompt.replace('"', "")
        );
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
        let out = std::process::Command::new("zenity")
            .args(["--file-selection", "--directory", "--title", prompt])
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
    #[cfg(not(any(target_os = "macos", target_os = "linux")))]
    {
        let _ = prompt;
        None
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
#[derive(Clone, Debug, Default)]
pub struct LauncherOptions {
    pub initial_theme: ThemePreset,
    pub screenshot: Option<PathBuf>,
    pub frames: Option<u32>,
}

/// Runs the standalone native GPU Unbound Hub window and returns the chosen project (if any).
pub fn run_launcher(options: LauncherOptions) -> Result<Option<LauncherOutcome>> {
    let event_loop = EventLoop::new().context("creating Unbound Hub event loop")?;
    let initial_theme = options.initial_theme;
    let mut app = LauncherWindowApp {
        options,
        state: LauncherState::new(initial_theme),
        ctx: egui::Context::default(),
        window: None,
        winit_state: None,
        gpu: None,
        frame_count: 0,
        screenshot_saved: false,
        next_repaint: Some(Instant::now()),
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
    error: Option<anyhow::Error>,
}

impl LauncherWindowApp {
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
        let (Some(window), Some(ws), Some(gpu)) = (
            self.window.clone(),
            self.winit_state.as_mut(),
            self.gpu.as_mut(),
        ) else {
            return;
        };

        let raw_input = ws.take_egui_input(&window);
        let full_output = self.ctx.run_ui(raw_input, |ui| {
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
            self.gpu = None;
            self.winit_state = None;
            self.window = None;
            event_loop.exit();
        }
    }
}

impl ApplicationHandler for LauncherWindowApp {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        if self.window.is_some() {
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
                event_loop.exit();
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
        self.winit_state = Some(ws);
        if let Err(e) = self.init_gpu(window.clone()) {
            self.error = Some(e);
            event_loop.exit();
            return;
        }
        self.window = Some(window);
    }

    fn window_event(&mut self, event_loop: &ActiveEventLoop, _id: WindowId, event: WindowEvent) {
        if let (Some(w), Some(ws)) = (self.window.as_ref(), self.winit_state.as_mut()) {
            let _ = ws.on_window_event(w, &event);
        }
        match event {
            WindowEvent::CloseRequested => {
                self.gpu = None;
                self.winit_state = None;
                self.window = None;
                event_loop.exit();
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
}

fn capture_hub_png(
    gpu: &mut LauncherGpu,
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
    let tex = gpu.device.create_texture(&wgpu::TextureDescriptor {
        label: Some("unbound hub capture"),
        size: extent,
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: gpu.format,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = tex.create_view(&wgpu::TextureViewDescriptor::default());
    let row_bytes = (w * 4).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
    let buf = gpu.device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound hub capture buf"),
        size: u64::from(row_bytes) * u64::from(h),
        usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let mut enc = gpu
        .device
        .create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound hub capture enc"),
        });
    let mut submits =
        gpu.renderer
            .update_buffers(&gpu.device, &gpu.queue, &mut enc, tris, screen_desc);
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
        gpu.renderer
            .render(&mut pass.forget_lifetime(), tris, screen_desc);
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
    gpu.queue.submit(submits);
    let (tx, rx) = std::sync::mpsc::sync_channel(1);
    buf.slice(..).map_async(wgpu::MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    let _ = gpu.device.poll(wgpu::PollType::wait_indefinitely());
    if let Ok(Ok(())) = rx.recv() {
        if let Ok(mapped) = buf.slice(..).get_mapped_range() {
            let is_bgra = matches!(
                gpu.format,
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

        let loaded = ProjectsStore::load_from(&store_path);
        assert_eq!(loaded.projects.len(), 2);
        assert!(loaded.projects[0].pinned);
        assert_eq!(loaded.projects[0].name, "AlphaGame");
        assert_eq!(loaded.projects[1].render_pipeline, "URP");

        let _ = std::fs::remove_dir_all(&dir);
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
        std::fs::create_dir_all(cache.join("6000.0.50f1")).unwrap();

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

        let _ = std::fs::remove_dir_all(&dir);
    }
}
