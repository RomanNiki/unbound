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

use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use unbound_assets::bundle::{Bundle, BundleFile, NODE_SERIALIZED};
use unbound_assets::serialized::{External, write_serialized_file};
use unbound_yaml::{Document, Guid, Map, Value};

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
    let Some((guid, file)) = resolve_asset_file(s, &req.guid, &req.scene_path, &req.file_path)
    else {
        return Ok(serde_json::to_string(&InspectAssetResponse {
            guid: req.guid.to_ascii_lowercase(),
            file_type: 0,
            objects: Vec::new(),
            references: Vec::new(),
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

fn hex_lower(bytes: &[u8]) -> String {
    const LUT: &[u8; 16] = b"0123456789abcdef";
    let mut out = Vec::with_capacity(bytes.len() * 2);
    for &b in bytes {
        out.push(LUT[(b >> 4) as usize]);
        out.push(LUT[(b & 0x0f) as usize]);
    }
    // SAFETY: LUT is pure ASCII.
    unsafe { String::from_utf8_unchecked(out) }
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

fn synthesize_texture_and_sprites(
    s: &RuntimeState,
    file: &Path,
    res_s_name: &str,
    res_s_buf: &mut Vec<u8>,
) -> Result<Vec<Document>> {
    let meta = PathBuf::from(format!("{}.meta", file.display()));
    let importer = s.current_texture_importer();
    let imported = s.imports.get_or_import(&importer, file, &meta)?;
    let mut imported =
        std::sync::Arc::try_unwrap(imported).unwrap_or_else(|shared| (*shared).clone());
    imported.ensure_mips(&s.imports)?;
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
    let texture_format = match imported.format {
        unbound_assets::texture::TextureFormat::Rgba8 => 4, // RGBA32
        unbound_assets::texture::TextureFormat::Rgba32F => 20, // RGBAFloat
    };
    let image_count = imported.layers.max(1);
    if imported.mips.is_empty() && imported.width > 0 && imported.height > 0 {
        bail!(
            "imported texture '{}' produced no CPU mip data after ensure_mips",
            file.display()
        );
    }

    // Concatenate mip pixel data into the bundle's `.resS` stream.
    let offset = res_s_buf.len();
    for mip in &imported.mips {
        res_s_buf.extend_from_slice(&mip.data);
    }
    let size = res_s_buf.len() - offset;
    let mip_count = (imported.mips.len() / image_count as usize).max(1);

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
                ("offset".to_string(), scalar(offset)),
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
        let rect = &sp.texture_rect;
        let rw = rect.width.max(1.0);
        let rh = rect.height.max(1.0);
        let pivot_x = sp.pivot[0];
        let pivot_y = sp.pivot[1];

        // 4 full-rect quad vertices in sprite local units (origin at pivot).
        let x0 = -pivot_x * rw / ppu;
        let x1 = (1.0 - pivot_x) * rw / ppu;
        let y0 = -pivot_y * rh / ppu;
        let y1 = (1.0 - pivot_y) * rh / ppu;
        let u0 = if tex_w > 0.0 { rect.x / tex_w } else { 0.0 };
        let u1 = if tex_w > 0.0 {
            (rect.x + rw) / tex_w
        } else {
            1.0
        };
        let v0 = if tex_h > 0.0 { rect.y / tex_h } else { 0.0 };
        let v1 = if tex_h > 0.0 {
            (rect.y + rh) / tex_h
        } else {
            1.0
        };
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

        // uvTransform: (ppu, rect.x + pivot_x * rw, ppu, rect.y + pivot_y * rh)
        let uv_tx = rect.x + pivot_x * rw;
        let uv_ty = rect.y + pivot_y * rh;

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
            ("x".to_string(), scalar(rect.x)),
            ("y".to_string(), scalar(rect.y)),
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

    Ok(docs)
}

fn synthesize_audio_doc(
    s: &RuntimeState,
    file: &Path,
    resource_name: &str,
    resource_buf: &mut Vec<u8>,
) -> Result<Document> {
    let meta = PathBuf::from(format!("{}.meta", file.display()));
    let importer = s.current_audio_importer();
    let imported = s.imports.get_or_import(&importer, file, &meta)?;
    let fsb5 = unbound_assets::fsb5::encode_pcm16(
        imported.channels as usize,
        imported.sample_rate,
        &imported.samples,
    );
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
        ("m_CompressionFormat".to_string(), scalar(0)),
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
        match value {
            Value::Seq(items) => {
                for item in items {
                    self.remap_value(item);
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

                    // Referenced MonoScript not in any MonoScript bundle: synthesize locally so
                    // AssetBundles.BundleFiles.RegisterScripts always resolves m_Script.
                    if lookup_script_meta(self.scripts_meta, &target_guid, fid).is_some() {
                        let synth_id = self.alloc_synth_script(&target_guid, fid);
                        *value = make_pptr(0, synth_id);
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
                    self.remap_value(v);
                }
            }
            _ => {}
        }
    }
}

fn build_asset_bundle_doc(info: &BundleInfoInput) -> Document {
    let mut preload_table = Vec::new();
    let mut container = Vec::new();
    for asset in &info.assets {
        let preload_index = preload_table.len() as i32;
        for &idx in &asset.preload_indices {
            preload_table.push(make_pptr(0, idx));
        }
        let preload_size = (preload_table.len() as i32) - preload_index;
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
        file_id: 1,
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
            ("m_SceneHashes".to_string(), Value::Seq(Vec::new())),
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
    let mut used_path_ids: HashSet<i64> = HashSet::with_capacity(req.serialize_objects.len() + 1);
    used_path_ids.insert(1); // reserved for AssetBundle header
    for obj in &req.serialize_objects {
        ref_map.insert(
            (obj.guid.to_ascii_lowercase(), obj.local_id),
            (req.internal_name.clone(), obj.serialization_index),
        );
        used_path_ids.insert(obj.serialization_index);
    }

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
    for guid in unique_guids {
        if let Some(meta) = req.scripts.get(&guid) {
            let mut by_id = HashMap::new();
            by_id.insert(11500000, build_monoscript_doc(11500000, meta));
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
        let docs: Vec<Document> = if is_serialized_asset_ext(&ext) {
            load_yaml_or_binary_docs(s, &file)
                .with_context(|| format!("loading serialized asset {}", file.display()))?
        } else if is_texture_ext(&ext) {
            synthesize_texture_and_sprites(s, &file, &res_s_internal, &mut res_s_buf)
                .with_context(|| format!("synthesizing texture {}", file.display()))?
        } else if is_audio_ext(&ext) {
            vec![
                synthesize_audio_doc(s, &file, &resource_internal, &mut resource_buf)
                    .with_context(|| format!("synthesizing audio {}", file.display()))?,
            ]
        } else if ext == "shader" {
            vec![
                synthesize_text_doc(&file, 48, "Shader")
                    .with_context(|| format!("synthesizing shader {}", file.display()))?,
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
            crate::state::model_documents_for_guid(parsed_guid)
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

    let mut out_docs: Vec<Document> = Vec::with_capacity(req.serialize_objects.len() + 2);
    if let Some(ref bundle_info) = req.bundle_info {
        out_docs.push(build_asset_bundle_doc(bundle_info));
    }

    // Optional scene documents (WriteSceneSerializedFile).
    if let Some(ref scene_path) = req.scene_path
        && !scene_path.is_empty()
    {
        let (scene_guid, scene_file) = resolve_asset_file(s, "", scene_path, "")
            .with_context(|| format!("resolving scene '{scene_path}'"))?;
        let scene_docs = load_yaml_or_binary_docs(s, &scene_file)
            .with_context(|| format!("loading scene {}", scene_file.display()))?;
        remap.owner_guid = scene_guid;
        for mut doc in scene_docs {
            if doc.class_id == 1001 || doc.class_id == 1660057539 {
                continue;
            }
            if doc.file_id == 1 && req.bundle_info.is_some() {
                continue;
            }
            remap.used_path_ids.insert(doc.file_id);
            remap.remap_value(&mut doc.body);
            out_docs.push(doc);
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
    if serialized_objects.is_empty()
        && let Some((path_id, offset, size)) = first_written
    {
        // Ensure at least one SerializedLocation exists for header-only or scene CAB files
        // (SBP WriteSerializedFiles.CalculateFileMetadata inspects serializedObjects.First).
        serialized_objects.push(SerializedObjectOutput {
            guid: "00000000000000000000000000000000".to_string(),
            local_id: path_id,
            file_type: 0,
            file_path: String::new(),
            file_name: req.file_name.clone(),
            offset,
            size,
        });
    }

    let external_file_references = remap
        .externals
        .iter()
        .map(|ext| ExternalFileRefOutput {
            file_path: ext.path.clone(),
            ref_type: 0,
            guid: ext.guid_hex(),
        })
        .collect();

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
