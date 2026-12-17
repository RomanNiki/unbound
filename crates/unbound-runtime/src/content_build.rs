//! Native Rust backend for `UnityEditor.Build.Content.ContentBuildInterface`
//! (`ScriptableBuildPipeline` / Addressables content builds).
//!
//! Keeps heavy asset inspection, PPtr remapping, binary `SerializedFile` writing (format 22 with
//! full type trees), `.resS`/`.resource` stream packing, and UnityFS archive compression + CRC32
//! calculation entirely in Rust (`unbound-bundle`), while managed `UnityEditor` provides the thin
//! Unity C# API surface.

use std::collections::{BTreeSet, HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};

use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use unbound_assets::bundle::{Bundle, BundleFile, NODE_SERIALIZED};
use unbound_assets::serialized::{External, SerializedFile, write_serialized_file};
use unbound_yaml::{Document, Guid, Map, Value};

use crate::models::hex_lower;
use crate::state::RuntimeState;

const BUILTIN_DEFAULT_GUID: &str = "0000000000000000e000000000000000";
const BUILTIN_EXTRA_GUID: &str = "0000000000000000f000000000000000";
const BUILTIN_DEFAULT_PATH: &str = "library/unity default resources";
const BUILTIN_EXTRA_PATH: &str = "resources/unity_builtin_extra";

// --------------------------------------------------------------------------- inspect-asset

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct InspectAssetRequest {
    #[serde(default)]
    guid: String,
    #[serde(default)]
    scene_path: String,
    #[serde(default)]
    file_path: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct InspectedObject {
    local_id: i64,
    class_id: i32,
    is_main: bool,
    is_representation: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    script_guid: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    script_local_id: Option<i64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct InspectedRef {
    source_local_id: i64,
    target_guid: String,
    target_local_id: i64,
    ref_type: i32,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct InspectAssetResponse {
    guid: String,
    file_type: i32,
    objects: Vec<InspectedObject>,
    references: Vec<InspectedRef>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    is_scripted: bool,
}

fn is_serialized_asset_ext(ext: &str) -> bool {
    matches!(
        ext,
        "asset"
            | "prefab"
            | "unity"
            | "mat"
            | "anim"
            | "controller"
            | "overridecontroller"
            | "physicmaterial"
            | "physicsmaterial"
            | "physicsmaterial2d"
            | "mask"
            | "rendertexture"
            | "spriteatlas"
            | "spriteatlasv2"
            | "guiskin"
            | "mixer"
            | "playable"
            | "signal"
            | "lighting"
            | "flare"
            | "cubemap"
            | "fontsettings"
            | "terrainlayer"
            | "brush"
            | "preset"
            | "shadervariants"
    )
}

fn is_texture_ext(ext: &str) -> bool {
    matches!(
        ext,
        "png"
            | "jpg"
            | "jpeg"
            | "tga"
            | "bmp"
            | "psd"
            | "tif"
            | "tiff"
            | "gif"
            | "webp"
            | "exr"
            | "hdr"
    )
}

fn is_audio_ext(ext: &str) -> bool {
    matches!(
        ext,
        "wav" | "ogg" | "mp3" | "aiff" | "aif" | "flac" | "mod" | "xm" | "s3m" | "it"
    )
}

fn is_text_ext(ext: &str) -> bool {
    matches!(
        ext,
        "txt"
            | "json"
            | "xml"
            | "bytes"
            | "html"
            | "htm"
            | "csv"
            | "yaml"
            | "yml"
            | "fnt"
            | "uss"
            | "uxml"
            | "md"
            | "cginc"
            | "hlsl"
            | "glslinc"
    )
}

fn is_model_ext(ext: &str) -> bool {
    unbound_assets::model::EXTENSIONS.contains(&ext)
}

fn extract_pptr_refs(
    source_local_id: i64,
    owner_guid: &str,
    value: &Value,
    out: &mut Vec<InspectedRef>,
) {
    match value {
        Value::Seq(items) => {
            for item in items {
                extract_pptr_refs(source_local_id, owner_guid, item, out);
            }
        }
        Value::Map(map) => {
            if let Some(fid_val) = map.get("fileID")
                && let Some(fid_str) = fid_val.as_str()
                && let Ok(fid) = fid_str.parse::<i64>()
                && (map.0.len() == 1 || (map.get("guid").is_some() && map.0.len() <= 3))
            {
                if fid != 0 {
                    let target_guid = map
                        .get("guid")
                        .and_then(Value::as_str)
                        .filter(|s| !s.is_empty())
                        .map(|s| s.to_ascii_lowercase())
                        .unwrap_or_else(|| owner_guid.to_string());
                    let ref_type = map
                        .get("type")
                        .and_then(Value::as_str)
                        .and_then(|s| s.parse::<i32>().ok())
                        .unwrap_or(if target_guid == owner_guid { 0 } else { 2 });
                    out.push(InspectedRef {
                        source_local_id,
                        target_guid,
                        target_local_id: fid,
                        ref_type,
                    });
                }
                return;
            }
            for (_, v) in &map.0 {
                extract_pptr_refs(source_local_id, owner_guid, v, out);
            }
        }
        _ => {}
    }
}

fn doc_script_ref(doc: &Document) -> (Option<String>, Option<i64>) {
    if doc.class_id != 114 {
        return (None, None);
    }
    let Some(script) = doc.body.get("m_Script") else {
        return (None, None);
    };
    let guid = script
        .get("guid")
        .and_then(Value::as_str)
        .filter(|s| !s.is_empty())
        .map(|s| s.to_ascii_lowercase());
    let local_id = script
        .get("fileID")
        .and_then(Value::as_str)
        .and_then(|s| s.parse::<i64>().ok())
        .filter(|&id| id != 0);
    (guid, local_id)
}

fn load_yaml_or_binary_docs(s: &RuntimeState, file: &Path) -> Result<Vec<Document>> {
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
        && crate::state::is_binary_asset_file(file).unwrap_or(false)
    {
        let bytes = fs::read(file).with_context(|| format!("reading {}", file.display()))?;
        return unbound_assets::serialized::documents(&bytes);
    }
    let (docs, _) = s.loader.load_with_deps(file)?;
    Ok(docs)
}

fn parse_texture_meta_sprites(file: &Path) -> Vec<i64> {
    let meta_path = PathBuf::from(format!("{}.meta", file.display()));
    let Ok(meta_text) = fs::read_to_string(&meta_path) else {
        return Vec::new();
    };
    let Ok(meta) = unbound_yaml::parse_meta_value(&meta_text) else {
        return Vec::new();
    };
    let Some(imp) = meta.get("TextureImporter") else {
        return Vec::new();
    };
    let texture_type = imp
        .get("textureType")
        .and_then(Value::as_str)
        .and_then(|v| v.parse::<i32>().ok())
        .unwrap_or(0);
    if texture_type != 8 {
        return Vec::new();
    }
    let sprite_mode = imp
        .get("spriteMode")
        .and_then(Value::as_str)
        .and_then(|v| v.parse::<i32>().ok())
        .unwrap_or(1);
    let mut ids = Vec::new();
    if sprite_mode == 2 {
        // Multiple sprites: read internalIDToNameTable or spriteSheet.sprites.
        if let Some(Value::Seq(table)) = imp.get("internalIDToNameTable") {
            for entry in table {
                if let Some(first) = entry.get("first").and_then(Value::as_map) {
                    for (k, v) in &first.0 {
                        if k == "213"
                            && let Some(id) = v.as_str().and_then(|s| s.parse::<i64>().ok())
                        {
                            ids.push(id);
                        }
                    }
                }
            }
        }
        if ids.is_empty()
            && let Some(Value::Seq(sprites)) =
                imp.get("spriteSheet").and_then(|ss| ss.get("sprites"))
        {
            for sp in sprites {
                if let Some(id) = sp
                    .get("internalID")
                    .and_then(Value::as_str)
                    .and_then(|s| s.parse::<i64>().ok())
                    && id != 0
                {
                    ids.push(id);
                }
            }
        }
    }
    if ids.is_empty() {
        ids.push(21300000);
    }
    ids
}

fn is_scripted_asset_in_db(db: &unbound_project::AssetDb, guid: &str) -> bool {
    Guid::parse(guid)
        .and_then(|g| db.by_guid(g))
        .is_some_and(|asset| {
            asset.importer.as_deref() == Some("ScriptedImporter")
                || asset.info.scripted_importer.is_some()
                || asset.info.has_importer_override
        })
}

fn parse_scripted_asset_docs(
    guid: &str,
    yaml: &str,
    res_s_internal: &str,
    res_s_buf: &mut Vec<u8>,
) -> Result<HashMap<i64, Document>> {
    let mut docs = unbound_yaml::parse_documents(yaml)
        .with_context(|| format!("parsing scripted asset YAML for {guid}"))?;
    for d in &mut docs {
        normalize_yaml_doc_for_bundle(d, res_s_internal, res_s_buf);
    }
    let mut by_id = HashMap::with_capacity(docs.len());
    for d in docs {
        by_id.insert(d.file_id, d);
    }
    Ok(by_id)
}

fn resolve_asset_file(
    s: &RuntimeState,
    guid_str: &str,
    scene_path: &str,
    file_path: &str,
) -> Option<(String, PathBuf)> {
    let db = s.db();
    if !guid_str.is_empty()
        && let Some(g) = Guid::parse(guid_str)
        && let Some(asset) = db.by_guid(g)
    {
        return Some((g.to_string(), asset.file.clone()));
    }
    let lookup_path = if !scene_path.is_empty() {
        scene_path
    } else {
        file_path
    };
    if !lookup_path.is_empty() {
        let norm = lookup_path.replace('\\', "/");
        if let Some(asset) = db.by_path(&norm) {
            return Some((asset.guid.to_string(), asset.file.clone()));
        }
        let candidate = PathBuf::from(&norm);
        if candidate.is_absolute() {
            if candidate.is_file() {
                return Some((guid_str.to_ascii_lowercase(), candidate));
            }
        } else {
            let in_root = s.project_root.join(&norm);
            if in_root.is_file() {
                return Some((guid_str.to_ascii_lowercase(), in_root));
            }
        }
    }
    None
}

pub fn inspect_asset(s: &RuntimeState, request: &str) -> Result<String> {
    let req: InspectAssetRequest = serde_json::from_str(request)?;
    let req_guid = req.guid.to_ascii_lowercase();
    if req_guid == BUILTIN_EXTRA_GUID || req_guid == BUILTIN_DEFAULT_GUID {
        return Ok(serde_json::to_string(&inspect_builtin_resource(
            &s.unity_data,
            &req_guid,
        ))?);
    }
    let Some((guid, file)) = resolve_asset_file(s, &req.guid, &req.scene_path, &req.file_path)
    else {
        return Ok(serde_json::to_string(&InspectAssetResponse {
            guid: req_guid,
            file_type: 0,
            objects: Vec::new(),
            references: Vec::new(),
            is_scripted: false,
        })?);
    };

    let ext = file
        .extension()
        .and_then(|e| e.to_str())
        .map(|e| e.to_ascii_lowercase())
        .unwrap_or_default();
    let file_type = if is_serialized_asset_ext(&ext) { 2 } else { 3 };
    let mut objects = Vec::new();
    let mut references = Vec::new();
    let is_scripted = !is_serialized_asset_ext(&ext)
        && ext != "shadergraph"
        && ext != "shadersubgraph"
        && file.is_file()
        && is_scripted_asset_in_db(&s.db(), &guid);

    if is_serialized_asset_ext(&ext) {
        if let Ok(docs) = load_yaml_or_binary_docs(s, &file) {
            let is_prefab = ext == "prefab";
            let is_scene = ext == "unity";
            // For prefabs, identify root GameObject as main representation.
            let mut root_go_id: Option<i64> = None;
            if is_prefab {
                for doc in &docs {
                    if doc.class_id == 4 || doc.class_id == 224 {
                        let father = doc
                            .body
                            .get("m_Father")
                            .and_then(|v| v.get("fileID"))
                            .and_then(Value::as_str)
                            .and_then(|s| s.parse::<i64>().ok())
                            .unwrap_or(0);
                        if father == 0 {
                            root_go_id = doc
                                .body
                                .get("m_GameObject")
                                .and_then(|v| v.get("fileID"))
                                .and_then(Value::as_str)
                                .and_then(|s| s.parse::<i64>().ok());
                            if root_go_id.is_some() {
                                break;
                            }
                        }
                    }
                }
            }
            let mut has_main = false;
            for doc in &docs {
                // Skip PrefabInstance (1001) / SceneRoots (1660057539) editor-only docs.
                if doc.class_id == 1001 || doc.class_id == 1660057539 {
                    continue;
                }
                extract_pptr_refs(doc.file_id, &guid, &doc.body, &mut references);
                if is_scene {
                    continue;
                }
                let is_main = if is_prefab {
                    match root_go_id {
                        Some(id) => doc.file_id == id,
                        None => !has_main && doc.class_id == 1,
                    }
                } else {
                    !has_main
                };
                if is_main {
                    has_main = true;
                }
                let is_representation = if is_prefab {
                    is_main
                } else {
                    !matches!(doc.class_id, 1 | 4 | 224) || is_main
                };
                let (script_guid, script_local_id) = doc_script_ref(doc);
                objects.push(InspectedObject {
                    local_id: doc.file_id,
                    class_id: doc.class_id,
                    is_main,
                    is_representation,
                    script_guid,
                    script_local_id,
                });
            }
        }
    } else if is_texture_ext(&ext) {
        let meta_path = PathBuf::from(format!("{}.meta", file.display()));
        let shape = unbound_assets::meta::peek_texture_meta_shape(&meta_path)
            .unwrap_or(unbound_assets::texture::TextureShape::Texture2D);
        let (tex_local_id, tex_class_id) = match shape {
            unbound_assets::texture::TextureShape::Cube => (8900000, 89),
            unbound_assets::texture::TextureShape::Texture2DArray => (18700000, 187),
            unbound_assets::texture::TextureShape::Texture3D => (11700000, 117),
            unbound_assets::texture::TextureShape::Texture2D => (2800000, 28),
        };
        objects.push(InspectedObject {
            local_id: tex_local_id,
            class_id: tex_class_id,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
        if shape == unbound_assets::texture::TextureShape::Texture2D {
            for sprite_id in parse_texture_meta_sprites(&file) {
                objects.push(InspectedObject {
                    local_id: sprite_id,
                    class_id: 213,
                    is_main: false,
                    is_representation: true,
                    script_guid: None,
                    script_local_id: None,
                });
                references.push(InspectedRef {
                    source_local_id: sprite_id,
                    target_guid: guid.clone(),
                    target_local_id: 2800000,
                    ref_type: 0,
                });
            }
        }
    } else if is_audio_ext(&ext) {
        objects.push(InspectedObject {
            local_id: 8300000,
            class_id: 83,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if ext == "shader" {
        objects.push(InspectedObject {
            local_id: 4800000,
            class_id: 48,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if ext == "shadergraph" {
        objects.push(InspectedObject {
            local_id: SHADERGRAPH_MAIN_FILE_ID,
            class_id: 48,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if ext == "compute" {
        objects.push(InspectedObject {
            local_id: 7200000,
            class_id: 72,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if ext == "cs" {
        objects.push(InspectedObject {
            local_id: 11500000,
            class_id: 115,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if ext == "ttf" || ext == "otf" {
        objects.push(InspectedObject {
            local_id: 12800000,
            class_id: 128,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if is_text_ext(&ext) {
        objects.push(InspectedObject {
            local_id: 4900000,
            class_id: 49,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    } else if is_model_ext(&ext) {
        if let Some(parsed_guid) = Guid::parse(&guid)
            && let Ok(docs) = crate::state::model_documents_for_guid(parsed_guid)
        {
            let mut has_main = false;
            for doc in &docs {
                extract_pptr_refs(doc.file_id, &guid, &doc.body, &mut references);
                let is_main = !has_main && doc.class_id == 1;
                if is_main {
                    has_main = true;
                }
                let is_rep = is_main || matches!(doc.class_id, 43 | 74 | 21 | 90);
                objects.push(InspectedObject {
                    local_id: doc.file_id,
                    class_id: doc.class_id,
                    is_main,
                    is_representation: is_rep,
                    script_guid: None,
                    script_local_id: None,
                });
            }
        }
        if objects.is_empty() {
            objects.push(InspectedObject {
                local_id: 100000,
                class_id: 1,
                is_main: true,
                is_representation: true,
                script_guid: None,
                script_local_id: None,
            });
        }
    } else if file.is_file() {
        objects.push(InspectedObject {
            local_id: 102900000,
            class_id: 1029,
            is_main: true,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    }

    Ok(serde_json::to_string(&InspectAssetResponse {
        guid,
        file_type,
        objects,
        references,
        is_scripted,
    })?)
}

// --------------------------------------------------------------------------- write-serialized

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SerializeObjectEntry {
    guid: String,
    local_id: i64,
    #[serde(default)]
    file_type: i32,
    #[serde(default)]
    file_path: String,
    serialization_index: i64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReferenceMapEntry {
    guid: String,
    local_id: i64,
    internal_file_name: String,
    serialization_index: i64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BundleAssetEntry {
    address: String,
    #[serde(default)]
    internal_name: String,
    #[serde(default)]
    included_indices: Vec<i64>,
    #[serde(default)]
    preload_indices: Vec<i64>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BundleInfoInput {
    bundle_name: String,
    #[serde(default)]
    is_scene_bundle: bool,
    #[serde(default)]
    assets: Vec<BundleAssetEntry>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ScriptMetaInput {
    name: String,
    class_name: String,
    #[serde(default)]
    namespace: String,
    #[serde(default)]
    assembly_name: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WriteSerializedRequest {
    output_folder: String,
    file_name: String,
    internal_name: String,
    unity_version: String,
    target_platform: i32,
    #[serde(default)]
    strip_unity_version: bool,
    #[serde(default)]
    scene_path: Option<String>,
    #[serde(default)]
    serialize_objects: Vec<SerializeObjectEntry>,
    #[serde(default)]
    reference_map: Vec<ReferenceMapEntry>,
    #[serde(default)]
    bundle_info: Option<BundleInfoInput>,
    #[serde(default)]
    scripts: HashMap<String, ScriptMetaInput>,
    #[serde(default)]
    scripted_assets: HashMap<String, String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ResourceFileOutput {
    file_name: String,
    file_alias: String,
    serialized_file: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SerializedObjectOutput {
    guid: String,
    local_id: i64,
    file_type: i32,
    file_path: String,
    file_name: String,
    offset: u64,
    size: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ExternalFileRefOutput {
    file_path: String,
    #[serde(rename = "type")]
    ref_type: i32,
    guid: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct WriteSerializedResponse {
    resource_files: Vec<ResourceFileOutput>,
    serialized_objects: Vec<SerializedObjectOutput>,
    external_file_references: Vec<ExternalFileRefOutput>,
}

fn guid_to_external_bytes(hex: &str) -> [u8; 16] {
    let mut out = [0u8; 16];
    let raw = hex.as_bytes();
    let nib = |b: u8| match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    };
    for (i, slot) in out.iter_mut().enumerate() {
        if let (Some(&lo_c), Some(&hi_c)) = (raw.get(i * 2), raw.get(i * 2 + 1))
            && let (Some(lo), Some(hi)) = (nib(lo_c), nib(hi_c))
        {
            // External::guid_hex prints low nibble first, high nibble second.
            *slot = (hi << 4) | lo;
        }
    }
    out
}

fn decode_hex_bytes(hex: &str) -> Vec<u8> {
    let raw = hex.as_bytes();
    let nib = |b: u8| match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    };
    let mut out = Vec::with_capacity(raw.len() / 2);
    for pair in raw.chunks_exact(2) {
        if let (Some(hi), Some(lo)) = (nib(pair[0]), nib(pair[1])) {
            out.push((hi << 4) | lo);
        }
    }
    out
}

fn strip_shared_assets_suffix(name: &str) -> Option<&str> {
    const SUFFIX: &str = ".sharedassets";
    if name.len() <= SUFFIX.len() {
        return None;
    }
    let split = name.len() - SUFFIX.len();
    if name.is_char_boundary(split) && name[split..].eq_ignore_ascii_case(SUFFIX) {
        Some(&name[..split])
    } else {
        None
    }
}

fn normalize_scene_file_name(raw: &str) -> &str {
    let trimmed = raw.trim();
    let base = trimmed.rsplit(['/', '\\']).next().unwrap_or(trimmed);
    strip_shared_assets_suffix(base).unwrap_or(base)
}

/// Normalizes YAML-loaded `Texture2D`/`Cubemap` and `Mesh` documents for binary `SerializedFile`
/// output:
/// - YAML `Texture2D`/`Cubemap` stores pixel bytes in `_typelessdata` and a decimal byte count in
///   `image data`; binary `SerializedFile` expects raw bytes under `image data` (`TypelessData`).
/// - YAML `Mesh` stores inline vertex bytes in `m_VertexData._typelessdata` with a byte count in
///   `m_DataSize`; moving those bytes into `.resS` via `m_StreamData` lets `inline_mesh` hydrate
///   them identically to Unity-built bundles.
fn normalize_yaml_doc_for_bundle(
    doc: &mut Document,
    res_s_internal: &str,
    res_s_buf: &mut Vec<u8>,
) {
    let Value::Map(map) = &mut doc.body else {
        return;
    };
    if matches!(doc.class_id, 28 | 89) {
        if let Some(pos) = map.0.iter().position(|(k, _)| k == "_typelessdata") {
            let (_, typeless) = map.0.remove(pos);
            if let Some((_, img)) = map.0.iter_mut().find(|(k, _)| k == "image data") {
                *img = typeless;
            } else {
                map.0.push(("image data".to_string(), typeless));
            }
        }
        return;
    }
    if doc.class_id == 43 {
        let has_stream_path = map
            .get("m_StreamData")
            .and_then(|s| s.get("path"))
            .and_then(Value::as_str)
            .is_some_and(|p| !p.is_empty());
        if has_stream_path {
            return;
        }
        let mut extracted_hex: Option<String> = None;
        if let Some((_, Value::Map(vdata))) = map.0.iter_mut().find(|(k, _)| k == "m_VertexData")
            && let Some(pos) = vdata.0.iter().position(|(k, _)| k == "_typelessdata")
        {
            let (_, val) = vdata.0.remove(pos);
            if let Value::Scalar(h) = val {
                extracted_hex = Some(h);
            }
            if let Some((_, sz)) = vdata.0.iter_mut().find(|(k, _)| k == "m_DataSize") {
                *sz = scalar(0);
            }
        }
        if let Some(hex) = extracted_hex {
            let bytes = decode_hex_bytes(&hex);
            let (offset, size, path) = if !bytes.is_empty() {
                while !res_s_buf.len().is_multiple_of(16) {
                    res_s_buf.push(0);
                }
                let off = res_s_buf.len();
                res_s_buf.extend_from_slice(&bytes);
                (off, bytes.len(), format!("archive:/{res_s_internal}"))
            } else {
                (0, 0, String::new())
            };
            let stream_val = Value::Map(Map::from(vec![
                ("offset".to_string(), scalar(offset)),
                ("size".to_string(), scalar(size)),
                ("path".to_string(), scalar(path)),
            ]));
            if let Some((_, existing)) = map.0.iter_mut().find(|(k, _)| k == "m_StreamData") {
                *existing = stream_val;
            } else {
                map.0.push(("m_StreamData".to_string(), stream_val));
            }
        }
    }
}

fn make_pptr(file_id: i32, path_id: i64) -> Value {
    Value::Map(Map::from(vec![
        ("m_FileID".to_string(), Value::Scalar(file_id.to_string())),
        ("m_PathID".to_string(), Value::Scalar(path_id.to_string())),
    ]))
}

fn scalar<T: ToString>(v: T) -> Value {
    Value::Scalar(v.to_string())
}

fn build_monoscript_doc(path_id: i64, meta: &ScriptMetaInput) -> Document {
    Document {
        class_id: 115,
        file_id: path_id,
        stripped: false,
        type_name: "MonoScript".to_string(),
        body: Value::Map(Map::from(vec![
            ("m_Name".to_string(), scalar(&meta.name)),
            ("m_ClassName".to_string(), scalar(&meta.class_name)),
            ("m_Namespace".to_string(), scalar(&meta.namespace)),
            ("m_AssemblyName".to_string(), scalar(&meta.assembly_name)),
        ])),
    }
}

const BUILD_TARGET_IOS: i32 = 9;
const BUILD_TARGET_ANDROID: i32 = 13;

fn texture_importer_for_target(
    s: &RuntimeState,
    target_platform: i32,
) -> unbound_assets::texture::TextureImporter {
    let mut importer = s.current_texture_importer();
    // SBP bundle serialization writes the target platform's own GPU block format directly;
    // avoid generating a redundant desktop BC7 fallback during bundle builds.
    importer.compress = false;
    match target_platform {
        BUILD_TARGET_ANDROID => {
            importer.build_target = "Android".to_string();
            importer.normal_maps_xyz = true;
            importer.mobile_compression_bypass =
                Some(unbound_assets::texture::MobileCompressionBypass::NONE);
        }
        BUILD_TARGET_IOS => {
            importer.build_target = "iPhone".to_string();
            importer.normal_maps_xyz = true;
            importer.mobile_compression_bypass =
                Some(unbound_assets::texture::MobileCompressionBypass::NONE);
        }
        2 | 5 | 19 | 24 => {
            importer.build_target = "Standalone".to_string();
            importer.normal_maps_xyz = false;
        }
        _ => {}
    }
    importer
}

fn is_bundle_decodable_ldr_block_format(format: unbound_assets::texture::BlockFormat) -> bool {
    use unbound_assets::texture::BlockFormat;
    !format.is_astc_hdr() && format != BlockFormat::Bc6h
}

fn block_format_fits_2d_dimensions(
    format: unbound_assets::texture::BlockFormat,
    width: u32,
    height: u32,
    mip_count: usize,
) -> bool {
    if width == 0 || height == 0 || mip_count == 0 {
        return false;
    }
    let full_chain = (u32::BITS - width.max(height).leading_zeros()) as usize;
    if mip_count > full_chain {
        return false;
    }
    let is_pot = width.is_power_of_two() && height.is_power_of_two();
    if format.is_astc() {
        return mip_count == 1 || is_pot;
    }
    if format == unbound_assets::texture::BlockFormat::Etc1 {
        return width % 4 == 0 && height % 4 == 0 && is_pot;
    }
    width % 4 == 0 && height % 4 == 0 && (mip_count == 1 || is_pot)
}

fn expected_compressed_mip_bytes(
    format: unbound_assets::texture::BlockFormat,
    width: u32,
    height: u32,
) -> usize {
    let block = format.footprint() as usize;
    let bytes = format.block_bytes();
    (width as usize).div_ceil(block).max(1) * (height as usize).div_ceil(block).max(1) * bytes
}

fn select_fallback_mobile_block_format(
    imported: &unbound_assets::texture::ImportedTexture,
    target_platform: i32,
    mip_count: usize,
) -> Option<unbound_assets::texture::BlockFormat> {
    use unbound_assets::texture::{BlockFormat, TextureType};
    let s = &imported.settings;
    if imported.format != unbound_assets::texture::TextureFormat::Rgba8
        || s.shape != unbound_assets::texture::TextureShape::Texture2D
        || imported.layers.max(1) != 1
        || s.texture_type == TextureType::Cursor
        || (s.uncompressed && s.explicit_format.is_none())
    {
        return None;
    }

    let auto_compressible_type = matches!(
        s.texture_type,
        TextureType::Default
            | TextureType::NormalMap
            | TextureType::Sprite
            | TextureType::Gui
            | TextureType::Lightmap
    );

    match target_platform {
        BUILD_TARGET_IOS => {
            if let Some(explicit) = s.explicit_format {
                let fmt = BlockFormat::from_unity_format(explicit as i32)?;
                if (fmt.is_astc() || fmt.is_etc())
                    && is_bundle_decodable_ldr_block_format(fmt)
                    && block_format_fits_2d_dimensions(
                        fmt,
                        imported.width,
                        imported.height,
                        mip_count,
                    )
                {
                    return Some(fmt);
                }
                return None;
            }
            if !auto_compressible_type || imported.width < 4 || imported.height < 4 {
                return None;
            }
            let fmt = match s.compression {
                2 => BlockFormat::Astc4x4,
                3 => BlockFormat::Astc8x8,
                _ => BlockFormat::Astc6x6,
            };
            block_format_fits_2d_dimensions(fmt, imported.width, imported.height, mip_count)
                .then_some(fmt)
        }
        BUILD_TARGET_ANDROID => {
            // `TextureImporter` already encodes every measured Android format into
            // `imported.blocks`. Handle two automatic mipless compressed cases that
            // `TextureImporter` leaves uncompressed: (a) opaque mipless NPOT multiple-of-4
            // textures under ETC default -> ETC2_RGB/ETC2_RGBA8; (b) mipless non-multiple-of-4
            // compressed textures that cannot use 4x4 ETC2 blocks -> LDR ASTC (clamping partial
            // edge blocks).
            if s.explicit_format.is_some()
                || !auto_compressible_type
                || mip_count != 1
                || imported.width < 4
                || imported.height < 4
            {
                return None;
            }
            if imported.width % 4 == 0 && imported.height % 4 == 0 {
                let fmt = if imported.has_alpha && s.texture_type != TextureType::NormalMap {
                    BlockFormat::Etc2Rgba8
                } else {
                    BlockFormat::Etc2Rgb
                };
                block_format_fits_2d_dimensions(fmt, imported.width, imported.height, mip_count)
                    .then_some(fmt)
            } else {
                let fmt = match s.compression {
                    2 => BlockFormat::Astc4x4,
                    3 => BlockFormat::Astc8x8,
                    _ => BlockFormat::Astc6x6,
                };
                Some(fmt)
            }
        }
        _ => None,
    }
}

fn encode_bundle_texture_payload(
    imports: &unbound_assets::AssetCache,
    imported: &mut unbound_assets::texture::ImportedTexture,
    file: &Path,
    target_platform: i32,
) -> Result<(i32, usize, Vec<u8>)> {
    let image_count = imported.layers.max(1);
    let is_2d_single = imported.settings.shape == unbound_assets::texture::TextureShape::Texture2D
        && image_count == 1;

    // Fast path: reuse target-compressed GPU blocks already computed & cached by TextureImporter.
    if is_2d_single
        && !imported.blocks_top_down
        && imported.format == unbound_assets::texture::TextureFormat::Rgba8
        && let Some(ref blocks) = imported.blocks
        && is_bundle_decodable_ldr_block_format(blocks.format)
        && block_format_fits_2d_dimensions(
            blocks.format,
            imported.width,
            imported.height,
            blocks.mips.len(),
        )
    {
        let mut sizes_valid = true;
        let mut total_bytes = 0usize;
        for (mip_idx, mip_bytes) in blocks.mips.iter().enumerate() {
            let mw = (imported.width >> mip_idx).max(1);
            let mh = (imported.height >> mip_idx).max(1);
            let expected = expected_compressed_mip_bytes(blocks.format, mw, mh);
            if mip_bytes.len() != expected {
                sizes_valid = false;
                break;
            }
            total_bytes += mip_bytes.len();
        }
        if sizes_valid {
            let mut buf = Vec::with_capacity(total_bytes);
            for mip_bytes in &blocks.mips {
                buf.extend_from_slice(mip_bytes);
            }
            return Ok((blocks.format.unity_format(), blocks.mips.len(), buf));
        }
    }

    imported.ensure_mips(imports)?;
    if imported.mips.is_empty() && imported.width > 0 && imported.height > 0 {
        bail!(
            "imported texture '{}' produced no CPU mip data after ensure_mips",
            file.display()
        );
    }
    let mip_count = (imported.mips.len() / image_count as usize).max(1);

    // Fallback mobile compression path (iOS ASTC/ETC and Android NPOT ETC2/ASTC).
    if is_2d_single
        && let Some(fmt) = select_fallback_mobile_block_format(imported, target_platform, mip_count)
    {
        let quality = imported.settings.compression_quality.clamp(0, 100);
        let expected_total: usize = imported
            .mips
            .iter()
            .map(|mip| expected_compressed_mip_bytes(fmt, mip.width.max(1), mip.height.max(1)))
            .sum();
        let mut buf = Vec::with_capacity(expected_total);
        let mut all_ok = true;
        for mip in &imported.mips {
            if let Some(encoded) = unbound_assets::texture::compress_ldr_block_level(
                &mip.data,
                mip.width.max(1),
                mip.height.max(1),
                fmt,
                quality,
            ) {
                buf.extend_from_slice(&encoded);
            } else {
                all_ok = false;
                break;
            }
        }
        if all_ok {
            return Ok((fmt.unity_format(), mip_count, buf));
        }
    }

    // Uncompressed fallback: use RGB24 (3) for opaque 2D LDR textures unless RGBA32 was
    // explicitly required (or TextureType::Cursor, which requires RGBA32), otherwise RGBA32 (4)
    // or RGBAFloat (20).
    let use_rgb24 = is_2d_single
        && imported.format == unbound_assets::texture::TextureFormat::Rgba8
        && !imported.has_alpha
        && imported.settings.texture_type != unbound_assets::texture::TextureType::Cursor
        && imported.settings.format_alpha != Some(true)
        && imported.settings.explicit_format != Some(4);
    if use_rgb24 {
        let total_px: usize = imported.mips.iter().map(|m| m.data.len() / 4).sum();
        let mut buf = Vec::with_capacity(total_px * 3);
        for mip in &imported.mips {
            for px in mip.data.chunks_exact(4) {
                buf.extend_from_slice(&px[..3]);
            }
        }
        return Ok((3, mip_count, buf));
    }

    let texture_format = match imported.format {
        unbound_assets::texture::TextureFormat::Rgba8 => 4, // RGBA32
        unbound_assets::texture::TextureFormat::Rgba32F => 20, // RGBAFloat
    };
    let total_bytes: usize = imported.mips.iter().map(|m| m.data.len()).sum();
    let mut buf = Vec::with_capacity(total_bytes);
    for mip in &imported.mips {
        buf.extend_from_slice(&mip.data);
    }
    Ok((texture_format, mip_count, buf))
}

fn clamp_bundle_sprite_axis(pos: f32, size: f32, tex_extent: f32) -> (f32, f32) {
    let pos = if pos.is_finite() { pos } else { 0.0 };
    let size = if size.is_finite() { size } else { 0.0 };
    if tex_extent <= 0.0 || !tex_extent.is_finite() {
        return (pos.max(0.0), size.max(1.0));
    }
    let min_size = 1.0_f32.min(tex_extent);
    let max_pos = (tex_extent - min_size).max(0.0);
    let clamped_pos = pos.clamp(0.0, max_pos);
    let max_size = (tex_extent - clamped_pos).max(min_size);
    let clamped_size = size.clamp(min_size, max_size);
    (clamped_pos, clamped_size)
}

fn clamp_bundle_sprite_rect(
    rect: &unbound_assets::sprite::Rect,
    tex_w: f32,
    tex_h: f32,
) -> (f32, f32, f32, f32) {
    let (rx, rw) = clamp_bundle_sprite_axis(rect.x, rect.width, tex_w);
    let (ry, rh) = clamp_bundle_sprite_axis(rect.y, rect.height, tex_h);
    (rx, ry, rw, rh)
}

fn synthesize_texture_and_sprites(
    imports: &unbound_assets::AssetCache,
    importer: &unbound_assets::texture::TextureImporter,
    target_platform: i32,
    file: &Path,
    res_s_name: &str,
) -> Result<(Vec<Document>, Vec<u8>)> {
    let meta = PathBuf::from(format!("{}.meta", file.display()));
    let imported = imports.get_or_import_shallow(importer, file, &meta)?;
    let mut imported =
        std::sync::Arc::try_unwrap(imported).unwrap_or_else(|shared| (*shared).clone());
    let mut docs = Vec::new();

    let (class_id, type_name, file_id, tex_dim) = match imported.settings.shape {
        unbound_assets::texture::TextureShape::Texture2D => (28, "Texture2D", 2800000, 2),
        unbound_assets::texture::TextureShape::Cube => (89, "Cubemap", 8900000, 4),
        unbound_assets::texture::TextureShape::Texture2DArray => {
            bail!(
                "Texture2DArray '{}' is not supported in ContentBuildInterface bundle serialization",
                file.display()
            );
        }
        unbound_assets::texture::TextureShape::Texture3D => {
            bail!(
                "Texture3D '{}' is not supported in ContentBuildInterface bundle serialization",
                file.display()
            );
        }
    };
    let image_count = imported.layers.max(1);
    let (texture_format, mip_count, payload) =
        encode_bundle_texture_payload(imports, &mut imported, file, target_platform)?;
    let size = payload.len();

    let wrap_mode = |m: unbound_assets::texture::WrapMode| -> i32 {
        match m {
            unbound_assets::texture::WrapMode::Repeat => 0,
            unbound_assets::texture::WrapMode::Clamp => 1,
            unbound_assets::texture::WrapMode::Mirror => 2,
            unbound_assets::texture::WrapMode::MirrorOnce => 3,
        }
    };
    let filter_mode = match imported.filter {
        unbound_assets::texture::FilterMode::Point => 0,
        unbound_assets::texture::FilterMode::Bilinear => 1,
        unbound_assets::texture::FilterMode::Trilinear => 2,
    };

    let tex_body = Value::Map(Map::from(vec![
        ("m_Name".to_string(), scalar(&imported.name)),
        ("m_Width".to_string(), scalar(imported.width)),
        ("m_Height".to_string(), scalar(imported.height)),
        ("m_CompleteImageSize".to_string(), scalar(size)),
        ("m_TextureFormat".to_string(), scalar(texture_format)),
        ("m_MipCount".to_string(), scalar(mip_count)),
        (
            "m_IsReadable".to_string(),
            scalar(u8::from(imported.is_readable)),
        ),
        ("m_ImageCount".to_string(), scalar(image_count)),
        ("m_TextureDimension".to_string(), scalar(tex_dim)),
        (
            "m_TextureSettings".to_string(),
            Value::Map(Map::from(vec![
                ("m_FilterMode".to_string(), scalar(filter_mode)),
                ("m_Aniso".to_string(), scalar(imported.aniso)),
                ("m_MipBias".to_string(), scalar(imported.mip_bias)),
                ("m_WrapU".to_string(), scalar(wrap_mode(imported.wrap_u))),
                ("m_WrapV".to_string(), scalar(wrap_mode(imported.wrap_v))),
                ("m_WrapW".to_string(), scalar(wrap_mode(imported.wrap_w))),
            ])),
        ),
        ("m_ColorSpace".to_string(), scalar(u8::from(imported.srgb))),
        ("image data".to_string(), scalar("")),
        (
            "m_StreamData".to_string(),
            Value::Map(Map::from(vec![
                ("offset".to_string(), scalar(0usize)),
                ("size".to_string(), scalar(size)),
                ("path".to_string(), scalar(format!("archive:/{res_s_name}"))),
            ])),
        ),
    ]));
    docs.push(Document {
        class_id,
        file_id,
        stripped: false,
        type_name: type_name.to_string(),
        body: tex_body,
    });

    // Synthesize Sprite sub-assets matching Sprite.Serialized.cs expectations.
    let tex_w = imported.width as f32;
    let tex_h = imported.height as f32;
    for sp in &imported.sprites {
        let ppu = if sp.texture_pixels_per_unit > 0.0 {
            sp.texture_pixels_per_unit
        } else if sp.pixels_per_unit > 0.0 {
            sp.pixels_per_unit
        } else {
            100.0
        };
        let (rx, ry, rw, rh) = clamp_bundle_sprite_rect(&sp.texture_rect, tex_w, tex_h);
        let pivot_x = sp.pivot[0];
        let pivot_y = sp.pivot[1];

        // 4 full-rect quad vertices in sprite local units (origin at pivot).
        let x0 = -pivot_x * rw / ppu;
        let x1 = (1.0 - pivot_x) * rw / ppu;
        let y0 = -pivot_y * rh / ppu;
        let y1 = (1.0 - pivot_y) * rh / ppu;
        let u0 = if tex_w > 0.0 { rx / tex_w } else { 0.0 };
        let u1 = if tex_w > 0.0 { (rx + rw) / tex_w } else { 1.0 };
        let v0 = if tex_h > 0.0 { ry / tex_h } else { 0.0 };
        let v1 = if tex_h > 0.0 { (ry + rh) / tex_h } else { 1.0 };
        let verts: [[f32; 5]; 4] = [
            [x0, y1, 0.0, u0, v1],
            [x1, y1, 0.0, u1, v1],
            [x0, y0, 0.0, u0, v0],
            [x1, y0, 0.0, u1, v0],
        ];
        let mut vert_bytes = Vec::with_capacity(4 * 20);
        for v in &verts {
            for &f in v {
                vert_bytes.extend_from_slice(&f.to_le_bytes());
            }
        }
        let indices: [u16; 6] = [0, 1, 2, 2, 1, 3];
        let mut idx_bytes = Vec::with_capacity(12);
        for &i in &indices {
            idx_bytes.extend_from_slice(&i.to_le_bytes());
        }

        // uvTransform: (ppu, rx + pivot_x * rw, ppu, ry + pivot_y * rh)
        let uv_tx = rx + pivot_x * rw;
        let uv_ty = ry + pivot_y * rh;

        let channel = |stream: i32, offset: i32, format: i32, dimension: i32| {
            Value::Map(Map::from(vec![
                ("stream".to_string(), scalar(stream)),
                ("offset".to_string(), scalar(offset)),
                ("format".to_string(), scalar(format)),
                ("dimension".to_string(), scalar(dimension)),
            ]))
        };
        // Interleaved stream 0 (20 bytes/vertex):
        //   channel 0 (Position): stream 0, offset 0, Float32 (0), dim 3
        //   channel 4 (TexCoord0): stream 0, offset 12, Float32 (0), dim 2
        let mut channels = Vec::with_capacity(14);
        for ch in 0..14 {
            match ch {
                0 => channels.push(channel(0, 0, 0, 3)),
                4 => channels.push(channel(0, 12, 0, 2)),
                _ => channels.push(channel(0, 0, 0, 0)),
            }
        }

        let rect_val = Value::Map(Map::from(vec![
            ("serializedVersion".to_string(), scalar(2)),
            ("x".to_string(), scalar(rx)),
            ("y".to_string(), scalar(ry)),
            ("width".to_string(), scalar(rw)),
            ("height".to_string(), scalar(rh)),
        ]));
        let rd_val = Value::Map(Map::from(vec![
            ("serializedVersion".to_string(), scalar(3)),
            (
                "texture".to_string(),
                Value::Map(Map::from(vec![("fileID".to_string(), scalar(2800000))])),
            ),
            (
                "alphaTexture".to_string(),
                Value::Map(Map::from(vec![("fileID".to_string(), scalar(0))])),
            ),
            ("secondaryTextures".to_string(), Value::Seq(Vec::new())),
            (
                "m_SubMeshes".to_string(),
                Value::Seq(vec![Value::Map(Map::from(vec![
                    ("serializedVersion".to_string(), scalar(2)),
                    ("firstByte".to_string(), scalar(0)),
                    ("indexCount".to_string(), scalar(6)),
                    ("topology".to_string(), scalar(0)),
                    ("baseVertex".to_string(), scalar(0)),
                    ("firstVertex".to_string(), scalar(0)),
                    ("vertexCount".to_string(), scalar(4)),
                    (
                        "localAABB".to_string(),
                        Value::Map(Map::from(vec![
                            (
                                "m_Center".to_string(),
                                Value::Map(Map::from(vec![
                                    ("x".to_string(), scalar((x0 + x1) * 0.5)),
                                    ("y".to_string(), scalar((y0 + y1) * 0.5)),
                                    ("z".to_string(), scalar(0.0)),
                                ])),
                            ),
                            (
                                "m_Extent".to_string(),
                                Value::Map(Map::from(vec![
                                    ("x".to_string(), scalar((x1 - x0) * 0.5)),
                                    ("y".to_string(), scalar((y1 - y0) * 0.5)),
                                    ("z".to_string(), scalar(0.0)),
                                ])),
                            ),
                        ])),
                    ),
                ]))]),
            ),
            ("m_IndexBuffer".to_string(), scalar(hex_lower(&idx_bytes))),
            (
                "m_VertexData".to_string(),
                Value::Map(Map::from(vec![
                    ("serializedVersion".to_string(), scalar(3)),
                    ("m_VertexCount".to_string(), scalar(4)),
                    ("m_Channels".to_string(), Value::Seq(channels)),
                    ("m_DataSize".to_string(), scalar(vert_bytes.len())),
                    ("_typelessdata".to_string(), scalar(hex_lower(&vert_bytes))),
                ])),
            ),
            ("m_Bindpose".to_string(), Value::Seq(Vec::new())),
            ("textureRect".to_string(), rect_val.clone()),
            (
                "textureRectOffset".to_string(),
                Value::Map(Map::from(vec![
                    ("x".to_string(), scalar(0.0)),
                    ("y".to_string(), scalar(0.0)),
                ])),
            ),
            (
                "atlasRectOffset".to_string(),
                Value::Map(Map::from(vec![
                    ("x".to_string(), scalar(-1.0)),
                    ("y".to_string(), scalar(-1.0)),
                ])),
            ),
            ("settingsRaw".to_string(), scalar(64)), // FullRect unpacked
            (
                "uvTransform".to_string(),
                Value::Map(Map::from(vec![
                    ("x".to_string(), scalar(ppu)),
                    ("y".to_string(), scalar(uv_tx)),
                    ("z".to_string(), scalar(ppu)),
                    ("w".to_string(), scalar(uv_ty)),
                ])),
            ),
            ("downscaleMultiplier".to_string(), scalar(1.0)),
        ]));

        let sprite_body = Value::Map(Map::from(vec![
            ("serializedVersion".to_string(), scalar(2)),
            ("m_Name".to_string(), scalar(&sp.name)),
            ("m_Rect".to_string(), rect_val),
            (
                "m_Offset".to_string(),
                Value::Map(Map::from(vec![
                    ("x".to_string(), scalar(0.0)),
                    ("y".to_string(), scalar(0.0)),
                ])),
            ),
            (
                "m_Border".to_string(),
                Value::Map(Map::from(vec![
                    ("x".to_string(), scalar(sp.border[0])),
                    ("y".to_string(), scalar(sp.border[1])),
                    ("z".to_string(), scalar(sp.border[2])),
                    ("w".to_string(), scalar(sp.border[3])),
                ])),
            ),
            ("m_PixelsToUnits".to_string(), scalar(ppu)),
            (
                "m_Pivot".to_string(),
                Value::Map(Map::from(vec![
                    ("x".to_string(), scalar(pivot_x)),
                    ("y".to_string(), scalar(pivot_y)),
                ])),
            ),
            ("m_Extrude".to_string(), scalar(1)),
            ("m_IsPolygon".to_string(), scalar(0)),
            ("m_RD".to_string(), rd_val),
            ("m_PhysicsShape".to_string(), Value::Seq(Vec::new())),
            ("m_Bones".to_string(), Value::Seq(Vec::new())),
            ("m_ScriptableObjects".to_string(), Value::Seq(Vec::new())),
        ]));

        docs.push(Document {
            class_id: 213,
            file_id: sp.file_id,
            stripped: false,
            type_name: "Sprite".to_string(),
            body: sprite_body,
        });
    }

    Ok((docs, payload))
}

fn patch_stream_offset(doc: &mut Document, offset: usize) {
    if let Value::Map(map) = &mut doc.body
        && let Some((_, Value::Map(stream))) = map.0.iter_mut().find(|(k, _)| k == "m_StreamData")
        && let Some((_, v)) = stream.0.iter_mut().find(|(k, _)| k == "offset")
    {
        *v = scalar(offset);
    }
}

fn audio_importer_for_target(
    s: &RuntimeState,
    target_platform: i32,
) -> unbound_assets::audio::AudioImporter {
    let mut importer = s.current_audio_importer();
    match target_platform {
        BUILD_TARGET_ANDROID => importer.build_target = "Android".to_string(),
        BUILD_TARGET_IOS => importer.build_target = "iPhone".to_string(),
        2 | 5 | 19 | 24 => importer.build_target = "Standalone".to_string(),
        _ => {}
    }
    importer
}

fn synthesize_audio_doc(
    s: &RuntimeState,
    target_platform: i32,
    file: &Path,
    resource_name: &str,
    resource_buf: &mut Vec<u8>,
) -> Result<Document> {
    let meta = PathBuf::from(format!("{}.meta", file.display()));
    let importer = audio_importer_for_target(s, target_platform);
    let imported = s.imports.get_or_import(&importer, file, &meta)?;
    let use_adpcm =
        imported.settings.sample.compression_format != 0 && !imported.samples.is_empty();
    let (fsb5, compression_format) = if use_adpcm {
        (
            unbound_assets::fsb5::encode_ima_adpcm(
                imported.channels as usize,
                imported.sample_rate,
                &imported.samples,
            ),
            2, // AudioCompressionFormat.ADPCM
        )
    } else {
        (
            unbound_assets::fsb5::encode_pcm16(
                imported.channels as usize,
                imported.sample_rate,
                &imported.samples,
            ),
            0, // AudioCompressionFormat.PCM
        )
    };
    let offset = resource_buf.len();
    let size = fsb5.len();
    resource_buf.extend_from_slice(&fsb5);

    let load_type = match imported.settings.sample.load_type {
        unbound_assets::audio::LoadType::DecompressOnLoad => 0,
        unbound_assets::audio::LoadType::CompressedInMemory => 1,
        unbound_assets::audio::LoadType::Streaming => 2,
    };
    let body = Value::Map(Map::from(vec![
        ("m_Name".to_string(), scalar(&imported.name)),
        ("m_LoadType".to_string(), scalar(load_type)),
        ("m_Channels".to_string(), scalar(imported.channels)),
        ("m_Frequency".to_string(), scalar(imported.sample_rate)),
        ("m_BitsPerSample".to_string(), scalar(16)),
        ("m_Length".to_string(), scalar(imported.length())),
        (
            "m_PreloadAudioData".to_string(),
            scalar(u8::from(imported.settings.sample.preload_audio_data)),
        ),
        (
            "m_LoadInBackground".to_string(),
            scalar(u8::from(imported.settings.load_in_background)),
        ),
        (
            "m_Ambisonic".to_string(),
            scalar(u8::from(imported.settings.ambisonic)),
        ),
        ("m_SubsoundIndex".to_string(), scalar(0)),
        (
            "m_CompressionFormat".to_string(),
            scalar(compression_format),
        ),
        (
            "m_Resource".to_string(),
            Value::Map(Map::from(vec![
                (
                    "m_Source".to_string(),
                    scalar(format!("archive:/{resource_name}")),
                ),
                ("m_Offset".to_string(), scalar(offset)),
                ("m_Size".to_string(), scalar(size)),
            ])),
        ),
    ]));
    Ok(Document {
        class_id: 83,
        file_id: 8300000,
        stripped: false,
        type_name: "AudioClip".to_string(),
        body,
    })
}

const SHADERGRAPH_MAIN_FILE_ID: i64 = -6465566751694194690;

fn declared_shadergraph_name(file: &Path, text: &str) -> String {
    let stem = file.file_stem().and_then(|s| s.to_str()).unwrap_or("Graph");
    let mut prefix = String::from("Shader Graphs");
    let mut de = serde_json::Deserializer::from_str(text).into_iter::<serde_json::Value>();
    if let Some(Ok(first)) = de.next()
        && let Some(p) = first.get("m_Path").and_then(|v| v.as_str())
    {
        let trimmed = p.trim().trim_matches('/');
        if !trimmed.is_empty() {
            prefix = trimmed.to_string();
        }
    }
    format!("{prefix}/{stem}")
}

fn build_shader_doc(file_id: i64, shader_name: &str) -> Document {
    Document {
        class_id: 48,
        file_id,
        stripped: false,
        type_name: "Shader".to_string(),
        body: Value::Map(Map::from(vec![
            ("m_Name".to_string(), scalar(shader_name)),
            (
                "m_ParsedForm".to_string(),
                Value::Map(Map::from(vec![("m_Name".to_string(), scalar(shader_name))])),
            ),
        ])),
    }
}

fn builtin_resource_path(unity_data: &Path, guid: &str) -> Option<PathBuf> {
    if guid.eq_ignore_ascii_case(BUILTIN_EXTRA_GUID) {
        Some(unity_data.join("Resources/unity_builtin_extra"))
    } else if guid.eq_ignore_ascii_case(BUILTIN_DEFAULT_GUID) {
        Some(unity_data.join("Resources/unity default resources"))
    } else {
        None
    }
}

fn builtin_external_guid(ext: &External) -> String {
    let lower = ext.path.to_ascii_lowercase();
    if lower.ends_with("unity_builtin_extra") {
        BUILTIN_EXTRA_GUID.to_string()
    } else if lower.ends_with("unity default resources") {
        BUILTIN_DEFAULT_GUID.to_string()
    } else {
        ext.guid_hex()
    }
}

fn cached_builtin_shader_name(
    path: &Path,
    file: &SerializedFile<'_>,
    path_id: i64,
) -> Option<String> {
    static NAMES: OnceLock<Mutex<HashMap<(PathBuf, i64), Option<String>>>> = OnceLock::new();
    let cache = NAMES.get_or_init(Default::default);
    let key = (path.to_path_buf(), path_id);
    if let Some(cached) = cache
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get(&key)
        .cloned()
    {
        return cached;
    }
    let resolved = file.read(path_id).ok().and_then(|shader| {
        shader
            .get("m_ParsedForm")
            .and_then(|p| p.get("m_Name"))
            .and_then(Value::as_str)
            .filter(|n| !n.is_empty())
            .or_else(|| {
                shader
                    .get("m_Name")
                    .and_then(Value::as_str)
                    .filter(|n| !n.is_empty())
            })
            .map(str::to_string)
    });
    cache
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .insert(key, resolved.clone());
    resolved
}

fn inspect_builtin_resource(unity_data: &Path, guid: &str) -> InspectAssetResponse {
    let mut objects = Vec::new();
    let mut references = Vec::new();
    let Some(path) = builtin_resource_path(unity_data, guid) else {
        return InspectAssetResponse {
            guid: guid.to_string(),
            file_type: 0,
            objects,
            references,
            is_scripted: false,
        };
    };
    let Ok(file) = crate::editor_resources::builtin_file(&path) else {
        return InspectAssetResponse {
            guid: guid.to_string(),
            file_type: 0,
            objects,
            references,
            is_scripted: false,
        };
    };
    objects.reserve(file.objects.len());
    for o in &file.objects {
        objects.push(InspectedObject {
            local_id: o.path_id,
            class_id: o.class_id,
            is_main: false,
            is_representation: true,
            script_guid: None,
            script_local_id: None,
        });
    }
    // Decode only non-shader built-in objects (Materials, Sprites, Textures, etc.) to collect
    // their internal PPtr dependencies (e.g. `Sprites-Default` -> `Sprites/Default`, `UISprite`
    // -> its Texture2D) while skipping multi-megabyte compiled shader blobs.
    if let Ok(docs) = file.documents_with_object_filter(builtin_external_guid, |cid, _| cid != 48) {
        for doc in &docs {
            extract_pptr_refs(doc.file_id, guid, &doc.body, &mut references);
        }
    }
    InspectAssetResponse {
        guid: guid.to_string(),
        file_type: 0,
        objects,
        references,
        is_scripted: false,
    }
}

fn load_builtin_docs(
    unity_data: &Path,
    guid: &str,
    needed_ids: &HashSet<i64>,
) -> HashMap<i64, Document> {
    let mut out = HashMap::new();
    if needed_ids.is_empty() {
        return out;
    }
    let Some(path) = builtin_resource_path(unity_data, guid) else {
        return out;
    };
    let Ok(file) = crate::editor_resources::builtin_file(&path) else {
        return out;
    };
    let mut has_non_shader = false;
    for object in file
        .objects
        .iter()
        .filter(|o| needed_ids.contains(&o.path_id))
    {
        if object.class_id != 48 {
            has_non_shader = true;
            continue;
        }
        if let Some(name) = cached_builtin_shader_name(&path, file, object.path_id) {
            out.insert(object.path_id, build_shader_doc(object.path_id, &name));
        }
    }
    if has_non_shader
        && let Ok(docs) = file.documents_with_object_filter(builtin_external_guid, |cid, pid| {
            cid != 48 && needed_ids.contains(&pid)
        })
    {
        for doc in docs {
            out.insert(doc.file_id, doc);
        }
    }
    out
}

fn synthesize_shader_doc(file: &Path, is_shadergraph: bool) -> Result<Document> {
    let bytes = fs::read(file).with_context(|| format!("reading shader {}", file.display()))?;
    let text = String::from_utf8_lossy(&bytes);
    let stem = file
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("Shader");
    let shader_name = if is_shadergraph {
        declared_shadergraph_name(file, &text)
    } else {
        unbound_shaders::shader_tags::declared_shader_name(&text)
            .map(str::trim)
            .filter(|n| !n.is_empty())
            .unwrap_or(stem)
            .to_string()
    };
    let file_id = if is_shadergraph {
        SHADERGRAPH_MAIN_FILE_ID
    } else {
        4_800_000
    };
    Ok(build_shader_doc(file_id, &shader_name))
}

fn synthesize_text_doc(file: &Path, class_id: i32, type_name: &str) -> Result<Document> {
    let bytes = fs::read(file).with_context(|| format!("reading {}", file.display()))?;
    let stem = file.file_stem().and_then(|s| s.to_str()).unwrap_or("Asset");
    let script_val = match std::str::from_utf8(&bytes) {
        Ok(text) => scalar(text),
        Err(_) => Value::Map(Map::from(vec![(
            "_bytes".to_string(),
            scalar(hex_lower(&bytes)),
        )])),
    };
    Ok(Document {
        class_id,
        file_id: i64::from(class_id) * 100_000,
        stripped: false,
        type_name: type_name.to_string(),
        body: Value::Map(Map::from(vec![
            ("m_Name".to_string(), scalar(stem)),
            ("m_Script".to_string(), script_val),
        ])),
    })
}

fn synthesize_font_doc(file: &Path) -> Result<Document> {
    let bytes = fs::read(file).with_context(|| format!("reading font {}", file.display()))?;
    let stem = file.file_stem().and_then(|s| s.to_str()).unwrap_or("Font");
    Ok(Document {
        class_id: 128,
        file_id: 12800000,
        stripped: false,
        type_name: "Font".to_string(),
        body: Value::Map(Map::from(vec![
            ("m_Name".to_string(), scalar(stem)),
            ("m_FontData".to_string(), scalar(hex_lower(&bytes))),
        ])),
    })
}

fn validate_single_file_name(name: &str) -> Result<&str> {
    if name.is_empty() || name.contains('/') || name.contains('\\') {
        bail!("invalid serialized output fileName '{name}'");
    }
    let mut comps = Path::new(name).components();
    match (comps.next(), comps.next()) {
        (Some(std::path::Component::Normal(_)), None) => Ok(name),
        _ => bail!("invalid serialized output fileName '{name}'"),
    }
}

struct RemapContext<'a> {
    owner_guid: String,
    local_internal_name: &'a str,
    /// `(guid_lower, local_id) -> (internal_file_name, serialization_index)`
    ref_map: &'a HashMap<(String, i64), (String, i64)>,
    /// `internal_file_name_or_builtin_or_guid -> 1-based external m_FileID`
    external_index: HashMap<String, i32>,
    externals: Vec<External>,
    /// Auto-synthesized local MonoScripts (`script_guid -> local path_id`) when a referenced
    /// MonoScript is not mapped in `ref_map`.
    synth_scripts: HashMap<String, i64>,
    synth_script_docs: Vec<Document>,
    next_synth_id: i64,
    used_path_ids: HashSet<i64>,
    scripts_meta: &'a HashMap<String, ScriptMetaInput>,
}

fn lookup_script_meta<'a>(
    scripts: &'a HashMap<String, ScriptMetaInput>,
    guid: &str,
    local_id: i64,
) -> Option<&'a ScriptMetaInput> {
    let composite = format!("{guid}:{local_id}");
    if let Some(meta) = scripts.get(&composite) {
        return Some(meta);
    }
    if local_id == 11500000 {
        return scripts.get(guid);
    }
    None
}

impl<'a> RemapContext<'a> {
    fn get_or_add_external(&mut self, key: String, guid: [u8; 16], path: String) -> i32 {
        if let Some(&idx) = self.external_index.get(&key) {
            return idx;
        }
        self.externals.push(External { guid, path });
        let idx = self.externals.len() as i32;
        self.external_index.insert(key, idx);
        idx
    }

    fn alloc_synth_script(&mut self, script_guid: &str, local_id: i64) -> i64 {
        let key = format!("{script_guid}:{local_id}");
        if let Some(&id) = self.synth_scripts.get(&key) {
            return id;
        }
        while self.used_path_ids.contains(&self.next_synth_id) || self.next_synth_id == 0 {
            self.next_synth_id -= 1;
        }
        let id = self.next_synth_id;
        self.next_synth_id -= 1;
        self.used_path_ids.insert(id);
        self.synth_scripts.insert(key, id);
        if let Some(meta) = lookup_script_meta(self.scripts_meta, script_guid, local_id) {
            self.synth_script_docs.push(build_monoscript_doc(id, meta));
        }
        id
    }

    fn remap_value(&mut self, value: &mut Value) {
        self.remap_value_inner(value, None);
    }

    fn remap_scene_value(
        &mut self,
        value: &mut Value,
        shared: &mut RemapContext<'_>,
        shared_ext_path: &str,
    ) {
        self.remap_value_inner(value, Some((shared, shared_ext_path)));
    }

    fn remap_value_inner(
        &mut self,
        value: &mut Value,
        mut synth_sink: Option<(&mut RemapContext<'_>, &str)>,
    ) {
        match value {
            Value::Seq(items) => {
                for item in items {
                    let sink = synth_sink.as_mut().map(|(s, p)| (&mut **s, *p));
                    self.remap_value_inner(item, sink);
                }
            }
            Value::Map(map) => {
                if let Some(fid_val) = map.get("fileID")
                    && let Some(fid_str) = fid_val.as_str()
                    && let Ok(fid) = fid_str.parse::<i64>()
                    && (map.0.len() == 1 || (map.get("guid").is_some() && map.0.len() <= 3))
                {
                    if fid == 0 {
                        *value = make_pptr(0, 0);
                        return;
                    }
                    let target_guid = map
                        .get("guid")
                        .and_then(Value::as_str)
                        .filter(|s| !s.is_empty())
                        .map(|s| s.to_ascii_lowercase())
                        .unwrap_or_else(|| self.owner_guid.clone());

                    if let Some((file_name, ser_idx)) =
                        self.ref_map.get(&(target_guid.clone(), fid))
                    {
                        if file_name == self.local_internal_name {
                            *value = make_pptr(0, *ser_idx);
                        } else {
                            let ext_path = if file_name.starts_with("archive:/") {
                                file_name.clone()
                            } else {
                                format!("archive:/{file_name}/{file_name}")
                            };
                            let ext_id =
                                self.get_or_add_external(ext_path.clone(), [0u8; 16], ext_path);
                            *value = make_pptr(ext_id, *ser_idx);
                        }
                        return;
                    }

                    // Built-in resources.
                    if target_guid == BUILTIN_EXTRA_GUID {
                        let ext_id = self.get_or_add_external(
                            BUILTIN_EXTRA_PATH.to_string(),
                            [0u8; 16],
                            BUILTIN_EXTRA_PATH.to_string(),
                        );
                        *value = make_pptr(ext_id, fid);
                        return;
                    }
                    if target_guid == BUILTIN_DEFAULT_GUID {
                        let ext_id = self.get_or_add_external(
                            BUILTIN_DEFAULT_PATH.to_string(),
                            [0u8; 16],
                            BUILTIN_DEFAULT_PATH.to_string(),
                        );
                        *value = make_pptr(ext_id, fid);
                        return;
                    }

                    // Referenced MonoScript not in any MonoScript bundle: synthesize locally (or in
                    // the companion `.sharedAssets` file for a split streamed scene) so
                    // AssetBundles.BundleFiles.RegisterScripts always resolves m_Script.
                    if lookup_script_meta(self.scripts_meta, &target_guid, fid).is_some() {
                        if let Some((shared, shared_ext_path)) = synth_sink {
                            let synth_id = shared.alloc_synth_script(&target_guid, fid);
                            let ext_id = self.get_or_add_external(
                                shared_ext_path.to_string(),
                                [0u8; 16],
                                shared_ext_path.to_string(),
                            );
                            *value = make_pptr(ext_id, synth_id);
                        } else {
                            let synth_id = self.alloc_synth_script(&target_guid, fid);
                            *value = make_pptr(0, synth_id);
                        }
                        return;
                    }

                    // Unmapped external project asset: preserve GUID in externals.
                    if !target_guid.is_empty() && target_guid != self.owner_guid {
                        let ext_id = self.get_or_add_external(
                            format!("guid:{target_guid}"),
                            guid_to_external_bytes(&target_guid),
                            String::new(),
                        );
                        *value = make_pptr(ext_id, fid);
                        return;
                    }

                    *value = make_pptr(0, fid);
                    return;
                }
                for (_, v) in &mut map.0 {
                    let sink = synth_sink.as_mut().map(|(s, p)| (&mut **s, *p));
                    self.remap_value_inner(v, sink);
                }
            }
            _ => {}
        }
    }
}

fn build_asset_bundle_doc(
    info: &BundleInfoInput,
    default_scene_file: Option<&str>,
    path_id: i64,
) -> Document {
    let mut preload_table = Vec::new();
    let mut container = Vec::new();
    let mut scene_hashes = Vec::new();
    for asset in &info.assets {
        let preload_index = preload_table.len() as i32;
        for &idx in &asset.preload_indices {
            preload_table.push(make_pptr(0, idx));
        }
        let preload_size = (preload_table.len() as i32) - preload_index;
        if info.is_scene_bundle && !asset.address.is_empty() {
            let scene_file = if !asset.internal_name.is_empty() {
                normalize_scene_file_name(&asset.internal_name)
            } else {
                default_scene_file
                    .map(normalize_scene_file_name)
                    .unwrap_or("")
            };
            if !scene_file.is_empty() {
                scene_hashes.push(Value::Map(Map::from(vec![
                    ("first".to_string(), scalar(&asset.address)),
                    ("second".to_string(), scalar(scene_file)),
                ])));
            }
        }
        if asset.included_indices.is_empty() {
            container.push(Value::Map(Map::from(vec![
                ("first".to_string(), scalar(&asset.address)),
                (
                    "second".to_string(),
                    Value::Map(Map::from(vec![
                        ("preloadIndex".to_string(), scalar(preload_index)),
                        ("preloadSize".to_string(), scalar(preload_size)),
                        ("asset".to_string(), make_pptr(0, 0)),
                    ])),
                ),
            ])));
        } else {
            for &inc_idx in &asset.included_indices {
                container.push(Value::Map(Map::from(vec![
                    ("first".to_string(), scalar(&asset.address)),
                    (
                        "second".to_string(),
                        Value::Map(Map::from(vec![
                            ("preloadIndex".to_string(), scalar(preload_index)),
                            ("preloadSize".to_string(), scalar(preload_size)),
                            ("asset".to_string(), make_pptr(0, inc_idx)),
                        ])),
                    ),
                ])));
            }
        }
    }
    Document {
        class_id: 142,
        file_id: path_id,
        stripped: false,
        type_name: "AssetBundle".to_string(),
        body: Value::Map(Map::from(vec![
            ("m_Name".to_string(), scalar(&info.bundle_name)),
            ("m_PreloadTable".to_string(), Value::Seq(preload_table)),
            ("m_Container".to_string(), Value::Seq(container)),
            (
                "m_MainAsset".to_string(),
                Value::Map(Map::from(vec![
                    ("preloadIndex".to_string(), scalar(0)),
                    ("preloadSize".to_string(), scalar(0)),
                    ("asset".to_string(), make_pptr(0, 0)),
                ])),
            ),
            ("m_RuntimeCompatibility".to_string(), scalar(1)),
            ("m_AssetBundleName".to_string(), scalar(&info.bundle_name)),
            ("m_Dependencies".to_string(), Value::Seq(Vec::new())),
            (
                "m_IsStreamedSceneAssetBundle".to_string(),
                scalar(u8::from(info.is_scene_bundle)),
            ),
            ("m_ExplicitDataLayout".to_string(), scalar(1)),
            // SBP stores exact explicit addresses (preserving case) rather than legacy lowercase.
            ("m_PathFlags".to_string(), scalar(0)),
            ("m_SceneHashes".to_string(), Value::Seq(scene_hashes)),
        ])),
    }
}

pub fn write_serialized(s: &RuntimeState, request: &str) -> Result<String> {
    let req: WriteSerializedRequest = serde_json::from_str(request)?;
    validate_single_file_name(&req.file_name)?;
    let out_dir = PathBuf::from(&req.output_folder);
    fs::create_dir_all(&out_dir)
        .with_context(|| format!("creating serialized output folder {}", out_dir.display()))?;

    // Build combined reference lookup map: requested referenceMap + this file's serializeObjects.
    let mut ref_map: HashMap<(String, i64), (String, i64)> =
        HashMap::with_capacity(req.reference_map.len() + req.serialize_objects.len());
    for entry in &req.reference_map {
        ref_map.insert(
            (entry.guid.to_ascii_lowercase(), entry.local_id),
            (entry.internal_file_name.clone(), entry.serialization_index),
        );
    }
    let mut used_path_ids: HashSet<i64> = HashSet::with_capacity(req.serialize_objects.len() + 2);
    for obj in &req.serialize_objects {
        ref_map.insert(
            (obj.guid.to_ascii_lowercase(), obj.local_id),
            (req.internal_name.clone(), obj.serialization_index),
        );
        used_path_ids.insert(obj.serialization_index);
    }
    let ab_path_id = if req.bundle_info.is_some() {
        let preferred = if req.scene_path.as_deref().is_some_and(|p| !p.is_empty())
            && !used_path_ids.contains(&2)
        {
            2
        } else if !used_path_ids.contains(&1) {
            1
        } else {
            (1i64..).find(|id| !used_path_ids.contains(id)).unwrap_or(1)
        };
        used_path_ids.insert(preferred);
        preferred
    } else {
        1
    };

    let res_s_alias = format!("{}.resS", req.file_name);
    let res_s_internal = format!("{}/{}", req.file_name, res_s_alias);
    let resource_alias = format!("{}.resource", req.file_name);
    let resource_internal = format!("{}/{}", req.file_name, resource_alias);
    let mut res_s_buf: Vec<u8> = Vec::new();
    let mut resource_buf: Vec<u8> = Vec::new();

    // Load documents per unique asset GUID once in deterministic order so `.resS`/`.resource`
    // stream offsets and resulting bundle CRCs are reproducible across runs.
    let mut loaded_assets: HashMap<String, HashMap<i64, Document>> = HashMap::new();
    let unique_guids: BTreeSet<String> = req
        .serialize_objects
        .iter()
        .map(|o| o.guid.to_ascii_lowercase())
        .filter(|g| !g.is_empty())
        .collect();

    // Prepare texture compression jobs in parallel across CPU cores while preserving exact
    // deterministic GUID order when appending payloads into `res_s_buf`.
    let scripted_assets: HashMap<String, &str> = req
        .scripted_assets
        .iter()
        .map(|(k, v)| (k.to_ascii_lowercase(), v.as_str()))
        .collect();
    let mut texture_jobs: Vec<(String, PathBuf)> = Vec::new();
    let mut resolved_non_tex: Vec<(String, PathBuf, String)> = Vec::new();
    for guid in unique_guids {
        if let Some(meta) = req.scripts.get(&guid) {
            let mut by_id = HashMap::new();
            by_id.insert(11500000, build_monoscript_doc(11500000, meta));
            loaded_assets.insert(guid, by_id);
            continue;
        }
        if guid == BUILTIN_EXTRA_GUID || guid == BUILTIN_DEFAULT_GUID {
            let needed_ids: HashSet<i64> = req
                .serialize_objects
                .iter()
                .filter(|o| o.guid.eq_ignore_ascii_case(&guid))
                .map(|o| o.local_id)
                .collect();
            let by_id = load_builtin_docs(&s.unity_data, &guid, &needed_ids);
            if !by_id.is_empty() {
                loaded_assets.insert(guid, by_id);
            }
            continue;
        }
        if let Some(&yaml) = scripted_assets.get(&guid) {
            let by_id = parse_scripted_asset_docs(&guid, yaml, &res_s_internal, &mut res_s_buf)?;
            loaded_assets.insert(guid, by_id);
            continue;
        }
        let Some((_, file)) = resolve_asset_file(s, &guid, "", "") else {
            continue;
        };
        let ext = file
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.to_ascii_lowercase())
            .unwrap_or_default();
        if is_texture_ext(&ext) {
            texture_jobs.push((guid, file));
        } else {
            resolved_non_tex.push((guid, file, ext));
        }
    }

    if !texture_jobs.is_empty() {
        use rayon::prelude::*;
        let tex_importer = texture_importer_for_target(s, req.target_platform);
        let tex_results: Vec<Result<(String, Vec<Document>, Vec<u8>)>> = texture_jobs
            .into_par_iter()
            .map(|(guid, file)| {
                let (docs, payload) = synthesize_texture_and_sprites(
                    &s.imports,
                    &tex_importer,
                    req.target_platform,
                    &file,
                    &res_s_internal,
                )
                .with_context(|| format!("synthesizing texture {}", file.display()))?;
                Ok((guid, docs, payload))
            })
            .collect();
        for res in tex_results {
            let (guid, mut docs, payload) = res?;
            let offset = res_s_buf.len();
            res_s_buf.extend_from_slice(&payload);
            if let Some(tex_doc) = docs.first_mut() {
                patch_stream_offset(tex_doc, offset);
            }
            let mut by_id = HashMap::with_capacity(docs.len());
            for d in docs {
                by_id.insert(d.file_id, d);
            }
            loaded_assets.insert(guid, by_id);
        }
    }

    for (guid, file, ext) in resolved_non_tex {
        let docs: Vec<Document> = if is_serialized_asset_ext(&ext) {
            let mut loaded = load_yaml_or_binary_docs(s, &file)
                .with_context(|| format!("loading serialized asset {}", file.display()))?;
            for d in &mut loaded {
                normalize_yaml_doc_for_bundle(d, &res_s_internal, &mut res_s_buf);
            }
            loaded
        } else if is_audio_ext(&ext) {
            vec![
                synthesize_audio_doc(
                    s,
                    req.target_platform,
                    &file,
                    &resource_internal,
                    &mut resource_buf,
                )
                .with_context(|| format!("synthesizing audio {}", file.display()))?,
            ]
        } else if ext == "shader" {
            vec![
                synthesize_shader_doc(&file, false)
                    .with_context(|| format!("synthesizing shader {}", file.display()))?,
            ]
        } else if ext == "shadergraph" {
            vec![
                synthesize_shader_doc(&file, true)
                    .with_context(|| format!("synthesizing shadergraph {}", file.display()))?,
            ]
        } else if ext == "compute" {
            vec![
                synthesize_text_doc(&file, 72, "ComputeShader")
                    .with_context(|| format!("synthesizing compute shader {}", file.display()))?,
            ]
        } else if ext == "ttf" || ext == "otf" {
            vec![synthesize_font_doc(&file)?]
        } else if is_text_ext(&ext) {
            vec![
                synthesize_text_doc(&file, 49, "TextAsset")
                    .with_context(|| format!("synthesizing text asset {}", file.display()))?,
            ]
        } else if is_model_ext(&ext) {
            let parsed_guid =
                Guid::parse(&guid).with_context(|| format!("invalid model asset GUID '{guid}'"))?;
            crate::state::model_documents_for_bundle(parsed_guid, &res_s_internal, &mut res_s_buf)
                .with_context(|| format!("loading model documents for {}", file.display()))?
        } else {
            Vec::new()
        };
        let mut by_id = HashMap::with_capacity(docs.len());
        for d in docs {
            by_id.insert(d.file_id, d);
        }
        loaded_assets.insert(guid, by_id);
    }

    let mut remap = RemapContext {
        owner_guid: String::new(),
        local_internal_name: &req.internal_name,
        ref_map: &ref_map,
        external_index: HashMap::new(),
        externals: Vec::new(),
        synth_scripts: HashMap::new(),
        synth_script_docs: Vec::new(),
        next_synth_id: -1000,
        used_path_ids,
        scripts_meta: &req.scripts,
    };

    let split_scene_file = req
        .scene_path
        .as_deref()
        .filter(|p| !p.is_empty())
        .and_then(|_| strip_shared_assets_suffix(&req.file_name).map(str::to_string));

    let mut out_docs: Vec<Document> = Vec::with_capacity(req.serialize_objects.len() + 2);
    if let Some(ref bundle_info) = req.bundle_info {
        let default_scene = split_scene_file.as_deref().or_else(|| {
            req.scene_path
                .as_deref()
                .filter(|p| !p.is_empty())
                .map(|_| req.file_name.as_str())
        });
        out_docs.push(build_asset_bundle_doc(
            bundle_info,
            default_scene,
            ab_path_id,
        ));
    }

    // Optional scene documents (WriteSceneSerializedFile).
    // SBP scene bundles pair `CAB-<hash>.sharedAssets` (AssetBundle header + shared assets +
    // MonoScripts) with a separate `CAB-<hash>` file holding the scene's own documents.
    let mut split_scene_output: Option<(String, Vec<Document>, Vec<External>)> = None;
    if let Some(ref scene_path) = req.scene_path
        && !scene_path.is_empty()
    {
        let (scene_guid, scene_file) = resolve_asset_file(s, "", scene_path, "")
            .with_context(|| format!("resolving scene '{scene_path}'"))?;
        let scene_docs = load_yaml_or_binary_docs(s, &scene_file)
            .with_context(|| format!("loading scene {}", scene_file.display()))?;
        if let Some(ref scene_file_name) = split_scene_file {
            let shared_ext_path = if req.internal_name.starts_with("archive:/") {
                req.internal_name.clone()
            } else {
                format!("archive:/{}/{}", req.file_name, req.file_name)
            };
            let mut scene_remap = RemapContext {
                owner_guid: scene_guid,
                local_internal_name: scene_file_name,
                ref_map: &ref_map,
                external_index: HashMap::new(),
                externals: Vec::new(),
                synth_scripts: HashMap::new(),
                synth_script_docs: Vec::new(),
                next_synth_id: -1000,
                used_path_ids: HashSet::new(),
                scripts_meta: &req.scripts,
            };
            let mut scene_out_docs = Vec::with_capacity(scene_docs.len());
            for mut doc in scene_docs {
                if doc.class_id == 1001 || doc.class_id == 1660057539 {
                    continue;
                }
                normalize_yaml_doc_for_bundle(&mut doc, &res_s_internal, &mut res_s_buf);
                scene_remap.used_path_ids.insert(doc.file_id);
                scene_remap.remap_scene_value(&mut doc.body, &mut remap, &shared_ext_path);
                scene_out_docs.push(doc);
            }
            split_scene_output = Some((
                scene_file_name.clone(),
                scene_out_docs,
                scene_remap.externals,
            ));
        } else {
            remap.owner_guid = scene_guid;
            for mut doc in scene_docs {
                if doc.class_id == 1001 || doc.class_id == 1660057539 {
                    continue;
                }
                if doc.file_id == ab_path_id && req.bundle_info.is_some() {
                    continue;
                }
                normalize_yaml_doc_for_bundle(&mut doc, &res_s_internal, &mut res_s_buf);
                remap.used_path_ids.insert(doc.file_id);
                remap.remap_value(&mut doc.body);
                out_docs.push(doc);
            }
        }
    }

    let mut obj_meta_by_path_id: HashMap<i64, &SerializeObjectEntry> =
        HashMap::with_capacity(req.serialize_objects.len());
    for obj in &req.serialize_objects {
        let g = obj.guid.to_ascii_lowercase();
        obj_meta_by_path_id.insert(obj.serialization_index, obj);
        if let Some(meta) = lookup_script_meta(&req.scripts, &g, obj.local_id) {
            out_docs.push(build_monoscript_doc(obj.serialization_index, meta));
        } else if let Some(mut doc) = loaded_assets
            .get(&g)
            .and_then(|m| m.get(&obj.local_id))
            .cloned()
        {
            doc.file_id = obj.serialization_index;
            remap.owner_guid = g;
            remap.remap_value(&mut doc.body);
            out_docs.push(doc);
        } else {
            // Preserve placeholder object entry so serializationIndex / preload references remain valid.
            out_docs.push(Document {
                class_id: 1,
                file_id: obj.serialization_index,
                stripped: false,
                type_name: "Object".to_string(),
                body: Value::Map(Map::from(vec![("m_Name".to_string(), scalar(""))])),
            });
        }
    }

    // Append any auto-synthesized local MonoScripts referenced by MonoBehaviours in this file.
    out_docs.extend(remap.synth_script_docs);

    let unity_ver = if req.strip_unity_version {
        "0.0.0"
    } else {
        req.unity_version.as_str()
    };
    let written =
        write_serialized_file(unity_ver, req.target_platform, &out_docs, &remap.externals)?;

    let main_out_path = out_dir.join(&req.file_name);
    fs::write(&main_out_path, &written.bytes)
        .with_context(|| format!("writing serialized file {}", main_out_path.display()))?;

    let mut resource_files = vec![ResourceFileOutput {
        file_name: main_out_path.to_string_lossy().into_owned(),
        file_alias: req.file_name.clone(),
        serialized_file: true,
    }];
    let mut extra_externals: Vec<External> = Vec::new();
    let mut split_scene_first_obj: Option<(String, i64, u64, u64)> = None;
    if let Some((scene_file_name, scene_docs, scene_externals)) = split_scene_output {
        let scene_written = write_serialized_file(
            unity_ver,
            req.target_platform,
            &scene_docs,
            &scene_externals,
        )?;
        let scene_out_path = out_dir.join(&scene_file_name);
        fs::write(&scene_out_path, &scene_written.bytes).with_context(|| {
            format!("writing scene serialized file {}", scene_out_path.display())
        })?;
        let (path_id, offset, size) = scene_written.objects.first().copied().unwrap_or((1, 0, 0));
        split_scene_first_obj = Some((scene_file_name.clone(), path_id, offset, size));
        resource_files.push(ResourceFileOutput {
            file_name: scene_out_path.to_string_lossy().into_owned(),
            file_alias: scene_file_name,
            serialized_file: true,
        });
        extra_externals = scene_externals;
    }
    if !res_s_buf.is_empty() {
        let res_s_path = out_dir.join(&res_s_alias);
        fs::write(&res_s_path, &res_s_buf)
            .with_context(|| format!("writing stream file {}", res_s_path.display()))?;
        resource_files.push(ResourceFileOutput {
            file_name: res_s_path.to_string_lossy().into_owned(),
            file_alias: res_s_alias,
            serialized_file: false,
        });
    }
    if !resource_buf.is_empty() {
        let resource_path = out_dir.join(&resource_alias);
        fs::write(&resource_path, &resource_buf)
            .with_context(|| format!("writing audio resource file {}", resource_path.display()))?;
        resource_files.push(ResourceFileOutput {
            file_name: resource_path.to_string_lossy().into_owned(),
            file_alias: resource_alias,
            serialized_file: false,
        });
    }

    let mut serialized_objects = Vec::with_capacity(written.objects.len());
    let mut first_written: Option<(i64, u64, u64)> = None;
    for (path_id, offset, size) in written.objects {
        if first_written.is_none() {
            first_written = Some((path_id, offset, size));
        }
        if let Some(src) = obj_meta_by_path_id.get(&path_id) {
            serialized_objects.push(SerializedObjectOutput {
                guid: src.guid.clone(),
                local_id: src.local_id,
                file_type: src.file_type,
                file_path: src.file_path.clone(),
                file_name: req.file_name.clone(),
                offset,
                size,
            });
        }
    }
    ensure_sbp_serialized_file_coverage(
        &mut serialized_objects,
        &resource_files,
        &req.file_name,
        first_written,
        split_scene_first_obj,
    );

    let mut seen_externals: HashSet<(String, String)> = HashSet::new();
    let mut external_file_references = Vec::new();
    for ext in remap.externals.iter().chain(extra_externals.iter()) {
        let guid = ext.guid_hex();
        if seen_externals.insert((ext.path.clone(), guid.clone())) {
            external_file_references.push(ExternalFileRefOutput {
                file_path: ext.path.clone(),
                ref_type: 0,
                guid,
            });
        }
    }

    Ok(serde_json::to_string(&WriteSerializedResponse {
        resource_files,
        serialized_objects,
        external_file_references,
    })?)
}

// --------------------------------------------------------------------------- archive-bundle

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ArchiveResourceFile {
    file_name: String,
    file_alias: String,
    #[serde(default)]
    serialized_file: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ArchiveBundleRequest {
    output_path: String,
    unity_version: String,
    compression_type: u32,
    #[serde(default)]
    strip_unity_version: bool,
    files: Vec<ArchiveResourceFile>,
}

#[derive(Serialize)]
struct ArchiveBundleResponse {
    crc: u32,
}

pub fn archive_bundle(request: &str) -> Result<String> {
    let req: ArchiveBundleRequest = serde_json::from_str(request)?;
    let mut bundle_files = Vec::with_capacity(req.files.len());
    for f in &req.files {
        let data = fs::read(&f.file_name)
            .with_context(|| format!("reading resource file {}", f.file_name))?;
        let flags = if f.serialized_file {
            NODE_SERIALIZED
        } else {
            0
        };
        bundle_files.push(BundleFile {
            path: f.file_alias.clone(),
            flags,
            data,
        });
    }
    let bundle = Bundle {
        unity_version: req.unity_version,
        files: bundle_files,
    };
    let (bytes, crc) =
        bundle.write_with_compression(req.compression_type, req.strip_unity_version)?;
    let out_path = PathBuf::from(&req.output_path);
    if let Some(parent) = out_path.parent()
        && !parent.as_os_str().is_empty()
    {
        fs::create_dir_all(parent)
            .with_context(|| format!("creating bundle output folder {}", parent.display()))?;
    }
    fs::write(&out_path, &bytes)
        .with_context(|| format!("writing AssetBundle {}", out_path.display()))?;
    if bytes.is_empty() {
        bail!("failed to serialize UnityFS bundle {}", out_path.display());
    }
    Ok(serde_json::to_string(&ArchiveBundleResponse { crc })?)
}

fn ensure_sbp_serialized_file_coverage(
    serialized_objects: &mut Vec<SerializedObjectOutput>,
    resource_files: &[ResourceFileOutput],
    main_file_name: &str,
    first_written: Option<(i64, u64, u64)>,
    split_scene_first_obj: Option<(String, i64, u64, u64)>,
) {
    if let Some((path_id, offset, size)) = first_written
        && !serialized_objects
            .iter()
            .any(|o| o.file_name == main_file_name)
    {
        // Ensure at least one SerializedLocation exists for header-only or scene CAB files
        // (SBP WriteSerializedFiles.CalculateFileMetadata inspects serializedObjects.First).
        serialized_objects.push(SerializedObjectOutput {
            guid: "00000000000000000000000000000000".to_string(),
            local_id: path_id,
            file_type: 0,
            file_path: String::new(),
            file_name: main_file_name.to_string(),
            offset,
            size,
        });
    }
    if let Some((scene_file_name, path_id, offset, size)) = split_scene_first_obj
        && !serialized_objects
            .iter()
            .any(|o| o.file_name == scene_file_name)
    {
        serialized_objects.push(SerializedObjectOutput {
            guid: "00000000000000000000000000000000".to_string(),
            local_id: path_id,
            file_type: 0,
            file_path: String::new(),
            file_name: scene_file_name,
            offset,
            size,
        });
    }
    // SBP WriteSerializedFiles.CalculateFileMetadata requires at least one matching
    // ObjectSerializedInfo for every `serializedFile: true` ResourceFile whenever
    // `serializedObjects` is non-empty (e.g. a split-scene `.sharedAssets` file with zero
    // objects alongside a non-empty scene CAB file).
    if !serialized_objects.is_empty() {
        for rf in resource_files {
            if rf.serialized_file
                && !serialized_objects
                    .iter()
                    .any(|o| o.file_name == rf.file_alias)
            {
                serialized_objects.push(SerializedObjectOutput {
                    guid: "00000000000000000000000000000000".to_string(),
                    local_id: 1,
                    file_type: 0,
                    file_path: String::new(),
                    file_name: rf.file_alias.clone(),
                    offset: 0,
                    size: 0,
                });
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn write_test_tga(path: &Path, width: u32, height: u32, with_alpha: bool) {
        let mut out = Vec::with_capacity(18 + (width * height * 4) as usize);
        out.extend_from_slice(&[
            0, 0, 2, // uncompressed true-color
            0, 0, 0, 0, 0, // no color map
            0, 0, 0, 0, // origin (0, 0)
        ]);
        out.extend_from_slice(&(width as u16).to_le_bytes());
        out.extend_from_slice(&(height as u16).to_le_bytes());
        out.push(32); // 32 bpp BGRA
        out.push(0x28); // top-left origin (bit 5) + 8 alpha bits
        for y in 0..height {
            for x in 0..width {
                let top = y < height / 2;
                let left = x < width / 2;
                let [r, g, b, a] = match (top, left) {
                    (true, true) => [220, 40, 40, 255],
                    (true, false) => [40, 220, 40, if with_alpha { 180 } else { 255 }],
                    (false, true) => [40, 40, 220, if with_alpha { 100 } else { 255 }],
                    (false, false) => [220, 220, 40, 255],
                };
                out.extend_from_slice(&[b, g, r, a]);
            }
        }
        fs::write(path, out).unwrap();
    }

    fn write_texture_meta(
        path: &Path,
        guid: &str,
        compression: i32,
        platform_override: Option<(&str, i32, i32)>,
    ) {
        let mut platforms = format!(
            "  - serializedVersion: 4\n    buildTarget: DefaultTexturePlatform\n    maxTextureSize: 2048\n    resizeAlgorithm: 0\n    textureFormat: -1\n    textureCompression: {compression}\n    compressionQuality: 50\n    crunchedCompression: 0\n    allowsAlphaSplitting: 0\n    overridden: 0\n"
        );
        if let Some((target, max_size, fmt)) = platform_override {
            platforms.push_str(&format!(
                "  - serializedVersion: 4\n    buildTarget: {target}\n    maxTextureSize: {max_size}\n    resizeAlgorithm: 0\n    textureFormat: {fmt}\n    textureCompression: {compression}\n    compressionQuality: 50\n    crunchedCompression: 0\n    allowsAlphaSplitting: 0\n    overridden: 1\n"
            ));
        }
        let meta = format!(
            "fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 0\n  textureType: 8\n  textureShape: 1\n  npotScale: 0\n  isReadable: 0\n  sRGBTexture: 1\n  alphaSource: 1\n  alphaIsTransparency: 1\n  platformSettings:\n{platforms}"
        );
        fs::write(PathBuf::from(format!("{}.meta", path.display())), meta).unwrap();
    }

    fn round_trip_bundle_texture(
        tex_doc: Document,
        payload: Vec<u8>,
        res_s_alias: &str,
        target_platform: i32,
    ) -> Document {
        let written =
            write_serialized_file("6000.0.71f1", target_platform, &[tex_doc], &[]).unwrap();
        let bundle = Bundle {
            unity_version: "6000.0.71f1".to_string(),
            files: vec![
                BundleFile {
                    path: "CAB-test".to_string(),
                    flags: NODE_SERIALIZED,
                    data: written.bytes,
                },
                BundleFile {
                    path: res_s_alias.to_string(),
                    flags: 0,
                    data: payload,
                },
            ],
        };
        let (archive_bytes, _crc) = bundle.write_with_compression(3, false).unwrap();
        let reopened = Bundle::parse(&archive_bytes).unwrap();
        let ser = reopened.serialized_files().next().unwrap();
        let docs = reopened.documents(&ser.path).unwrap();
        docs.into_iter()
            .find(|d| d.class_id == 28)
            .expect("Texture2D document in reopened bundle")
    }

    fn decode_hex_rgba(doc: &Document) -> Vec<u8> {
        let hex = doc
            .body
            .get("image data")
            .and_then(Value::as_str)
            .expect("image data scalar");
        let mut out = Vec::with_capacity(hex.len() / 2);
        let bytes = hex.as_bytes();
        for pair in bytes.chunks_exact(2) {
            let s = std::str::from_utf8(pair).unwrap();
            out.push(u8::from_str_radix(s, 16).unwrap());
        }
        out
    }

    fn sample_rgba(pixels: &[u8], width: usize, x: usize, y: usize) -> [u8; 4] {
        let i = (y * width + x) * 4;
        [pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]]
    }

    fn test_importer(build_target: &str) -> unbound_assets::texture::TextureImporter {
        let mut imp = unbound_assets::texture::TextureImporter {
            build_target: build_target.to_string(),
            compress: false,
            gamma: true,
            normal_maps_xyz: matches!(build_target, "Android" | "iPhone"),
            mobile_compression_bypass: Some(unbound_assets::texture::MobileCompressionBypass::NONE),
            ..Default::default()
        };
        imp.project.encoders = unbound_compat::TextureCompressionRules::for_version(
            unbound_compat::UnityVersion::new(6000, 0, 71),
        );
        imp
    }

    #[test]
    fn sbp_texture_android_compresses_etc2_astc_and_round_trips_bundle() {
        let dir =
            std::env::temp_dir().join(format!("unbound_sbp_tex_android_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let cache = unbound_assets::AssetCache::new(dir.join("cache"));
        let imp = test_importer("Android");

        // 1. Alpha 64x64 sprite -> ETC2_RGBA8 (47), 4x smaller than RGBA32.
        let alpha_png = dir.join("alpha64.tga");
        write_test_tga(&alpha_png, 64, 64, true);
        write_texture_meta(&alpha_png, "11111111111111111111111111111111", 1, None);
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_ANDROID,
            &alpha_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("47")
        );
        assert_eq!(payload.len(), 64 * 64); // 1 byte/px vs 4 bytes/px RGBA32
        let reopened =
            round_trip_bundle_texture(tex_doc, payload, "CAB-test.resS", BUILD_TARGET_ANDROID);
        assert_eq!(
            reopened.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("4")
        );
        assert_eq!(
            reopened
                .body
                .get("m_SourceTextureFormat")
                .and_then(Value::as_str),
            Some("47")
        );
        let rgba = decode_hex_rgba(&reopened);
        assert_eq!(rgba.len(), 64 * 64 * 4);
        // Unity Texture2D rows are bottom-up: y=48 is image top (red left, green right w/ alpha ~180),
        // y=16 is image bottom (blue left w/ alpha ~100, yellow right).
        let top_left = sample_rgba(&rgba, 64, 16, 48);
        let top_right = sample_rgba(&rgba, 64, 48, 48);
        let bot_left = sample_rgba(&rgba, 64, 16, 16);
        let bot_right = sample_rgba(&rgba, 64, 48, 16);
        assert!(
            top_left[0] > 200 && top_left[1] < 60 && top_left[3] > 240,
            "top_left={top_left:?}"
        );
        assert!(
            top_right[1] > 200 && top_right[0] < 60 && (160..=200).contains(&top_right[3]),
            "top_right={top_right:?}"
        );
        assert!(
            bot_left[2] > 200 && bot_left[0] < 60 && (80..=120).contains(&bot_left[3]),
            "bot_left={bot_left:?}"
        );
        assert!(
            bot_right[0] > 200 && bot_right[1] > 200 && bot_right[2] < 60,
            "bot_right={bot_right:?}"
        );

        // 2. Opaque NPOT multiple-of-4 60x40 mipless sprite -> ETC2_RGB (45), 8x smaller than RGBA32.
        let npot_png = dir.join("opaque_npot.tga");
        write_test_tga(&npot_png, 60, 40, false);
        write_texture_meta(&npot_png, "22222222222222222222222222222222", 1, None);
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_ANDROID,
            &npot_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("45")
        );
        assert_eq!(payload.len(), (60 / 4) * (40 / 4) * 8);
        let reopened =
            round_trip_bundle_texture(tex_doc, payload, "CAB-test.resS", BUILD_TARGET_ANDROID);
        assert_eq!(
            reopened
                .body
                .get("m_SourceTextureFormat")
                .and_then(Value::as_str),
            Some("45")
        );
        assert_eq!(decode_hex_rgba(&reopened).len(), 60 * 40 * 4);

        // 3. Explicit Android ASTC_6x6 override with maxTextureSize=32 clamp.
        let astc_png = dir.join("astc64.tga");
        write_test_tga(&astc_png, 64, 64, true);
        write_texture_meta(
            &astc_png,
            "33333333333333333333333333333333",
            1,
            Some(("Android", 32, 50)),
        );
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_ANDROID,
            &astc_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_Width").and_then(Value::as_str),
            Some("32")
        );
        assert_eq!(
            tex_doc.body.get("m_Height").and_then(Value::as_str),
            Some("32")
        );
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("50")
        );
        assert_eq!(
            payload.len(),
            32usize.div_ceil(6) * 32usize.div_ceil(6) * 16
        );
        let reopened =
            round_trip_bundle_texture(tex_doc, payload, "CAB-test.resS", BUILD_TARGET_ANDROID);
        assert_eq!(
            reopened
                .body
                .get("m_SourceTextureFormat")
                .and_then(Value::as_str),
            Some("50")
        );
        assert_eq!(decode_hex_rgba(&reopened).len(), 32 * 32 * 4);

        // 4. Non-multiple-of-4 mipless compressed Android sprite -> ASTC_6x6 (50) fallback.
        let non_mult4_png = dir.join("android_non_mult4.tga");
        write_test_tga(&non_mult4_png, 35, 27, true);
        write_texture_meta(&non_mult4_png, "3a3a3a3a3a3a3a3a3a3a3a3a3a3a3a3a", 1, None);
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_ANDROID,
            &non_mult4_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("50")
        );
        assert_eq!(
            payload.len(),
            35usize.div_ceil(6) * 27usize.div_ceil(6) * 16
        );
        let reopened =
            round_trip_bundle_texture(tex_doc, payload, "CAB-test.resS", BUILD_TARGET_ANDROID);
        assert_eq!(
            reopened
                .body
                .get("m_SourceTextureFormat")
                .and_then(Value::as_str),
            Some("50")
        );
        assert_eq!(decode_hex_rgba(&reopened).len(), 35 * 27 * 4);

        // 5. Control: uncompressed texture stays uncompressed (RGBA32 when alpha).
        let uncomp_png = dir.join("uncomp.tga");
        write_test_tga(&uncomp_png, 32, 32, true);
        write_texture_meta(&uncomp_png, "44444444444444444444444444444444", 0, None);
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_ANDROID,
            &uncomp_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("4")
        );
        assert_eq!(payload.len(), 32 * 32 * 4);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sbp_texture_ios_compresses_astc_and_round_trips_bundle() {
        let dir = std::env::temp_dir().join(format!("unbound_sbp_tex_ios_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let cache = unbound_assets::AssetCache::new(dir.join("cache"));
        let imp = test_importer("iPhone");

        // 1. Default compressed 64x64 alpha sprite -> ASTC_6x6 (50), ~9x smaller than RGBA32.
        let alpha_png = dir.join("ios_alpha64.tga");
        write_test_tga(&alpha_png, 64, 64, true);
        write_texture_meta(&alpha_png, "55555555555555555555555555555555", 1, None);
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_IOS,
            &alpha_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("50")
        );
        assert_eq!(
            payload.len(),
            64usize.div_ceil(6) * 64usize.div_ceil(6) * 16
        );
        let reopened =
            round_trip_bundle_texture(tex_doc, payload, "CAB-test.resS", BUILD_TARGET_IOS);
        assert_eq!(
            reopened.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("4")
        );
        assert_eq!(
            reopened
                .body
                .get("m_SourceTextureFormat")
                .and_then(Value::as_str),
            Some("50")
        );
        let rgba = decode_hex_rgba(&reopened);
        assert_eq!(rgba.len(), 64 * 64 * 4);
        let top_left = sample_rgba(&rgba, 64, 16, 48);
        let top_right = sample_rgba(&rgba, 64, 48, 48);
        let bot_left = sample_rgba(&rgba, 64, 16, 16);
        let bot_right = sample_rgba(&rgba, 64, 48, 16);
        assert!(
            top_left[0] > 190 && top_left[1] < 70 && top_left[3] > 235,
            "top_left={top_left:?}"
        );
        assert!(
            top_right[1] > 190 && top_right[0] < 70 && (155..=205).contains(&top_right[3]),
            "top_right={top_right:?}"
        );
        assert!(
            bot_left[2] > 190 && bot_left[0] < 70 && (75..=125).contains(&bot_left[3]),
            "bot_left={bot_left:?}"
        );
        assert!(
            bot_right[0] > 190 && bot_right[1] > 190 && bot_right[2] < 70,
            "bot_right={bot_right:?}"
        );

        // 2. Explicit iOS ASTC_5x5 on non-multiple-of-4 35x27 sprite.
        let odd_png = dir.join("ios_odd.tga");
        write_test_tga(&odd_png, 35, 27, true);
        write_texture_meta(
            &odd_png,
            "66666666666666666666666666666666",
            1,
            Some(("iPhone", 2048, 49)),
        );
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_IOS,
            &odd_png,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("49")
        );
        assert_eq!(
            payload.len(),
            35usize.div_ceil(5) * 27usize.div_ceil(5) * 16
        );
        let reopened =
            round_trip_bundle_texture(tex_doc, payload, "CAB-test.resS", BUILD_TARGET_IOS);
        assert_eq!(
            reopened
                .body
                .get("m_SourceTextureFormat")
                .and_then(Value::as_str),
            Some("49")
        );
        assert_eq!(decode_hex_rgba(&reopened).len(), 35 * 27 * 4);

        // 3. Control: uncompressed opaque texture emits RGB24 (3), 25% smaller than RGBA32.
        let uncomp_opaque = dir.join("ios_uncomp_opaque.tga");
        write_test_tga(&uncomp_opaque, 32, 32, false);
        write_texture_meta(&uncomp_opaque, "77777777777777777777777777777777", 0, None);
        let (docs, payload) = synthesize_texture_and_sprites(
            &cache,
            &imp,
            BUILD_TARGET_IOS,
            &uncomp_opaque,
            "CAB-test/CAB-test.resS",
        )
        .unwrap();
        let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
        assert_eq!(
            tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
            Some("3")
        );
        assert_eq!(payload.len(), 32 * 32 * 3);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sbp_texture_mobile_keeps_cursor_and_single_channel_alpha_uncompressed() {
        let dir =
            std::env::temp_dir().join(format!("unbound_sbp_tex_controls_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let cache = unbound_assets::AssetCache::new(dir.join("cache"));

        // 1. Opaque Cursor (textureType: 7) must remain RGBA32 (4) on both Android and iOS
        //    even with default textureCompression: 1 and no alpha pixels.
        let cursor_path = dir.join("cursor32.tga");
        write_test_tga(&cursor_path, 32, 32, false);
        let cursor_meta = "fileFormatVersion: 2\nguid: 88888888888888888888888888888888\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 0\n  textureType: 7\n  textureShape: 1\n  npotScale: 0\n  isReadable: 1\n  sRGBTexture: 1\n  alphaSource: 1\n  alphaIsTransparency: 1\n  platformSettings:\n  - serializedVersion: 4\n    buildTarget: DefaultTexturePlatform\n    maxTextureSize: 2048\n    resizeAlgorithm: 0\n    textureFormat: -1\n    textureCompression: 1\n    compressionQuality: 50\n    crunchedCompression: 0\n    allowsAlphaSplitting: 0\n    overridden: 0\n";
        fs::write(
            PathBuf::from(format!("{}.meta", cursor_path.display())),
            cursor_meta,
        )
        .unwrap();

        for (target_name, target_id) in [
            ("Android", BUILD_TARGET_ANDROID),
            ("iPhone", BUILD_TARGET_IOS),
        ] {
            let imp = test_importer(target_name);
            let (docs, payload) = synthesize_texture_and_sprites(
                &cache,
                &imp,
                target_id,
                &cursor_path,
                "CAB-test/CAB-test.resS",
            )
            .unwrap();
            let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
            assert_eq!(
                tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
                Some("4"),
                "Cursor must stay RGBA32 on {target_name}"
            );
            assert_eq!(payload.len(), 32 * 32 * 4);
        }

        // 2. SingleChannel Alpha8 (textureType: 10, singleChannelComponent: 0) with alpha
        //    must not be forced into ETC2/ASTC on Android or iOS.
        let alpha8_path = dir.join("alpha8_32.tga");
        write_test_tga(&alpha8_path, 32, 32, true);
        let alpha8_meta = "fileFormatVersion: 2\nguid: 99999999999999999999999999999999\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 0\n  textureType: 10\n  singleChannelComponent: 0\n  textureShape: 1\n  npotScale: 0\n  isReadable: 0\n  sRGBTexture: 0\n  alphaSource: 1\n  alphaIsTransparency: 1\n  platformSettings:\n  - serializedVersion: 4\n    buildTarget: DefaultTexturePlatform\n    maxTextureSize: 2048\n    resizeAlgorithm: 0\n    textureFormat: -1\n    textureCompression: 1\n    compressionQuality: 50\n    crunchedCompression: 0\n    allowsAlphaSplitting: 0\n    overridden: 0\n";
        fs::write(
            PathBuf::from(format!("{}.meta", alpha8_path.display())),
            alpha8_meta,
        )
        .unwrap();

        for (target_name, target_id) in [
            ("Android", BUILD_TARGET_ANDROID),
            ("iPhone", BUILD_TARGET_IOS),
        ] {
            let imp = test_importer(target_name);
            let (docs, payload) = synthesize_texture_and_sprites(
                &cache,
                &imp,
                target_id,
                &alpha8_path,
                "CAB-test/CAB-test.resS",
            )
            .unwrap();
            let tex_doc = docs.into_iter().find(|d| d.class_id == 28).unwrap();
            assert_eq!(
                tex_doc.body.get("m_TextureFormat").and_then(Value::as_str),
                Some("4"),
                "SingleChannel Alpha8 must stay uncompressed RGBA32 on {target_name}"
            );
            assert_eq!(payload.len(), 32 * 32 * 4);
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn synthesize_shader_doc_preserves_declared_name_through_bundle_roundtrip() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_sbp_shader_test_{}_{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&dir).unwrap();

        // 1. Standard ShaderLab file whose filename stem differs from its declared Shader name.
        let tmp_shader = dir.join("TMP_SDF-Mobile.shader");
        fs::write(
            &tmp_shader,
            "// comment before declaration\nShader \"TextMeshPro/Mobile/Distance Field\" {\n    Properties {}\n    SubShader { Pass {} }\n}\n",
        )
        .unwrap();
        let shader_doc = synthesize_shader_doc(&tmp_shader, false).unwrap();
        assert_eq!(shader_doc.class_id, 48);
        assert_eq!(shader_doc.file_id, 4_800_000);
        assert_eq!(
            shader_doc.body.get("m_Name").and_then(Value::as_str),
            Some("TextMeshPro/Mobile/Distance Field")
        );
        assert_eq!(
            shader_doc
                .body
                .get("m_ParsedForm")
                .and_then(|v| v.get("m_Name"))
                .and_then(Value::as_str),
            Some("TextMeshPro/Mobile/Distance Field")
        );

        // 2. ShaderGraph file with default path and custom m_Path.
        let sg_default = dir.join("SampleSurface.shadergraph");
        fs::write(
            &sg_default,
            "{\"m_Type\":\"UnityEditor.ShaderGraph.GraphData\"}",
        )
        .unwrap();
        let sg_doc = synthesize_shader_doc(&sg_default, true).unwrap();
        assert_eq!(sg_doc.class_id, 48);
        assert_eq!(sg_doc.file_id, SHADERGRAPH_MAIN_FILE_ID);
        assert_eq!(
            sg_doc
                .body
                .get("m_ParsedForm")
                .and_then(|v| v.get("m_Name"))
                .and_then(Value::as_str),
            Some("Shader Graphs/SampleSurface")
        );

        let sg_custom = dir.join("SampleAccent.shadergraph");
        fs::write(&sg_custom, "{\"m_Path\":\"Custom/Materials\"}").unwrap();
        let sg_custom_doc = synthesize_shader_doc(&sg_custom, true).unwrap();
        assert_eq!(
            sg_custom_doc
                .body
                .get("m_ParsedForm")
                .and_then(|v| v.get("m_Name"))
                .and_then(Value::as_str),
            Some("Custom/Materials/SampleAccent")
        );

        // 3. Binary UnityFS bundle round-trip must preserve the declared Shader name after slim_shader.
        let written = write_serialized_file(
            "6000.0.71f1",
            BUILD_TARGET_ANDROID,
            &[shader_doc, sg_doc, sg_custom_doc],
            &[],
        )
        .unwrap();
        let bundle = Bundle {
            unity_version: "6000.0.71f1".to_string(),
            files: vec![BundleFile {
                path: "CAB-shaders".to_string(),
                flags: NODE_SERIALIZED,
                data: written.bytes,
            }],
        };
        let (packed, crc) = bundle.write_with_compression(2, false).unwrap();
        let archive = unbound_assets::bundle::Archive::open_slice(&packed, crc).unwrap();
        let decoded = archive.documents("CAB-shaders").unwrap();
        let names: Vec<Option<&str>> = decoded
            .iter()
            .map(|d| d.body.get("m_Name").and_then(Value::as_str))
            .collect();
        assert_eq!(
            names,
            vec![
                Some("TextMeshPro/Mobile/Distance Field"),
                Some("Shader Graphs/SampleSurface"),
                Some("Custom/Materials/SampleAccent"),
            ]
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn build_asset_bundle_doc_populates_scene_hashes_for_streamed_scenes() {
        let info = BundleInfoInput {
            bundle_name: "sample_scenes.bundle".to_string(),
            is_scene_bundle: true,
            assets: vec![
                BundleAssetEntry {
                    address: "Assets/Scenes/StageA.unity".to_string(),
                    internal_name: "archive:/CAB-aaa/CAB-aaa.sharedAssets".to_string(),
                    included_indices: Vec::new(),
                    preload_indices: Vec::new(),
                },
                BundleAssetEntry {
                    address: "Assets/Scenes/StageB.unity".to_string(),
                    internal_name: String::new(),
                    included_indices: Vec::new(),
                    preload_indices: Vec::new(),
                },
            ],
        };
        let doc = build_asset_bundle_doc(&info, Some("CAB-fallback.sharedAssets"), 2);
        assert_eq!(doc.class_id, 142);
        assert_eq!(doc.file_id, 2);
        let hashes = doc
            .body
            .get("m_SceneHashes")
            .and_then(Value::as_seq)
            .expect("m_SceneHashes seq");
        assert_eq!(hashes.len(), 2);
        assert_eq!(
            hashes[0].get("first").and_then(Value::as_str),
            Some("Assets/Scenes/StageA.unity")
        );
        assert_eq!(
            hashes[0].get("second").and_then(Value::as_str),
            Some("CAB-aaa")
        );
        assert_eq!(
            hashes[1].get("first").and_then(Value::as_str),
            Some("Assets/Scenes/StageB.unity")
        );
        assert_eq!(
            hashes[1].get("second").and_then(Value::as_str),
            Some("CAB-fallback")
        );
    }

    #[test]
    fn normalize_yaml_texture_and_bundle_mesh_round_trip_in_unityfs() {
        let mut res_s_buf = Vec::new();
        let res_s_internal = "CAB-mixed/CAB-mixed.resS";

        // 1. Embedded YAML Alpha8 Texture2D (image data holds decimal length, _typelessdata holds hex).
        let alpha_pixels = "00112233445566778899aabbccddeeff";
        let mut tex_doc = Document {
            class_id: 28,
            file_id: 10,
            stripped: false,
            type_name: "Texture2D".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), scalar("FontAtlas")),
                ("m_Width".to_string(), scalar(4)),
                ("m_Height".to_string(), scalar(4)),
                ("m_CompleteImageSize".to_string(), scalar(16)),
                ("m_TextureFormat".to_string(), scalar(1)), // Alpha8
                ("m_MipCount".to_string(), scalar(1)),
                ("image data".to_string(), scalar(16)),
                ("_typelessdata".to_string(), scalar(alpha_pixels)),
                (
                    "m_StreamData".to_string(),
                    Value::Map(Map::from(vec![
                        ("offset".to_string(), scalar(0)),
                        ("size".to_string(), scalar(0)),
                        ("path".to_string(), scalar("")),
                    ])),
                ),
            ])),
        };
        normalize_yaml_doc_for_bundle(&mut tex_doc, res_s_internal, &mut res_s_buf);
        assert!(tex_doc.body.get("_typelessdata").is_none());
        assert_eq!(
            tex_doc.body.get("image data").and_then(Value::as_str),
            Some(alpha_pixels)
        );

        // 2. Embedded YAML Mesh with inline _typelessdata moved into .resS stream.
        let mut vert_bytes = Vec::new();
        for p in [[0.0f32, 0.0, 0.0], [1.0, 0.0, 0.0], [0.0, 1.0, 0.0]] {
            for f in p {
                vert_bytes.extend_from_slice(&f.to_le_bytes());
            }
        }
        let vert_hex = hex_lower(&vert_bytes);
        let mut mesh_doc = Document {
            class_id: 43,
            file_id: 11,
            stripped: false,
            type_name: "Mesh".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), scalar("InlineTri")),
                ("m_IndexFormat".to_string(), scalar(0)),
                ("m_IndexBuffer".to_string(), scalar("000001000200")),
                (
                    "m_VertexData".to_string(),
                    Value::Map(Map::from(vec![
                        ("m_VertexCount".to_string(), scalar(3)),
                        ("m_DataSize".to_string(), scalar(vert_bytes.len())),
                        ("_typelessdata".to_string(), scalar(&vert_hex)),
                    ])),
                ),
            ])),
        };
        normalize_yaml_doc_for_bundle(&mut mesh_doc, res_s_internal, &mut res_s_buf);
        assert_eq!(res_s_buf, vert_bytes);

        let written = write_serialized_file(
            "6000.0.71f1",
            BUILD_TARGET_ANDROID,
            &[tex_doc, mesh_doc],
            &[],
        )
        .unwrap();
        let bundle = Bundle {
            unity_version: "6000.0.71f1".to_string(),
            files: vec![
                BundleFile {
                    path: "CAB-mixed".to_string(),
                    flags: NODE_SERIALIZED,
                    data: written.bytes,
                },
                BundleFile {
                    path: "CAB-mixed.resS".to_string(),
                    flags: 0,
                    data: res_s_buf,
                },
            ],
        };
        let (packed, crc) = bundle.write_with_compression(2, false).unwrap();
        let archive = unbound_assets::bundle::Archive::open_slice(&packed, crc).unwrap();
        let decoded = archive.documents("CAB-mixed").unwrap();
        assert_eq!(decoded.len(), 2);
        assert_eq!(
            decoded[0].body.get("image data").and_then(Value::as_str),
            Some(alpha_pixels)
        );
        assert_eq!(
            decoded[1].body.get("m_IndexBuffer").and_then(Value::as_str),
            Some("000001000200")
        );
        assert_eq!(
            decoded[1]
                .body
                .get("m_VertexData")
                .and_then(|v| v.get("_typelessdata"))
                .and_then(Value::as_str),
            Some(vert_hex.as_str())
        );
    }

    #[test]
    fn write_serialized_file_serializes_scripted_mesh_asset_into_bundle_stream() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_content_build_scripted_mesh_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let settings = dir.join("ProjectSettings");
        let out_dir = dir.join("out");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&settings).unwrap();
        fs::create_dir_all(&out_dir).unwrap();
        fs::write(
            settings.join("ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();

        let mesh_guid = "1e01d80fdc2155d4692276500db33fc9";
        let mesh_fid: i64 = -8670151273213183110;
        let scripted_file = assets.join("surface.custommesh");
        fs::write(&scripted_file, b"").unwrap();
        fs::write(
            assets.join("surface.custommesh.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {mesh_guid}\nScriptedImporter:\n  script: {{fileID: 11500000, guid: 5b8903faabaa4d64bbf306b8787d2d67, type: 3}}\n"
            ),
        )
        .unwrap();

        // Overridden built-in extension (e.g. `.json` with `ScriptedImporter`) is also scripted.
        let json_guid = "3e01d80fdc2155d4692276500db33fc9";
        fs::write(assets.join("table.json"), b"{}").unwrap();
        fs::write(
            assets.join("table.json.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {json_guid}\nScriptedImporter:\n  script: {{fileID: 11500000, guid: 5b8903faabaa4d64bbf306b8787d2d67, type: 3}}\n"
            ),
        )
        .unwrap();

        // Control: non-scripted unknown file stays isScripted=false.
        let plain_guid = "2e01d80fdc2155d4692276500db33fc9";
        fs::write(assets.join("opaque.unknownbin"), b"raw").unwrap();
        fs::write(
            assets.join("opaque.unknownbin.meta"),
            format!("fileFormatVersion: 2\nguid: {plain_guid}\nDefaultImporter:\n"),
        )
        .unwrap();

        let db = unbound_project::AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".to_string(),
        }]);
        assert!(is_scripted_asset_in_db(&db, mesh_guid));
        assert!(is_scripted_asset_in_db(&db, json_guid));
        assert!(!is_scripted_asset_in_db(&db, plain_guid));

        let mut vert_bytes = Vec::new();
        for p in [[0.0f32, 0.0, 0.0], [10.0, 0.0, 0.0], [0.0, 0.0, 10.0]] {
            for f in p {
                vert_bytes.extend_from_slice(&f.to_le_bytes());
            }
        }
        let vert_hex = hex_lower(&vert_bytes);
        let scripted_yaml = format!(
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!43 &{mesh_fid}\nMesh:\n  m_ObjectHideFlags: 0\n  m_Name: proceduralSurface\n  m_IndexFormat: 0\n  m_IndexBuffer: 000001000200\n  m_VertexData:\n    serializedVersion: 3\n    m_VertexCount: 3\n    m_DataSize: {}\n    _typelessdata: {vert_hex}\n  m_StreamData:\n    offset: 0\n    size: 0\n    path: \n",
            vert_bytes.len()
        );

        let mut res_s_buf = Vec::new();
        let by_id = parse_scripted_asset_docs(
            mesh_guid,
            &scripted_yaml,
            "CAB-scriptedmesh/CAB-scriptedmesh.resS",
            &mut res_s_buf,
        )
        .unwrap();
        assert_eq!(res_s_buf, vert_bytes);
        let mut mesh_doc = by_id.get(&mesh_fid).cloned().expect("scripted Mesh doc");
        mesh_doc.file_id = 100;

        let written =
            write_serialized_file("6000.0.71f1", BUILD_TARGET_IOS, &[mesh_doc], &[]).unwrap();
        let bundle = Bundle {
            unity_version: "6000.0.71f1".to_string(),
            files: vec![
                BundleFile {
                    path: "CAB-scriptedmesh".to_string(),
                    flags: NODE_SERIALIZED,
                    data: written.bytes,
                },
                BundleFile {
                    path: "CAB-scriptedmesh.resS".to_string(),
                    flags: 0,
                    data: res_s_buf,
                },
            ],
        };
        let (packed, crc) = bundle.write_with_compression(2, false).unwrap();
        let archive = unbound_assets::bundle::Archive::open_slice(&packed, crc).unwrap();
        let decoded = archive.documents("CAB-scriptedmesh").unwrap();
        assert_eq!(decoded.len(), 1);
        assert_eq!(decoded[0].class_id, 43);
        assert_eq!(decoded[0].file_id, 100);
        assert_eq!(
            decoded[0].body.get("m_Name").and_then(Value::as_str),
            Some("proceduralSurface")
        );
        assert_eq!(
            decoded[0]
                .body
                .get("m_VertexData")
                .and_then(|v| v.get("_typelessdata"))
                .and_then(Value::as_str),
            Some(vert_hex.as_str())
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn load_builtin_docs_reads_shaders_materials_textures_and_sprites_from_unity_builtin_extra() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_content_build_builtin_docs_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let resources_dir = dir.join("Resources");
        fs::create_dir_all(&resources_dir).unwrap();

        let std_doc = build_shader_doc(46, "Standard");
        let sprites_shader_doc = build_shader_doc(10753, "Sprites/Default");
        let unrequested_shader = build_shader_doc(103, "Skybox/Cubemap");
        let sprites_mat_doc = Document {
            class_id: 21,
            file_id: 10754,
            stripped: false,
            type_name: "Material".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), scalar("Sprites-Default")),
                ("m_Shader".to_string(), make_pptr(0, 10753)),
                ("m_CustomRenderQueue".to_string(), scalar(-1)),
            ])),
        };
        let tex_doc = Document {
            class_id: 28,
            file_id: 10904,
            stripped: false,
            type_name: "Texture2D".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), scalar("UISprite")),
                ("m_Width".to_string(), scalar(2)),
                ("m_Height".to_string(), scalar(2)),
                ("m_TextureFormat".to_string(), scalar(4)),
                (
                    "image data".to_string(),
                    scalar("ffffffff000000ff00ff00ffff0000ff"),
                ),
            ])),
        };
        let sprite_doc = Document {
            class_id: 213,
            file_id: 10905,
            stripped: false,
            type_name: "Sprite".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), scalar("UISprite")),
                (
                    "m_RD".to_string(),
                    Value::Map(Map::from(vec![
                        ("texture".to_string(), make_pptr(0, 10904)),
                        (
                            "m_VertexData".to_string(),
                            Value::Map(Map::from(vec![(
                                "m_DataSize".to_string(),
                                scalar("01020304"),
                            )])),
                        ),
                    ])),
                ),
            ])),
        };
        let written = write_serialized_file(
            "6000.0.71f1",
            BUILD_TARGET_ANDROID,
            &[
                std_doc,
                sprites_shader_doc,
                unrequested_shader,
                sprites_mat_doc,
                tex_doc,
                sprite_doc,
            ],
            &[],
        )
        .unwrap();
        fs::write(resources_dir.join("unity_builtin_extra"), &written.bytes).unwrap();

        // Inspect discovers internal built-in dependencies (`Sprites-Default` -> `Sprites/Default`,
        // `UISprite` -> Texture2D `10904`) so SBP packs both into the built-in bundle.
        let inspected = inspect_builtin_resource(&dir, BUILTIN_EXTRA_GUID);
        assert!(inspected.references.iter().any(|r| {
            r.source_local_id == 10754
                && r.target_guid == BUILTIN_EXTRA_GUID
                && r.target_local_id == 10753
        }));
        assert!(inspected.references.iter().any(|r| {
            r.source_local_id == 10905
                && r.target_guid == BUILTIN_EXTRA_GUID
                && r.target_local_id == 10904
        }));

        let needed: HashSet<i64> = [46, 10753, 10754, 10904, 10905, 99999]
            .into_iter()
            .collect();
        let loaded = load_builtin_docs(&dir, BUILTIN_EXTRA_GUID, &needed);
        assert_eq!(loaded.len(), 5);
        assert_eq!(loaded[&46].class_id, 48);
        assert_eq!(loaded[&10753].class_id, 48);
        assert_eq!(loaded[&10754].class_id, 21);
        assert_eq!(loaded[&10904].class_id, 28);
        assert_eq!(loaded[&10905].class_id, 213);
        assert!(!loaded.contains_key(&103));

        // Remap internal built-in references and round-trip through a UnityFS bundle.
        let mut ref_map: HashMap<(String, i64), (String, i64)> = HashMap::new();
        ref_map.insert(
            (BUILTIN_EXTRA_GUID.to_string(), 10753),
            ("CAB-builtin".into(), 10),
        );
        ref_map.insert(
            (BUILTIN_EXTRA_GUID.to_string(), 10754),
            ("CAB-builtin".into(), 11),
        );
        ref_map.insert(
            (BUILTIN_EXTRA_GUID.to_string(), 10904),
            ("CAB-builtin".into(), 12),
        );
        ref_map.insert(
            (BUILTIN_EXTRA_GUID.to_string(), 10905),
            ("CAB-builtin".into(), 13),
        );
        let empty_scripts = HashMap::new();
        let mut remap = RemapContext {
            owner_guid: BUILTIN_EXTRA_GUID.to_string(),
            local_internal_name: "CAB-builtin",
            ref_map: &ref_map,
            external_index: HashMap::new(),
            externals: Vec::new(),
            synth_scripts: HashMap::new(),
            synth_script_docs: Vec::new(),
            next_synth_id: -1000,
            used_path_ids: HashSet::new(),
            scripts_meta: &empty_scripts,
        };
        let mut docs_out = Vec::new();
        for (orig_id, ser_idx) in [(10753, 10), (10754, 11), (10904, 12), (10905, 13)] {
            let mut d = loaded[&orig_id].clone();
            d.file_id = ser_idx;
            remap.remap_value(&mut d.body);
            docs_out.push(d);
        }
        let bundled_sf = write_serialized_file(
            "6000.0.71f1",
            BUILD_TARGET_ANDROID,
            &docs_out,
            &remap.externals,
        )
        .unwrap();
        let bundle = Bundle {
            unity_version: "6000.0.71f1".to_string(),
            files: vec![BundleFile {
                path: "CAB-builtin".to_string(),
                flags: NODE_SERIALIZED,
                data: bundled_sf.bytes,
            }],
        };
        let (packed, crc) = bundle.write_with_compression(2, false).unwrap();
        let archive = unbound_assets::bundle::Archive::open_slice(&packed, crc).unwrap();
        let decoded = archive.documents("CAB-builtin").unwrap();
        let by_id: HashMap<i64, &Document> = decoded.iter().map(|d| (d.file_id, d)).collect();
        assert_eq!(by_id[&10].class_id, 48);
        assert_eq!(
            by_id[&10].body.get("m_Name").and_then(Value::as_str),
            Some("Sprites/Default")
        );
        assert_eq!(by_id[&11].class_id, 21);
        assert_eq!(
            by_id[&11].body.get("m_Name").and_then(Value::as_str),
            Some("Sprites-Default")
        );
        assert_eq!(
            by_id[&11]
                .body
                .get("m_Shader")
                .and_then(|v| v.get("fileID"))
                .and_then(Value::as_str),
            Some("10")
        );
        assert_eq!(by_id[&12].class_id, 28);
        assert_eq!(
            by_id[&12].body.get("image data").and_then(Value::as_str),
            Some("ffffffff000000ff00ff00ffff0000ff")
        );
        assert_eq!(by_id[&13].class_id, 213);
        assert_eq!(
            by_id[&13]
                .body
                .get("m_RD")
                .and_then(|v| v.get("texture"))
                .and_then(|v| v.get("fileID"))
                .and_then(Value::as_str),
            Some("12")
        );
        assert_eq!(
            by_id[&13]
                .body
                .get("m_RD")
                .and_then(|v| v.get("m_VertexData"))
                .and_then(|v| v.get("_typelessdata"))
                .and_then(Value::as_str),
            Some("01020304")
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn clamp_bundle_sprite_rect_keeps_edge_overshoot_and_nan_within_bounds() {
        let check = |x: f32, y: f32, w: f32, h: f32, tw: f32, th: f32| {
            let rect = unbound_assets::sprite::Rect {
                x,
                y,
                width: w,
                height: h,
            };
            let (rx, ry, rw, rh) = clamp_bundle_sprite_rect(&rect, tw, th);
            assert!(rx.is_finite() && ry.is_finite() && rw.is_finite() && rh.is_finite());
            assert!(rx >= 0.0 && ry >= 0.0 && rw >= 0.0 && rh >= 0.0);
            assert!(rx + rw <= tw, "rx={rx} rw={rw} tw={tw}");
            assert!(ry + rh <= th, "ry={ry} rh={rh} th={th}");
            (rx, ry, rw, rh)
        };
        // 1-ULP overshoot above 512
        let (rx, ry, rw, rh) = check(0.0, 0.0, 512.00003, 512.00003, 512.0, 512.0);
        assert_eq!((rx, ry, rw, rh), (0.0, 0.0, 512.0, 512.0));
        // Edge slice (511.5 + 0.5) must not be pushed past 512.0 when applying min size
        check(511.5, 511.5, 0.5, 0.5, 512.0, 512.0);
        // Right/top edge (rx == tex_w)
        check(512.0, 512.0, 0.0, 0.0, 512.0, 512.0);
        // Non-finite inputs sanitize to finite in-bounds rects
        check(
            f32::NAN,
            f32::INFINITY,
            f32::NEG_INFINITY,
            f32::NAN,
            512.0,
            256.0,
        );
    }

    #[test]
    fn ensure_sbp_serialized_file_coverage_covers_empty_shared_assets_in_split_scene() {
        let resource_files = vec![
            ResourceFileOutput {
                file_name: "/tmp/CAB-scene.sharedAssets".to_string(),
                file_alias: "CAB-scene.sharedAssets".to_string(),
                serialized_file: true,
            },
            ResourceFileOutput {
                file_name: "/tmp/CAB-scene".to_string(),
                file_alias: "CAB-scene".to_string(),
                serialized_file: true,
            },
            ResourceFileOutput {
                file_name: "/tmp/CAB-scene.resS".to_string(),
                file_alias: "CAB-scene.resS".to_string(),
                serialized_file: false,
            },
        ];
        // Split-scene bundle where `.sharedAssets` has zero written objects (`first_written = None`)
        // while the scene file has objects: both serialized ResourceFiles must be represented.
        let mut objs = Vec::new();
        ensure_sbp_serialized_file_coverage(
            &mut objs,
            &resource_files,
            "CAB-scene.sharedAssets",
            None,
            Some(("CAB-scene".to_string(), 100, 128, 64)),
        );
        assert!(objs.iter().any(|o| o.file_name == "CAB-scene"));
        assert!(
            objs.iter()
                .any(|o| o.file_name == "CAB-scene.sharedAssets" && o.offset == 0)
        );
        assert!(!objs.iter().any(|o| o.file_name == "CAB-scene.resS"));

        // Control: when both main and split-scene have no objects, serialized_objects stays empty.
        let mut empty_objs = Vec::new();
        ensure_sbp_serialized_file_coverage(
            &mut empty_objs,
            &resource_files,
            "CAB-scene.sharedAssets",
            None,
            None,
        );
        assert!(empty_objs.is_empty());
    }
}
