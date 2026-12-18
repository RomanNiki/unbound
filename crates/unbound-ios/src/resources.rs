//! Native iOS packed resource/asset/shader/scene index (`Data/unbound/resources.json` and
//! `Data/unbound/assets/index.json`) powering `NativeApi.Call` (`asset-info`, `resources-find`,
//! `shader-find`, `builtin-resources`) and `NativeApi.LoadDocuments`.

use std::collections::{HashMap, HashSet};
use std::path::{Component, Path, PathBuf};
use std::sync::{Mutex, OnceLock};

use anyhow::{Context, Result, bail};
use serde_json::{Value, json};

#[derive(Debug, Clone)]
struct PackedResource {
    resource_path_lower: String,
    guid: String,
    asset_path: String,
}

#[derive(Debug, Clone)]
struct PackedAsset {
    guid: String,
    path: String,
    kind: String,
    main_file_id: i64,
    main_name: Option<String>,
    doc_path: String,
    raw_path: String,
}

#[derive(Debug, Clone)]
struct PackedScene {
    doc_path: String,
}

/// Metadata for one packed iOS `.utex` texture loaded from `assets/index.json`.
#[derive(Debug, Clone)]
pub struct PackedTextureMeta {
    pub name: String,
    pub full_path: PathBuf,
    pub width: u32,
    pub height: u32,
    pub srgb: bool,
    pub is_cubemap: bool,
    pub readable: bool,
    pub wrap_u: Option<i32>,
    pub wrap_v: Option<i32>,
    pub wrap_w: Option<i32>,
    pub aniso_level: i32,
    pub dimension: Option<i32>,
    pub layers: Option<u32>,
    pub usage_mode: i32,
    pub ignore_mipmap_limit: bool,
}

#[derive(Debug, Clone)]
struct PackedSpriteMeta {
    file_id: i64,
    name: String,
    sprite_id: String,
    rect: [f32; 4],
    pivot: [f32; 2],
    pixels_per_unit: f32,
    border: [f32; 4],
    mesh_type: i32,
    polygon: bool,
}

#[derive(Default)]
struct ResourceIndex {
    data_dir: PathBuf,
    unity_version: String,
    resources: Vec<PackedResource>,
    assets_by_guid: HashMap<String, PackedAsset>,
    assets_by_path: HashMap<String, PackedAsset>,
    scenes_by_key: HashMap<String, PackedScene>,
    shader_name_by_guid: HashMap<String, String>,
    shader_guid_by_name: HashMap<String, String>,
    packed_texture_guids: HashSet<String>,
    packed_textures: HashMap<String, PackedTextureMeta>,
    packed_sprites_by_tex: HashMap<String, Vec<PackedSpriteMeta>>,
    packed_material_guids: HashSet<String>,
}

static BUNDLE_DATA_DIR: OnceLock<Mutex<PathBuf>> = OnceLock::new();

pub fn set_bundle_data_dir(path: PathBuf) {
    let lock = BUNDLE_DATA_DIR.get_or_init(|| Mutex::new(PathBuf::new()));
    *lock.lock().unwrap_or_else(|e| e.into_inner()) = path;
}

pub fn bundle_data_dir() -> PathBuf {
    let lock = BUNDLE_DATA_DIR.get_or_init(|| Mutex::new(PathBuf::new()));
    lock.lock().unwrap_or_else(|e| e.into_inner()).clone()
}

pub fn lookup_packed_texture(guid: &str) -> Option<PackedTextureMeta> {
    let idx = index().lock().unwrap_or_else(|e| e.into_inner());
    idx.packed_textures.get(&guid.to_ascii_lowercase()).cloned()
}

pub fn packed_sprite_count_for_texture(guid: &str) -> usize {
    let idx = index().lock().unwrap_or_else(|e| e.into_inner());
    idx.packed_sprites_by_tex
        .get(&guid.to_ascii_lowercase())
        .map_or(0, Vec::len)
}

impl ResourceIndex {
    fn resolve_unbound_file(&self, rel: &str) -> Result<PathBuf> {
        let normalized = rel.replace('\\', "/");
        if normalized.is_empty() {
            bail!("empty packed relative path");
        }
        let mut sanitized = PathBuf::new();
        for comp in Path::new(&normalized).components() {
            match comp {
                Component::Normal(part) => sanitized.push(part),
                Component::CurDir => {}
                Component::ParentDir | Component::RootDir | Component::Prefix(_) => {
                    bail!("invalid packed relative path '{rel}'");
                }
            }
        }
        if sanitized.as_os_str().is_empty() {
            bail!("empty packed relative path '{rel}'");
        }
        let under_unbound = self.data_dir.join("unbound").join(&sanitized);
        if under_unbound.is_file() {
            return Ok(under_unbound);
        }
        Ok(self.data_dir.join(&sanitized))
    }
}

static INDEX: OnceLock<Mutex<ResourceIndex>> = OnceLock::new();

#[cfg(test)]
pub(crate) static TEST_INDEX_LOCK: Mutex<()> = Mutex::new(());

fn index() -> &'static Mutex<ResourceIndex> {
    INDEX.get_or_init(|| Mutex::new(ResourceIndex::default()))
}

/// Loads `Data/unbound/resources.json` and `Data/unbound/assets/index.json` for native queries.
pub fn load_from_data_dir(data_dir: &Path, unity_version: &str) {
    set_bundle_data_dir(data_dir.to_path_buf());
    let mut next = ResourceIndex {
        data_dir: data_dir.to_path_buf(),
        unity_version: unity_version.to_string(),
        ..Default::default()
    };

    let res_path = data_dir.join("unbound").join("resources.json");
    if let Ok(text) = std::fs::read_to_string(&res_path)
        && let Ok(root) = serde_json::from_str::<Value>(&text)
    {
        if let Some(arr) = root.get("resources").and_then(Value::as_array) {
            for el in arr {
                let resource_path = el
                    .get("resource_path")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .replace('\\', "/")
                    .trim_matches('/')
                    .to_string();
                let guid = el
                    .get("guid")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                let asset_path = el
                    .get("asset_path")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                if !resource_path.is_empty() && !guid.is_empty() {
                    next.resources.push(PackedResource {
                        resource_path_lower: resource_path.to_ascii_lowercase(),
                        guid,
                        asset_path,
                    });
                }
            }
        }

        if let Some(obj) = root.get("assets").and_then(Value::as_object) {
            for (guid, v) in obj {
                let entry = PackedAsset {
                    guid: guid.clone(),
                    path: v
                        .get("path")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string(),
                    kind: v
                        .get("kind")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string(),
                    main_file_id: v.get("main_file_id").and_then(Value::as_i64).unwrap_or(0),
                    main_name: v
                        .get("main_name")
                        .and_then(Value::as_str)
                        .map(str::to_string),
                    doc_path: v
                        .get("doc_path")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string(),
                    raw_path: v
                        .get("raw_path")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string(),
                };
                if !entry.path.is_empty() {
                    next.assets_by_path.insert(
                        entry.path.replace('\\', "/").to_ascii_lowercase(),
                        entry.clone(),
                    );
                }
                next.assets_by_guid.insert(guid.to_ascii_lowercase(), entry);
            }
        }

        if let Some(arr) = root.get("scenes").and_then(Value::as_array) {
            for el in arr {
                let path = el
                    .get("path")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .replace('\\', "/");
                let guid = el
                    .get("guid")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                let doc_path = el
                    .get("doc_path")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                if !doc_path.is_empty() {
                    let sc = PackedScene { doc_path };
                    if !path.is_empty() {
                        next.scenes_by_key
                            .insert(path.to_ascii_lowercase(), sc.clone());
                    }
                    if !guid.is_empty() {
                        next.scenes_by_key.insert(guid.to_ascii_lowercase(), sc);
                    }
                }
            }
        }

        if let Some(obj) = root.get("shader_guids").and_then(Value::as_object) {
            for (guid, val) in obj {
                if let Some(name) = val.as_str()
                    && !name.is_empty()
                {
                    next.shader_name_by_guid
                        .insert(guid.to_ascii_lowercase(), name.to_string());
                    next.shader_guid_by_name
                        .entry(name.to_string())
                        .or_insert_with(|| guid.clone());
                }
            }
        }
    }

    let asset_index_path = data_dir.join("unbound").join("assets").join("index.json");
    if let Ok(text) = std::fs::read_to_string(&asset_index_path)
        && let Ok(root) = serde_json::from_str::<Value>(&text)
    {
        if let Some(obj) = root.get("textures").and_then(Value::as_object) {
            for (guid, v) in obj {
                let g = guid.to_ascii_lowercase();
                next.packed_texture_guids.insert(g.clone());
                let rel = v.get("pack_path").and_then(Value::as_str).unwrap_or("");
                if let Ok(full_path) = next.resolve_unbound_file(rel) {
                    let name = v
                        .get("name")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string();
                    let wrap_mode_fallback =
                        v.get("wrap_mode").and_then(Value::as_i64).map(|x| x as i32);
                    next.packed_textures.insert(
                        g,
                        PackedTextureMeta {
                            name,
                            full_path,
                            width: v.get("width").and_then(Value::as_u64).unwrap_or(1) as u32,
                            height: v.get("height").and_then(Value::as_u64).unwrap_or(1) as u32,
                            srgb: v.get("srgb").and_then(Value::as_bool).unwrap_or(true),
                            is_cubemap: v
                                .get("is_cubemap")
                                .and_then(Value::as_bool)
                                .unwrap_or(false),
                            readable: v.get("readable").and_then(Value::as_bool).unwrap_or(false),
                            wrap_u: v
                                .get("wrap_u")
                                .and_then(Value::as_i64)
                                .map(|x| x as i32)
                                .or(wrap_mode_fallback),
                            wrap_v: v
                                .get("wrap_v")
                                .and_then(Value::as_i64)
                                .map(|x| x as i32)
                                .or(wrap_mode_fallback),
                            wrap_w: v
                                .get("wrap_w")
                                .and_then(Value::as_i64)
                                .map(|x| x as i32)
                                .or(wrap_mode_fallback),
                            aniso_level: v.get("aniso_level").and_then(Value::as_i64).unwrap_or(1)
                                as i32,
                            dimension: v.get("dimension").and_then(Value::as_i64).map(|x| x as i32),
                            layers: v.get("layers").and_then(Value::as_u64).map(|x| x as u32),
                            usage_mode: v.get("usage_mode").and_then(Value::as_i64).unwrap_or(0)
                                as i32,
                            ignore_mipmap_limit: v
                                .get("ignore_mipmap_limit")
                                .and_then(Value::as_bool)
                                .unwrap_or(false),
                        },
                    );
                }
            }
        }
        if let Some(obj) = root.get("sprites").and_then(Value::as_object) {
            let read_f4 = |v: &Value, key: &str, def: [f32; 4]| -> [f32; 4] {
                let Some(arr) = v.get(key).and_then(Value::as_array) else {
                    return def;
                };
                if arr.len() < 4 {
                    return def;
                }
                [
                    arr[0].as_f64().unwrap_or(def[0] as f64) as f32,
                    arr[1].as_f64().unwrap_or(def[1] as f64) as f32,
                    arr[2].as_f64().unwrap_or(def[2] as f64) as f32,
                    arr[3].as_f64().unwrap_or(def[3] as f64) as f32,
                ]
            };
            let read_f2 = |v: &Value, key: &str, def: [f32; 2]| -> [f32; 2] {
                let Some(arr) = v.get(key).and_then(Value::as_array) else {
                    return def;
                };
                if arr.len() < 2 {
                    return def;
                }
                [
                    arr[0].as_f64().unwrap_or(def[0] as f64) as f32,
                    arr[1].as_f64().unwrap_or(def[1] as f64) as f32,
                ]
            };
            for (key, v) in obj {
                let tex_guid = v
                    .get("texture_guid")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_ascii_lowercase();
                if tex_guid.is_empty() {
                    continue;
                }
                let file_id = key
                    .rsplit_once(':')
                    .and_then(|(_, fid)| fid.parse::<i64>().ok())
                    .unwrap_or(21300000);
                let name = v
                    .get("name")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                let sprite_id = v
                    .get("sprite_id")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                let default_rect = next
                    .packed_textures
                    .get(&tex_guid)
                    .map(|t| [0.0, 0.0, t.width.max(1) as f32, t.height.max(1) as f32])
                    .unwrap_or([0.0, 0.0, 0.0, 0.0]);
                let rect = read_f4(v, "rect", default_rect);
                let pivot = read_f2(v, "pivot", [0.5, 0.5]);
                let border = read_f4(v, "border", [0.0, 0.0, 0.0, 0.0]);
                let pixels_per_unit = v
                    .get("pixels_per_unit")
                    .and_then(Value::as_f64)
                    .unwrap_or(100.0) as f32;
                let mesh_type = v.get("mesh_type").and_then(Value::as_i64).unwrap_or(0) as i32;
                let polygon = v.get("polygon").and_then(Value::as_bool).unwrap_or(false);
                next.packed_sprites_by_tex
                    .entry(tex_guid)
                    .or_default()
                    .push(PackedSpriteMeta {
                        file_id,
                        name,
                        sprite_id,
                        rect,
                        pivot,
                        pixels_per_unit,
                        border,
                        mesh_type,
                        polygon,
                    });
            }
        }
        if let Some(obj) = root.get("materials").and_then(Value::as_object) {
            for guid in obj.keys() {
                next.packed_material_guids.insert(guid.to_ascii_lowercase());
            }
        }
    }

    let mut slot = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    *slot = next;
}

/// Resolves a packed iOS raw asset file (e.g. binary `LightingData.asset`) by asset GUID.
pub fn resolve_asset_raw_guid(guid: &str) -> Option<PathBuf> {
    let g_lower = guid.to_ascii_lowercase();
    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let entry = idx.assets_by_guid.get(&g_lower)?;
    if !entry.raw_path.is_empty()
        && let Ok(p) = idx.resolve_unbound_file(&entry.raw_path)
        && p.is_file()
    {
        return Some(p);
    }
    None
}

/// Resolves a packed iOS font file by asset GUID (`Data/unbound/fonts/<guid>.{ttf,otf,ttc}` or
/// `resources.json` `raw_path`).
pub fn resolve_font_guid(guid: &str) -> Option<PathBuf> {
    let g_lower = guid.to_ascii_lowercase();
    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if let Some(entry) = idx.assets_by_guid.get(&g_lower)
        && !entry.raw_path.is_empty()
        && let Ok(p) = idx.resolve_unbound_file(&entry.raw_path)
        && p.is_file()
    {
        return Some(p);
    }
    let fonts_dir = idx.data_dir.join("unbound").join("fonts");
    for ext in ["ttf", "otf", "ttc"] {
        let candidate = fonts_dir.join(format!("{g_lower}.{ext}"));
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

/// Resolves a packed iOS font file by Unity asset path or relative bundle path.
pub fn resolve_font_path(path: &str) -> Option<PathBuf> {
    let norm = path.replace('\\', "/").to_ascii_lowercase();
    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if let Some(entry) = idx.assets_by_path.get(&norm)
        && !entry.raw_path.is_empty()
        && let Ok(p) = idx.resolve_unbound_file(&entry.raw_path)
        && p.is_file()
    {
        return Some(p);
    }
    if let Ok(p) = idx.resolve_unbound_file(path)
        && p.is_file()
    {
        return Some(p);
    }
    None
}

/// Handles iOS native resource/asset/shader/builtin/font JSON RPC calls.
/// Returns `None` if `method` belongs to another subsystem.
pub fn handle_native_call(method: &str, request: &str) -> Option<Result<String>> {
    if let Some(res) = crate::unified_render::handle_render_call(method, request) {
        return Some(res);
    }
    if let Some(res) = unbound_mobile_runtime::fonts::handle_font_call(
        method,
        request,
        resolve_font_guid,
        resolve_font_path,
    ) {
        return Some(res.map_err(|e| anyhow::anyhow!(e)));
    }
    match method {
        "display-info" => Some(crate::managed::handle_display_info(request)),
        "asset-info" => Some(handle_asset_info(request)),
        "asset-list" => Some(Ok(handle_asset_list())),
        "memory-stats" => Some(Ok(handle_memory_stats())),
        "resources-find" => Some(handle_resources_find(request)),
        "shader-find" => Some(handle_shader_find(request)),
        "texture-sprites" => Some(handle_texture_sprites(request)),
        "texture-pixels" => Some(handle_texture_pixels(request)),
        "texture-raw" => Some(handle_texture_raw(request)),
        "texture-decode-blocks" => Some(unbound_mobile_runtime::rpc::decode_blocks_json(
            request,
            measured_eac16(),
        )),
        "builtin-resources" => Some(Ok(handle_builtin_resources())),
        "builtin-shader-source" => Some(Ok("null".to_string())),
        _ => None,
    }
}

/// Returns whether the active packed Unity version uses the measured runtime EAC16 encoder.
pub(crate) fn measured_eac16() -> bool {
    let unity_ver = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .unity_version
        .clone();
    let version = unity_ver
        .parse::<unbound_compat::UnityVersion>()
        .unwrap_or_else(|_| unbound_compat::UnityVersion::new(6000, 0, 71));
    unbound_compat::TextureCompressionRules::for_version(version).measured_runtime_encoder
}

fn handle_asset_list() -> String {
    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut entries: Vec<Value> = idx
        .assets_by_guid
        .values()
        .map(|a| {
            json!({
                "guid": a.guid,
                "path": a.path,
                "kind": a.kind,
            })
        })
        .collect();
    for guid in &idx.packed_texture_guids {
        if !idx.assets_by_guid.contains_key(guid) {
            let name = idx
                .packed_textures
                .get(guid)
                .map(|t| t.name.as_str())
                .unwrap_or(guid.as_str());
            entries.push(json!({
                "guid": guid,
                "path": name,
                "kind": "texture",
            }));
        }
    }
    Value::Array(entries).to_string()
}

fn handle_memory_stats() -> String {
    let sprite_textures = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .packed_textures
        .len();
    unbound_mobile_runtime::rpc::memory_stats_json(sprite_textures, 0, 0, 0, 0)
}

fn handle_texture_raw(request: &str) -> Result<String> {
    let req: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    let guid = req
        .get("guid")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_ascii_lowercase();
    if guid.is_empty() {
        bail!("texture-raw: missing guid");
    }
    let Some(meta) = lookup_packed_texture(&guid) else {
        bail!("texture-raw: packed texture '{guid}' not found");
    };
    let bytes = std::fs::read(&meta.full_path)
        .with_context(|| format!("reading packed texture {}", meta.full_path.display()))?;
    let utex = unbound_bundle::utex::decode(&bytes)
        .with_context(|| format!("decoding .utex for '{guid}'"))?;
    Ok(json!({
        "format": utex.format.unity_texture_format(),
        "raw": unbound_mobile_runtime::bundles::base64_encode(utex.blocks()),
    })
    .to_string())
}

fn handle_texture_sprites(request: &str) -> Result<String> {
    let req: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    let guid = req
        .get("guid")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_ascii_lowercase();
    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let tex_name = idx
        .packed_textures
        .get(&guid)
        .map(|t| t.name.clone())
        .unwrap_or_default();
    let sprites = idx
        .packed_sprites_by_tex
        .get(&guid)
        .map(|list| {
            list.iter()
                .map(|s| {
                    json!({
                        "fileId": s.file_id,
                        "name": s.name,
                        "spriteId": s.sprite_id,
                        "rect": s.rect,
                        "pivot": s.pivot,
                        "border": s.border,
                        "pixelsPerUnit": s.pixels_per_unit,
                        "meshType": s.mesh_type,
                        "polygon": s.polygon,
                    })
                })
                .collect::<Vec<_>>()
        })
        .unwrap_or_default();
    Ok(json!({ "name": tex_name, "sprites": sprites }).to_string())
}

fn handle_asset_info(request: &str) -> Result<String> {
    let req: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    let guid_raw = req.get("guid").and_then(Value::as_str);
    let path_raw = req.get("path").and_then(Value::as_str);

    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());

    if let Some(g) = guid_raw {
        let g_lower = g.to_ascii_lowercase();
        if let Some(shader_name) = idx.shader_name_by_guid.get(&g_lower) {
            return Ok(json!({
                "guid": g,
                "path": shader_name,
                "file": "",
                "kind": "shader",
                "mainFileId": 4800000,
                "importer": Value::Null,
                "importerFileId": 0,
                "listedKind": "shader",
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        if let Some(entry) = idx.assets_by_guid.get(&g_lower) {
            let file_on_disk = if !entry.raw_path.is_empty() {
                idx.resolve_unbound_file(&entry.raw_path)
                    .map(|p| p.to_string_lossy().into_owned())
                    .unwrap_or_default()
            } else if !entry.doc_path.is_empty() {
                idx.resolve_unbound_file(&entry.doc_path)
                    .map(|p| p.to_string_lossy().into_owned())
                    .unwrap_or_default()
            } else {
                String::new()
            };
            return Ok(json!({
                "guid": entry.guid,
                "path": entry.path,
                "file": file_on_disk,
                "kind": entry.kind,
                "mainFileId": entry.main_file_id,
                "mainName": entry.main_name,
                "importer": Value::Null,
                "importerFileId": 0,
                "listedKind": entry.kind,
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        if idx.packed_texture_guids.contains(&g_lower) {
            return Ok(json!({
                "guid": g,
                "path": g,
                "file": "",
                "kind": "texture",
                "mainFileId": 0,
                "importer": Value::Null,
                "importerFileId": 0,
                "listedKind": "texture",
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        if idx.packed_material_guids.contains(&g_lower) {
            return Ok(json!({
                "guid": g,
                "path": g,
                "file": "",
                "kind": "material",
                "mainFileId": 0,
                "importer": Value::Null,
                "importerFileId": 0,
                "listedKind": "material",
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        bail!("packed asset '{g}' not found");
    }

    if let Some(p) = path_raw {
        let p_lower = p.replace('\\', "/").to_ascii_lowercase();
        if let Some(entry) = idx.assets_by_path.get(&p_lower) {
            let file_on_disk = if !entry.raw_path.is_empty() {
                idx.resolve_unbound_file(&entry.raw_path)
                    .map(|p| p.to_string_lossy().into_owned())
                    .unwrap_or_default()
            } else if !entry.doc_path.is_empty() {
                idx.resolve_unbound_file(&entry.doc_path)
                    .map(|p| p.to_string_lossy().into_owned())
                    .unwrap_or_default()
            } else {
                String::new()
            };
            return Ok(json!({
                "guid": entry.guid,
                "path": entry.path,
                "file": file_on_disk,
                "kind": entry.kind,
                "mainFileId": entry.main_file_id,
                "mainName": entry.main_name,
                "importer": Value::Null,
                "importerFileId": 0,
                "listedKind": entry.kind,
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        bail!("packed asset path '{p}' not found");
    }

    bail!("asset-info missing guid and path");
}

fn handle_resources_find(request: &str) -> Result<String> {
    let req: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    let query = req
        .get("path")
        .and_then(Value::as_str)
        .unwrap_or("")
        .replace('\\', "/")
        .trim_matches('/')
        .to_ascii_lowercase();
    let folder = req.get("folder").and_then(Value::as_bool).unwrap_or(false);
    let prefix = if query.is_empty() {
        String::new()
    } else {
        format!("{query}/")
    };

    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut out = Vec::new();
    for r in &idx.resources {
        let r_lower = r.resource_path_lower.as_str();
        let matched = if !folder {
            r_lower == query
        } else {
            query.is_empty() || r_lower == query || r_lower.starts_with(&prefix)
        };
        if matched {
            out.push(json!({
                "guid": r.guid,
                "path": r.asset_path,
            }));
        }
    }
    Ok(Value::Array(out).to_string())
}

fn handle_texture_pixels(request: &str) -> Result<String> {
    let req: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    let guid = req
        .get("guid")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_ascii_lowercase();
    let mip_index = req.get("mip").and_then(Value::as_u64).unwrap_or(0) as u16;
    let layer_opt = req.get("layer").and_then(Value::as_u64).map(|l| l as u32);
    if guid.is_empty() {
        bail!("texture-pixels: missing guid");
    }
    let Some(meta) = lookup_packed_texture(&guid) else {
        bail!("texture-pixels: packed texture '{guid}' not found");
    };
    let bytes = std::fs::read(&meta.full_path)
        .with_context(|| format!("reading packed texture {}", meta.full_path.display()))?;
    if !unbound_bundle::utex::is_utex(&bytes) {
        bail!("texture-pixels: '{guid}' is not a valid .utex container");
    }
    let utex = unbound_bundle::utex::decode(&bytes)
        .with_context(|| format!("decoding .utex for '{guid}'"))?;
    let Some(mip) = utex.subresource(layer_opt.unwrap_or(0), mip_index) else {
        bail!(
            "texture-pixels: mip {mip_index} (layer {layer_opt:?}) out of range for '{guid}' (mips={}, layers={})",
            utex.mip_count,
            utex.layer_count
        );
    };
    let (format_code, pixels) = if utex.format.is_hdr() {
        (
            2,
            unbound_bundle::utex::decode_to_rgba32f(utex.format, mip.width, mip.height, &mip.data)?,
        )
    } else {
        (
            0,
            unbound_bundle::utex::decode_to_rgba8(utex.format, mip.width, mip.height, &mip.data)?,
        )
    };
    Ok(json!({
        "width": mip.width.max(1),
        "height": mip.height.max(1),
        "format": format_code,
        "rgba": unbound_mobile_runtime::bundles::base64_encode(&pixels),
    })
    .to_string())
}

fn handle_shader_find(request: &str) -> Result<String> {
    let req: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    let name = req.get("name").and_then(Value::as_str).unwrap_or("");
    let idx = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if let Some(guid) = idx.shader_guid_by_name.get(name) {
        return Ok(json!(guid).to_string());
    }
    drop(idx);
    let guid = crate::unified_render::precompiled_shader_guid(name).unwrap_or_default();
    Ok(json!(guid).to_string())
}

fn handle_builtin_resources() -> String {
    let unity_ver = index()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .unity_version
        .clone();
    let version = unity_ver
        .parse::<unbound_compat::UnityVersion>()
        .unwrap_or_else(|_| unbound_compat::UnityVersion::new(6000, 0, 71));
    let profile = unbound_compat::Profile::for_version(version).or_else(|_| {
        unbound_compat::Profile::for_version(unbound_compat::UnityVersion::new(6000, 0, 71))
    });
    match profile {
        Ok(p) => p.builtin_resources().to_string(),
        Err(_) => "{}".to_string(),
    }
}

static SUBDOC_INDEX_CACHE: OnceLock<Mutex<unbound_scene::Uyb2DocIndexCache>> = OnceLock::new();

fn subdoc_index_cache() -> &'static Mutex<unbound_scene::Uyb2DocIndexCache> {
    SUBDOC_INDEX_CACHE
        .get_or_init(|| Mutex::new(unbound_scene::Uyb2DocIndexCache::new(8, 8 * 1024 * 1024)))
}

/// Loads `YBinary` documents for `bundle:*`, `umesh:*`, `subdoc:*`, `raw:*`, packed asset GUIDs,
/// scene paths, or direct `.udoc` relative paths.
pub fn load_documents(path_or_guid: &str) -> Result<Vec<u8>> {
    if path_or_guid.is_empty() {
        bail!("empty document key");
    }
    if let Some((file_id, target)) = unbound_scene::parse_subdoc_key(path_or_guid) {
        let cache_key = target.to_ascii_lowercase();
        let cached = subdoc_index_cache()
            .lock()
            .ok()
            .and_then(|mut c| c.get(&cache_key));
        let index = if let Some(idx) = cached {
            idx
        } else {
            let raw_uyb2 = load_documents(target)?;
            let built = std::sync::Arc::new(unbound_scene::Uyb2DocIndex::build(raw_uyb2)?);
            if let Ok(mut cache) = subdoc_index_cache().lock() {
                cache.insert(cache_key, std::sync::Arc::clone(&built));
            }
            built
        };
        return Ok(index
            .extract_single_document(
                file_id,
                Some(&unbound_scene::STANDALONE_MODEL_SUBASSET_CLASSES),
            )?
            .unwrap_or_else(unbound_scene::empty_uyb2));
    }
    if path_or_guid.starts_with("bundle:") || path_or_guid.starts_with("umesh:") {
        return crate::bundles::load_documents(path_or_guid);
    }
    if let Some(meta_key) = path_or_guid.strip_prefix("meta:") {
        let meta_guid = meta_key.trim().to_ascii_lowercase();
        let meta_path: Option<PathBuf> = {
            let idx = index()
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            let mut found = None;
            if let Some(entry) = idx.assets_by_guid.get(&meta_guid) {
                for rel in [&entry.raw_path, &entry.doc_path] {
                    if !rel.is_empty()
                        && let Ok(p) = idx.resolve_unbound_file(&format!("{rel}.meta"))
                        && p.is_file()
                    {
                        found = Some(p);
                        break;
                    }
                }
            }
            if found.is_none()
                && !meta_guid.is_empty()
                && let Ok(p) = idx.resolve_unbound_file(&format!("meta/{meta_guid}.meta"))
                && p.is_file()
            {
                found = Some(p);
            }
            found
        };
        if let Some(path) = meta_path {
            let text = std::fs::read_to_string(&path)
                .with_context(|| format!("reading packed meta {}", path.display()))?;
            let docs = unbound_yaml::parse_documents(&text)
                .with_context(|| format!("parsing packed meta {}", path.display()))?;
            return Ok(unbound_scene::encode_documents(&docs));
        }
        tracing::debug!("iOS packed meta '{meta_key}' not bundled; returning empty document list");
        return Ok(unbound_scene::encode_documents(&[]));
    }
    let key = path_or_guid.strip_prefix("raw:").unwrap_or(path_or_guid);
    let normalized = key.replace('\\', "/").to_ascii_lowercase();

    let resolved: Option<(String, PathBuf)> = {
        let idx = index()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let rel = idx
            .assets_by_guid
            .get(&normalized)
            .filter(|a| !a.doc_path.is_empty())
            .map(|a| a.doc_path.clone())
            .or_else(|| {
                idx.assets_by_path
                    .get(&normalized)
                    .filter(|a| !a.doc_path.is_empty())
                    .map(|a| a.doc_path.clone())
            })
            .or_else(|| {
                idx.scenes_by_key
                    .get(&normalized)
                    .filter(|s| !s.doc_path.is_empty())
                    .map(|s| s.doc_path.clone())
            })
            .or_else(|| {
                key.to_ascii_lowercase()
                    .ends_with(".udoc")
                    .then(|| key.to_string())
            });
        if let Some(rel) = rel {
            let full = idx.resolve_unbound_file(&rel)?;
            Some((rel, full))
        } else if !idx.data_dir.as_os_str().is_empty() {
            // Fall back to YAML files under `Data/unbound/` (such as `ProjectSettings/*.asset`
            // read by `GraphicsSettings`, `QualitySettings`, `Physics2DSettings`, `DynamicsManager`).
            let unbound_dir = idx.data_dir.join("unbound");
            let candidate = PathBuf::from(key);
            let direct = if candidate.is_absolute() {
                candidate
            } else {
                unbound_dir.join(key)
            };
            if direct.is_file()
                && let (Ok(canon_root), Ok(canon_file)) =
                    (unbound_dir.canonicalize(), direct.canonicalize())
                && canon_file.starts_with(&canon_root)
            {
                Some((String::new(), canon_file))
            } else {
                None
            }
        } else {
            None
        }
    };

    let Some((doc_rel, full_path)) = resolved else {
        bail!("packed document '{path_or_guid}' not found");
    };

    if doc_rel.is_empty() {
        let text = std::fs::read_to_string(&full_path)
            .with_context(|| format!("reading YAML document {}", full_path.display()))?;
        let docs = unbound_yaml::parse_documents(&text)
            .with_context(|| format!("parsing YAML document {}", full_path.display()))?;
        return Ok(unbound_scene::encode_documents(&docs));
    }

    if doc_rel.to_ascii_lowercase().ends_with(".umesh") {
        return crate::bundles::load_documents(&format!("umesh:{doc_rel}"));
    }
    let raw = std::fs::read(&full_path)
        .with_context(|| format!("reading packed document {}", full_path.display()))?;
    if raw.len() >= 4 && &raw[..4] == unbound_bundle::udoc::UDOC_LZ4_MAGIC {
        return unbound_bundle::udoc::decode(&raw)
            .with_context(|| format!("decompressing packed document {}", full_path.display()));
    }
    Ok(raw)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn texture_pixels_decodes_readable_rgba8_utex_mip() {
        let _guard = TEST_INDEX_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let dir =
            std::env::temp_dir().join(format!("unbound-ios-tex-pixels-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let tex_dir = dir.join("unbound/assets/textures");
        std::fs::create_dir_all(&tex_dir).unwrap();
        let guid = "abcdef0123456789abcdef0123456789";
        let astc_guid = "fedcba9876543210fedcba9876543210";
        let pixels = vec![
            10u8, 20, 30, 255, 40, 50, 60, 128, 70, 80, 90, 255, 1, 2, 3, 255,
        ];
        let utex_bytes = unbound_bundle::utex::encode_mips(
            unbound_bundle::utex::UtexFormat::Rgba8,
            true,
            2,
            2,
            0,
            1,
            &[(2, 2, pixels.clone())],
        )
        .unwrap();
        let utex_path = tex_dir.join(format!("{guid}.utex"));
        std::fs::write(&utex_path, utex_bytes).unwrap();
        // Valid 16-byte ASTC 4x4 void-extent block encoding constant RGBA=(0xFF, 0x80, 0x40, 0xFF).
        let astc_void_block: Vec<u8> = vec![
            0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x80, 0x80, 0x40, 0x40,
            0xFF, 0xFF,
        ];
        let astc_bytes = unbound_bundle::utex::encode_mips(
            unbound_bundle::utex::UtexFormat::Astc4x4,
            true,
            4,
            4,
            0,
            1,
            &[(4, 4, astc_void_block)],
        )
        .unwrap();
        std::fs::write(tex_dir.join(format!("{astc_guid}.utex")), astc_bytes).unwrap();
        let hdr_guid = "11112222333344445555666677778888";
        let mut hdr_cube_subs = Vec::new();
        for face in 0u32..6 {
            let intensity = 2.0 + face as f32;
            let mut face_bytes = Vec::with_capacity(2 * 2 * 8);
            for _ in 0..4 {
                for c in [intensity, 0.5, 1.5, 1.0] {
                    face_bytes
                        .extend_from_slice(&unbound_bundle::utex::f32_to_f16(c).to_le_bytes());
                }
            }
            hdr_cube_subs.push((2u32, 2u32, face_bytes));
        }
        let hdr_bytes = unbound_bundle::utex::encode_layered(
            unbound_bundle::utex::UtexFormat::Rgba16F,
            false,
            unbound_bundle::utex::UtexDimension::Cube,
            2,
            2,
            6,
            1,
            1,
            1,
            1,
            1,
            &hdr_cube_subs,
        )
        .unwrap();
        std::fs::write(tex_dir.join(format!("{hdr_guid}.utex")), hdr_bytes).unwrap();
        std::fs::write(
            dir.join("unbound/assets/index.json"),
            json!({
                "textures": {
                    guid: {
                        "name": "Canvas",
                        "pack_path": format!("assets/textures/{guid}.utex"),
                        "width": 2,
                        "height": 2,
                        "format": "RGBA8_sRGB",
                        "srgb": true,
                        "readable": true,
                        "wrap_mode": 0,
                        "filter_mode": 1,
                        "raw_bytes": 16,
                        "packed_bytes": 32,
                    },
                    astc_guid: {
                        "name": "Compressed",
                        "pack_path": format!("assets/textures/{astc_guid}.utex"),
                        "width": 4,
                        "height": 4,
                        "format": "ASTC_4x4_sRGB",
                        "srgb": true,
                        "readable": false,
                        "wrap_mode": 0,
                        "filter_mode": 1,
                        "raw_bytes": 64,
                        "packed_bytes": 32,
                    },
                    hdr_guid: {
                        "name": "HdrCube",
                        "pack_path": format!("assets/textures/{hdr_guid}.utex"),
                        "width": 2,
                        "height": 2,
                        "format": "RGBA16F",
                        "srgb": false,
                        "is_cubemap": true,
                        "readable": true,
                        "wrap_mode": 1,
                        "filter_mode": 1,
                        "raw_bytes": 192,
                        "packed_bytes": 240,
                    }
                }
            })
            .to_string(),
        )
        .unwrap();
        std::fs::write(dir.join("unbound/resources.json"), "{}").unwrap();

        load_from_data_dir(&dir, "6000.0.71f1");
        let meta = lookup_packed_texture(guid).expect("packed texture registered");
        assert!(meta.readable);

        let reply: Value = serde_json::from_str(
            &handle_native_call(
                "texture-pixels",
                &json!({"guid": guid, "mip": 0}).to_string(),
            )
            .expect("handled")
            .expect("ok"),
        )
        .unwrap();
        assert_eq!(reply["width"], 2);
        assert_eq!(reply["height"], 2);
        assert_eq!(reply["format"], 0);
        let decoded =
            unbound_mobile_runtime::bundles::decode_base64(reply["rgba"].as_str().unwrap())
                .unwrap();
        assert_eq!(decoded, pixels);

        // Compressed ASTC .utex decodes cleanly to RGBA8 pixels.
        let astc_reply: Value = serde_json::from_str(
            &handle_native_call(
                "texture-pixels",
                &json!({"guid": astc_guid, "mip": 0}).to_string(),
            )
            .expect("handled")
            .expect("ok"),
        )
        .unwrap();
        assert_eq!(astc_reply["format"], 0);
        let astc_px =
            unbound_mobile_runtime::bundles::decode_base64(astc_reply["rgba"].as_str().unwrap())
                .unwrap();
        assert_eq!(&astc_px[..4], &[0xFF, 0x80, 0x40, 0xFF]);

        // HDR cubemap .utex v3 decodes distinct faces preserving radiance > 1.0 (format == 2).
        let hdr_face4: Value = serde_json::from_str(
            &handle_native_call(
                "texture-pixels",
                &json!({"guid": hdr_guid, "mip": 0, "layer": 4}).to_string(),
            )
            .expect("handled")
            .expect("ok"),
        )
        .unwrap();
        assert_eq!(hdr_face4["format"], 2);
        let hdr_px =
            unbound_mobile_runtime::bundles::decode_base64(hdr_face4["rgba"].as_str().unwrap())
                .unwrap();
        let face4_r = f32::from_le_bytes(hdr_px[0..4].try_into().unwrap());
        assert!((face4_r - 6.0).abs() < 1e-2, "face 4 r={face4_r}");

        // Controls: out-of-range mip and out-of-range layer must return errors.
        assert!(
            handle_native_call(
                "texture-pixels",
                &json!({"guid": guid, "mip": 3}).to_string(),
            )
            .expect("handled")
            .is_err()
        );
        assert!(
            handle_native_call(
                "texture-pixels",
                &json!({"guid": hdr_guid, "mip": 0, "layer": 6}).to_string(),
            )
            .expect("handled")
            .is_err()
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}
