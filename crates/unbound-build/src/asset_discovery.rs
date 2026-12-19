//! Unified mobile asset discovery and dependency traversal backed by `Project::asset_db()`.
//!
//! Replaces separate `WalkDir` asset scans in the Android and iOS builders with a single index
//! and transitive GUID reachability walk over enabled build scenes, `Resources/`, `StreamingAssets/`,
//! `ProjectSettings/`, and `PlayerSettings.preloadedAssets`.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Path, PathBuf};

use unbound_project::{AssetDb, Project};
use unbound_yaml::Guid;
use walkdir::WalkDir;

/// Options controlling how `discover_mobile_assets` seeds and filters transitive asset traversal.
#[derive(Debug, Clone, Copy)]
pub struct AssetDiscoveryOptions {
    /// Exclude built-in Unity packages (`PackageSource::BuiltIn`) from the indexed asset set.
    pub exclude_builtin_packages: bool,
    /// Exclude `Samples/` folders (in addition to `Editor/`, `Tests/`, `Test/`).
    pub exclude_samples: bool,
    /// Seed all `.shader` / `.shadergraph` files into the reachable set (Android packs raw shaders).
    pub seed_shaders: bool,
    /// Seed all `Assets/StreamingAssets/` files into the reachable set.
    pub seed_streaming_assets: bool,
    /// Seed `ProjectSettings/*.asset` files when walking transitive references.
    pub seed_project_settings: bool,
}

/// Result of indexing `Project::asset_db()` and walking reachable runtime assets.
#[derive(Debug, Default)]
pub struct DiscoveredAssets {
    /// Lowercase 32-hex GUID -> absolute file path on disk.
    pub guid_to_path: BTreeMap<Guid, PathBuf>,
    /// Absolute file path -> GUID.
    pub path_to_guid: BTreeMap<PathBuf, Guid>,
    /// Absolute file path -> sorted `unbound-compat.json` alias GUIDs pointing to that file.
    pub path_to_alias_guids: BTreeMap<PathBuf, Vec<Guid>>,
    /// Absolute file path -> Unity virtual path (`Assets/...` or `Packages/<name>/...`).
    pub path_to_unity: BTreeMap<PathBuf, String>,
    /// Enabled build scenes (or fallback `.unity` scenes under `Assets/` when none are configured),
    /// ordered deterministically.
    pub scenes: Vec<(String, PathBuf)>,
    /// Whether `EditorBuildSettings.asset` had at least one enabled scene on disk.
    pub has_enabled_scenes: bool,
    /// All non-Editor `.shader` and `.shadergraph` files discovered across `Assets/` and packages.
    pub shader_files: Vec<PathBuf>,
    /// Reachable asset files (`Some(...)` when build scenes exist, `None` when falling back to all
    /// non-Editor assets in `Assets/`).
    pub reachable_files: Option<BTreeSet<PathBuf>>,
    /// All reachable asset paths (always populated: either the transitive closure or all indexed
    /// `Assets/` files when no build scenes are enabled).
    pub all_reachable_files: Vec<PathBuf>,
    /// Lowercase GUIDs encountered during transitive discovery (including referenced scripts).
    pub reachable_guids: BTreeSet<String>,
}

/// Returns true if any path segment matches `Editor` (case-insensitive).
pub fn has_editor_segment(unity_path: &str) -> bool {
    unity_path
        .split(['/', '\\'])
        .any(|seg| seg.eq_ignore_ascii_case("Editor"))
}

/// Returns true if any path segment matches `Tests`, `Test`, `Samples~`, or `Documentation~`.
pub fn has_test_segment(unity_path: &str, exclude_samples: bool) -> bool {
    unity_path.split(['/', '\\']).any(|seg| {
        seg.eq_ignore_ascii_case("Tests")
            || seg.eq_ignore_ascii_case("Test")
            || seg.eq_ignore_ascii_case("Samples~")
            || seg.eq_ignore_ascii_case("Documentation~")
            || (exclude_samples && seg.eq_ignore_ascii_case("Samples"))
    })
}

/// Returns true if any directory (non-final) path segment is a native Apple/macOS bundle
/// directory (`.dSYM`, `.bundle`, `.framework`, `.xcframework`, `.app`) whose internal
/// `Contents/Resources/` layout must not be confused with a Unity `Resources/` folder or packed as
/// runtime assets. Regular files ending in `.bundle` (Unity AssetBundles / Addressables bundles)
/// are not matched.
pub fn has_native_bundle_segment(unity_path: &str) -> bool {
    let mut segments = unity_path.split(['/', '\\']).peekable();
    while let Some(seg) = segments.next() {
        if segments.peek().is_none() {
            break;
        }
        let lower = seg.to_ascii_lowercase();
        if lower.ends_with(".dsym")
            || lower.ends_with(".bundle")
            || lower.ends_with(".framework")
            || lower.ends_with(".xcframework")
            || lower.ends_with(".app")
        {
            return true;
        }
    }
    false
}

/// Returns true if any path segment matches `Resources` (case-insensitive) outside native plugin
/// bundles.
pub fn has_resources_segment(unity_path: &str) -> bool {
    if has_native_bundle_segment(unity_path) {
        return false;
    }
    unity_path
        .split(['/', '\\'])
        .any(|seg| seg.eq_ignore_ascii_case("Resources"))
}

/// Returns true if `unity_path` is inside `Assets/StreamingAssets/`.
pub fn is_streaming_assets_unity_path(unity_path: &str) -> bool {
    unity_path
        .split(['/', '\\'])
        .any(|seg| seg.eq_ignore_ascii_case("StreamingAssets"))
}

/// Returns true for compile-time/native plugin files that are not packed as runtime Unity assets.
pub fn is_excluded_runtime_asset(path: &Path) -> bool {
    matches!(
        path.extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
            .as_deref(),
        Some("cs" | "asmdef" | "asmref" | "rsp" | "meta" | "so" | "aar" | "jar" | "java" | "kt")
    )
}

/// Scans `bytes` for Unity YAML (`guid: <32-hex>`) and UI Toolkit URL (`guid=<32-hex>`)
/// references and appends parsed GUIDs.
pub fn scan_guid_references(bytes: &[u8], out: &mut Vec<Guid>) {
    let mut i = 0;
    while i + 5 < bytes.len() {
        if &bytes[i..i + 4] == b"guid" && matches!(bytes[i + 4], b':' | b'=') {
            let mut j = i + 5;
            while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                j += 1;
            }
            let start = j;
            while j < bytes.len() && bytes[j].is_ascii_hexdigit() {
                j += 1;
            }
            if j - start == 32
                && let Ok(s) = std::str::from_utf8(&bytes[start..j])
                && let Some(guid) = Guid::parse(s)
            {
                out.push(guid);
            }
            i = j;
        } else {
            i += 1;
        }
    }
}

fn should_scan_body_for_guids(path: &Path) -> bool {
    matches!(
        path.extension()
            .and_then(|e| e.to_str())
            .map(|e| e.to_ascii_lowercase())
            .as_deref(),
        Some(
            "unity"
                | "prefab"
                | "mat"
                | "asset"
                | "controller"
                | "overridecontroller"
                | "anim"
                | "spriteatlas"
                | "spriteatlasv2"
                | "physicmaterial"
                | "physicsmaterial"
                | "physicsmaterial2d"
                | "mixer"
                | "lighting"
                | "rendertexture"
                | "flare"
                | "guiskin"
                | "fontsettings"
                | "cubemap"
                | "mask"
                | "brush"
                | "terrainlayer"
                | "playable"
                | "signal"
                | "shadervariants"
                | "giparams"
                | "shadergraph"
                | "shadersubgraph"
                | "vfx"
                | "uxml"
                | "uss"
                | "tss"
                | "inputactions"
                | "json"
        )
    )
}

/// Normalizes caller-supplied scene override paths into `(unity_path, absolute_path)` pairs.
pub fn resolve_override_scenes(
    project: &Project,
    override_scenes: &[String],
) -> Vec<(String, PathBuf)> {
    override_scenes
        .iter()
        .map(|s| {
            let normalized = s.replace('\\', "/");
            let p = PathBuf::from(&normalized);
            let full = if p.is_absolute() {
                p
            } else {
                project.root.join(&normalized)
            };
            (normalized, full)
        })
        .collect()
}

/// Indexes `asset_db` and computes the transitive set of runtime assets reachable from the
/// project's scenes, `Resources/`, `StreamingAssets/`, `ProjectSettings/`, and `preloadedAssets`.
pub fn discover_mobile_assets(
    project: &Project,
    asset_db: &AssetDb,
    opts: AssetDiscoveryOptions,
) -> DiscoveredAssets {
    discover_mobile_assets_with_scenes(project, asset_db, opts, None)
}

/// As [`discover_mobile_assets`], optionally overriding the seed scenes (e.g. for `--scene` /
/// MCP `scenes` overrides) instead of using `EditorBuildSettings.asset`.
pub fn discover_mobile_assets_with_scenes(
    project: &Project,
    asset_db: &AssetDb,
    opts: AssetDiscoveryOptions,
    override_scenes: Option<&[(String, PathBuf)]>,
) -> DiscoveredAssets {
    let mut out = DiscoveredAssets::default();

    let builtin_pkg_prefixes: BTreeSet<String> = if opts.exclude_builtin_packages {
        project
            .packages
            .iter()
            .filter(|p| p.source == unbound_project::packages::PackageSource::BuiltIn)
            .map(|p| format!("Packages/{}/", p.name))
            .collect()
    } else {
        BTreeSet::new()
    };

    let mut fallback_scenes: Vec<(String, PathBuf)> = Vec::new();
    let mut seeds: Vec<PathBuf> = Vec::new();
    let mut all_assets_files: Vec<PathBuf> = Vec::new();
    let mut shader_set: BTreeSet<PathBuf> = BTreeSet::new();

    for asset in asset_db.iter() {
        if asset.is_folder || !asset.file.is_file() {
            continue;
        }
        let unity_path = asset.path.replace('\\', "/");
        if has_editor_segment(&unity_path)
            || has_test_segment(&unity_path, opts.exclude_samples)
            || has_native_bundle_segment(&unity_path)
        {
            continue;
        }

        let ext = asset
            .file
            .extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
            .unwrap_or_default();

        if ext == "shader" || ext == "shadergraph" {
            shader_set.insert(asset.file.clone());
        }

        if opts.exclude_builtin_packages
            && builtin_pkg_prefixes
                .iter()
                .any(|prefix| unity_path.starts_with(prefix))
        {
            continue;
        }

        if is_excluded_runtime_asset(&asset.file) {
            // Keep `.cs` GUIDs in `guid_to_path` only when not excluded? No: scripts are tracked
            // by GUID in `reachable_guids` even without being packed as runtime assets.
            continue;
        }

        out.guid_to_path.insert(asset.guid, asset.file.clone());
        out.path_to_guid.insert(asset.file.clone(), asset.guid);
        out.path_to_unity
            .insert(asset.file.clone(), unity_path.clone());

        if unity_path.starts_with("Assets/") {
            all_assets_files.push(asset.file.clone());
            if ext == "unity" {
                fallback_scenes.push((unity_path.clone(), asset.file.clone()));
            }
        }

        if has_resources_segment(&unity_path) {
            seeds.push(asset.file.clone());
        } else if opts.seed_streaming_assets && is_streaming_assets_unity_path(&unity_path) {
            seeds.push(asset.file.clone());
        } else if opts.seed_shaders && (ext == "shader" || ext == "shadergraph") {
            seeds.push(asset.file.clone());
        }
    }

    // Include `unbound-compat.json` GUID aliases for every discovered runtime asset so reachability
    // walking and packed mobile asset indices resolve original Unity GUIDs transparently.
    for (alias_guid, target_asset) in asset_db.guid_aliases() {
        if out.path_to_guid.contains_key(&target_asset.file) {
            out.guid_to_path
                .entry(alias_guid)
                .or_insert_with(|| target_asset.file.clone());
            let list = out
                .path_to_alias_guids
                .entry(target_asset.file.clone())
                .or_default();
            if !list.contains(&alias_guid) {
                list.push(alias_guid);
            }
        }
    }
    for list in out.path_to_alias_guids.values_mut() {
        list.sort_by_key(|g| g.0);
    }

    // StreamingAssets files do not always have `.meta` files (e.g. raw data files or test fixtures);
    // include any non-`.meta` files under `Assets/StreamingAssets/` not already in `AssetDb`.
    if opts.seed_streaming_assets {
        let sa_dir = project.root.join("Assets/StreamingAssets");
        if sa_dir.is_dir() {
            for entry in WalkDir::new(&sa_dir).into_iter().filter_map(|e| e.ok()) {
                if !entry.file_type().is_file() {
                    continue;
                }
                let p = entry.path();
                if is_excluded_runtime_asset(p) {
                    continue;
                }
                if let Ok(rel) = p.strip_prefix(&project.root) {
                    let unity_path = rel.to_string_lossy().replace('\\', "/");
                    if has_native_bundle_segment(&unity_path) {
                        continue;
                    }
                    out.path_to_unity
                        .entry(p.to_path_buf())
                        .or_insert(unity_path);
                    seeds.push(p.to_path_buf());
                }
            }
        }
    }

    // Enabled build scenes: explicit caller override first, else `EditorBuildSettings.asset`.
    let has_scene_override = override_scenes.is_some_and(|s| !s.is_empty());
    let enabled_scenes: Vec<(String, PathBuf)> = if let Some(overrides) = override_scenes
        && !overrides.is_empty()
    {
        overrides.to_vec()
    } else {
        project
            .settings
            .build_scenes
            .iter()
            .filter(|s| s.enabled && !s.path.is_empty())
            .filter_map(|s| {
                let p = project.root.join(&s.path);
                p.is_file().then(|| (s.path.replace('\\', "/"), p))
            })
            .collect()
    };

    out.has_enabled_scenes = !enabled_scenes.is_empty();
    if out.has_enabled_scenes {
        for (_, p) in &enabled_scenes {
            seeds.push(p.clone());
        }
        out.scenes = enabled_scenes;
    } else {
        fallback_scenes.sort_by(|a, b| a.0.cmp(&b.0));
        // If Assets/ contains `.unity` scenes without `.meta` files (synthetic test fixtures),
        // fall back to scanning for `.unity` files directly.
        if fallback_scenes.is_empty() {
            let assets_dir = project.root.join("Assets");
            if assets_dir.is_dir() {
                for entry in WalkDir::new(&assets_dir).into_iter().filter_map(|e| e.ok()) {
                    if entry.file_type().is_file()
                        && entry
                            .path()
                            .extension()
                            .and_then(|e| e.to_str())
                            .is_some_and(|e| e.eq_ignore_ascii_case("unity"))
                        && let Ok(rel) = entry.path().strip_prefix(&project.root)
                    {
                        let unity_path = rel.to_string_lossy().replace('\\', "/");
                        if !has_editor_segment(&unity_path)
                            && !has_test_segment(&unity_path, opts.exclude_samples)
                        {
                            fallback_scenes.push((unity_path, entry.path().to_path_buf()));
                        }
                    }
                }
                fallback_scenes.sort_by(|a, b| a.0.cmp(&b.0));
            }
        }
        for (_, p) in &fallback_scenes {
            seeds.push(p.clone());
        }
        out.scenes = fallback_scenes;
    }

    if opts.seed_project_settings {
        let ps_dir = project.root.join("ProjectSettings");
        if ps_dir.is_dir() {
            for entry in fs::read_dir(&ps_dir).into_iter().flatten().flatten() {
                let p = entry.path();
                if has_scene_override
                    && p.file_name()
                        .and_then(|n| n.to_str())
                        .is_some_and(|n| n.eq_ignore_ascii_case("EditorBuildSettings.asset"))
                {
                    continue;
                }
                if p.is_file()
                    && p.extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
                {
                    seeds.push(p);
                }
            }
        }
    }

    let mut queue = seeds;
    for (guid, _) in &project.settings.preloaded_assets {
        out.reachable_guids
            .insert(guid.to_string().to_ascii_lowercase());
        if let Some(target) = out.guid_to_path.get(guid) {
            queue.push(target.clone());
        }
    }

    let mut visited: BTreeSet<PathBuf> = BTreeSet::new();
    let mut found_guids: Vec<Guid> = Vec::new();
    while let Some(path) = queue.pop() {
        if !visited.insert(path.clone()) {
            continue;
        }
        if let Some(guid) = out.path_to_guid.get(&path) {
            out.reachable_guids
                .insert(guid.to_string().to_ascii_lowercase());
        }
        found_guids.clear();
        // Scan companion `.meta` for external object remaps (`ModelImporter.externalObjects`,
        // `ScriptedImporter.m_Script`, etc.).
        let meta_path = PathBuf::from(format!("{}.meta", path.display()));
        if let Ok(meta_bytes) = fs::read(&meta_path) {
            scan_guid_references(&meta_bytes, &mut found_guids);
        }
        if should_scan_body_for_guids(&path)
            && let Ok(bytes) = fs::read(&path)
        {
            scan_guid_references(&bytes, &mut found_guids);
            // Binary Unity SerializedFile assets (e.g. `LightingData.asset`) store external asset
            // GUIDs in their binary externals table rather than YAML `guid:` text; walk them so
            // baked lightmaps, reflection probe cubemaps, and external LightProbes are discovered
            // and packed for standalone/mobile builds.
            if unbound_bundle::serialized::looks_like_binary_header(&bytes, bytes.len() as u64)
                && let Ok(sf) = unbound_bundle::serialized::SerializedFile::parse(&bytes)
            {
                for ext in &sf.externals {
                    if let Some(guid) = Guid::parse(&ext.guid_hex())
                        && !guid.is_zero()
                    {
                        found_guids.push(guid);
                    }
                }
            }
        }
        for g in &found_guids {
            out.reachable_guids
                .insert(g.to_string().to_ascii_lowercase());
            if let Some(target) = out.guid_to_path.get(g)
                && !visited.contains(target)
            {
                queue.push(target.clone());
            }
        }
    }

    out.shader_files = shader_set.into_iter().collect();
    if out.has_enabled_scenes {
        out.all_reachable_files = visited.iter().cloned().collect();
        out.reachable_files = Some(visited);
    } else {
        all_assets_files.extend(visited);
        all_assets_files.sort();
        all_assets_files.dedup();
        out.all_reachable_files = all_assets_files;
        out.reachable_files = None;
    }

    out
}

/// Computes a deterministic workspace-relative key (always using `/`) for native C/C++ source
/// fingerprinting so files with identical basenames in different subdirectories never collide,
/// and checkouts at different absolute paths share one cache entry even when `mbedtls_root` lives
/// outside `workspace_root`.
pub fn relative_source_hash_key(workspace_root: &Path, mbedtls_root: &Path, path: &Path) -> String {
    if let Ok(rel) = path.strip_prefix(mbedtls_root) {
        format!("mbedtls/{}", rel.to_string_lossy().replace('\\', "/"))
    } else if let Ok(rel) = path.strip_prefix(workspace_root) {
        rel.to_string_lossy().replace('\\', "/")
    } else {
        path.to_string_lossy().replace('\\', "/")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn relative_source_hash_key_distinguishes_same_basename_in_different_dirs() {
        let root = Path::new("/workspace/unbound");
        let mbedtls = Path::new("/cache/mbedtls-3.6");
        let a = Path::new("/workspace/unbound/native/physx/source/common/src/Utils.cpp");
        let b = Path::new("/workspace/unbound/native/nvcloth/src/Utils.cpp");
        let m = Path::new("/cache/mbedtls-3.6/include/ssl.h");
        let ka = relative_source_hash_key(root, mbedtls, a);
        let kb = relative_source_hash_key(root, mbedtls, b);
        let km = relative_source_hash_key(root, mbedtls, m);
        assert_eq!(ka, "native/physx/source/common/src/Utils.cpp");
        assert_eq!(kb, "native/nvcloth/src/Utils.cpp");
        assert_eq!(km, "mbedtls/include/ssl.h");
        assert_ne!(ka, kb);
    }

    #[test]
    fn scan_guid_references_extracts_32_hex_guids() {
        let yaml = b"m_Material: {fileID: 2100000, guid: AABBCCDD11223344556677889900aabb, type: 2}\n\
                     m_Script: {fileID: 11500000, guid:   0123456789abcdef0123456789abcdef, type: 3}\n\
                     url(\"project://database/Assets/UI.png?fileID=2800000&amp;guid=fedcba9876543210fedcba9876543210&amp;type=3\")\n\
                     short: {guid: 1234}\n";
        let mut out = Vec::new();
        scan_guid_references(yaml, &mut out);
        assert_eq!(out.len(), 3);
        assert_eq!(out[0].to_string(), "aabbccdd11223344556677889900aabb");
        assert_eq!(out[1].to_string(), "0123456789abcdef0123456789abcdef");
        assert_eq!(out[2].to_string(), "fedcba9876543210fedcba9876543210");
    }

    #[test]
    fn should_scan_body_includes_fontsettings_cubemap_and_mask() {
        for ext in ["fontsettings", "cubemap", "mask", "FONTSETTINGS", "Cubemap"] {
            let p = Path::new("Assets/Test").with_extension(ext);
            assert!(
                should_scan_body_for_guids(&p),
                "expected {ext} to be scanned for transitive YAML GUID references"
            );
        }
    }

    #[test]
    fn transitive_discovery_follows_fontsettings_and_cubemap_references() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_asset_discovery_font_cubemap_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let settings = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&packages).unwrap();
        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();

        let scene_guid = "10000000000000000000000000000001";
        let font_guid = "20000000000000000000000000000002";
        let font_tex_guid = "30000000000000000000000000000003";
        let cubemap_guid = "40000000000000000000000000000004";
        let face_tex_guid = "50000000000000000000000000000005";

        let write_asset = |rel: &str, guid: &str, body: &[u8]| {
            let p = assets.join(rel);
            fs::write(&p, body).unwrap();
            fs::write(
                PathBuf::from(format!("{}.meta", p.display())),
                format!("fileFormatVersion: 2\nguid: {guid}\n"),
            )
            .unwrap();
        };

        write_asset(
            "Main.unity",
            scene_guid,
            format!(
                "m_Font: {{fileID: 12800000, guid: {font_guid}, type: 2}}\n\
                 m_Cubemap: {{fileID: 8900000, guid: {cubemap_guid}, type: 2}}\n"
            )
            .as_bytes(),
        );
        write_asset(
            "Custom.fontsettings",
            font_guid,
            format!("m_Texture: {{fileID: 2800000, guid: {font_tex_guid}, type: 3}}\n").as_bytes(),
        );
        write_asset("FontAtlas.png", font_tex_guid, b"png");
        write_asset(
            "Sky.cubemap",
            cubemap_guid,
            format!("m_SourceTextures: [{{fileID: 2800000, guid: {face_tex_guid}, type: 3}}]\n")
                .as_bytes(),
        );
        write_asset("SkyFace.png", face_tex_guid, b"png");
        write_asset(
            "Unreferenced.png",
            "60000000000000000000000000000006",
            b"png",
        );
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            settings.join("EditorBuildSettings.asset"),
            format!(
                "%YAML 1.1\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Main.unity\n    guid: {scene_guid}\n"
            ),
        )
        .unwrap();

        let project = Project::open(&dir).unwrap();
        let asset_db = project.asset_db();
        let discovered = discover_mobile_assets(
            &project,
            &asset_db,
            AssetDiscoveryOptions {
                exclude_builtin_packages: true,
                exclude_samples: true,
                seed_shaders: false,
                seed_streaming_assets: false,
                seed_project_settings: false,
            },
        );
        let reachable = discovered.reachable_files.as_ref().unwrap();
        let assets_canon = project.root.join("Assets");
        assert!(
            reachable.contains(&assets_canon.join("FontAtlas.png")),
            "expected FontAtlas.png referenced from .fontsettings to be reachable (got {reachable:?})"
        );
        assert!(
            reachable.contains(&assets_canon.join("SkyFace.png")),
            "expected SkyFace.png referenced from .cubemap to be reachable (got {reachable:?})"
        );
        assert!(
            !reachable.contains(&assets_canon.join("Unreferenced.png")),
            "control: unreferenced texture must not be marked reachable"
        );
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn resolve_override_scenes_and_reachable_large_audio_assets() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_asset_discovery_audio_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let settings = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&packages).unwrap();
        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();

        let scene_guid = "a0000000000000000000000000000001";
        let audio_guid = "b0000000000000000000000000000002";
        let unused_audio_guid = "c0000000000000000000000000000003";

        let write_asset = |rel: &str, guid: &str, body: &[u8]| {
            let p = assets.join(rel);
            fs::write(&p, body).unwrap();
            fs::write(
                PathBuf::from(format!("{}.meta", p.display())),
                format!("fileFormatVersion: 2\nguid: {guid}\n"),
            )
            .unwrap();
        };

        write_asset(
            "Level.unity",
            scene_guid,
            format!("m_audioClip: {{fileID: 8300000, guid: {audio_guid}, type: 3}}\n").as_bytes(),
        );
        // Exceeds the 512 KiB fallback cap to confirm reachability-pruned builds include large audio.
        let large_wav = vec![0u8; 600 * 1024];
        write_asset("Theme.wav", audio_guid, &large_wav);
        write_asset("Unused.wav", unused_audio_guid, &large_wav);
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            settings.join("EditorBuildSettings.asset"),
            "%YAML 1.1\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes: []\n",
        )
        .unwrap();

        let project = Project::open(&dir).unwrap();
        let asset_db = project.asset_db();
        let overrides = resolve_override_scenes(&project, &["Assets\\Level.unity".to_string()]);
        assert_eq!(overrides.len(), 1);
        assert_eq!(overrides[0].0, "Assets/Level.unity");
        assert_eq!(overrides[0].1, project.root.join("Assets/Level.unity"));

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
            Some(&overrides),
        );
        let assets_canon = project.root.join("Assets");
        assert!(
            discovered
                .all_reachable_files
                .contains(&assets_canon.join("Theme.wav")),
            "reachable large audio clip must be discovered for mobile packing"
        );
        assert!(
            !discovered
                .all_reachable_files
                .contains(&assets_canon.join("Unused.wav")),
            "control: unreferenced audio clip must not be marked reachable"
        );
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn native_bundle_contents_resources_are_excluded_from_runtime_assets() {
        assert!(has_native_bundle_segment(
            "Assets/Plugins/Mac/Audio.bundle.dSYM/Contents/Resources/DWARF/Audio"
        ));
        assert!(has_native_bundle_segment(
            "Assets/Plugins/iOS/Sdk.xcframework/ios-arm64/Sdk.framework/Resources/Info.plist"
        ));
        assert!(!has_resources_segment(
            "Assets/Plugins/Mac/Audio.bundle.dSYM/Contents/Resources/DWARF/Audio"
        ));
        assert!(!has_resources_segment(
            "Assets/Plugins/Mac/Plugin.bundle/Contents/Resources/icon.png"
        ));
        // Unity AssetBundle / Addressables `.bundle` regular files must remain included.
        assert!(!has_native_bundle_segment(
            "Assets/StreamingAssets/levels.bundle"
        ));
        assert!(!has_native_bundle_segment(
            "Assets/StreamingAssets/aa/Android/group_all.bundle"
        ));
        assert!(!is_excluded_runtime_asset(Path::new(
            "Assets/StreamingAssets/levels.bundle"
        )));
        // Absolute host paths containing `.app`/`.bundle` parent directories outside project.root
        // must not cause `is_excluded_runtime_asset` to drop project assets.
        assert!(!is_excluded_runtime_asset(Path::new(
            "/tmp/my.app/project/Assets/Game/Resources/Hud.prefab"
        )));
        // Control: ordinary Unity Resources folder remains included.
        assert!(!has_native_bundle_segment(
            "Assets/Game/Resources/Hud.prefab"
        ));
        assert!(has_resources_segment("Assets/Game/Resources/Hud.prefab"));
        assert!(!is_excluded_runtime_asset(Path::new(
            "Assets/Game/Resources/Hud.prefab"
        )));
    }

    #[test]
    fn binary_lighting_data_external_guids_are_discovered() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-build-discovery-lighting-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let packages = dir.join("Packages");
        let settings = dir.join("ProjectSettings");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&packages).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();

        let lighting_src = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/baked/Assets/Scenes/Baked/LightingData.asset");
        let lighting_bytes = fs::read(&lighting_src).unwrap();

        let scene_guid = "a1000000000000000000000000000001";
        let lighting_guid = "b1000000000000000000000000000002";
        // External lightmap & reflection cubemap GUIDs stored in baked's binary LightingData.asset.
        let lightmap_guid = "96a7994b4d6074e308ed29be6a522349";
        let sky_refl_guid = "44b272d6c5192f376997a44ae02d8475";
        let unused_tex_guid = "c1000000000000000000000000000003";

        let write_asset = |rel: &str, guid: &str, body: &[u8]| {
            let p = assets.join(rel);
            fs::write(&p, body).unwrap();
            fs::write(
                PathBuf::from(format!("{}.meta", p.display())),
                format!("fileFormatVersion: 2\nguid: {guid}\n"),
            )
            .unwrap();
        };

        write_asset(
            "Baked.unity",
            scene_guid,
            format!("m_LightingDataAsset: {{fileID: 112000000, guid: {lighting_guid}, type: 2}}\n")
                .as_bytes(),
        );
        write_asset("LightingData.asset", lighting_guid, &lighting_bytes);
        write_asset("Lightmap-0_comp_light.exr", lightmap_guid, b"exr-stub");
        write_asset("ReflectionProbe-0.exr", sky_refl_guid, b"refl-stub");
        write_asset("Unreferenced.exr", unused_tex_guid, b"unused");
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            settings.join("EditorBuildSettings.asset"),
            "%YAML 1.1\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Baked.unity\n    guid: a1000000000000000000000000000001\n",
        )
        .unwrap();

        let project = Project::open(&dir).unwrap();
        let asset_db = project.asset_db();
        let discovered = discover_mobile_assets(
            &project,
            &asset_db,
            AssetDiscoveryOptions {
                exclude_builtin_packages: true,
                exclude_samples: true,
                seed_shaders: true,
                seed_streaming_assets: true,
                seed_project_settings: true,
            },
        );
        let assets_canon = project.root.join("Assets");
        assert!(
            discovered
                .all_reachable_files
                .contains(&assets_canon.join("LightingData.asset")),
            "binary LightingData.asset must be reachable"
        );
        assert!(
            discovered
                .all_reachable_files
                .contains(&assets_canon.join("Lightmap-0_comp_light.exr")),
            "lightmap referenced by binary LightingData.asset externals must be reachable"
        );
        assert!(
            discovered
                .all_reachable_files
                .contains(&assets_canon.join("ReflectionProbe-0.exr")),
            "reflection cubemap referenced by binary LightingData.asset externals must be reachable"
        );
        assert!(
            !discovered
                .all_reachable_files
                .contains(&assets_canon.join("Unreferenced.exr")),
            "control: unreferenced EXR must stay unreachable"
        );
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn discovery_reaches_and_aliases_unbound_package_assets_referenced_by_unity_guid() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-disc-compat-alias-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let pkg_root = dir.join("unbound-store/com.unbound.sample");
        fs::create_dir_all(assets.join("Scenes")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        fs::create_dir_all(dir.join("Packages")).unwrap();
        fs::create_dir_all(pkg_root.join("Materials")).unwrap();

        let unity_mat_guid = "44444444444444444444444444444444";
        let clean_mat_guid = "cccccccccccccccccccccccccccccccc";
        fs::write(
            pkg_root.join("package.json"),
            r#"{"name":"com.unbound.sample","version":"2.0.0"}"#,
        )
        .unwrap();
        fs::write(
            pkg_root.join("Materials/CleanMat.mat"),
            "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: CleanMat\n",
        )
        .unwrap();
        fs::write(
            pkg_root.join("Materials/CleanMat.mat.meta"),
            format!("fileFormatVersion: 2\nguid: {clean_mat_guid}\nNativeFormatImporter:\n"),
        )
        .unwrap();

        // Scene references the material via the original Unity GUID (not the clean-room GUID).
        fs::write(
            assets.join("Scenes/Main.unity"),
            format!(
                "%YAML 1.1\n--- !u!23 &1\nMeshRenderer:\n  m_Materials:\n  - {{fileID: 2100000, guid: {unity_mat_guid}, type: 2}}\n"
            ),
        )
        .unwrap();
        fs::write(
            assets.join("Scenes/Main.unity.meta"),
            "fileFormatVersion: 2\nguid: 55555555555555555555555555555555\nDefaultImporter:\n",
        )
        .unwrap();

        let mut guid_map = BTreeMap::new();
        guid_map.insert(
            unity_mat_guid.to_string(),
            "Materials/CleanMat.mat".to_string(),
        );
        let version = unbound_compat::UnityVersion::new(6000, 0, 71);
        let project = Project {
            root: dir.clone(),
            assets,
            packages_root: dir.clone(),
            library_redirect: None,
            open_options: unbound_project::OpenOptions::default(),
            version,
            profile: unbound_compat::Profile::for_version(version).unwrap(),
            install: unbound_project::UnityInstall {
                data: dir.join("UnityEditor/Data"),
                version,
            },
            settings: unbound_project::Settings::default(),
            packages: vec![unbound_project::Package {
                name: "com.unbound.sample".into(),
                version: "2.0.0".into(),
                source: unbound_project::PackageSource::Unbound,
                root: pkg_root.clone(),
                testable: false,
                replaces: Some("com.unity.sample".into()),
                replaced_requested_version: Some("2.0.0".into()),
                compat_version: Some("2.0.0".into()),
                compat: Some(unbound_project::UnboundCompat {
                    schema_version: 1,
                    replaces: "com.unity.sample".into(),
                    compat_version: "2.0.0".into(),
                    supported_versions: ">=2.0.0 <3.0.0".into(),
                    virtual_path_alias: true,
                    asmdef_guid_map: BTreeMap::new(),
                    guid_map,
                }),
            }],
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: unbound_project::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: Default::default(),
        };

        let db = project.asset_db();
        let discovered = discover_mobile_assets(
            &project,
            &db,
            AssetDiscoveryOptions {
                exclude_builtin_packages: true,
                exclude_samples: true,
                seed_shaders: true,
                seed_streaming_assets: true,
                seed_project_settings: true,
            },
        );
        let mat_file = pkg_root.join("Materials/CleanMat.mat");
        let unity_guid_parsed = Guid::parse(unity_mat_guid).unwrap();
        assert_eq!(
            discovered.guid_to_path.get(&unity_guid_parsed),
            Some(&mat_file)
        );
        assert!(
            discovered.all_reachable_files.contains(&mat_file),
            "material in com.unbound.sample referenced by Unity guidMap GUID must be reachable"
        );
        assert_eq!(
            discovered.path_to_alias_guids.get(&mat_file),
            Some(&vec![unity_guid_parsed])
        );

        let _ = fs::remove_dir_all(&dir);
    }
}
