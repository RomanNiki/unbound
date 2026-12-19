//! Host-side iOS asset, ASTC texture (`.utex`), model (`.umesh`), and material packing for
//! `unbound build ios`.
//!
//! Produces canonical `unbound_bundle::utex` / `unbound_bundle::umesh` containers and `YBinary`
//! `.udoc` descriptors under `Data/unbound/` with content-addressed host disk caching.
use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use unbound_bundle::utex::{UTEX_FORMAT_VERSION, UtexDimension, UtexFormat};
use unbound_project::Project;
use walkdir::WalkDir;

const IOS_UTEX_CACHE_VERSION: u32 = 5;
const IOS_UMESH_CACHE_VERSION: u32 = 3;

static ATOMIC_TMP_COUNTER: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

fn write_file_atomic(dest: &Path, bytes: &[u8]) -> Result<()> {
    let seq = ATOMIC_TMP_COUNTER.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = dest.with_extension(format!("tmp.{}.{seq}", std::process::id()));
    if let Err(err) = fs::write(&tmp, bytes) {
        let _ = fs::remove_file(&tmp);
        return Err(err.into());
    }
    if let Err(err) = fs::rename(&tmp, dest) {
        let _ = fs::remove_file(&tmp);
        return Err(err.into());
    }
    Ok(())
}

fn is_model_asset_ext(ext: &str) -> bool {
    matches!(
        ext,
        "obj" | "fbx" | "dae" | "3ds" | "blend" | "glb" | "gltf"
    )
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct PackedIosAssetIndex {
    pub textures: BTreeMap<String, PackedIosTextureMeta>,
    pub materials: BTreeMap<String, PackedIosMaterialMeta>,
    pub sprites: BTreeMap<String, PackedIosSpriteMeta>,
}

fn default_dim_2d() -> i32 {
    2
}

fn default_one_u32() -> u32 {
    1
}

fn default_one_i32() -> i32 {
    1
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosTextureMeta {
    pub name: String,
    pub pack_path: String,
    pub width: u32,
    pub height: u32,
    pub format: String,
    pub srgb: bool,
    #[serde(default)]
    pub is_cubemap: bool,
    #[serde(default)]
    pub readable: bool,
    pub wrap_mode: u32,
    #[serde(default)]
    pub wrap_u: i32,
    #[serde(default)]
    pub wrap_v: i32,
    #[serde(default)]
    pub wrap_w: i32,
    #[serde(default = "default_one_i32")]
    pub aniso_level: i32,
    #[serde(default = "default_dim_2d")]
    pub dimension: i32,
    #[serde(default = "default_one_u32")]
    pub layers: u32,
    #[serde(default)]
    pub usage_mode: i32,
    #[serde(default)]
    pub ignore_mipmap_limit: bool,
    pub filter_mode: u32,
    pub raw_bytes: u64,
    pub packed_bytes: u64,
}

fn default_one_f32() -> f32 {
    1.0
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosMaterialMeta {
    pub name: String,
    pub shader_name: String,
    /// `"lit"`, `"unlit"`, or `"sprite"`.
    pub shader_kind: String,
    pub color: [f32; 4],
    pub emission: [f32; 3],
    #[serde(default)]
    pub emission_enabled: bool,
    pub metallic: f32,
    pub smoothness: f32,
    pub main_tex_guid: String,
    pub main_tex_st: [f32; 4],
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub bump_tex_guid: String,
    #[serde(default = "default_one_f32")]
    pub bump_scale: f32,
    #[serde(default)]
    pub cutoff: f32,
    #[serde(default)]
    pub alpha_test: bool,
    pub alpha_blend: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosSpriteMeta {
    pub name: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub sprite_id: String,
    pub texture_guid: String,
    pub rect: [f32; 4],
    pub pivot: [f32; 2],
    pub pixels_per_unit: f32,
    #[serde(default)]
    pub border: [f32; 4],
    #[serde(default)]
    pub mesh_type: i32,
    #[serde(default)]
    pub polygon: bool,
}

#[derive(Debug, Clone, Default)]
pub struct IosAssetPackSummary {
    pub texture_count: usize,
    pub astc_texture_count: usize,
    pub texture_cache_hits: usize,
    pub model_count: usize,
    pub model_cache_hits: usize,
    pub material_count: usize,
    pub sprite_count: usize,
    pub resource_count: usize,
    pub packed_doc_count: usize,
    pub texture_raw_bytes: u64,
    pub texture_packed_bytes: u64,
    /// All 32-hex GUIDs referenced transitively by enabled build scenes, `Resources/`, and
    /// `ProjectSettings/` (used to preserve referenced scripts under NativeAOT trimming).
    pub reachable_guids: BTreeSet<String>,
    /// All `(assembly_name, full_type_name)` entries referenced via Unity `[SerializeReference]`
    /// `references` (`RefIds` / legacy hex tables) in packed scenes, prefabs, and `.asset` files,
    /// so NativeAOT preserves polymorphic managed reference types and registers their assemblies.
    pub serialize_reference_types: BTreeSet<(String, String)>,
}

/// One entry in `Data/unbound/resources.json`'s `Resources.Load*` lookup table.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosResourceEntry {
    /// Path relative to the innermost `Resources/` directory, without file extension.
    pub resource_path: String,
    pub guid: String,
    pub asset_path: String,
    pub kind: String,
}

/// Metadata for any packed asset loadable offline by GUID on iOS (`AssetDatabaseRuntime`).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosAssetEntry {
    pub guid: String,
    pub path: String,
    pub kind: String,
    pub main_file_id: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub main_name: Option<String>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub doc_path: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub raw_path: String,
}

/// Packed scene entry in `Data/unbound/resources.json` for `SceneManager.LoadScene*` on iOS.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosSceneEntry {
    pub name: String,
    pub path: String,
    pub guid: String,
    pub build_index: i32,
    pub doc_path: String,
}

/// Packed `PlayerSettings.m_PreloadedAssets` entry in `Data/unbound/resources.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosPreloadedAsset {
    pub guid: String,
    pub file_id: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosSortingLayer {
    pub name: String,
    pub id: i32,
    pub locked: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct PackedIosInputAxis {
    pub name: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub negative: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub positive: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub alt_negative: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub alt_positive: String,
    pub gravity: f32,
    pub dead: f32,
    pub sensitivity: f32,
    pub snap: bool,
    pub invert: bool,
    pub kind: i32,
    pub axis: i32,
    pub joy_num: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedIosProjectSettings {
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub tags: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub layers: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub sorting_layers: Vec<PackedIosSortingLayer>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub input_axes: Vec<PackedIosInputAxis>,
    pub fixed_delta_time: f32,
    pub maximum_delta_time: f32,
    pub time_scale: f32,
    pub color_space: i32,
    pub transparency_sort_mode: i32,
    pub transparency_sort_axis: [f32; 3],
    #[serde(default)]
    pub tier_use_hdr: [bool; 3],
}

impl Default for PackedIosProjectSettings {
    fn default() -> Self {
        Self {
            tags: Vec::new(),
            layers: Vec::new(),
            sorting_layers: Vec::new(),
            input_axes: Vec::new(),
            fixed_delta_time: 0.02,
            maximum_delta_time: 0.333_333_34,
            time_scale: 1.0,
            color_space: 0,
            transparency_sort_mode: 0,
            transparency_sort_axis: [0.0, 0.0, 1.0],
            tier_use_hdr: [false; 3],
        }
    }
}

/// Offline `Resources.Load*` and GUID asset index written to `Data/unbound/resources.json`.
#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct PackedIosResourcesIndex {
    pub resources: Vec<PackedIosResourceEntry>,
    pub assets: BTreeMap<String, PackedIosAssetEntry>,
    pub scenes: Vec<PackedIosSceneEntry>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub preloaded_assets: Vec<PackedIosPreloadedAsset>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub shader_names: Vec<String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub shader_guids: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub shader_headers: BTreeMap<String, String>,
    #[serde(default)]
    pub project_settings: PackedIosProjectSettings,
}

struct ReachableAssetWalk {
    guid_to_path: BTreeMap<String, PathBuf>,
    path_to_unity_rel: BTreeMap<PathBuf, String>,
    reachable: Option<BTreeSet<PathBuf>>,
    reachable_guids: BTreeSet<String>,
}

fn extract_resources_subpath(unity_rel_path: &str) -> Option<String> {
    let norm = unity_rel_path.replace('\\', "/");
    let segs: Vec<&str> = norm.split('/').collect();
    let res_idx = segs
        .iter()
        .rposition(|s| s.eq_ignore_ascii_case("Resources"))?;
    if res_idx + 1 >= segs.len() {
        return None;
    }
    let tail = segs[res_idx + 1..].join("/");
    let p = Path::new(&tail);
    let stem = match p.extension() {
        Some(_) => p.with_extension(""),
        None => p.to_path_buf(),
    };
    let s = stem.to_string_lossy().replace('\\', "/");
    let trimmed = s.trim_matches('/').to_string();
    (!trimmed.is_empty()).then_some(trimmed)
}

fn is_yaml_doc_asset_ext(ext: &str) -> bool {
    matches!(
        ext,
        "prefab"
            | "asset"
            | "mat"
            | "controller"
            | "overridecontroller"
            | "anim"
            | "playable"
            | "spriteatlas"
            | "spriteatlasv2"
            | "fontsettings"
            | "rendertexture"
            | "mixer"
            | "mask"
            | "cubemap"
            | "guiskin"
            | "flare"
            | "lighting"
            | "terrainlayer"
            | "physicmaterial"
            | "physicsmaterial"
            | "physicsmaterial2d"
            | "signal"
            | "brush"
            | "shadervariants"
            | "giparams"
    )
}

fn is_text_asset_ext(ext: &str) -> bool {
    const EXTS: &[&str] = &[
        "txt", "json", "bytes", "xml", "csv", "yaml", "yml", "html", "htm", "fnt", "md", "crt",
        "key", "pem", "cer", "der", "csr", "ini", "cfg", "conf", "plist", "tsv", "svg", "uss",
        "tss", "uxml", "cginc", "hlsl", "glsl", "lua",
    ];
    EXTS.iter().any(|e| ext.eq_ignore_ascii_case(e))
}

fn text_asset_kind(ext: &str) -> &'static str {
    if ext.eq_ignore_ascii_case("uxml") {
        "uxml"
    } else if ext.eq_ignore_ascii_case("uss") {
        "uss"
    } else if ext.eq_ignore_ascii_case("tss") {
        "tss"
    } else {
        "text"
    }
}

fn is_font_asset_ext(ext: &str) -> bool {
    matches!(ext, "ttf" | "otf")
}

fn is_audio_asset_ext(ext: &str) -> bool {
    matches!(ext, "wav" | "mp3" | "ogg" | "aif" | "aiff")
}

fn is_shader_asset_ext(ext: &str) -> bool {
    matches!(ext, "shader" | "shadergraph")
}

fn is_shadergraph_ext(ext: &str) -> bool {
    matches!(ext, "shadergraph" | "shadersubgraph")
}

fn is_compute_asset_ext(ext: &str) -> bool {
    ext.eq_ignore_ascii_case("compute")
}

/// Packs audio bytes for any asset in a reachability-pruned build or under `Resources/`, and
/// caps unpruned fallback scans at 512 KiB so stray unused audio files do not bloat bundles.
fn should_pack_audio_bytes(has_reachability: bool, is_resource: bool, byte_len: u64) -> bool {
    has_reachability || is_resource || byte_len <= 512 * 1024
}

/// Computes the GUID index across `Assets/` and resolved packages using `Project::asset_db()`,
/// plus the set of asset files reachable from enabled build scenes in `EditorBuildSettings.asset`,
/// `Resources/` folders (outside `Editor/`/`Tests/`), and `ProjectSettings/`.
fn collect_reachable_assets(
    project: &Project,
    asset_db: &unbound_project::AssetDb,
    override_scenes: &[String],
) -> (ReachableAssetWalk, Vec<(String, PathBuf)>, Vec<PathBuf>) {
    let resolved_override_scenes =
        crate::asset_discovery::resolve_override_scenes(project, override_scenes);
    let discovered = crate::asset_discovery::discover_mobile_assets_with_scenes(
        project,
        asset_db,
        crate::asset_discovery::AssetDiscoveryOptions {
            exclude_builtin_packages: false,
            exclude_samples: false,
            seed_shaders: false,
            seed_streaming_assets: false,
            seed_project_settings: true,
        },
        (!resolved_override_scenes.is_empty()).then_some(resolved_override_scenes.as_slice()),
    );

    let guid_to_path: BTreeMap<String, PathBuf> = discovered
        .guid_to_path
        .into_iter()
        .map(|(g, p)| (g.to_string().to_ascii_lowercase(), p))
        .collect();

    // Only enforce reachability filter if enabled scenes exist and at least one packable asset
    // is reachable; otherwise fall back to packing all Assets/ files for synthetic test projects.
    let reachable = discovered.reachable_files.and_then(|visited| {
        let has_packable = visited.iter().any(|p| {
            p.extension()
                .and_then(|e| e.to_str())
                .map(|s| s.to_ascii_lowercase())
                .is_some_and(|ext| {
                    unbound_assets::texture::EXTENSIONS.contains(&ext.as_str())
                        || matches!(
                            ext.as_str(),
                            "obj"
                                | "fbx"
                                | "dae"
                                | "3ds"
                                | "blend"
                                | "glb"
                                | "gltf"
                                | "mat"
                                | "prefab"
                                | "asset"
                                | "compute"
                        )
                })
        });
        has_packable.then_some(visited)
    });

    let walk = ReachableAssetWalk {
        guid_to_path,
        path_to_unity_rel: discovered.path_to_unity,
        reachable,
        reachable_guids: discovered.reachable_guids,
    };
    (walk, discovered.scenes, discovered.shader_files)
}

fn extract_meta_guid(text: &str) -> Option<String> {
    for line in text.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("guid:") {
            let g = rest.trim();
            if g.len() == 32 && g.bytes().all(|b| b.is_ascii_hexdigit()) {
                return Some(g.to_ascii_lowercase());
            }
        }
    }
    None
}

/// Descriptor for a reachable project asset whose `.meta` selects a `ScriptedImporter`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScriptedIosAssetRequest {
    pub guid: String,
    pub path: String,
    pub file: String,
    pub importer_guid: String,
    pub importer_file_id: i64,
}

/// Callback invoked by `pack_ios_assets_with_scripted` to evaluate `ScriptedImporter` assets in the
/// Editor managed runtime and return `guid -> (main_file_id, unity_yaml)`.
pub type ScriptedImporterFn<'a> =
    &'a mut dyn FnMut(&[ScriptedIosAssetRequest]) -> Result<BTreeMap<String, (i64, String)>>;

/// Scans the Unity project (`Assets/` and resolved `Packages/`) via `Project::asset_db()` and
/// packs textures (canonical `unbound_bundle::utex` ASTC/RGBA8), models (canonical
/// `unbound_bundle::umesh`), materials (`.mat`), sprites, reachable `Resources/**` assets, and
/// binary scene `.udoc` descriptors into `Data/unbound/` with host disk caching.
pub fn pack_ios_assets(project: &Project, unbound_data_dir: &Path) -> Result<IosAssetPackSummary> {
    pack_ios_assets_with_scenes(project, unbound_data_dir, &[], None)
}

pub fn pack_ios_assets_with_scripted(
    project: &Project,
    unbound_data_dir: &Path,
    scripted_importer: Option<ScriptedImporterFn<'_>>,
) -> Result<IosAssetPackSummary> {
    pack_ios_assets_with_scenes(project, unbound_data_dir, &[], scripted_importer)
}

pub fn pack_ios_assets_with_scenes(
    project: &Project,
    unbound_data_dir: &Path,
    override_scenes: &[String],
    scripted_importer: Option<ScriptedImporterFn<'_>>,
) -> Result<IosAssetPackSummary> {
    let assets_out = unbound_data_dir.join("assets");
    let tex_out = assets_out.join("textures");
    let models_out = assets_out.join("models");
    let docs_out = unbound_data_dir.join("docs");
    let raw_out = unbound_data_dir.join("raw");
    let fonts_out = unbound_data_dir.join("fonts");
    let audio_out = unbound_data_dir.join("audio");
    let scenes_out = unbound_data_dir.join("scenes");
    fs::create_dir_all(&tex_out)?;
    fs::create_dir_all(&models_out)?;
    fs::create_dir_all(&docs_out)?;
    fs::create_dir_all(&raw_out)?;
    fs::create_dir_all(&fonts_out)?;
    fs::create_dir_all(&audio_out)?;
    fs::create_dir_all(&scenes_out)?;

    let tex_cache_dir = project.unbound_dir().join("ios-texture-cache");
    let model_cache_dir = project.unbound_dir().join("ios-model-cache");
    fs::create_dir_all(&tex_cache_dir)?;
    fs::create_dir_all(&model_cache_dir)?;

    let asset_db = project.asset_db();
    let db_fingerprint = compute_asset_db_fingerprint(&asset_db);

    let mut index = PackedIosAssetIndex::default();
    let mut res_index = PackedIosResourcesIndex::default();
    let mut summary = IosAssetPackSummary::default();
    let (walk, discovered_scenes, mut discovered_shaders) =
        collect_reachable_assets(project, &asset_db, override_scenes);
    {
        let mut asset_sources: Vec<PathBuf> = discovered_scenes
            .iter()
            .map(|(_, p)| p.clone())
            .chain(discovered_shaders.iter().cloned())
            .collect();
        match &walk.reachable {
            Some(files) => asset_sources.extend(files.iter().cloned()),
            None => asset_sources.extend(walk.path_to_unity_rel.keys().cloned()),
        }
        crate::package_gate::verify_player_outputs(project, &asset_sources)?;
    }
    summary.reachable_guids = walk.reachable_guids;
    let mut discovered_shaders_set: BTreeSet<PathBuf> =
        discovered_shaders.iter().cloned().collect();

    let guid_map = walk.guid_to_path;
    let alias_to_primary_guid: std::collections::HashMap<String, String> = asset_db
        .guid_aliases()
        .map(|(alias, target)| {
            (
                alias.to_string().to_ascii_lowercase(),
                target.guid.to_string().to_ascii_lowercase(),
            )
        })
        .collect();
    let models_dir_for_synth = models_out.clone();
    let doc_loader = unbound_scene::DocumentLoader::new(|g: unbound_yaml::Guid| {
        guid_map.get(&g.to_string()).cloned()
    })
    .with_synthesizer(Box::new(move |guid, file| {
        let ext = file
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.to_ascii_lowercase())?;
        if matches!(
            ext.as_str(),
            "obj" | "fbx" | "dae" | "3ds" | "blend" | "glb" | "gltf"
        ) {
            let req_guid = guid.to_string().to_ascii_lowercase();
            let umesh_guid = alias_to_primary_guid.get(&req_guid).unwrap_or(&req_guid);
            let umesh_path = models_dir_for_synth.join(format!("{umesh_guid}.umesh"));
            if umesh_path.is_file() {
                return Some(
                    unbound_bundle::umesh::read_docs_blob_from_file(&umesh_path)
                        .and_then(|blob| unbound_scene::decode_documents(&blob)),
                );
            }
            return None;
        }
        if ext == "asset" {
            let data = std::fs::read(file).ok()?;
            return unbound_assets::serialized::is_binary(&data)
                .then(|| unbound_assets::serialized::documents(&data));
        }
        None
    }));

    // Collect candidate files in deterministic order: all reachable files (across Assets/ and
    // Packages/) or all non-Editor files under Assets/ when no build scenes are configured.
    // Models are packed before prefabs/scenes so `.umesh` containers exist when `doc_loader`
    // flattens `PrefabInstance` references to `.fbx`/`.obj` assets.
    let mut files: Vec<PathBuf> = if let Some(ref allow) = walk.reachable {
        allow
            .iter()
            .filter(|p| p.is_file() && !p.starts_with(project.root.join("ProjectSettings")))
            .cloned()
            .collect()
    } else {
        let assets_root = project.root.join("Assets");
        if assets_root.is_dir() {
            WalkDir::new(&assets_root)
                .into_iter()
                .filter_map(|e| e.ok())
                .filter(|e| e.file_type().is_file())
                .map(|e| e.into_path())
                .collect()
        } else {
            Vec::new()
        }
    };
    files.sort();
    files.dedup();
    files.sort_by(|a, b| {
        let is_model = |p: &Path| {
            p.extension().and_then(|e| e.to_str()).is_some_and(|e| {
                matches!(
                    e.to_ascii_lowercase().as_str(),
                    "obj" | "fbx" | "dae" | "3ds" | "blend" | "glb" | "gltf"
                )
            })
        };
        is_model(b).cmp(&is_model(a)).then_with(|| a.cmp(b))
    });

    let mut worklist: VecDeque<PathBuf> = files.into_iter().collect();
    let mut seen_files: BTreeSet<PathBuf> = worklist.iter().cloned().collect();
    let project_settings_root = project.root.join("ProjectSettings");

    struct PendingScriptedEntry {
        req: ScriptedIosAssetRequest,
        resource_path: Option<String>,
        ext: String,
        src_path: PathBuf,
    }
    fn queue_shadergraph_scripted_entry(
        guid: &str,
        rel_str: &str,
        path: &Path,
        ext: &str,
        meta_val: &unbound_yaml::Value,
        seen_scripted_guids: &mut BTreeSet<String>,
        pending_scripted: &mut Vec<PendingScriptedEntry>,
    ) {
        if !seen_scripted_guids.insert(guid.to_string()) {
            return;
        }
        let script_ref = meta_val
            .get("ScriptedImporter")
            .and_then(|si| si.get("script"))
            .and_then(|v| v.as_ref());
        pending_scripted.push(PendingScriptedEntry {
            req: ScriptedIosAssetRequest {
                guid: guid.to_string(),
                path: rel_str.to_string(),
                file: path.to_string_lossy().into_owned(),
                importer_guid: script_ref
                    .filter(|r| !r.guid.is_zero())
                    .map(|r| r.guid.to_string().to_ascii_lowercase())
                    .unwrap_or_default(),
                importer_file_id: script_ref.map(|r| r.file_id).unwrap_or(0),
            },
            resource_path: None,
            ext: ext.to_string(),
            src_path: path.to_path_buf(),
        });
    }
    let mut pending_scripted: Vec<PendingScriptedEntry> = Vec::new();
    let mut seen_scripted_guids: BTreeSet<String> = BTreeSet::new();

    while let Some(path) = worklist.pop_front() {
        let path = &path;
        let rel_str = walk
            .path_to_unity_rel
            .get(path)
            .cloned()
            .or_else(|| {
                path.strip_prefix(&project.root)
                    .ok()
                    .map(|r| r.to_string_lossy().replace('\\', "/"))
            })
            .unwrap_or_default();
        if rel_str.is_empty()
            || rel_str
                .split('/')
                .any(|seg| seg.eq_ignore_ascii_case("Editor") || seg.eq_ignore_ascii_case("Tests"))
        {
            continue;
        }
        let Some(ext) = path
            .extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
        else {
            continue;
        };
        if ext == "meta" || ext == "cs" || ext == "unity" || ext == "dll" {
            continue;
        }

        let (guid, meta_val) = read_asset_guid_and_meta(path, &rel_str);
        let mut main_file_id = meta_val
            .get("mainObjectFileID")
            .and_then(|v| v.as_i64())
            .unwrap_or(0);
        let mut main_name: Option<String> = None;
        let resource_path = extract_resources_subpath(&rel_str);
        let mut packed_kind: Option<&'static str> = None;
        let mut doc_rel = String::new();
        let mut raw_rel = String::new();

        // Bake reachable `.shadergraph` / `.shadersubgraph` assets through the Editor
        // `ScriptedImporter` (regardless of whether `.meta` uses `ScriptedImporter` or legacy
        // `DefaultImporter`) so `ShaderGraphImporter` writes compiled `.shader` sources into
        // `generated-shaders/` before `precompile_project_shaders` runs.
        if is_shadergraph_ext(&ext) {
            queue_shadergraph_scripted_entry(
                &guid,
                &rel_str,
                &path,
                &ext,
                &meta_val,
                &mut seen_scripted_guids,
                &mut pending_scripted,
            );
            if ext == "shadersubgraph" {
                continue;
            }
        }

        // Check if this asset uses a custom `ScriptedImporter` in its `.meta` (for example custom
        // certificate/key or data importers producing ScriptableObjects).
        if !unbound_assets::texture::EXTENSIONS.contains(&ext.as_str())
            && !is_model_asset_ext(&ext)
            && ext != "mat"
            && ext != "prefab"
            && !is_yaml_doc_asset_ext(&ext)
            && !is_font_asset_ext(&ext)
            && !is_audio_asset_ext(&ext)
            && !is_shader_asset_ext(&ext)
            && !is_compute_asset_ext(&ext)
            && let Some(si) = meta_val.get("ScriptedImporter")
            && let Some(script_ref) = si.get("script").and_then(|v| v.as_ref())
            && !script_ref.guid.is_zero()
        {
            if seen_scripted_guids.insert(guid.clone()) {
                pending_scripted.push(PendingScriptedEntry {
                    req: ScriptedIosAssetRequest {
                        guid,
                        path: rel_str,
                        file: path.to_string_lossy().into_owned(),
                        importer_guid: script_ref.guid.to_string().to_ascii_lowercase(),
                        importer_file_id: script_ref.file_id,
                    },
                    resource_path,
                    ext,
                    src_path: path.clone(),
                });
            }
            continue;
        }

        if unbound_assets::texture::EXTENSIONS.contains(&ext.as_str()) {
            if let Err(err) = pack_single_texture(
                path,
                &guid,
                &meta_val,
                &tex_out,
                Some(&tex_cache_dir),
                &mut index,
                &mut summary,
            ) {
                tracing::warn!("skipping iOS texture {}: {err:#}", rel_str);
            } else {
                packed_kind = Some("texture");
            }
        } else if is_model_asset_ext(&ext) {
            match pack_single_model(
                path,
                &guid,
                &rel_str,
                &meta_val,
                &project.version,
                &asset_db,
                &db_fingerprint,
                &models_out,
                Some(&model_cache_dir),
                &mut summary,
            ) {
                Err(err) => {
                    tracing::warn!("skipping iOS model {}: {err:#}", rel_str);
                }
                Ok((model_main_fid, model_doc_rel, model_ref_guids)) => {
                    if model_main_fid != 0 {
                        main_file_id = model_main_fid;
                    }
                    doc_rel = model_doc_rel;
                    packed_kind = Some("model");
                    enqueue_discovered_model_guids(
                        &model_ref_guids,
                        &guid_map,
                        &project_settings_root,
                        &mut summary.reachable_guids,
                        &mut seen_files,
                        &mut worklist,
                        &mut discovered_shaders,
                        &mut discovered_shaders_set,
                    );
                }
            }
        } else if ext == "mat" {
            if let Ok(mat) = parse_unity_material(path) {
                index.materials.insert(guid.clone(), mat);
                summary.material_count += 1;
            }
            if let Ok(docs) = load_or_parse_yaml_docs(&doc_loader, path)
                && !docs.is_empty()
            {
                let bin = unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs))?;
                let out_file = docs_out.join(format!("{guid}.udoc"));
                fs::write(&out_file, bin)?;
                doc_rel = format!("docs/{guid}.udoc");
                summary.packed_doc_count += 1;
                packed_kind = Some("yaml");
            }
        } else if ext == "prefab" {
            if let Ok(docs) = load_or_parse_yaml_docs(&doc_loader, path)
                && !docs.is_empty()
            {
                if let Some((root_fid, root_name)) = unbound_scene::prefab_root_game_object(&docs) {
                    main_file_id = root_fid;
                    let stem = Path::new(&rel_str)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or("");
                    if !root_name.is_empty() && root_name != stem {
                        main_name = Some(root_name.to_string());
                    }
                }
                collect_serialize_reference_types(&docs, &mut summary.serialize_reference_types);
                let bin = unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs))?;
                let out_file = docs_out.join(format!("{guid}.udoc"));
                fs::write(&out_file, bin)?;
                doc_rel = format!("docs/{guid}.udoc");
                summary.packed_doc_count += 1;
                packed_kind = Some("prefab");
            }
        } else if is_yaml_doc_asset_ext(&ext) {
            if let Ok(docs) = load_or_parse_yaml_docs(&doc_loader, path)
                && !docs.is_empty()
            {
                collect_serialize_reference_types(&docs, &mut summary.serialize_reference_types);
                let bin = unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs))?;
                let out_file = docs_out.join(format!("{guid}.udoc"));
                fs::write(&out_file, bin)?;
                doc_rel = format!("docs/{guid}.udoc");
                summary.packed_doc_count += 1;
                packed_kind = Some("yaml");
                // Keep raw bytes for YAML LightingDataAsset / LightProbes so iOS `lighting-data`
                // can decode them through the shared parser too.
                if ext == "asset"
                    && docs.iter().any(|d| {
                        d.class_id == unbound_bundle::lighting::LIGHTING_DATA_ASSET_CLASS_ID
                            || d.class_id == unbound_bundle::lighting::LIGHT_PROBES_CLASS_ID
                    })
                    && let Ok(bytes) = fs::read(path)
                {
                    let raw_file = raw_out.join(format!("{guid}.bin"));
                    fs::write(&raw_file, bytes)?;
                    raw_rel = format!("raw/{guid}.bin");
                }
            } else if ext == "asset"
                && let Ok(bytes) = fs::read(path)
                && unbound_bundle::serialized::looks_like_binary_header(&bytes, bytes.len() as u64)
                && unbound_bundle::serialized::SerializedFile::parse(&bytes).is_ok()
            {
                // Binary SerializedFile `.asset` (e.g. `LightingData.asset`, binary `LightProbes`)
                // cannot parse as YAML; pack raw bytes so iOS `lighting-data` decodes them at runtime.
                let raw_file = raw_out.join(format!("{guid}.bin"));
                fs::write(&raw_file, bytes)?;
                raw_rel = format!("raw/{guid}.bin");
                packed_kind = Some("binary-asset");
            }
        } else if is_text_asset_ext(&ext) {
            if let Ok(bytes) = fs::read(path) {
                let out_file = raw_out.join(format!("{guid}.bin"));
                fs::write(&out_file, bytes)?;
                raw_rel = format!("raw/{guid}.bin");
                packed_kind = Some(text_asset_kind(&ext));
            }
        } else if is_font_asset_ext(&ext) {
            if let Ok(bytes) = fs::read(path) {
                let out_file = fonts_out.join(format!("{guid}.{ext}"));
                fs::write(&out_file, bytes)?;
                raw_rel = format!("fonts/{guid}.{ext}");
                packed_kind = Some("font");
            }
        } else if is_audio_asset_ext(&ext) {
            if let Ok(meta) = fs::metadata(path) {
                if should_pack_audio_bytes(
                    walk.reachable.is_some(),
                    resource_path.is_some(),
                    meta.len(),
                ) && let Ok(bytes) = fs::read(path)
                {
                    let out_file = audio_out.join(format!("{guid}.{ext}"));
                    fs::write(&out_file, bytes)?;
                    raw_rel = format!("audio/{guid}.{ext}");
                }
                packed_kind = Some("audio");
            }
        } else if is_shader_asset_ext(&ext) {
            main_file_id = 4_800_000;
            packed_kind = Some("shader");
        } else if is_compute_asset_ext(&ext) {
            if let Ok(bytes) = fs::read(path) {
                let out_file = raw_out.join(format!("{guid}.bin"));
                fs::write(&out_file, bytes)?;
                raw_rel = format!("raw/{guid}.bin");
                main_file_id = 7_200_000;
                packed_kind = Some("compute");
            }
        }

        if let Some(kind) = packed_kind {
            res_index.assets.insert(
                guid.clone(),
                PackedIosAssetEntry {
                    guid: guid.clone(),
                    path: rel_str.clone(),
                    kind: kind.to_string(),
                    main_file_id,
                    main_name,
                    doc_path: doc_rel,
                    raw_path: raw_rel,
                },
            );
            if let Some(res_path) = resource_path {
                res_index.resources.push(PackedIosResourceEntry {
                    resource_path: res_path,
                    guid,
                    asset_path: rel_str,
                    kind: kind.to_string(),
                });
                summary.resource_count += 1;
            }
        }
    }

    // Ensure every non-Editor/non-Tests `.shadergraph` and `.shadersubgraph` asset across the
    // project and packages is baked into `generated-shaders/` before `precompile_project_shaders`
    // runs — even when referenced solely from Addressables bundles rather than `EditorBuildSettings`
    // scenes (which are the only roots in `walk.reachable`).
    let mut extra_shadergraphs: BTreeSet<PathBuf> = BTreeSet::new();
    for p in &discovered_shaders {
        if p.extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| is_shadergraph_ext(&e.to_ascii_lowercase()))
        {
            extra_shadergraphs.insert(p.clone());
        }
    }
    for p in guid_map.values() {
        if p.extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| is_shadergraph_ext(&e.to_ascii_lowercase()))
        {
            extra_shadergraphs.insert(p.clone());
        }
    }
    for sg_path in extra_shadergraphs {
        if !sg_path.is_file() {
            continue;
        }
        let rel_str = walk
            .path_to_unity_rel
            .get(&sg_path)
            .cloned()
            .or_else(|| {
                sg_path
                    .strip_prefix(&project.root)
                    .ok()
                    .map(|r| r.to_string_lossy().replace('\\', "/"))
            })
            .unwrap_or_default();
        if rel_str.is_empty()
            || crate::asset_discovery::has_editor_segment(&rel_str)
            || crate::asset_discovery::has_test_segment(&rel_str, false)
            || rel_str.split('/').any(|seg| seg.ends_with('~'))
        {
            continue;
        }
        let Some(ext) = sg_path
            .extension()
            .and_then(|e| e.to_str())
            .map(|s| s.to_ascii_lowercase())
        else {
            continue;
        };
        let (guid, meta_val) = read_asset_guid_and_meta(&sg_path, &rel_str);
        queue_shadergraph_scripted_entry(
            &guid,
            &rel_str,
            &sg_path,
            &ext,
            &meta_val,
            &mut seen_scripted_guids,
            &mut pending_scripted,
        );
        if ext == "shadergraph" && !res_index.assets.contains_key(&guid) {
            res_index.assets.insert(
                guid.clone(),
                PackedIosAssetEntry {
                    guid,
                    path: rel_str,
                    kind: "shader".to_string(),
                    main_file_id: 4_800_000,
                    main_name: None,
                    doc_path: String::new(),
                    raw_path: String::new(),
                },
            );
        }
    }

    if !pending_scripted.is_empty() {
        let imported_map = if let Some(import_fn) = scripted_importer {
            let reqs: Vec<ScriptedIosAssetRequest> =
                pending_scripted.iter().map(|p| p.req.clone()).collect();
            import_fn(&reqs).unwrap_or_default()
        } else {
            BTreeMap::new()
        };
        let mut extra_guids: Vec<unbound_yaml::Guid> = Vec::new();
        for item in pending_scripted {
            if is_shadergraph_ext(&item.ext) {
                // `.shadergraph` entries are already registered as `kind = "shader"` above;
                // importing them via the scripted callback only populates `generated-shaders/`.
                continue;
            }
            let guid = item.req.guid;
            let rel_str = item.req.path;
            let mut packed_kind: Option<&'static str> = None;
            let mut doc_rel = String::new();
            let mut raw_rel = String::new();
            let mut main_file_id = 0i64;

            if let Some((fid, yaml)) = imported_map.get(&guid)
                && let Ok(docs) = unbound_yaml::parse_documents(yaml)
                && !docs.is_empty()
            {
                extra_guids.clear();
                crate::asset_discovery::scan_guid_references(yaml.as_bytes(), &mut extra_guids);
                for eg in &extra_guids {
                    summary
                        .reachable_guids
                        .insert(eg.to_string().to_ascii_lowercase());
                }
                collect_serialize_reference_types(&docs, &mut summary.serialize_reference_types);
                let bin = unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs))?;
                fs::write(docs_out.join(format!("{guid}.udoc")), bin)?;
                doc_rel = format!("docs/{guid}.udoc");
                main_file_id = *fid;
                summary.packed_doc_count += 1;
                packed_kind = Some("yaml");
            } else if is_text_asset_ext(&item.ext)
                && let Ok(bytes) = fs::read(&item.src_path)
            {
                fs::write(raw_out.join(format!("{guid}.bin")), bytes)?;
                raw_rel = format!("raw/{guid}.bin");
                packed_kind = Some(text_asset_kind(&item.ext));
            }

            if let Some(kind) = packed_kind {
                res_index.assets.insert(
                    guid.clone(),
                    PackedIosAssetEntry {
                        guid: guid.clone(),
                        path: rel_str.clone(),
                        kind: kind.to_string(),
                        main_file_id,
                        main_name: None,
                        doc_path: doc_rel,
                        raw_path: raw_rel,
                    },
                );
                if let Some(res_path) = item.resource_path {
                    res_index.resources.push(PackedIosResourceEntry {
                        resource_path: res_path,
                        guid,
                        asset_path: rel_str,
                        kind: kind.to_string(),
                    });
                    summary.resource_count += 1;
                }
            }
        }
    }

    // Pack enabled build scenes (or discovered `.unity` scenes when none are listed in
    // `EditorBuildSettings.asset`) into compact `YBinary` `.udoc` files so `Unbound.IosHost` and
    // `SceneManager.LoadScene*` instantiate scenes with full prefab/UI/serialized-field fidelity.
    for (idx, (scene_rel, src)) in discovered_scenes.iter().enumerate() {
        if !src.is_file() {
            continue;
        }
        if let Ok(docs) = load_or_parse_yaml_docs(&doc_loader, src)
            && !docs.is_empty()
        {
            collect_serialize_reference_types(&docs, &mut summary.serialize_reference_types);
            let bin = unbound_bundle::udoc::encode(&unbound_scene::encode_documents(&docs))?;
            let rel_doc = format!("scenes/{idx}.udoc");
            fs::write(unbound_data_dir.join(&rel_doc), bin)?;
            let name = src
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("Scene")
                .to_string();
            let (guid, _) = read_asset_guid_and_meta(src, scene_rel);
            res_index.scenes.push(PackedIosSceneEntry {
                name,
                path: scene_rel.replace('\\', "/"),
                guid,
                build_index: idx as i32,
                doc_path: rel_doc,
            });
            summary.packed_doc_count += 1;
        }
    }

    for (guid, file_id) in &project.settings.preloaded_assets {
        let g = guid.to_string().to_ascii_lowercase();
        if !g.is_empty() && *file_id != 0 {
            res_index.preloaded_assets.push(PackedIosPreloadedAsset {
                guid: g,
                file_id: *file_id,
            });
        }
    }

    res_index.resources.sort_by(|a, b| {
        a.resource_path
            .cmp(&b.resource_path)
            .then(a.asset_path.cmp(&b.asset_path))
    });

    // Register `unbound-compat.json` GUID aliases in the packed iOS texture, material, sprite,
    // and resource indices so original Unity GUIDs resolve identically to the clean-room GUIDs.
    let mut sprite_alias_additions: Vec<(String, PackedIosSpriteMeta)> = Vec::new();
    for (alias_guid, target_asset) in asset_db.guid_aliases() {
        let orig_key = target_asset.guid.to_string().to_ascii_lowercase();
        let alias_key = alias_guid.to_string().to_ascii_lowercase();
        if orig_key == alias_key {
            continue;
        }
        if let Some(tex) = index.textures.get(&orig_key).cloned() {
            index.textures.entry(alias_key.clone()).or_insert(tex);
        }
        if let Some(mat) = index.materials.get(&orig_key).cloned() {
            index.materials.entry(alias_key.clone()).or_insert(mat);
        }
        let sprite_prefix = format!("{orig_key}:");
        for (k, sp) in index.sprites.range(sprite_prefix.clone()..) {
            let Some(rest) = k.strip_prefix(&sprite_prefix) else {
                break;
            };
            sprite_alias_additions.push((format!("{alias_key}:{rest}"), sp.clone()));
        }
        if let Some(asset_entry) = res_index.assets.get(&orig_key).cloned() {
            res_index.assets.entry(alias_key).or_insert(asset_entry);
        }
    }
    for (k, sp) in sprite_alias_additions {
        index.sprites.entry(k).or_insert(sp);
    }

    // Write asset index JSON and offline Resources/AssetDatabase index JSON.
    fs::write(
        assets_out.join("index.json"),
        serde_json::to_string_pretty(&index)?,
    )?;
    // Record declared `Shader "<name>"` names, `.shader.meta` GUIDs, and stripped ShaderLab pass
    // headers from project and package `.shader` files discovered via `AssetDb`.
    let mut shader_names: BTreeSet<String> = BTreeSet::new();
    let mut shader_guids: BTreeMap<String, String> = BTreeMap::new();
    let mut shader_headers: BTreeMap<String, String> = BTreeMap::new();
    for shader_path in &discovered_shaders {
        let ext_lower = shader_path
            .extension()
            .and_then(|s| s.to_str())
            .map(|s| s.to_ascii_lowercase())
            .unwrap_or_default();
        if ext_lower == "shadergraph" {
            let text_opt = fs::read_to_string(shader_path).ok();
            let name = crate::shader_precompile::declared_shadergraph_name_from_text(
                shader_path,
                text_opt.as_deref(),
            )
            .unwrap_or_else(|| "Shader Graphs/Graph".to_string());
            shader_names.insert(name.clone());
            if let Some(ref text) = text_opt {
                let synth = synthesize_shadergraph_header(&name, text);
                shader_headers.entry(name.clone()).or_insert(synth);
            }
            let meta_path = PathBuf::from(format!("{}.meta", shader_path.display()));
            if let Ok(meta_text) = fs::read_to_string(&meta_path)
                && let Some(guid) = extract_meta_guid(&meta_text)
            {
                shader_guids.insert(guid, name);
            }
            continue;
        }
        if ext_lower != "shader" {
            continue;
        }
        if let Ok(text) = fs::read_to_string(shader_path)
            && let Some(name) = unbound_shaders::shader_tags::declared_shader_name(&text)
        {
            let name = name.trim();
            if !name.is_empty() {
                shader_names.insert(name.to_string());
                shader_headers
                    .entry(name.to_string())
                    .or_insert_with(|| compact_shaderlab_header(&text));
                let meta_path = PathBuf::from(format!("{}.meta", shader_path.display()));
                if let Ok(meta_text) = fs::read_to_string(&meta_path)
                    && let Some(guid) = extract_meta_guid(&meta_text)
                {
                    shader_guids.insert(guid, name.to_string());
                }
            }
        }
    }
    for (alias_guid, target_asset) in asset_db.guid_aliases() {
        let orig_key = target_asset.guid.to_string().to_ascii_lowercase();
        let alias_key = alias_guid.to_string().to_ascii_lowercase();
        if let Some(name) = shader_guids.get(&orig_key).cloned() {
            shader_guids.entry(alias_key).or_insert(name);
        }
    }
    res_index.shader_names = shader_names.into_iter().collect();
    res_index.shader_guids = shader_guids;
    res_index.shader_headers = shader_headers;
    res_index.project_settings = stage_ios_project_settings(project, unbound_data_dir)?;

    fs::write(
        unbound_data_dir.join("resources.json"),
        serde_json::to_string_pretty(&res_index)?,
    )?;

    Ok(summary)
}

/// Strips CG/HLSL/GLSL program bodies from a `.shader` file while preserving ShaderLab
/// SubShader/Pass commands and `#pragma surface` / `UnpackToVec2` hints for offline
/// `ShaderLab.ParsePassState` + `ShaderLab.Queue` parsing on iOS.
pub(crate) fn compact_shaderlab_header(source: &str) -> String {
    let has_packed_uv = source.contains("UnpackToVec2");
    let mut has_surface = false;
    let mut out = String::with_capacity(512);
    let mut in_program = false;
    let mut in_block_comment = false;
    for line in source.lines() {
        // Strip `/* ... */` and `// ...` comments while tracking multiline block comments so
        // commented-out `#pragma surface` or `CGPROGRAM` lines never trigger false positives.
        let mut active = String::with_capacity(line.len());
        let bytes = line.as_bytes();
        let mut i = 0;
        while i < bytes.len() {
            if in_block_comment {
                if i + 1 < bytes.len() && bytes[i] == b'*' && bytes[i + 1] == b'/' {
                    in_block_comment = false;
                    i += 2;
                } else {
                    i += 1;
                }
            } else if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'/' {
                break;
            } else if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'*' {
                in_block_comment = true;
                i += 2;
            } else {
                let ch = line[i..].chars().next().unwrap();
                active.push(ch);
                i += ch.len_utf8();
            }
        }
        let trimmed = active.trim();
        if trimmed.is_empty() {
            continue;
        }
        let upper = trimmed.to_ascii_uppercase();
        if !in_program {
            if upper.starts_with("CGPROGRAM")
                || upper.starts_with("HLSLPROGRAM")
                || upper.starts_with("GLSLPROGRAM")
                || upper.starts_with("CGINCLUDE")
                || upper.starts_with("HLSLINCLUDE")
                || upper.starts_with("GLSLINCLUDE")
            {
                in_program = true;
                continue;
            }
            out.push_str(trimmed);
            out.push('\n');
        } else {
            if trimmed.to_ascii_lowercase().contains("#pragma surface") {
                has_surface = true;
            }
            if upper.starts_with("ENDCG")
                || upper.starts_with("ENDHLSL")
                || upper.starts_with("ENDGLSL")
            {
                in_program = false;
            }
        }
    }
    if has_packed_uv {
        out.push_str("// UnpackToVec2\n");
    }
    if has_surface {
        // Emit inside a minimal non-comment program block so `ShaderLab.ParsePassState`
        // preserves `#pragma surface` after stripping comments while still stripping the block
        // before tokenizing ShaderLab commands.
        out.push_str("CGPROGRAM\n#pragma surface surf Standard\nENDCG\n");
    }
    out
}

/// Stages essential `ProjectSettings/*.asset` YAML files into `Data/unbound/ProjectSettings/`
/// and extracts runtime settings (tags, layers, sorting layers, time, color space, transparency
/// sort mode/axis) for `Unbound.IosHost`.
fn stage_ios_project_settings(
    project: &Project,
    unbound_data_dir: &Path,
) -> Result<PackedIosProjectSettings> {
    const FILES: &[&str] = &[
        "TagManager.asset",
        "Physics2DSettings.asset",
        "DynamicsManager.asset",
        "AudioManager.asset",
        "TimeManager.asset",
        "GraphicsSettings.asset",
        "QualitySettings.asset",
        "InputManager.asset",
        "ProjectSettings.asset",
    ];
    let src_dir = project.root.join("ProjectSettings");
    let dst_dir = unbound_data_dir.join("ProjectSettings");
    if src_dir.is_dir() {
        fs::create_dir_all(&dst_dir)?;
        for name in FILES {
            let src = src_dir.join(name);
            if src.is_file() {
                let _ = fs::copy(&src, dst_dir.join(name));
            }
        }
    }

    let mut out = PackedIosProjectSettings {
        tags: project.settings.tags.clone(),
        layers: project.settings.layers.clone(),
        tier_use_hdr: [
            project
                .settings
                .tier_settings(i64::from(crate::execute_method::BUILD_TARGET_GROUP_IOS), 0)
                .hdr,
            project
                .settings
                .tier_settings(i64::from(crate::execute_method::BUILD_TARGET_GROUP_IOS), 1)
                .hdr,
            project
                .settings
                .tier_settings(i64::from(crate::execute_method::BUILD_TARGET_GROUP_IOS), 2)
                .hdr,
        ],
        ..Default::default()
    };

    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("TagManager.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
        && let Some(seq) = body
            .get("m_SortingLayers")
            .and_then(unbound_yaml::Value::as_seq)
    {
        for item in seq {
            let name = item
                .get("name")
                .and_then(unbound_yaml::Value::as_str)
                .unwrap_or("")
                .to_string();
            let id = item
                .get("uniqueID")
                .and_then(unbound_yaml::Value::as_i64)
                .unwrap_or(0) as i32;
            let locked = item
                .get("locked")
                .and_then(unbound_yaml::Value::as_i64)
                .unwrap_or(0)
                != 0;
            out.sorting_layers
                .push(PackedIosSortingLayer { name, id, locked });
        }
    }
    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("TimeManager.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
    {
        if let Some(v) = body
            .get("Fixed Timestep")
            .and_then(unbound_yaml::Value::as_f64)
            && v > 0.0
        {
            out.fixed_delta_time = v as f32;
        }
        if let Some(v) = body
            .get("Maximum Allowed Timestep")
            .and_then(unbound_yaml::Value::as_f64)
            && v > 0.0
        {
            out.maximum_delta_time = v as f32;
        }
        if let Some(v) = body
            .get("m_TimeScale")
            .and_then(unbound_yaml::Value::as_f64)
            && v >= 0.0
        {
            out.time_scale = v as f32;
        }
    }
    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("ProjectSettings.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
        && let Some(cs) = body
            .get("m_ActiveColorSpace")
            .and_then(unbound_yaml::Value::as_i64)
    {
        out.color_space = cs as i32;
    }
    if let Ok(docs) = unbound_yaml::reads::read_documents(&src_dir.join("GraphicsSettings.asset"))
        && let Some(body) = docs.first().map(|d| &d.body)
    {
        if let Some(mode) = body
            .get("m_TransparencySortMode")
            .and_then(unbound_yaml::Value::as_i64)
        {
            out.transparency_sort_mode = mode as i32;
        }
        if let Some(axis) = body.get("m_TransparencySortAxis") {
            let x = axis
                .get("x")
                .and_then(unbound_yaml::Value::as_f64)
                .unwrap_or(0.0) as f32;
            let y = axis
                .get("y")
                .and_then(unbound_yaml::Value::as_f64)
                .unwrap_or(0.0) as f32;
            let z = axis
                .get("z")
                .and_then(unbound_yaml::Value::as_f64)
                .unwrap_or(1.0) as f32;
            out.transparency_sort_axis = [x, y, z];
        }
    }
    out.input_axes = parse_input_manager_axes(&src_dir.join("InputManager.asset"));
    Ok(out)
}

fn parse_input_manager_axes(path: &Path) -> Vec<PackedIosInputAxis> {
    let mut axes = Vec::new();
    if let Ok(docs) = unbound_yaml::reads::read_documents(path)
        && let Some(body) = docs.first().map(|d| &d.body)
        && let Some(seq) = body.get("m_Axes").and_then(unbound_yaml::Value::as_seq)
    {
        for item in seq {
            let name = item
                .get("m_Name")
                .and_then(unbound_yaml::Value::as_str)
                .unwrap_or("")
                .to_string();
            if name.is_empty() {
                continue;
            }
            let str_field = |k: &str| {
                item.get(k)
                    .and_then(unbound_yaml::Value::as_str)
                    .unwrap_or("")
                    .to_string()
            };
            let f32_field = |k: &str| {
                item.get(k)
                    .and_then(unbound_yaml::Value::as_f64)
                    .unwrap_or(0.0) as f32
            };
            let i32_field = |k: &str| {
                item.get(k)
                    .and_then(unbound_yaml::Value::as_i64)
                    .unwrap_or(0) as i32
            };
            let bool_field = |k: &str| {
                item.get(k)
                    .and_then(unbound_yaml::Value::as_i64)
                    .unwrap_or(0)
                    != 0
            };
            axes.push(PackedIosInputAxis {
                name,
                negative: str_field("negativeButton"),
                positive: str_field("positiveButton"),
                alt_negative: str_field("altNegativeButton"),
                alt_positive: str_field("altPositiveButton"),
                gravity: f32_field("gravity"),
                dead: f32_field("dead"),
                sensitivity: f32_field("sensitivity"),
                snap: bool_field("snap"),
                invert: bool_field("invert"),
                kind: i32_field("type"),
                axis: i32_field("axis"),
                joy_num: i32_field("joyNum"),
            });
        }
    }
    axes
}

fn load_or_parse_yaml_docs<F>(
    loader: &unbound_scene::DocumentLoader<F>,
    path: &Path,
) -> Result<Vec<unbound_yaml::Document>>
where
    F: Fn(unbound_yaml::Guid) -> Option<PathBuf> + Send + Sync,
{
    if let Ok(docs) = loader.load(path)
        && !docs.is_empty()
    {
        return Ok(docs);
    }
    let text = fs::read_to_string(path)?;
    Ok(unbound_yaml::parse_documents(&text)?)
}

fn read_asset_guid_and_meta(path: &Path, rel_str: &str) -> (String, unbound_yaml::Value) {
    let meta_path = PathBuf::from(format!("{}.meta", path.display()));
    if let Ok(text) = fs::read_to_string(&meta_path)
        && let Ok(val) = unbound_yaml::parse_meta_value(&text)
        && let Some(guid) = val
            .get("guid")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|s| !s.is_empty())
    {
        return (guid.to_ascii_lowercase(), val);
    }
    let hash = blake3::hash(rel_str.as_bytes());
    let mut fallback_guid = String::with_capacity(32);
    for b in &hash.as_bytes()[..16] {
        fallback_guid.push_str(&format!("{b:02x}"));
    }
    (fallback_guid, unbound_yaml::Value::Null)
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct CachedIosTextureSidecar {
    is_astc: bool,
    meta: PackedIosTextureMeta,
    sprites: Vec<(String, PackedIosSpriteMeta)>,
}

fn compute_asset_db_fingerprint(db: &unbound_project::AssetDb) -> [u8; 32] {
    let mut entries: Vec<(&str, String)> = db
        .iter()
        .filter(|a| !a.is_folder)
        .map(|a| (a.path.as_str(), a.guid.to_string()))
        .collect();
    entries.sort_unstable_by(|a, b| a.0.cmp(b.0).then_with(|| a.1.cmp(&b.1)));
    let mut h = blake3::Hasher::new();
    for (p, g) in entries {
        h.update(p.as_bytes());
        h.update(b"\0");
        h.update(g.as_bytes());
        h.update(b"\n");
    }
    *h.finalize().as_bytes()
}

/// Flattens an [`unbound_assets::texture::ImportedTexture`] into the `.utex` v3 subresource order
/// `(dimension, layer_count, mip_count, Vec<(width, height, level_idx, slice_bytes)>)`.
///
/// For `Texture3D`, `unbound_assets::texture::volume_chain` packs each mip level's depth slices
/// back-to-back in a single `MipLevel::data` buffer (`w * h * depth_at_mip * bpp`), which this
/// helper splits into `depth_at_mip` individual 2D slices so `utex::encode_layered` receives the
/// exact expected slice count.
pub(crate) fn flatten_imported_subresources<'a>(
    imported: &'a unbound_assets::texture::ImportedTexture,
) -> Result<(UtexDimension, u32, u16, Vec<(u32, u32, u16, &'a [u8])>)> {
    if imported.mips.is_empty() {
        anyhow::bail!("imported texture has no mip levels");
    }
    match imported.settings.shape {
        unbound_assets::texture::TextureShape::Cube => {
            let layers = imported.layers.max(1);
            if layers == 6 && imported.mips.len() % 6 == 0 {
                let mip_count = (imported.mips.len() / 6).max(1) as u16;
                let subs = imported
                    .mips
                    .iter()
                    .enumerate()
                    .map(|(i, m)| {
                        (
                            m.width.max(1),
                            m.height.max(1),
                            (i % usize::from(mip_count)) as u16,
                            m.data.as_slice(),
                        )
                    })
                    .collect();
                return Ok((UtexDimension::Cube, 6, mip_count, subs));
            }
        }
        unbound_assets::texture::TextureShape::Texture2DArray => {
            let layers = imported.layers.max(1);
            if imported.mips.len() % (layers as usize) == 0 {
                let mip_count = (imported.mips.len() / (layers as usize)).max(1) as u16;
                let subs = imported
                    .mips
                    .iter()
                    .enumerate()
                    .map(|(i, m)| {
                        (
                            m.width.max(1),
                            m.height.max(1),
                            (i % usize::from(mip_count)) as u16,
                            m.data.as_slice(),
                        )
                    })
                    .collect();
                return Ok((UtexDimension::Tex2DArray, layers, mip_count, subs));
            }
        }
        unbound_assets::texture::TextureShape::Texture3D => {
            let depth = imported.layers.max(1);
            let mip_count = imported.mips.len().max(1) as u16;
            let bpp: usize = match imported.format {
                unbound_assets::texture::TextureFormat::Rgba32F => 16,
                unbound_assets::texture::TextureFormat::Rgba8 => 4,
            };
            let mut subs = Vec::new();
            for (level, mip) in imported.mips.iter().enumerate() {
                let mw = mip.width.max(1);
                let mh = mip.height.max(1);
                let d_l = (depth >> level).max(1) as usize;
                let slice_bytes = (mw as usize)
                    .checked_mul(mh as usize)
                    .and_then(|n| n.checked_mul(bpp))
                    .ok_or_else(|| anyhow::anyhow!("Texture3D slice byte count overflow"))?;
                let expected = slice_bytes
                    .checked_mul(d_l)
                    .ok_or_else(|| anyhow::anyhow!("Texture3D mip byte count overflow"))?;
                if mip.data.len() != expected {
                    anyhow::bail!(
                        "Texture3D mip {level} ({mw}x{mh}x{d_l}) byte length {} != expected {expected}",
                        mip.data.len()
                    );
                }
                for z in 0..d_l {
                    let start = z * slice_bytes;
                    subs.push((mw, mh, level as u16, &mip.data[start..start + slice_bytes]));
                }
            }
            return Ok((UtexDimension::Tex3D, depth, mip_count, subs));
        }
        unbound_assets::texture::TextureShape::Texture2D => {}
    }

    let mip_count = imported.mips.len().max(1) as u16;
    let subs = imported
        .mips
        .iter()
        .enumerate()
        .map(|(i, m)| (m.width.max(1), m.height.max(1), i as u16, m.data.as_slice()))
        .collect();
    Ok((UtexDimension::Tex2D, 1, mip_count, subs))
}

fn pack_single_texture(
    path: &Path,
    guid: &str,
    meta_val: &unbound_yaml::Value,
    tex_out: &Path,
    cache_dir: Option<&Path>,
    index: &mut PackedIosAssetIndex,
    summary: &mut IosAssetPackSummary,
) -> Result<()> {
    let bytes = fs::read(path)?;
    let meta_bytes =
        fs::read(PathBuf::from(format!("{}.meta", path.display()))).unwrap_or_default();
    let file_name = format!("{guid}.utex");
    let pack_path = format!("assets/textures/{file_name}");
    let name = path
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or(guid)
        .to_string();

    let ext_lower = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|e| e.to_ascii_lowercase())
        .unwrap_or_default();

    let cache_key = cache_dir.map(|_| {
        use unbound_assets::Importer as _;
        let mut h = blake3::Hasher::new();
        h.update(b"unbound-ios-utex\0");
        h.update(&IOS_UTEX_CACHE_VERSION.to_le_bytes());
        h.update(&UTEX_FORMAT_VERSION.to_le_bytes());
        h.update(&unbound_assets::TextureImporter::VERSION.to_le_bytes());
        h.update(guid.as_bytes());
        h.update(b"\0");
        h.update(name.as_bytes());
        h.update(b"\0");
        h.update(ext_lower.as_bytes());
        h.update(b"\0");
        h.update(&bytes);
        h.update(b"\0");
        h.update(&meta_bytes);
        h.finalize().to_hex().to_string()
    });

    if let (Some(cdir), Some(key)) = (cache_dir, cache_key.as_deref()) {
        let cached_utex = cdir.join(format!("{key}.utex"));
        let cached_sidecar = cdir.join(format!("{key}.json"));
        if let (Ok(utex_bytes), Ok(sidecar_text)) =
            (fs::read(&cached_utex), fs::read_to_string(&cached_sidecar))
            && unbound_bundle::utex::decode(&utex_bytes).is_ok()
            && let Ok(sidecar) = serde_json::from_str::<CachedIosTextureSidecar>(&sidecar_text)
        {
            fs::write(tex_out.join(&file_name), &utex_bytes)?;
            let raw_bytes = sidecar.meta.raw_bytes;
            let packed_bytes = utex_bytes.len() as u64;
            if sidecar.is_astc {
                summary.astc_texture_count += 1;
            }
            summary.sprite_count += sidecar.sprites.len();
            for (k, sp) in sidecar.sprites {
                index.sprites.insert(k, sp);
            }
            index.textures.insert(guid.to_string(), sidecar.meta);
            summary.texture_count += 1;
            summary.texture_cache_hits += 1;
            summary.texture_raw_bytes += raw_bytes;
            summary.texture_packed_bytes += packed_bytes;
            return Ok(());
        }
    }

    let mut settings = unbound_assets::texture::TextureSettings::read(meta_val, "iPhone");
    // Unity iOS shaders define `UNITY_NO_DXT5nm` and unpack tangent-space XYZ directly (R=X, G=Y, B=Z).
    settings.normal_maps_xyz = true;
    let imported = unbound_assets::texture::import_texture(path, &bytes, meta_val, settings)?;
    let Some(top_mip) = imported.mips.first() else {
        return Ok(());
    };
    let width = imported.width.max(1);
    let height = imported.height.max(1);
    let srgb = imported.srgb;

    let wrap_u = imported.wrap_u as i32;
    let wrap_v = imported.wrap_v as i32;
    let wrap_w = imported.wrap_w as i32;
    let wrap_mode = wrap_u.max(0) as u32;
    let filter_mode = match imported.settings.filter {
        unbound_assets::texture::FilterMode::Point => 0u32,
        unbound_assets::texture::FilterMode::Bilinear => 1u32,
        unbound_assets::texture::FilterMode::Trilinear => 2u32,
    };

    let (dimension, layer_count, mip_count, flat_subs) = flatten_imported_subresources(&imported)?;

    // Honor `.meta` iOS platform ASTC block-size overrides (48/54=4x4, 50/56=6x6, 51/57=8x8;
    // 66/68/69=ASTC_HDR 4x4/6x6/8x8; compression == 0 disables compression).
    let override_astc_side = match imported.settings.explicit_format {
        Some(48 | 54 | 66) => Some(4u32),
        Some(50 | 56 | 68) => Some(6u32),
        Some(51 | 57 | 69) => Some(8u32),
        _ => None,
    };
    let astc_block_side = override_astc_side.unwrap_or_else(|| {
        if width >= 512 || height >= 512 {
            6u32
        } else {
            4u32
        }
    });

    // Compress 2D/Cube/2DArray RGBA8 textures >= 8x8 to ASTC for iOS Metal unless marked
    // uncompressed or CPU-readable (`isReadable: 1`, which needs uncompressed mips for script APIs).
    let use_astc = imported.format == unbound_assets::texture::TextureFormat::Rgba8
        && dimension != UtexDimension::Tex3D
        && !imported.settings.uncompressed
        && imported.settings.compression != 0
        && !imported.settings.is_readable
        && width >= 8
        && height >= 8;

    let dilate_mips = imported.format == unbound_assets::texture::TextureFormat::Rgba8
        && imported.settings.alpha_is_transparency
        && imported.settings.format_alpha != Some(false);

    let (utex_fmt, fmt_label, srgb_out, mip_payloads): (
        UtexFormat,
        &'static str,
        bool,
        Vec<(u32, u32, Vec<u8>)>,
    ) = if imported.format == unbound_assets::texture::TextureFormat::Rgba32F {
        // Preserve unclamped HDR dynamic range (> 1.0) in compact RGBA16F (.utex v3).
        let mut mips = Vec::with_capacity(flat_subs.len().max(1));
        for &(mw, mh, _level_idx, slice_data) in &flat_subs {
            mips.push((mw, mh, unbound_bundle::utex::rgba32f_to_rgba16f(slice_data)));
        }
        (UtexFormat::Rgba16F, "RGBA16F", false, mips)
    } else if use_astc {
        let quality = imported.settings.compression_quality.clamp(0, 100);
        let mut mips = Vec::with_capacity(flat_subs.len().max(1));
        for &(mw, mh, level_idx, slice_data) in &flat_subs {
            let dilated;
            let rgba_slice = if dilate_mips && level_idx > 0 {
                dilated = {
                    let mut buf = slice_data.to_vec();
                    unbound_assets::texture::dilate_rgba8(
                        &mut buf,
                        mw as usize,
                        mh as usize,
                        false,
                    );
                    buf
                };
                &dilated
            } else {
                slice_data
            };
            let blocks = unbound_assets::texture::compress_astc_rgba(
                rgba_slice,
                mw,
                mh,
                astc_block_side,
                quality,
            )
            .context("ASTC compression failed")?;
            mips.push((mw, mh, blocks));
        }
        let (fmt, label) = match (astc_block_side, srgb) {
            (4, true) => (UtexFormat::Astc4x4, "ASTC_4x4_sRGB"),
            (4, false) => (UtexFormat::Astc4x4, "ASTC_4x4"),
            (6, true) => (UtexFormat::Astc6x6, "ASTC_6x6_sRGB"),
            (6, false) => (UtexFormat::Astc6x6, "ASTC_6x6"),
            (_, true) => (UtexFormat::Astc8x8, "ASTC_8x8_sRGB"),
            (_, false) => (UtexFormat::Astc8x8, "ASTC_8x8"),
        };
        summary.astc_texture_count += 1;
        (fmt, label, srgb, mips)
    } else {
        let mut mips = Vec::with_capacity(flat_subs.len().max(1));
        for &(mw, mh, level_idx, slice_data) in &flat_subs {
            let mut rgba = slice_data.to_vec();
            if dilate_mips && level_idx > 0 {
                unbound_assets::texture::dilate_rgba8(&mut rgba, mw as usize, mh as usize, false);
            }
            mips.push((mw, mh, rgba));
        }
        let label = if srgb { "RGBA8_sRGB" } else { "RGBA8" };
        (UtexFormat::Rgba8, label, srgb, mips)
    };

    let utex_bytes = unbound_bundle::utex::encode_layered(
        utex_fmt,
        srgb_out,
        dimension,
        width,
        height,
        layer_count,
        mip_count,
        wrap_u.max(0) as u32,
        wrap_v.max(0) as u32,
        wrap_w.max(0) as u32,
        filter_mode,
        &mip_payloads,
    )?;
    fs::write(tex_out.join(&file_name), &utex_bytes)?;

    let raw_bytes = (top_mip.data.len() as u64).max((width as u64) * (height as u64) * 4);
    let packed_bytes = utex_bytes.len() as u64;

    let is_cubemap = dimension == UtexDimension::Cube;
    let tex_meta = PackedIosTextureMeta {
        name: name.clone(),
        pack_path,
        width,
        height,
        format: fmt_label.to_string(),
        srgb: srgb_out,
        is_cubemap,
        readable: imported.settings.is_readable,
        wrap_mode,
        wrap_u,
        wrap_v,
        wrap_w,
        aniso_level: imported.aniso,
        dimension: dimension.unity_dimension(),
        layers: layer_count,
        usage_mode: imported.usage_mode,
        ignore_mipmap_limit: imported.settings.ignore_mipmap_limit,
        filter_mode,
        raw_bytes,
        packed_bytes,
    };

    // Register default single-sprite entry (fileID 21300000) and any sub-sprites from `.meta`.
    let mut sprites_out: Vec<(String, PackedIosSpriteMeta)> = Vec::new();
    let is_polygon = imported.settings.sprite.mode == unbound_assets::sprite::SpriteMode::Polygon;
    if imported.settings.texture_type == unbound_assets::texture::TextureType::Sprite
        || !imported.sprites.is_empty()
    {
        let scale_x = width as f32 / imported.original_width.max(1) as f32;
        let scale_y = height as f32 / imported.original_height.max(1) as f32;
        let scale_border = |b: [f32; 4]| -> [f32; 4] {
            [
                b[0] * scale_x,
                b[1] * scale_y,
                b[2] * scale_x,
                b[3] * scale_y,
            ]
        };
        if imported.sprites.is_empty() {
            let ppu = (imported.settings.sprite.pixels_per_unit * scale_x).max(0.0001);
            let pivot = single_sprite_alignment_pivot(
                imported.settings.sprite.alignment,
                imported.settings.sprite.pivot,
            );
            sprites_out.push((
                format!("{guid}:21300000"),
                PackedIosSpriteMeta {
                    name,
                    sprite_id: String::new(),
                    texture_guid: guid.to_string(),
                    rect: [0.0, 0.0, width as f32, height as f32],
                    pivot,
                    pixels_per_unit: ppu,
                    border: scale_border(imported.settings.sprite.border),
                    mesh_type: imported.settings.sprite.mesh_type as i32,
                    polygon: is_polygon,
                },
            ));
        } else {
            for sp in &imported.sprites {
                let key = format!("{guid}:{}", sp.file_id);
                let tr = if sp.texture_rect.width > 0.0 && sp.texture_rect.height > 0.0 {
                    sp.texture_rect
                } else {
                    unbound_assets::sprite::Rect {
                        x: sp.rect.x * scale_x,
                        y: sp.rect.y * scale_y,
                        width: sp.rect.width * scale_x,
                        height: sp.rect.height * scale_y,
                    }
                };
                let rx = tr.x.clamp(0.0, width as f32);
                let ry = tr.y.clamp(0.0, height as f32);
                let rw = tr.width.clamp(0.0, (width as f32 - rx).max(0.0));
                let rh = tr.height.clamp(0.0, (height as f32 - ry).max(0.0));
                let ppu = if sp.texture_pixels_per_unit > 0.0 {
                    sp.texture_pixels_per_unit
                } else {
                    (sp.pixels_per_unit * scale_x).max(0.0001)
                };
                sprites_out.push((
                    key,
                    PackedIosSpriteMeta {
                        name: sp.name.clone(),
                        sprite_id: sp.sprite_id.clone(),
                        texture_guid: guid.to_string(),
                        rect: [rx, ry, rw, rh],
                        pivot: sp.pivot,
                        pixels_per_unit: ppu,
                        border: scale_border(sp.border),
                        mesh_type: sp.mesh_type as i32,
                        polygon: is_polygon,
                    },
                ));
            }
        }
    }

    if let (Some(cdir), Some(key)) = (cache_dir, cache_key.as_deref()) {
        let sidecar = CachedIosTextureSidecar {
            is_astc: use_astc,
            meta: tex_meta.clone(),
            sprites: sprites_out.clone(),
        };
        if let Ok(sidecar_json) = serde_json::to_string(&sidecar) {
            let _ = write_file_atomic(&cdir.join(format!("{key}.utex")), &utex_bytes);
            let _ = write_file_atomic(&cdir.join(format!("{key}.json")), sidecar_json.as_bytes());
        }
    }

    summary.sprite_count += sprites_out.len();
    for (k, sp) in sprites_out {
        index.sprites.insert(k, sp);
    }
    index.textures.insert(guid.to_string(), tex_meta);
    summary.texture_count += 1;
    summary.texture_raw_bytes += raw_bytes;
    summary.texture_packed_bytes += packed_bytes;
    Ok(())
}

fn single_sprite_alignment_pivot(alignment: i32, custom: [f32; 2]) -> [f32; 2] {
    match alignment {
        1 => [0.0, 1.0],
        2 => [0.5, 1.0],
        3 => [1.0, 1.0],
        4 => [0.0, 0.5],
        5 => [1.0, 0.5],
        6 => [0.0, 0.0],
        7 => [0.5, 0.0],
        8 => [1.0, 0.0],
        9 => custom,
        _ => [0.5, 0.5],
    }
}

#[allow(clippy::too_many_arguments)]
fn enqueue_discovered_model_guids(
    seed_guids: &[String],
    guid_map: &BTreeMap<String, PathBuf>,
    project_settings_root: &Path,
    reachable_guids: &mut BTreeSet<String>,
    seen_files: &mut BTreeSet<PathBuf>,
    worklist: &mut VecDeque<PathBuf>,
    discovered_shaders: &mut Vec<PathBuf>,
    discovered_shaders_set: &mut BTreeSet<PathBuf>,
) {
    let mut bfs: VecDeque<String> = seed_guids.iter().cloned().collect();
    let mut visited_guids: BTreeSet<String> = BTreeSet::new();
    let mut scanned = Vec::new();

    while let Some(raw_guid) = bfs.pop_front() {
        let g = raw_guid.to_ascii_lowercase();
        if !visited_guids.insert(g.clone()) {
            continue;
        }
        reachable_guids.insert(g.clone());
        let Some(ref_path) = guid_map.get(&g) else {
            continue;
        };
        if !ref_path.is_file() || ref_path.starts_with(project_settings_root) {
            continue;
        }
        if !seen_files.insert(ref_path.clone()) {
            continue;
        }
        let ext = ref_path
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.to_ascii_lowercase())
            .unwrap_or_default();
        if matches!(ext.as_str(), "shader" | "shadergraph")
            && discovered_shaders_set.insert(ref_path.clone())
        {
            discovered_shaders.push(ref_path.clone());
        }
        worklist.push_back(ref_path.clone());

        // Transitively follow GUID references inside newly discovered YAML/text assets (for
        // example legacy external `.mat` files found by `find_material` referencing textures or
        // custom shaders) as well as their `.meta` files.
        let is_scannable = matches!(
            ext.as_str(),
            "mat"
                | "prefab"
                | "asset"
                | "controller"
                | "overridecontroller"
                | "anim"
                | "playable"
                | "spriteatlas"
                | "spriteatlasv2"
                | "shader"
                | "shadergraph"
                | "shadersubgraph"
                | "rendertexture"
                | "mixer"
                | "terrainlayer"
                | "guiskin"
                | "fontsettings"
                | "physicmaterial"
                | "physicsmaterial2d"
                | "flare"
                | "lighting"
                | "cubemap"
                | "mask"
        );
        if is_scannable && let Ok(bytes) = fs::read(ref_path) {
            scanned.clear();
            crate::asset_discovery::scan_guid_references(&bytes, &mut scanned);
            for next in &scanned {
                bfs.push_back(next.to_string().to_ascii_lowercase());
            }
        }
        let meta_path = PathBuf::from(format!("{}.meta", ref_path.display()));
        if meta_path.is_file()
            && let Ok(meta_bytes) = fs::read(&meta_path)
        {
            scanned.clear();
            crate::asset_discovery::scan_guid_references(&meta_bytes, &mut scanned);
            for next in &scanned {
                bfs.push_back(next.to_string().to_ascii_lowercase());
            }
        }
    }
}

fn collect_doc_external_guids(docs: &[unbound_yaml::Document], out: &mut Vec<String>) {
    fn walk_value(val: &unbound_yaml::Value, out: &mut BTreeSet<String>) {
        if let Some(r) = val.as_ref() {
            if !r.guid.is_zero() {
                let g = r.guid.to_string().to_ascii_lowercase();
                if g != "0000000000000000e000000000000000"
                    && g != "0000000000000000f000000000000000"
                {
                    out.insert(g);
                }
            }
            return;
        }
        match val {
            unbound_yaml::Value::Seq(items) => {
                for item in items {
                    walk_value(item, out);
                }
            }
            unbound_yaml::Value::Map(map) => {
                for (_, v) in map.iter() {
                    walk_value(v, out);
                }
            }
            unbound_yaml::Value::Null | unbound_yaml::Value::Scalar(_) => {}
        }
    }

    let mut set = BTreeSet::new();
    for doc in docs {
        walk_value(&doc.body, &mut set);
    }
    out.extend(set);
}

#[allow(clippy::too_many_arguments)]
fn pack_single_model(
    path: &Path,
    guid: &str,
    unity_rel_path: &str,
    meta_val: &unbound_yaml::Value,
    unity_version: &unbound_compat::UnityVersion,
    asset_db: &unbound_project::AssetDb,
    db_fingerprint: &[u8; 32],
    models_out: &Path,
    cache_dir: Option<&Path>,
    summary: &mut IosAssetPackSummary,
) -> Result<(i64, String, Vec<String>)> {
    use unbound_assets::Importer as _;

    let Some(parsed_guid) = unbound_yaml::Guid::parse(guid) else {
        return Ok((0, String::new(), Vec::new()));
    };
    let bytes = fs::read(path)?;
    let meta_bytes =
        fs::read(PathBuf::from(format!("{}.meta", path.display()))).unwrap_or_default();
    let umesh_name = format!("{guid}.umesh");
    let doc_rel = format!("assets/models/{umesh_name}");

    let model_deps = unbound_assets::ModelImporter::for_release(unity_version)
        .dependencies(path)
        .unwrap_or_default();

    let cache_key = cache_dir.map(|_| {
        let mut h = blake3::Hasher::new();
        h.update(b"unbound-ios-umesh\0");
        h.update(&IOS_UMESH_CACHE_VERSION.to_le_bytes());
        h.update(&unbound_assets::ModelImporter::VERSION.to_le_bytes());
        h.update(&unbound_bundle::umesh::UMESH_FORMAT_VERSION.to_le_bytes());
        h.update(&unbound_scene::BINARY_FORMAT_VERSION.to_le_bytes());
        h.update(unity_version.to_string().as_bytes());
        h.update(db_fingerprint);
        h.update(unity_rel_path.as_bytes());
        h.update(b"\0");
        h.update(guid.as_bytes());
        h.update(b"\0");
        h.update(&bytes);
        h.update(b"\0");
        h.update(&meta_bytes);
        h.update(&(model_deps.len() as u64).to_le_bytes());
        for dep in &model_deps {
            let dep_key = dep.to_string_lossy();
            h.update(&(dep_key.len() as u64).to_le_bytes());
            h.update(dep_key.as_bytes());
            match fs::read(dep) {
                Ok(dep_bytes) => {
                    h.update(&[1u8]);
                    h.update(&(dep_bytes.len() as u64).to_le_bytes());
                    h.update(&dep_bytes);
                }
                Err(_) => {
                    h.update(&[0u8]);
                }
            }
        }
        h.finalize().to_hex().to_string()
    });

    if let (Some(cdir), Some(key)) = (cache_dir, cache_key.as_deref()) {
        let cached_umesh = cdir.join(format!("{key}.umesh"));
        if let Ok(hit) = fs::read(&cached_umesh)
            && let Ok(main_file_id) = unbound_bundle::umesh::read_main_file_id(&hit)
            && let Ok(docs_blob) = unbound_bundle::umesh::read_docs_blob(&hit)
            && let Ok(docs) = unbound_scene::decode_documents(&docs_blob)
        {
            let mut ref_guids = Vec::new();
            collect_doc_external_guids(&docs, &mut ref_guids);
            fs::write(models_out.join(&umesh_name), &hit)?;
            summary.model_count += 1;
            summary.model_cache_hits += 1;
            summary.packed_doc_count += 1;
            return Ok((main_file_id, doc_rel, ref_guids));
        }
    }

    let mtl = unbound_compat::MtlRules::of(unity_version);
    let imported = unbound_assets::model::import_model(path, &bytes, meta_val, mtl)?;
    let docs = unbound_runtime::models::documents(parsed_guid, unity_rel_path, &imported, asset_db);
    if docs.is_empty() {
        return Ok((0, String::new(), Vec::new()));
    }
    let mut ref_guids = Vec::new();
    collect_doc_external_guids(&docs, &mut ref_guids);
    let main_file_id = docs
        .iter()
        .find(|d| d.class_id == 1)
        .or_else(|| docs.first())
        .map(|d| d.file_id)
        .unwrap_or(919132149155446097);
    let docs_blob = unbound_scene::encode_documents(&docs);
    let mut mesh_payloads = Vec::with_capacity(imported.meshes.len());
    for mesh in &imported.meshes {
        let meta_json = serde_json::to_vec(&unbound_runtime::models::mesh_meta_json(
            mesh,
            imported.settings.is_readable,
        ))?;
        let payload =
            unbound_bundle::umesh::encode_binary_mesh(&unbound_bundle::umesh::BinaryMeshInput {
                positions: &mesh.positions,
                normals: &mesh.normals,
                tangents: &mesh.tangents,
                colors: &mesh.colors,
                uvs: &mesh.uvs,
                submeshes: &mesh.submeshes,
                meta_json: &meta_json,
            })?;
        mesh_payloads.push(payload);
    }
    let encoded = unbound_bundle::umesh::encode(main_file_id, &docs_blob, &mesh_payloads)?;
    fs::write(models_out.join(&umesh_name), &encoded)?;
    if let (Some(cdir), Some(key)) = (cache_dir, cache_key.as_deref()) {
        let _ = write_file_atomic(&cdir.join(format!("{key}.umesh")), &encoded);
    }
    summary.model_count += 1;
    summary.packed_doc_count += 1;
    Ok((main_file_id, doc_rel, ref_guids))
}

/// Extracts `(assembly_name, full_type_name)` entries from Unity `[SerializeReference]`
/// `references` tables (both Unity 2021.2+ `RefIds` sequences and legacy hex-keyed maps) so
/// NativeAOT preserves polymorphic managed reference types referenced by scenes, prefabs, and
/// preloaded/reachable `.asset` files.
pub fn collect_serialize_reference_types(
    docs: &[unbound_yaml::Document],
    out: &mut BTreeSet<(String, String)>,
) {
    fn record_entry(entry: &unbound_yaml::Value, out: &mut BTreeSet<(String, String)>) {
        let Some(ty) = entry.get("type") else {
            return;
        };
        let class = ty
            .get("class")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim();
        let ns = ty.get("ns").and_then(|v| v.as_str()).unwrap_or("").trim();
        let asm = ty.get("asm").and_then(|v| v.as_str()).unwrap_or("").trim();
        if class.is_empty() || asm.is_empty() {
            return;
        }
        // Strip optional `.dll` suffix (case-insensitively) or assembly-qualified trailing metadata.
        let asm_head = asm.split(',').next().unwrap_or(asm).trim();
        let asm_clean =
            if asm_head.len() >= 4 && asm_head[asm_head.len() - 4..].eq_ignore_ascii_case(".dll") {
                &asm_head[..asm_head.len() - 4]
            } else {
                asm_head
            };
        if asm_clean.is_empty() {
            return;
        }
        // Normalize CLR nested `+` or Unity `/` syntax to ILLinker `/` syntax and strip closed
        // generic argument lists (`[...]`) so ILLinker preserves the open generic definition.
        let class_base = class.split('[').next().unwrap_or(class).trim();
        if class_base.is_empty() {
            return;
        }
        let class_norm = class_base.replace('+', "/");
        let full = if ns.is_empty() {
            class_norm
        } else {
            format!("{ns}.{class_norm}")
        };
        out.insert((asm_clean.to_string(), full));
    }

    fn try_extract_assembly_qualified_type(s: &str, out: &mut BTreeSet<(String, String)>) {
        if !s.is_ascii() || !s.contains(',') {
            return;
        }
        let s = s.trim();
        // Split at the first top-level comma (outside generic `[...]` brackets).
        let mut depth = 0usize;
        let mut first_comma = None;
        for (i, b) in s.bytes().enumerate() {
            match b {
                b'[' => depth += 1,
                b']' => depth = depth.saturating_sub(1),
                b',' if depth == 0 => {
                    first_comma = Some(i);
                    break;
                }
                _ => {}
            }
        }
        let Some(c1) = first_comma else {
            return;
        };
        let type_raw = s[..c1].trim();
        let after_type = s[c1 + 1..].trim();
        // Accept both 5-part (`Type, Asm, Version=...`) and 2-part (`Namespace.Type, Asm`)
        // .NET assembly-qualified names used by `Type.GetType(...)`.
        let (asm_raw, require_namespace_dot) = if let Some(c2) = after_type.find(',') {
            let rest = after_type[c2 + 1..].trim_start();
            if !rest.starts_with("Version=") {
                return;
            }
            (after_type[..c2].trim(), false)
        } else {
            (after_type, true)
        };
        let asm_clean =
            if asm_raw.len() >= 4 && asm_raw[asm_raw.len() - 4..].eq_ignore_ascii_case(".dll") {
                &asm_raw[..asm_raw.len() - 4]
            } else {
                asm_raw
            };
        if asm_clean.is_empty()
            || !asm_clean
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'-'))
        {
            return;
        }
        let type_base = type_raw.split('[').next().unwrap_or(type_raw).trim();
        if type_base.is_empty()
            || (require_namespace_dot && !type_base.contains('.'))
            || !type_base
                .bytes()
                .next()
                .is_some_and(|b| b.is_ascii_alphabetic() || b == b'_')
            || !type_base
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'+' | b'/' | b'`'))
        {
            return;
        }
        let type_norm = type_base.replace('+', "/");
        out.insert((asm_clean.to_string(), type_norm));
    }

    fn walk_value_for_aqn(val: &unbound_yaml::Value, out: &mut BTreeSet<(String, String)>) {
        match val {
            unbound_yaml::Value::Null => {}
            unbound_yaml::Value::Scalar(s) => try_extract_assembly_qualified_type(s, out),
            unbound_yaml::Value::Seq(items) => {
                for item in items {
                    walk_value_for_aqn(item, out);
                }
            }
            unbound_yaml::Value::Map(map) => {
                for (_, v) in map.iter() {
                    walk_value_for_aqn(v, out);
                }
            }
        }
    }

    for doc in docs {
        walk_value_for_aqn(&doc.body, out);
        let Some(refs) = doc.body.get("references") else {
            continue;
        };
        if let Some(ref_ids) = refs.get("RefIds").and_then(|v| v.as_seq()) {
            for entry in ref_ids {
                record_entry(entry, out);
            }
        } else if let Some(map) = refs.as_map() {
            for (k, entry) in map.iter() {
                if k != "version" && k != "RefIds" {
                    record_entry(entry, out);
                }
            }
        }
    }
}

/// Parses a Unity `.mat` YAML file (ClassID 21) into a compact mobile material descriptor.
pub fn parse_unity_material(path: &Path) -> Result<PackedIosMaterialMeta> {
    let text = fs::read_to_string(path)?;
    let docs = unbound_yaml::parse_documents(&text)?;
    let fallback_name = path
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("Material")
        .to_string();

    for doc in &docs {
        if doc.class_id != 21 {
            continue;
        }
        let name = doc
            .body
            .get("m_Name")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .unwrap_or(&fallback_name)
            .to_string();

        let shader_file_id = doc
            .body
            .get("m_Shader")
            .and_then(|v| v.as_ref())
            .map(|r| r.file_id)
            .unwrap_or(46);
        let render_queue = doc
            .body
            .get("m_CustomRenderQueue")
            .and_then(|v| v.as_i64())
            .unwrap_or(-1);

        let mut color = [1.0f32, 1.0, 1.0, 1.0];
        let mut emission = [0.0f32, 0.0, 0.0];
        let emission_enabled = material_has_keyword(&doc.body, "_EMISSION");
        let mut metallic = 0.0f32;
        let mut smoothness = 0.5f32;
        let mut main_tex_guid = String::new();
        let mut main_tex_st = [1.0f32, 1.0, 0.0, 0.0];
        let mut bump_tex_guid = String::new();
        let mut bump_scale = 1.0f32;
        let mut cutoff = 0.0f32;
        let mut alpha_test = (2400..2600).contains(&render_queue)
            || material_has_keyword(&doc.body, "_ALPHATEST_ON");
        let mut alpha_blend = render_queue >= 3000
            || material_has_keyword(&doc.body, "_ALPHABLEND_ON")
            || material_has_keyword(&doc.body, "_ALPHAPREMULTIPLY_ON")
            || material_has_keyword(&doc.body, "_SURFACE_TYPE_TRANSPARENT");

        if let Some(props) = doc.body.get("m_SavedProperties") {
            if let Some(colors) = props.get("m_Colors").and_then(|v| v.as_seq()) {
                for entry in colors {
                    if let Some(map) = entry.as_map() {
                        for (k, v) in map.iter() {
                            if k == "_Color" || k == "_BaseColor" {
                                color = read_mat_color(v, color);
                            } else if k == "_EmissionColor" {
                                let e = read_mat_color(v, [0.0; 4]);
                                emission = [e[0], e[1], e[2]];
                            }
                        }
                    }
                }
            }
            if let Some(floats) = props.get("m_Floats").and_then(|v| v.as_seq()) {
                for entry in floats {
                    if let Some(map) = entry.as_map() {
                        for (k, v) in map.iter() {
                            if let Some(fv) = v.as_f64() {
                                match k {
                                    "_Metallic" => metallic = fv as f32,
                                    "_Glossiness" | "_Smoothness" => smoothness = fv as f32,
                                    "_BumpScale" => bump_scale = fv as f32,
                                    "_Cutoff" => cutoff = fv as f32,
                                    "_Mode" if (0.5..1.5).contains(&fv) => alpha_test = true,
                                    "_Mode" if fv >= 2.0 => alpha_blend = true,
                                    "_AlphaClip" if fv >= 0.5 => alpha_test = true,
                                    "_Surface" if fv >= 1.0 => alpha_blend = true,
                                    _ => {}
                                }
                            }
                        }
                    }
                }
            }
            if let Some(texs) = props.get("m_TexEnvs").and_then(|v| v.as_seq()) {
                for entry in texs {
                    if let Some(map) = entry.as_map() {
                        for (k, v) in map.iter() {
                            if k == "_MainTex" || k == "_BaseMap" {
                                if let Some(r) = v.get("m_Texture").and_then(|t| t.as_ref())
                                    && !r.guid.is_zero()
                                {
                                    main_tex_guid = r.guid.to_string().to_ascii_lowercase();
                                }
                                if let Some(scale) = v.get("m_Scale") {
                                    main_tex_st[0] =
                                        scale.get("x").and_then(|c| c.as_f64()).unwrap_or(1.0)
                                            as f32;
                                    main_tex_st[1] =
                                        scale.get("y").and_then(|c| c.as_f64()).unwrap_or(1.0)
                                            as f32;
                                }
                                if let Some(offset) = v.get("m_Offset") {
                                    main_tex_st[2] =
                                        offset.get("x").and_then(|c| c.as_f64()).unwrap_or(0.0)
                                            as f32;
                                    main_tex_st[3] =
                                        offset.get("y").and_then(|c| c.as_f64()).unwrap_or(0.0)
                                            as f32;
                                }
                            } else if k == "_BumpMap"
                                && let Some(r) = v.get("m_Texture").and_then(|t| t.as_ref())
                                && !r.guid.is_zero()
                            {
                                bump_tex_guid = r.guid.to_string().to_ascii_lowercase();
                            }
                        }
                    }
                }
            }
        }

        let (shader_name, shader_kind) = match shader_file_id {
            10753 | 10770 => ("Sprites/Default".to_string(), "sprite".to_string()),
            10750..=10752 => ("Unlit/Texture".to_string(), "unlit".to_string()),
            _ => {
                if name.to_ascii_lowercase().contains("unlit") {
                    ("Unlit/Texture".to_string(), "unlit".to_string())
                } else if name.to_ascii_lowercase().contains("sprite") {
                    ("Sprites/Default".to_string(), "sprite".to_string())
                } else {
                    ("Standard".to_string(), "lit".to_string())
                }
            }
        };

        return Ok(PackedIosMaterialMeta {
            name,
            shader_name,
            shader_kind,
            color,
            emission,
            emission_enabled,
            metallic,
            smoothness,
            main_tex_guid,
            main_tex_st,
            bump_tex_guid,
            bump_scale,
            cutoff,
            alpha_test,
            alpha_blend,
        });
    }

    Ok(PackedIosMaterialMeta {
        name: fallback_name,
        shader_name: "Standard".to_string(),
        shader_kind: "lit".to_string(),
        color: [1.0, 1.0, 1.0, 1.0],
        emission: [0.0, 0.0, 0.0],
        emission_enabled: false,
        metallic: 0.0,
        smoothness: 0.5,
        main_tex_guid: String::new(),
        main_tex_st: [1.0, 1.0, 0.0, 0.0],
        bump_tex_guid: String::new(),
        bump_scale: 1.0,
        cutoff: 0.0,
        alpha_test: false,
        alpha_blend: false,
    })
}

/// Checks Unity 6000.0 `m_ValidKeywords` (YAML sequence) and legacy `m_ShaderKeywords`
/// (space-delimited string) for an exact shader keyword match.
fn material_has_keyword(body: &unbound_yaml::Value, keyword: &str) -> bool {
    if let Some(seq) = body.get("m_ValidKeywords").and_then(|v| v.as_seq())
        && seq.iter().any(|item| item.as_str() == Some(keyword))
    {
        return true;
    }
    if let Some(legacy) = body.get("m_ShaderKeywords").and_then(|v| v.as_str())
        && legacy.split_whitespace().any(|tok| tok == keyword)
    {
        return true;
    }
    false
}

fn read_mat_color(v: &unbound_yaml::Value, fallback: [f32; 4]) -> [f32; 4] {
    [
        v.get("r")
            .and_then(|c| c.as_f64())
            .unwrap_or(fallback[0] as f64) as f32,
        v.get("g")
            .and_then(|c| c.as_f64())
            .unwrap_or(fallback[1] as f64) as f32,
        v.get("b")
            .and_then(|c| c.as_f64())
            .unwrap_or(fallback[2] as f64) as f32,
        v.get("a")
            .and_then(|c| c.as_f64())
            .unwrap_or(fallback[3] as f64) as f32,
    ]
}

/// Checks if every pod in `edm` is a local `:path` pod (allowing offline `pod install`).
pub fn all_pods_are_local(pods: &BTreeMap<String, crate::build_ios::IosPodSpec>) -> bool {
    !pods.is_empty() && pods.values().all(|p| p.path.is_some())
}

/// Locates the `pod` (CocoaPods) executable on PATH or standard macOS/Ruby gem locations.
pub fn find_pod_executable() -> Option<PathBuf> {
    // Prefer modern Homebrew/system CocoaPods installs over legacy `~/.gem/ruby/2.6.0/bin/pod`
    // shims that may appear earlier on PATH on macOS.
    for fixed in [
        "/opt/homebrew/bin/pod",
        "/usr/local/bin/pod",
        "/opt/homebrew/opt/cocoapods/bin/pod",
    ] {
        let p = PathBuf::from(fixed);
        if p.is_file() {
            return Some(p);
        }
    }
    if let Some(paths) = std::env::var_os("PATH") {
        for dir in std::env::split_paths(&paths) {
            let cand = dir.join("pod");
            if cand.is_file() {
                return Some(cand);
            }
        }
    }
    if let Some(home) = std::env::var_os("HOME") {
        let gem_ruby = PathBuf::from(home).join(".gem/ruby");
        if let Ok(entries) = fs::read_dir(&gem_ruby) {
            let mut versions: BTreeSet<PathBuf> = BTreeSet::new();
            for entry in entries.filter_map(|e| e.ok()) {
                let cand = entry.path().join("bin/pod");
                if cand.is_file() {
                    versions.insert(cand);
                }
            }
            if let Some(newest) = versions.into_iter().next_back() {
                return Some(newest);
            }
        }
    }
    None
}

/// Reads an integer JSON field value regardless of whitespace around `:` (handles both
/// pretty-printed and minified `.shadergraph` JSON payloads).
fn json_int_field(text: &str, key: &str) -> Option<i32> {
    let mut search = text;
    while let Some(pos) = search.find(key) {
        let after_key = &search[pos + key.len()..];
        let trimmed = after_key.trim_start();
        if let Some(after_colon) = trimmed.strip_prefix(':') {
            let val = after_colon.trim_start();
            let end = val
                .find(|c: char| !c.is_ascii_digit() && c != '-')
                .unwrap_or(val.len());
            if end > 0
                && let Ok(parsed) = val[..end].parse::<i32>()
            {
                return Some(parsed);
            }
        }
        search = after_key;
    }
    None
}

pub(crate) fn synthesize_shadergraph_header(name: &str, text: &str) -> String {
    let is_unlit =
        text.contains("UniversalUnlitSubTarget") && !text.contains("UniversalLitSubTarget");
    let is_transparent = json_int_field(text, "\"m_SurfaceType\"") == Some(1);
    let queue = if is_transparent {
        "Tags { \"Queue\" = \"Transparent\" \"RenderType\" = \"Transparent\" } "
    } else {
        ""
    };
    let blend = if !is_transparent {
        ""
    } else {
        match json_int_field(text, "\"m_BlendMode\"") {
            Some(1) => "Blend One OneMinusSrcAlpha ZWrite Off ",
            Some(2) => "Blend SrcAlpha One ZWrite Off ",
            Some(3) => "Blend DstColor Zero ZWrite Off ",
            _ => "Blend SrcAlpha OneMinusSrcAlpha ZWrite Off ",
        }
    };
    if is_unlit {
        format!("Shader \"{name}\" {{ SubShader {{ {queue}Lighting Off Pass {{ {blend}}} }} }}")
    } else {
        format!(
            "Shader \"{name}\" {{ SubShader {{ {queue}Pass {{ Tags {{ \"LightMode\" = \"UniversalForward\" }} {blend}}} }} }}"
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn text_asset_extensions_include_certificates_and_keys() {
        for ext in [
            "txt", "json", "xml", "bytes", "crt", "CRT", "key", "pem", "cer", "csv",
        ] {
            assert!(
                is_text_asset_ext(ext),
                "expected .{ext} to be treated as a TextAsset extension"
            );
        }
        for ext in ["png", "cs", "shader", "fbx", "mat", "prefab"] {
            assert!(
                !is_text_asset_ext(ext),
                "expected .{ext} NOT to be treated as a TextAsset extension"
            );
        }
    }

    #[test]
    fn packed_ios_resources_and_sprite_border_roundtrip() {
        let mut idx = PackedIosResourcesIndex::default();
        idx.preloaded_assets.push(PackedIosPreloadedAsset {
            guid: "0123456789abcdef0123456789abcdef".to_string(),
            file_id: 11400000,
        });
        idx.shader_names.push("UI/Additive".to_string());
        idx.shader_guids.insert(
            "fedcba9876543210fedcba9876543210".to_string(),
            "UI/Additive".to_string(),
        );
        let json = serde_json::to_string(&idx).unwrap();
        let decoded: PackedIosResourcesIndex = serde_json::from_str(&json).unwrap();
        assert_eq!(decoded.preloaded_assets.len(), 1);
        assert_eq!(decoded.preloaded_assets[0].file_id, 11400000);
        assert_eq!(decoded.shader_names, vec!["UI/Additive"]);
        assert_eq!(
            decoded
                .shader_guids
                .get("fedcba9876543210fedcba9876543210")
                .map(String::as_str),
            Some("UI/Additive")
        );

        let sp = PackedIosSpriteMeta {
            name: "Button9Slice".to_string(),
            sprite_id: "sprite-9slice".to_string(),
            texture_guid: "0123456789abcdef0123456789abcdef".to_string(),
            rect: [0.0, 0.0, 128.0, 64.0],
            pivot: [64.0, 32.0],
            pixels_per_unit: 100.0,
            border: [12.0, 10.0, 12.0, 10.0],
            mesh_type: 1,
            polygon: false,
        };
        let sp_json = serde_json::to_string(&sp).unwrap();
        let sp_dec: PackedIosSpriteMeta = serde_json::from_str(&sp_json).unwrap();
        assert_eq!(sp_dec.border, [12.0, 10.0, 12.0, 10.0]);
        assert_eq!(sp_dec.mesh_type, 1);
        assert_eq!(sp_dec.sprite_id, "sprite-9slice");
    }

    #[test]
    fn pack_single_texture_preserves_hdr_exr_and_six_face_cubemap_and_astc_override() {
        let dir =
            std::env::temp_dir().join(format!("unbound_ios_utex_v3_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let tex_out = dir.join("out");
        fs::create_dir_all(&tex_out).unwrap();

        // 1) HDR EXR (radiance > 1.0) must pack as UtexFormat::Rgba16F without clamping to 1.0.
        let exr_pixels: Vec<f32> = [4.25f32, 1.5, 0.25, 1.0].repeat(8 * 8);
        let exr_bytes =
            unbound_assets::image_io::encode_rgba_f32(8, 8, &exr_pixels, false).unwrap();
        let exr_path = dir.join("Lightmap.exr");
        fs::write(&exr_path, &exr_bytes).unwrap();
        let exr_meta = unbound_yaml::parse_meta_value(
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000001\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n  ignoreMipmapLimit: 1\n  textureSettings:\n    serializedVersion: 2\n    aniso: 4\n    wrapU: 1\n    wrapV: 0\n    wrapW: 2\n",
        )
        .unwrap();
        let mut index = PackedIosAssetIndex::default();
        let mut summary = IosAssetPackSummary::default();
        pack_single_texture(
            &exr_path,
            "10000000000000000000000000000001",
            &exr_meta,
            &tex_out,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();
        let decoded_exr = unbound_bundle::utex::decode(
            &fs::read(tex_out.join("10000000000000000000000000000001.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded_exr.format, UtexFormat::Rgba16F);
        assert!(!decoded_exr.srgb);
        let hdr_f32 = unbound_bundle::utex::decode_to_rgba32f(
            decoded_exr.format,
            decoded_exr.width,
            decoded_exr.height,
            decoded_exr.blocks(),
        )
        .unwrap();
        let r = f32::from_le_bytes(hdr_f32[0..4].try_into().unwrap());
        assert!((r - 4.25).abs() < 1e-2, "HDR red={r} should preserve 4.25");
        let meta = &index.textures["10000000000000000000000000000001"];
        assert_eq!(meta.aniso_level, 4);
        assert_eq!((meta.wrap_u, meta.wrap_v, meta.wrap_w), (1, 0, 2));
        assert!(meta.ignore_mipmap_limit);

        // 2) 6-face horizontal strip PNG cubemap (24x4 -> 6 distinct 4x4 faces).
        let mut img = image::RgbaImage::new(24, 4);
        let face_colors: [[u8; 4]; 6] = [
            [255, 0, 0, 255],
            [0, 255, 0, 255],
            [0, 0, 255, 255],
            [255, 255, 0, 255],
            [0, 255, 255, 255],
            [255, 0, 255, 255],
        ];
        for (face, col) in face_colors.iter().enumerate() {
            for y in 0..4 {
                for x in 0..4 {
                    img.put_pixel((face as u32) * 4 + x, y, image::Rgba(*col));
                }
            }
        }
        let cube_path = dir.join("Sky.png");
        img.save(&cube_path).unwrap();
        let cube_meta = unbound_yaml::parse_meta_value(
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000002\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n  textureShape: 2\n  generateCubemap: 5\n  enableMipMap: 0\n",
        )
        .unwrap();
        pack_single_texture(
            &cube_path,
            "10000000000000000000000000000002",
            &cube_meta,
            &tex_out,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();
        let decoded_cube = unbound_bundle::utex::decode(
            &fs::read(tex_out.join("10000000000000000000000000000002.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded_cube.dimension, UtexDimension::Cube);
        assert_eq!(decoded_cube.layer_count, 6);
        // Distinct faces must NOT all equal face 0!
        let f0 = &decoded_cube.subresource(0, 0).unwrap().data;
        let f1 = &decoded_cube.subresource(1, 0).unwrap().data;
        let f2 = &decoded_cube.subresource(2, 0).unwrap().data;
        assert_ne!(f0, f1, "cubemap face 1 must differ from face 0");
        assert_ne!(f0, f2, "cubemap face 2 must differ from face 0");
        assert_ne!(f1, f2, "cubemap face 2 must differ from face 1");

        // 3) iOS platform override to ASTC_8x8 (format 51) on a 16x16 texture must override default 4x4.
        let sq = image::RgbaImage::from_pixel(16, 16, image::Rgba([80, 120, 160, 255]));
        let sq_path = dir.join("OverrideAstc8.png");
        sq.save(&sq_path).unwrap();
        let ov_meta = unbound_yaml::parse_meta_value(
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000003\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n  platformSettings:\n  - buildTarget: iPhone\n    overridden: 1\n    textureFormat: 51\n",
        )
        .unwrap();
        pack_single_texture(
            &sq_path,
            "10000000000000000000000000000003",
            &ov_meta,
            &tex_out,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();
        let decoded_ov = unbound_bundle::utex::decode(
            &fs::read(tex_out.join("10000000000000000000000000000003.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded_ov.format, UtexFormat::Astc8x8);
        assert_eq!(decoded_ov.format.unity_texture_format(), 51);

        // 4) Texture3D (2x2 flipbook -> 4x4x4 with full mip chain: 4 + 2 + 1 = 7 slices).
        let mut flipbook = image::RgbaImage::new(8, 8);
        let slice_colors = [
            [255, 0, 0, 255],
            [0, 255, 0, 255],
            [0, 0, 255, 255],
            [255, 255, 0, 255],
        ];
        for (idx_s, col) in slice_colors.iter().enumerate() {
            let ox = ((idx_s % 2) * 4) as u32;
            let oy = ((idx_s / 2) * 4) as u32;
            for y in 0..4 {
                for x in 0..4 {
                    flipbook.put_pixel(ox + x, oy + y, image::Rgba(*col));
                }
            }
        }
        let vol_path = dir.join("Volume.png");
        flipbook.save(&vol_path).unwrap();
        let vol_meta = unbound_yaml::parse_meta_value(
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000004\nTextureImporter:\n  serializedVersion: 12\n  textureType: 0\n  textureShape: 8\n  flipbookColumns: 2\n  flipbookRows: 2\n  enableMipMap: 1\n",
        )
        .unwrap();
        pack_single_texture(
            &vol_path,
            "10000000000000000000000000000004",
            &vol_meta,
            &tex_out,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();
        let decoded_vol = unbound_bundle::utex::decode(
            &fs::read(tex_out.join("10000000000000000000000000000004.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded_vol.dimension, UtexDimension::Tex3D);
        assert_eq!(decoded_vol.width, 4);
        assert_eq!(decoded_vol.height, 4);
        assert_eq!(decoded_vol.layer_count, 4);
        assert_eq!(decoded_vol.mip_count, 3);
        assert_eq!(decoded_vol.mips.len(), 7);
        assert_ne!(
            decoded_vol.subresource(0, 0).unwrap().data,
            decoded_vol.subresource(1, 0).unwrap().data
        );
        assert!(decoded_vol.subresource(0, 2).is_some());

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pack_single_texture_and_model_hit_disk_cache_on_repeat() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_ios_asset_cache_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let tex_out = dir.join("out_tex");
        let model_out = dir.join("out_models");
        let tex_cache = dir.join("tex_cache");
        let model_cache = dir.join("model_cache");
        fs::create_dir_all(&tex_out).unwrap();
        fs::create_dir_all(&model_out).unwrap();
        fs::create_dir_all(&tex_cache).unwrap();
        fs::create_dir_all(&model_cache).unwrap();

        // 8x8 RGBA TGA texture to trigger ASTC 4x4 compression and disk caching.
        let tga_path = dir.join("albedo.tga");
        let mut tga = vec![0u8; 18 + 8 * 8 * 4];
        tga[2] = 2;
        tga[12] = 8;
        tga[14] = 8;
        tga[16] = 32;
        tga[17] = 8;
        for px in tga[18..].chunks_exact_mut(4) {
            px.copy_from_slice(&[200, 120, 40, 255]);
        }
        fs::write(&tga_path, &tga).unwrap();
        let meta_yaml = "fileFormatVersion: 2\nguid: 11223344556677889900aabbccddeeff\nTextureImporter:\n  mipmapEnabled: 1\n";
        fs::write(dir.join("albedo.tga.meta"), meta_yaml).unwrap();
        let meta_val = unbound_yaml::parse_value(meta_yaml).unwrap();

        let mut idx1 = PackedIosAssetIndex::default();
        let mut sum1 = IosAssetPackSummary::default();
        pack_single_texture(
            &tga_path,
            "11223344556677889900aabbccddeeff",
            &meta_val,
            &tex_out,
            Some(&tex_cache),
            &mut idx1,
            &mut sum1,
        )
        .unwrap();
        assert_eq!(sum1.texture_count, 1);
        assert_eq!(sum1.astc_texture_count, 1);
        assert_eq!(sum1.texture_cache_hits, 0);

        let utex_bytes = fs::read(tex_out.join("11223344556677889900aabbccddeeff.utex")).unwrap();
        let decoded = unbound_bundle::utex::decode(&utex_bytes).unwrap();
        assert_eq!(decoded.format, UtexFormat::Astc4x4);
        assert!(decoded.mips.len() >= 2);

        let mut idx2 = PackedIosAssetIndex::default();
        let mut sum2 = IosAssetPackSummary::default();
        pack_single_texture(
            &tga_path,
            "11223344556677889900aabbccddeeff",
            &meta_val,
            &tex_out,
            Some(&tex_cache),
            &mut idx2,
            &mut sum2,
        )
        .unwrap();
        assert_eq!(sum2.texture_count, 1);
        assert_eq!(sum2.astc_texture_count, 1);
        assert_eq!(sum2.texture_cache_hits, 1);

        // Simple OBJ model with external .mtl -> canonical unbound_bundle::umesh + disk cache hit
        // on repeat, and cache invalidation when the .mtl dependency changes.
        let mtl_path = dir.join("tri.mtl");
        fs::write(&mtl_path, "newmtl Red\nKd 1.0 0.0 0.0\n").unwrap();
        let obj_path = dir.join("tri.obj");
        fs::write(
            &obj_path,
            "mtllib tri.mtl\nusemtl Red\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvn 0 0 1\nvt 0 0\nvt 1 0\nvt 0 1\nf 1/1/1 2/2/1 3/3/1\n",
        )
        .unwrap();
        let obj_meta = "fileFormatVersion: 2\nguid: aabbccdd00112233445566778899aabb\nModelImporter:\n  isReadable: 1\n";
        fs::write(dir.join("tri.obj.meta"), obj_meta).unwrap();
        let obj_meta_val = unbound_yaml::parse_value(obj_meta).unwrap();
        let unity_ver = unbound_compat::UnityVersion::new(6000, 0, 71);
        let db = unbound_project::AssetDb::default();
        let fp = [0u8; 32];

        let mut msum1 = IosAssetPackSummary::default();
        let (fid1, rel1, _) = pack_single_model(
            &obj_path,
            "aabbccdd00112233445566778899aabb",
            "Assets/tri.obj",
            &obj_meta_val,
            &unity_ver,
            &db,
            &fp,
            &model_out,
            Some(&model_cache),
            &mut msum1,
        )
        .unwrap();
        assert_ne!(fid1, 0);
        assert_eq!(rel1, "assets/models/aabbccdd00112233445566778899aabb.umesh");
        assert_eq!(msum1.model_count, 1);
        assert_eq!(msum1.model_cache_hits, 0);

        let umesh_file = model_out.join("aabbccdd00112233445566778899aabb.umesh");
        let mesh_json = unbound_bundle::umesh::read_mesh_json_from_file(&umesh_file, 0).unwrap();
        let mesh_val: serde_json::Value = serde_json::from_slice(&mesh_json).unwrap();
        assert_eq!(mesh_val["vertexCount"], 3);

        let mut msum2 = IosAssetPackSummary::default();
        let (fid2, rel2, _) = pack_single_model(
            &obj_path,
            "aabbccdd00112233445566778899aabb",
            "Assets/tri.obj",
            &obj_meta_val,
            &unity_ver,
            &db,
            &fp,
            &model_out,
            Some(&model_cache),
            &mut msum2,
        )
        .unwrap();
        assert_eq!(fid2, fid1);
        assert_eq!(rel2, rel1);
        assert_eq!(msum2.model_count, 1);
        assert_eq!(msum2.model_cache_hits, 1);

        // Mutating the referenced .mtl material library must invalidate the .umesh disk cache.
        fs::write(&mtl_path, "newmtl Red\nKd 0.0 1.0 0.0\n").unwrap();
        let mut msum3 = IosAssetPackSummary::default();
        pack_single_model(
            &obj_path,
            "aabbccdd00112233445566778899aabb",
            "Assets/tri.obj",
            &obj_meta_val,
            &unity_ver,
            &db,
            &fp,
            &model_out,
            Some(&model_cache),
            &mut msum3,
        )
        .unwrap();
        assert_eq!(msum3.model_count, 1);
        assert_eq!(
            msum3.model_cache_hits, 0,
            "changing an .obj's external .mtl dependency must miss the .umesh disk cache"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn compact_shaderlab_header_preserves_uncommented_pragma_surface_only() {
        let surface_shader = r#"
Shader "Custom/SurfacePbr" {
    SubShader {
        Tags { "RenderType"="Opaque" }
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows
        void surf(Input IN, inout SurfaceOutputStandard o) {}
        ENDCG
    }
}
"#;
        let compacted = compact_shaderlab_header(surface_shader);
        assert!(
            compacted.contains("CGPROGRAM\n#pragma surface surf Standard\nENDCG\n"),
            "compacted header must emit non-comment #pragma surface block: {compacted}"
        );
        assert!(!compacted.contains("// #pragma surface"));

        // Control: commented-out #pragma surface must NOT emit surface marker.
        let commented = r#"
Shader "Custom/UnlitCommented" {
    SubShader {
        Pass {
            CGPROGRAM
            // #pragma surface surf Standard
            /* #pragma surface surf Lambert */
            ENDCG
        }
    }
}
"#;
        let compacted_unlit = compact_shaderlab_header(commented);
        assert!(
            !compacted_unlit.contains("#pragma surface"),
            "commented #pragma surface must be ignored: {compacted_unlit}"
        );
    }

    #[test]
    fn parse_unity_material_reads_unity6_valid_keywords_and_cutout_state() {
        let dir = std::env::temp_dir().join("unbound-ios-mat-valid-kw-test");
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let mat_path = dir.join("CutoutEmissive.mat");
        fs::write(
            &mat_path,
            r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  m_Name: CutoutEmissive
  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}
  m_ValidKeywords:
  - _EMISSION
  - _ALPHATEST_ON
  m_CustomRenderQueue: 2450
  m_SavedProperties:
    m_Floats:
    - _Cutoff: 0.42
    - _Mode: 1
    m_Colors:
    - _EmissionColor: {r: 0.2, g: 0.8, b: 1.0, a: 1.0}
"#,
        )
        .unwrap();
        let meta = parse_unity_material(&mat_path).unwrap();
        assert!(meta.emission_enabled);
        assert!(meta.alpha_test);
        assert!(!meta.alpha_blend);
        assert!((meta.cutoff - 0.42).abs() < 1e-4);

        // Control: opaque Standard material with serialized default _Cutoff: 0.5 must NOT be alpha_test.
        let opaque_path = dir.join("OpaqueStandard.mat");
        fs::write(
            &opaque_path,
            r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  m_Name: OpaqueStandard
  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}
  m_ValidKeywords: []
  m_CustomRenderQueue: -1
  m_SavedProperties:
    m_Floats:
    - _Cutoff: 0.5
    - _Mode: 0
"#,
        )
        .unwrap();
        let opaque = parse_unity_material(&opaque_path).unwrap();
        assert!(!opaque.emission_enabled);
        assert!(!opaque.alpha_test);
        assert!(!opaque.alpha_blend);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pack_single_texture_normal_map_packs_xyz_not_dxt5nm() {
        let dir = std::env::temp_dir().join("unbound-ios-normal-xyz-test");
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        // Build a 4x4 uncompressed 32-bit TGA normal map with distinctive RGBA=(64, 192, 240, 255)
        // so XYZ vs DXT5nm ([255, 192, 192, 64]) is unmistakable.
        let tga_path = dir.join("test_normal.tga");
        let mut tga = vec![0u8; 18 + 4 * 4 * 4];
        tga[2] = 2; // uncompressed true-color
        tga[12] = 4; // width = 4
        tga[14] = 4; // height = 4
        tga[16] = 32; // 32 bpp (BGRA)
        tga[17] = 8; // 8 alpha bits
        for px in tga[18..].chunks_exact_mut(4) {
            px.copy_from_slice(&[240, 192, 64, 255]); // B, G, R, A
        }
        fs::write(&tga_path, &tga).unwrap();

        let meta_yaml = r#"fileFormatVersion: 2
guid: 11223344556677889900aabbccddeeff
TextureImporter:
  textureType: 1
  mipmapEnabled: 0
  textureCompression: 0
"#;
        let meta_val = unbound_yaml::parse_value(meta_yaml).unwrap();
        let mut index = PackedIosAssetIndex::default();
        let mut summary = IosAssetPackSummary::default();
        pack_single_texture(
            &tga_path,
            "11223344556677889900aabbccddeeff",
            &meta_val,
            &dir,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();

        let utex_bytes = fs::read(dir.join("11223344556677889900aabbccddeeff.utex")).unwrap();
        let decoded = unbound_bundle::utex::decode(&utex_bytes).unwrap();
        assert_eq!(decoded.format, UtexFormat::Rgba8);
        let rgba = decoded.blocks();
        assert!(rgba.len() >= 4);
        let r = rgba[0];
        let g = rgba[1];
        let b = rgba[2];
        assert!(
            r < 120,
            "expected XYZ tangent normal R (~64), not DXT5nm R=255 (got rgba=[{r},{g},{b},{}])",
            rgba[3]
        );
        assert!(g > 150, "expected XYZ tangent normal G (~192), got {g}");
        assert!(b > 180, "expected XYZ tangent normal B (~240), got {b}");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn meta_reachability_scans_model_external_materials_and_transitive_textures() {
        let model_meta = "\
fileFormatVersion: 2
guid: b44f3940c4940544a8c2c6aee5fa086f
ModelImporter:
  externalObjects:
  - first:
      type: UnityEngine:Material
      name: CharacterMat
    second: {fileID: 2100000, guid: a0f36fc0d25b946499ac2f95f2b6ab9b, type: 2}
";
        let mat_yaml = "\
Material:
  m_SavedProperties:
    m_TexEnvs:
    - Texture2D_D7D2919C:
        m_Texture: {fileID: 2800000, guid: e20889403221e4d4a939367b675af181, type: 3}
";
        let mut model_refs = Vec::new();
        crate::asset_discovery::scan_guid_references(model_meta.as_bytes(), &mut model_refs);
        assert!(
            model_refs
                .iter()
                .any(|g| g.to_string() == "a0f36fc0d25b946499ac2f95f2b6ab9b"),
            "ModelImporter.externalObjects material GUID must be discovered from .fbx.meta"
        );
        let mut mat_refs = Vec::new();
        crate::asset_discovery::scan_guid_references(mat_yaml.as_bytes(), &mut mat_refs);
        assert!(
            mat_refs
                .iter()
                .any(|g| g.to_string() == "e20889403221e4d4a939367b675af181"),
            "ShaderGraph texture GUID must be discovered from remapped .mat"
        );
    }

    #[test]
    fn shadergraph_synthesis_handles_compact_json_and_multiply_blend() {
        let compact_mult = r#"{"m_Type":"UnityEditor.Rendering.Universal.ShaderGraph.UniversalUnlitSubTarget","m_SurfaceType":1,"m_BlendMode":3}"#;
        let synth = synthesize_shadergraph_header("Shader Graphs/ShadowTint", compact_mult);
        assert!(synth.contains("\"Queue\" = \"Transparent\""));
        assert!(synth.contains("Lighting Off"));
        assert!(synth.contains("Blend DstColor Zero ZWrite Off"));

        let pretty_add = "{\n  \"m_Type\": \"UniversalLitSubTarget\",\n  \"m_SurfaceType\" :  1,\n  \"m_BlendMode\":\n  2\n}";
        let synth_add = synthesize_shadergraph_header("Shader Graphs/Glow", pretty_add);
        assert!(synth_add.contains("UniversalForward"));
        assert!(synth_add.contains("Blend SrcAlpha One ZWrite Off"));

        let opaque = r#"{"m_Type":"UniversalLitSubTarget","m_SurfaceType":0}"#;
        let synth_op = synthesize_shadergraph_header("Shader Graphs/Wall", opaque);
        assert!(!synth_op.contains("Transparent"));
        assert!(!synth_op.contains("ZWrite Off"));
    }

    #[test]
    fn reachable_audio_assets_exceeding_fallback_size_cap_are_packed() {
        let large_wav = 921_644; // > 512 KiB
        assert!(should_pack_audio_bytes(true, false, large_wav));
        assert!(should_pack_audio_bytes(false, true, large_wav));
        assert!(should_pack_audio_bytes(false, false, 512 * 1024));
        assert!(!should_pack_audio_bytes(false, false, large_wav));
    }

    #[test]
    fn shader_assets_in_resources_are_recognized() {
        assert!(is_shader_asset_ext("shader"));
        assert!(is_shader_asset_ext("shadergraph"));
        assert!(!is_shader_asset_ext("cginc"));
        assert_eq!(
            extract_resources_subpath("Assets/Utils/SoftMask/Shaders/Resources/SoftMask.shader"),
            Some("SoftMask".to_string())
        );
    }

    #[test]
    fn collects_serialize_reference_types_from_ref_ids_and_legacy_tables() {
        let yaml = r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400000
MonoBehaviour:
  m_Name: Settings
  references:
    version: 2
    RefIds:
    - rid: 100
      type: {class: LocalizedStringDatabase, ns: UnityEngine.Localization.Settings,
        asm: Unity.Localization}
      data:
        m_UseFallback: 1
    - rid: 101
      type: {class: Outer+InnerNode, ns: Game.Data, asm: Game.Core}
      data: {}
    - rid: 102
      type: {class: GlobalRef, ns: '', asm: Assembly-CSharp}
      data: {}
    - rid: 103
      type: {class: 'GenericBox`1[System.String]', ns: Game.Data, asm: Game.Core}
      data: {}
"#;
        let docs = unbound_yaml::parse_documents(yaml).unwrap();
        let mut out = BTreeSet::new();
        collect_serialize_reference_types(&docs, &mut out);
        assert!(out.contains(&(
            "Unity.Localization".to_string(),
            "UnityEngine.Localization.Settings.LocalizedStringDatabase".to_string(),
        )));
        assert!(out.contains(&(
            "Game.Core".to_string(),
            "Game.Data.Outer/InnerNode".to_string(),
        )));
        assert!(out.contains(&("Assembly-CSharp".to_string(), "GlobalRef".to_string())));
        assert!(out.contains(&(
            "Game.Core".to_string(),
            "Game.Data.GenericBox`1".to_string(),
        )));

        // Legacy Unity `version: 1` hex-keyed `references:` table plus empty sentinel and `.DLL` suffix.
        let legacy_yaml = r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400001
MonoBehaviour:
  m_Name: LegacySettings
  references:
    version: 1
    00000000:
      type: {class: '', ns: '', asm: ''}
    00000001:
      type: {class: LegacyEntry, ns: Game.Legacy, asm: Game.Core.DLL}
      data: {}
"#;
        let legacy_docs = unbound_yaml::parse_documents(legacy_yaml).unwrap();
        let mut legacy_out = BTreeSet::new();
        collect_serialize_reference_types(&legacy_docs, &mut legacy_out);
        assert_eq!(legacy_out.len(), 1);
        assert!(legacy_out.contains(&(
            "Game.Core".to_string(),
            "Game.Legacy.LegacyEntry".to_string(),
        )));

        // Also extracts .NET assembly-qualified type names serialized in plain YAML string fields
        // (e.g. reflection-based service queues and polymorphic config assets).
        let aqn_yaml = r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400000
MonoBehaviour:
  m_Name: ServiceConfig
  serviceBindings:
  - serviceClass: Sample.Core.StateService, Sample.Core, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null
  - serviceClass: Sample.Core.Outer+NestedService, Sample.Core.dll, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
  - serviceClass: Sample.Core.Box`1[[System.Int32, mscorlib]], Sample.Core, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null
  - shortClass: Sample.Consent.ConsentManager, Sample.Consent
  - plainPhrase: Hello, World
  - utf8Phrase: "Привет, мирш"
  - label: Not a type, just a note, Version=1
  - empty: ""
"#;
        let aqn_docs = unbound_yaml::parse_documents(aqn_yaml).unwrap();
        let mut aqn_out = BTreeSet::new();
        collect_serialize_reference_types(&aqn_docs, &mut aqn_out);
        assert_eq!(aqn_out.len(), 4);
        assert!(aqn_out.contains(&(
            "Sample.Core".to_string(),
            "Sample.Core.StateService".to_string(),
        )));
        assert!(aqn_out.contains(&(
            "Sample.Core".to_string(),
            "Sample.Core.Outer/NestedService".to_string(),
        )));
        assert!(aqn_out.contains(&("Sample.Core".to_string(), "Sample.Core.Box`1".to_string())));
        assert!(aqn_out.contains(&(
            "Sample.Consent".to_string(),
            "Sample.Consent.ConsentManager".to_string(),
        )));
    }

    #[test]
    fn pack_single_texture_scales_sprite_ppu_when_iphone_max_size_downscales() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_ios_sprite_ppu_scale_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let tex_out = dir.join("out_tex");
        fs::create_dir_all(&tex_out).unwrap();

        // 64x128 RGBA TGA sprite texture with spritePixelsToUnits=10 (world size 6.4 x 12.8).
        let tga_path = dir.join("sky.tga");
        let (w, h) = (64usize, 128usize);
        let mut tga = vec![0u8; 18 + w * h * 4];
        tga[2] = 2;
        tga[12] = (w & 0xff) as u8;
        tga[13] = ((w >> 8) & 0xff) as u8;
        tga[14] = (h & 0xff) as u8;
        tga[15] = ((h >> 8) & 0xff) as u8;
        tga[16] = 32;
        tga[17] = 8;
        for px in tga[18..].chunks_exact_mut(4) {
            px.copy_from_slice(&[80, 180, 250, 255]);
        }
        fs::write(&tga_path, &tga).unwrap();

        let guid = "aabbccddeeff00112233445566778899";
        let meta_downscaled = format!(
            "fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spritePixelsToUnits: 10\n  platformSettings:\n  - buildTarget: iPhone\n    maxTextureSize: 32\n    overridden: 1\n"
        );
        fs::write(dir.join("sky.tga.meta"), &meta_downscaled).unwrap();
        let meta_val = unbound_yaml::parse_value(&meta_downscaled).unwrap();

        let mut idx = PackedIosAssetIndex::default();
        let mut sum = IosAssetPackSummary::default();
        pack_single_texture(
            &tga_path, guid, &meta_val, &tex_out, None, &mut idx, &mut sum,
        )
        .unwrap();

        let tex = idx.textures.get(guid).expect("packed texture");
        assert_eq!((tex.width, tex.height), (16, 32));
        let sp = idx
            .sprites
            .get(&format!("{guid}:21300000"))
            .expect("packed sprite");
        assert_eq!(sp.rect, [0.0, 0.0, 16.0, 32.0]);
        assert!(
            (sp.pixels_per_unit - 2.5).abs() < 1e-4,
            "expected scaled PPU 2.5 to preserve 6.4x12.8 world size, got {}",
            sp.pixels_per_unit
        );
        assert!((sp.rect[2] / sp.pixels_per_unit - 6.4).abs() < 1e-3);
        assert!((sp.rect[3] / sp.pixels_per_unit - 12.8).abs() < 1e-3);

        // Control: without downscaling, PPU stays 10.0.
        let meta_full = format!(
            "fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spritePixelsToUnits: 10\n  platformSettings:\n  - buildTarget: iPhone\n    maxTextureSize: 2048\n    overridden: 1\n"
        );
        fs::write(dir.join("sky.tga.meta"), &meta_full).unwrap();
        let meta_full_val = unbound_yaml::parse_value(&meta_full).unwrap();
        let mut idx_full = PackedIosAssetIndex::default();
        let mut sum_full = IosAssetPackSummary::default();
        pack_single_texture(
            &tga_path,
            guid,
            &meta_full_val,
            &tex_out,
            None,
            &mut idx_full,
            &mut sum_full,
        )
        .unwrap();
        let sp_full = idx_full
            .sprites
            .get(&format!("{guid}:21300000"))
            .expect("packed full sprite");
        assert_eq!(sp_full.rect, [0.0, 0.0, 64.0, 128.0]);
        assert!((sp_full.pixels_per_unit - 10.0).abs() < 1e-4);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn parses_project_input_manager_custom_axes() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-input-axes-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let asset = dir.join("InputManager.asset");
        fs::write(
            &asset,
            r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!13 &1
InputManager:
  m_ObjectHideFlags: 0
  serializedVersion: 2
  m_Axes:
  - serializedVersion: 3
    m_Name: Tap
    negativeButton:
    positiveButton: mouse 0
    altNegativeButton:
    altPositiveButton: space
    gravity: 1000
    dead: 0.001
    sensitivity: 1000
    snap: 1
    invert: 0
    type: 0
    axis: 0
    joyNum: 0
  - serializedVersion: 3
    m_Name: Music
    negativeButton:
    positiveButton: m
    altNegativeButton:
    altPositiveButton:
    gravity: 3
    dead: 0.001
    sensitivity: 3
    snap: 0
    invert: 1
    type: 0
    axis: 0
    joyNum: 0
"#,
        )
        .unwrap();
        let axes = parse_input_manager_axes(&asset);
        assert_eq!(axes.len(), 2);
        assert_eq!(axes[0].name, "Tap");
        assert_eq!(axes[0].positive, "mouse 0");
        assert_eq!(axes[0].alt_positive, "space");
        assert!(axes[0].snap);
        assert_eq!(axes[1].name, "Music");
        assert_eq!(axes[1].positive, "m");
        assert!(axes[1].invert);
        assert!(parse_input_manager_axes(&dir.join("Missing.asset")).is_empty());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn packs_compute_shaders_and_bakes_shadergraphs_on_ios() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-compute-sg-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let res_compute = assets.join("Resources/Compute");
        let shaders_dir = assets.join("Shaders");
        let settings = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&res_compute).unwrap();
        fs::create_dir_all(&shaders_dir).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&packages).unwrap();

        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            res_compute.join("Grid.compute"),
            "#pragma kernel Build\n[numthreads(64,1,1)]\nvoid Build() {}\n",
        )
        .unwrap();
        fs::write(
            res_compute.join("Grid.compute.meta"),
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nComputeShaderImporter:\n",
        )
        .unwrap();
        fs::write(
            shaders_dir.join("Ocean.shadergraph"),
            r#"{"m_Type":"UnityEditor.Rendering.Universal.ShaderGraph.UniversalLitSubTarget","m_SurfaceType":0}"#,
        )
        .unwrap();
        fs::write(
            shaders_dir.join("Ocean.shadergraph.meta"),
            "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nDefaultImporter:\n",
        )
        .unwrap();
        fs::write(shaders_dir.join("Common.shadersubgraph"), "{}").unwrap();
        fs::write(
            shaders_dir.join("Common.shadersubgraph.meta"),
            "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nScriptedImporter:\n  script: {fileID: 11500000, guid: 44444444444444444444444444444444, type: 3}\n",
        )
        .unwrap();

        let project = Project::open(&dir).expect("open temp project");
        let out_dir = dir.join("out");
        let mut seen_scripted: Vec<String> = Vec::new();
        let mut cb = |reqs: &[ScriptedIosAssetRequest]| -> Result<BTreeMap<String, (i64, String)>> {
            for r in reqs {
                seen_scripted.push(r.path.clone());
            }
            Ok(BTreeMap::new())
        };
        let summary = pack_ios_assets_with_scripted(&project, &out_dir, Some(&mut cb))
            .expect("pack iOS assets");
        assert!(summary.resource_count >= 1);

        let res_json: PackedIosResourcesIndex =
            serde_json::from_str(&fs::read_to_string(out_dir.join("resources.json")).unwrap())
                .unwrap();

        let compute = res_json
            .assets
            .get("11111111111111111111111111111111")
            .expect("compute shader packed");
        assert_eq!(compute.kind, "compute");
        assert_eq!(compute.main_file_id, 7_200_000);
        assert_eq!(compute.raw_path, "raw/11111111111111111111111111111111.bin");
        assert!(out_dir.join(&compute.raw_path).is_file());
        assert!(res_json.resources.iter().any(|r| {
            r.resource_path == "Compute/Grid"
                && r.guid == "11111111111111111111111111111111"
                && r.kind == "compute"
        }));

        let sg = res_json
            .assets
            .get("22222222222222222222222222222222")
            .expect("shadergraph stays registered as shader");
        assert_eq!(sg.kind, "shader");
        assert_eq!(sg.main_file_id, 4_800_000);
        assert!(
            !res_json
                .assets
                .contains_key("33333333333333333333333333333333"),
            "shadersubgraph should not emit runtime asset entry"
        );
        assert!(
            seen_scripted
                .iter()
                .any(|p| p.ends_with("Ocean.shadergraph")),
            "legacy DefaultImporter .shadergraph should be passed to scripted importer: {seen_scripted:?}"
        );
        assert!(
            seen_scripted
                .iter()
                .any(|p| p.ends_with("Common.shadersubgraph")),
            ".shadersubgraph should be passed to scripted importer: {seen_scripted:?}"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn bakes_addressables_only_shadergraphs_when_build_scene_filters_reachability() {
        let dir = std::env::temp_dir().join(format!("unbound-ios-addr-sg-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let scenes_dir = assets.join("Scenes");
        let fx_dir = assets.join("Effects");
        let editor_dir = assets.join("Editor");
        let settings = dir.join("ProjectSettings");
        let packages = dir.join("Packages");
        fs::create_dir_all(&scenes_dir).unwrap();
        fs::create_dir_all(&fx_dir).unwrap();
        fs::create_dir_all(&editor_dir).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&packages).unwrap();

        fs::write(packages.join("manifest.json"), r#"{"dependencies":{}}"#).unwrap();
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            settings.join("EditorBuildSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Boot.unity\n    guid: 10000000000000000000000000000001\n",
        )
        .unwrap();
        fs::write(
            scenes_dir.join("Boot.unity"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1\nGameObject:\n  m_Name: Root\n--- !u!114 &2\nMonoBehaviour:\n  m_Asset: {fileID: 2100000, guid: 10000000000000000000000000000002, type: 2}\n",
        )
        .unwrap();
        fs::write(
            scenes_dir.join("Boot.unity.meta"),
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000001\nDefaultImporter:\n",
        )
        .unwrap();
        fs::write(
            scenes_dir.join("BootMat.mat"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Name: BootMat\n",
        )
        .unwrap();
        fs::write(
            scenes_dir.join("BootMat.mat.meta"),
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000002\nNativeFormatImporter:\n",
        )
        .unwrap();
        // Unreachable from Boot.unity (simulating an Addressables-only ShaderGraph + SubGraph).
        fs::write(
            fx_dir.join("Banner.shadergraph"),
            r#"{"m_SGVersion":2,"m_Type":"UnityEditor.ShaderGraph.GraphData","m_Path":"Custom Graphs"}"#,
        )
        .unwrap();
        fs::write(
            fx_dir.join("Banner.shadergraph.meta"),
            "fileFormatVersion: 2\nguid: 20000000000000000000000000000001\nScriptedImporter:\n  script: {fileID: 11500000, guid: 625f186215c104763be7675aa2d941aa, type: 3}\n",
        )
        .unwrap();
        fs::write(fx_dir.join("BannerHelper.shadersubgraph"), "{}").unwrap();
        fs::write(
            fx_dir.join("BannerHelper.shadersubgraph.meta"),
            "fileFormatVersion: 2\nguid: 20000000000000000000000000000002\nScriptedImporter:\n  script: {fileID: 11500000, guid: 625f186215c104763be7675aa2d941aa, type: 3}\n",
        )
        .unwrap();
        // Control: Editor-folder ShaderGraph must not be baked.
        fs::write(editor_dir.join("Preview.shadergraph"), "{}").unwrap();
        fs::write(
            editor_dir.join("Preview.shadergraph.meta"),
            "fileFormatVersion: 2\nguid: 20000000000000000000000000000003\nDefaultImporter:\n",
        )
        .unwrap();

        let project = Project::open(&dir).expect("open temp project");
        let out_dir = dir.join("out");
        let mut seen_scripted: Vec<String> = Vec::new();
        let mut cb = |reqs: &[ScriptedIosAssetRequest]| -> Result<BTreeMap<String, (i64, String)>> {
            for r in reqs {
                seen_scripted.push(r.path.clone());
            }
            Ok(BTreeMap::new())
        };
        pack_ios_assets_with_scripted(&project, &out_dir, Some(&mut cb)).expect("pack iOS assets");

        assert!(
            seen_scripted
                .iter()
                .any(|p| p.ends_with("Banner.shadergraph")),
            "Addressables-only .shadergraph must be baked even with build-scene reachability filtering: {seen_scripted:?}"
        );
        assert!(
            seen_scripted
                .iter()
                .any(|p| p.ends_with("BannerHelper.shadersubgraph")),
            "Addressables-only .shadersubgraph must be baked: {seen_scripted:?}"
        );
        assert!(
            !seen_scripted
                .iter()
                .any(|p| p.ends_with("Preview.shadergraph")),
            "Editor/ .shadergraph control must remain excluded: {seen_scripted:?}"
        );
        let res_json: PackedIosResourcesIndex =
            serde_json::from_str(&fs::read_to_string(out_dir.join("resources.json")).unwrap())
                .unwrap();
        assert_eq!(
            res_json
                .shader_guids
                .get("20000000000000000000000000000001")
                .map(String::as_str),
            Some("Custom Graphs/Banner")
        );
        assert!(
            res_json
                .assets
                .contains_key("20000000000000000000000000000001"),
            "Addressables-only .shadergraph should also be registered in resources.json assets"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pack_ios_assets_discovers_model_embedded_material_textures_and_external_materials() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-ios-model-tex-discover-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("Assets/Models")).unwrap();
        fs::create_dir_all(dir.join("Assets/Textures")).unwrap();
        fs::create_dir_all(dir.join("Assets/Scenes")).unwrap();
        fs::create_dir_all(dir.join("Packages")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        fs::write(
            dir.join("Packages/manifest.json"),
            "{\"dependencies\":{}}\n",
        )
        .unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            dir.join("ProjectSettings/EditorBuildSettings.asset"),
            "%YAML 1.1\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: 10000000000000000000000000000001\n",
        )
        .unwrap();

        // Model referenced by the enabled scene; its embedded `.mtl` references `FloorTex.png`,
        // which is NOT referenced by any YAML scene/prefab/material file.
        let model_guid = "20000000000000000000000000000002";
        let used_tex_guid = "30000000000000000000000000000003";
        let unused_tex_guid = "40000000000000000000000000000004";

        fs::write(
            dir.join("Assets/Scenes/Main.unity"),
            format!(
                "%YAML 1.1\n--- !u!1001 &10\nPrefabInstance:\n  m_SourcePrefab: {{fileID: 100100000, guid: {model_guid}, type: 3}}\n"
            ),
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Scenes/Main.unity.meta"),
            "fileFormatVersion: 2\nguid: 10000000000000000000000000000001\n",
        )
        .unwrap();

        fs::write(
            dir.join("Assets/Models/Room.mtl"),
            "newmtl FloorMat\nKd 1.0 1.0 1.0\nmap_Kd FloorTex.png\n",
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Models/Room.obj"),
            "mtllib Room.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nusemtl FloorMat\nf 1/1 2/2 3/3\n",
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Models/Room.obj.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {model_guid}\nModelImporter:\n  materials:\n    materialImportMode: 2\n    materialLocation: 1\n"
            ),
        )
        .unwrap();

        let img = image::RgbaImage::from_pixel(4, 4, image::Rgba([120, 180, 90, 255]));
        img.save(dir.join("Assets/Textures/FloorTex.png")).unwrap();
        fs::write(
            dir.join("Assets/Textures/FloorTex.png.meta"),
            format!("fileFormatVersion: 2\nguid: {used_tex_guid}\nTextureImporter:\n  serializedVersion: 11\n"),
        )
        .unwrap();

        // Control: an unrelated texture that must remain pruned when reachability is active.
        img.save(dir.join("Assets/Textures/Unused.png")).unwrap();
        fs::write(
            dir.join("Assets/Textures/Unused.png.meta"),
            format!("fileFormatVersion: 2\nguid: {unused_tex_guid}\nTextureImporter:\n  serializedVersion: 11\n"),
        )
        .unwrap();

        let project = Project::open(&dir).expect("open temp project");
        // Run twice: first populates `ios-model-cache` (cache miss), second hits `ios-model-cache`.
        for (pass, out_name) in [(1, "out1"), (2, "out2")] {
            let out_dir = dir.join(out_name);
            let summary =
                pack_ios_assets_with_scripted(&project, &out_dir, None).expect("pack iOS assets");
            if pass == 2 {
                assert!(
                    summary.model_cache_hits >= 1,
                    "second pass must exercise .umesh cache hit path"
                );
            }
            let res_json: PackedIosResourcesIndex =
                serde_json::from_str(&fs::read_to_string(out_dir.join("resources.json")).unwrap())
                    .unwrap();
            assert!(
                res_json.assets.contains_key(used_tex_guid),
                "pass {pass}: embedded model material texture FloorTex.png must be packed"
            );
            assert!(
                summary.reachable_guids.contains(used_tex_guid),
                "pass {pass}: FloorTex.png GUID must be recorded in reachable_guids"
            );
            assert!(
                !res_json.assets.contains_key(unused_tex_guid),
                "pass {pass}: unreferenced control texture must stay excluded"
            );
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pack_single_texture_preserves_is_readable_uncompressed_rgba8() {
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-readable-tex-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let tex_out = dir.join("out");
        fs::create_dir_all(&tex_out).unwrap();

        let img = image::RgbaImage::from_pixel(16, 16, image::Rgba([20, 80, 200, 255]));
        let rw_path = dir.join("Canvas.png");
        let ro_path = dir.join("Opaque.png");
        img.save(&rw_path).unwrap();
        img.save(&ro_path).unwrap();

        let rw_meta = unbound_yaml::parse_value(
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nTextureImporter:\n  serializedVersion: 11\n  isReadable: 1\n",
        )
        .unwrap();
        let ro_meta = unbound_yaml::parse_value(
            "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nTextureImporter:\n  serializedVersion: 11\n  isReadable: 0\n",
        )
        .unwrap();

        let mut index = PackedIosAssetIndex::default();
        let mut summary = IosAssetPackSummary::default();
        pack_single_texture(
            &rw_path,
            "11111111111111111111111111111111",
            &rw_meta,
            &tex_out,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();
        pack_single_texture(
            &ro_path,
            "22222222222222222222222222222222",
            &ro_meta,
            &tex_out,
            None,
            &mut index,
            &mut summary,
        )
        .unwrap();

        let rw = &index.textures["11111111111111111111111111111111"];
        assert!(rw.readable);
        assert!(
            rw.format.starts_with("RGBA8"),
            "readable texture must stay RGBA8, got {}",
            rw.format
        );
        let decoded = unbound_bundle::utex::decode(
            &fs::read(tex_out.join("11111111111111111111111111111111.utex")).unwrap(),
        )
        .unwrap();
        assert_eq!(decoded.format, UtexFormat::Rgba8);

        let ro = &index.textures["22222222222222222222222222222222"];
        assert!(!ro.readable);
        assert!(
            ro.format.starts_with("ASTC"),
            "non-readable 16x16 texture should compress to ASTC, got {}",
            ro.format
        );

        let _ = fs::remove_dir_all(&dir);
    }
}
