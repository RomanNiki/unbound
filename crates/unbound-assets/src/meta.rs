//! Reading importer settings from `.meta` files, and the sub-asset fileID tables.
//!
//! A `.meta` holds one importer section (`TextureImporter:`, `ModelImporter:`, ...). Its layout
//! changed over Unity releases; readers here accept every layout this project's assets use and
//! fall back to Unity's defaults for missing fields.
//!
//! An imported asset's objects (the Texture2D and its Sprites, a model's GameObjects, Meshes, ...)
//! are referenced from scenes as `{fileID, guid}`. Their fileIDs come from:
//!
//! * `fileIDToRecycleName` (before 2019.3): `fileID: name`, the class given by the fileID's range
//!   (`fileID / 100000` is the class ID: 100000 GameObject, 4300000 Mesh, 21300000 Sprite, ...);
//! * `internalIDToNameTable` (2019.3+): `- first: {classID: fileID}, second: name`;
//! * per-object fields such as a sprite's `internalID`.
//!
//! Unity converts the old table into the new one on upgrade, keeping the IDs, so both name the
//! same objects.
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use unbound_yaml::Value;

/// Unity class IDs of the objects importers create.
pub mod class {
    pub const GAME_OBJECT: i32 = 1;
    pub const TRANSFORM: i32 = 4;
    pub const CAMERA: i32 = 20;
    pub const MATERIAL: i32 = 21;
    pub const MESH_RENDERER: i32 = 23;
    pub const TEXTURE_2D: i32 = 28;
    pub const MESH_FILTER: i32 = 33;
    pub const MESH: i32 = 43;
    pub const MESH_COLLIDER: i32 = 64;
    pub const ANIMATION_CLIP: i32 = 74;
    pub const AVATAR: i32 = 90;
    pub const ANIMATOR: i32 = 95;
    pub const LIGHT: i32 = 108;
    pub const SKINNED_MESH_RENDERER: i32 = 137;
    pub const LOD_GROUP: i32 = 205;
    pub const SPRITE: i32 = 213;
}

/// The legacy fileID of the first object of a class: `classID * 100000`. Further objects of the
/// class took `+2`, `+4`, ...
pub fn legacy_file_id(class_id: i32, index: usize) -> i64 {
    class_id as i64 * 100_000 + 2 * index as i64
}

/// The GUID `.meta` files give the Editor's own (built-in) scripts.
pub const BUILTIN_SCRIPT_GUID: &str = "0000000000000000e000000000000000";

/// The file id of a project's (or package's) importer script in its `.meta` reference.
pub const PROJECT_SCRIPT_FILE_ID: i64 = 11500000;

/// The Editor's own scripted importers Unbound runs as scripted importers (its managed
/// implementations), by their script's file ID. Others, such as the style sheet importers of
/// `.uss` and `.tss` files, are reproduced by Unbound's importers for their file types.
const BUILTIN_SCRIPTED_IMPORTERS: &[i64] = &[
    12405, // SpeedTree9Importer (.st9)
];

/// Whether an asset whose `.meta` names the ScriptedImporter script `{fileID, guid}` is imported
/// by running that importer: a project's script, or one of [`BUILTIN_SCRIPTED_IMPORTERS`].
pub fn runs_as_scripted_importer(guid: &str, file_id: i64) -> bool {
    if guid == BUILTIN_SCRIPT_GUID {
        BUILTIN_SCRIPTED_IMPORTERS.contains(&file_id)
    } else {
        file_id == PROJECT_SCRIPT_FILE_ID
    }
}

/// Summary of the metadata fields `asset-info` reads from a `.meta` file after reading it once.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct MetaSummary {
    pub scripted_importer: Option<(String, i64)>,
    pub has_importer_override: bool,
    pub importer_override_hash: Option<String>,
    pub main_object_file_id: Option<i64>,
}

/// Parses [`MetaSummary`] from a single `.meta` file string without re-reading the file per field.
pub fn parse_summary(meta: &str) -> MetaSummary {
    let has_importer_override = has_importer_override_in(meta);
    MetaSummary {
        scripted_importer: scripted_importer_in(meta),
        has_importer_override,
        importer_override_hash: has_importer_override
            .then(|| override_hash_in(meta))
            .flatten(),
        main_object_file_id: main_object_file_id_in(meta),
    }
}

/// The ScriptedImporter script `(guid, file id)` an asset file's `.meta` names, when Unity runs
/// that importer and Unbound does too ([`runs_as_scripted_importer`]); `None` without a readable
/// `.meta` or for other importers.
pub fn scripted_importer_of(file: &std::path::Path) -> Option<(String, i64)> {
    let mut path = file.as_os_str().to_owned();
    path.push(".meta");
    let meta = std::fs::read_to_string(path).ok()?;
    scripted_importer_in(&meta)
}

fn scripted_importer_in(meta: &str) -> Option<(String, i64)> {
    if !meta.lines().any(|l| l == "ScriptedImporter:") {
        return None;
    }
    // `  script: {fileID: <id>, guid: <guid>, type: <type>}`
    let fields = meta.lines().find_map(|l| l.strip_prefix("  script: {"))?;
    let field = |name: &str| {
        fields
            .split([',', '}'])
            .find_map(|part| part.trim().strip_prefix(name).map(|v| v.trim().to_string()))
    };
    let guid = field("guid:")?;
    let file_id = field("fileID:")?.parse().ok()?;
    runs_as_scripted_importer(&guid, file_id).then_some((guid, file_id))
}

/// Whether the asset's `.meta` sets an importer override (`importerOverride:`, which
/// `AssetDatabase.SetImporterOverride` writes beside the importer's section; matches the Unity
/// 6000.0.71f1 Editor, tests/projects/importselfload set_override.meta).
pub fn has_importer_override(file: &std::path::Path) -> bool {
    let mut path = file.as_os_str().to_owned();
    path.push(".meta");
    std::fs::read_to_string(path).is_ok_and(|meta| has_importer_override_in(&meta))
}

fn has_importer_override_in(meta: &str) -> bool {
    meta.lines().any(|l| l.trim_end() == "importerOverride:")
}

/// `nativeImporterType` of an importer override naming a ScriptedImporter (the ScriptedImporter
/// class id).
pub const SCRIPTED_IMPORTER_CLASS_ID: i64 = 2089858483;

/// The type hash of the ScriptedImporter an asset's `.meta` sets as its override
/// (`importerOverride:` with `nativeImporterType` [`SCRIPTED_IMPORTER_CLASS_ID`] and
/// `scriptedImporterType` `Hash`, which `AssetDatabase.SetImporterOverride` writes; matches the
/// Unity 6000.0.71f1 Editor, tests/projects/importselfload set_override.meta), lowercase; `None`
/// without one, or for an override of another importer type.
pub fn importer_override_hash(file: &std::path::Path) -> Option<String> {
    let mut path = file.as_os_str().to_owned();
    path.push(".meta");
    override_hash_in(&std::fs::read_to_string(path).ok()?)
}

/// [`importer_override_hash`] of a `.meta`'s text.
pub fn override_hash_in(meta: &str) -> Option<String> {
    let mut lines = meta
        .lines()
        .skip_while(|l| l.trim_end() != "importerOverride:")
        .skip(1);
    let (mut native, mut hash) = (None, None);
    for line in lines.by_ref() {
        if !line.starts_with(' ') {
            break;
        }
        if let Some(v) = line.strip_prefix("  nativeImporterType:") {
            native = v.trim().parse::<i64>().ok();
        } else if let Some(v) = line.strip_prefix("    Hash:") {
            hash = Some(v.trim().to_ascii_lowercase());
        }
    }
    hash.filter(|h| {
        native == Some(SCRIPTED_IMPORTER_CLASS_ID)
            && h.len() == 32
            && h.bytes().all(|b| b.is_ascii_hexdigit())
    })
}

/// The main object's file id a native-format asset's `.meta` names (`NativeFormatImporter`'s
/// `mainObjectFileID`): Unity's main object of a `.controller`, `.asset`, `.mat`, ... whatever
/// the order of the file's documents (a controller's sub-objects have random, often smaller,
/// file ids); `None` without a readable `.meta`, for other importers, and for the unset ids 0
/// and -1 that older `.meta` files hold.
pub fn main_object_file_id(file: &std::path::Path) -> Option<i64> {
    let mut path = file.as_os_str().to_owned();
    path.push(".meta");
    let meta = std::fs::read_to_string(path).ok()?;
    main_object_file_id_in(&meta)
}

fn main_object_file_id_in(meta: &str) -> Option<i64> {
    let mut lines = meta.lines().skip_while(|l| *l != "NativeFormatImporter:");
    lines.next()?;
    lines
        .take_while(|l| l.starts_with(' '))
        .find_map(|l| l.strip_prefix("  mainObjectFileID: "))
        .and_then(|v| v.trim().parse().ok())
        .filter(|id: &i64| *id != 0 && *id != -1)
}

/// The file id of the first document whose id is its class's main-object id (class id times
/// 100000: 9100000 for a controller, 11400000 for a script asset, 2100000 for a material), the
/// main object of a native-format file whose `.meta` names none.
pub fn conventional_main_file_id(text: &str) -> Option<i64> {
    text.lines()
        .filter_map(|l| l.strip_prefix("--- !u!"))
        .find_map(|header| {
            let mut parts = header.split_whitespace();
            let class: i64 = parts.next()?.parse().ok()?;
            let id: i64 = parts.next()?.strip_prefix('&')?.parse().ok()?;
            (id == class * 100000).then_some(id)
        })
}

/// Outcome of peeking a `TextureImporter` asset's effective shape from its `.meta` without
/// decoding pixels or constructing a full YAML DOM (matches Unity 6000.0.71f1,
/// tests/projects/maintypeunloaded).
pub fn peek_texture_meta_shape(file: &std::path::Path) -> Option<crate::texture::TextureShape> {
    let mut path = file.as_os_str().to_owned();
    path.push(".meta");
    let meta = match std::fs::read_to_string(path) {
        Ok(text) => text,
        Err(_) => return Some(crate::texture::TextureShape::Texture2D),
    };
    peek_texture_meta_shape_in(&meta)
}

/// [`peek_texture_meta_shape`] on a `.meta`'s text. Returns `None` if the `.meta` names a
/// different importer section (e.g., a `ScriptedImporter` override).
pub fn peek_texture_meta_shape_in(meta: &str) -> Option<crate::texture::TextureShape> {
    let mut in_texture = false;
    let mut saw_other_importer = false;
    let mut texture_type: i64 = 0;
    let mut texture_shape: i64 = 1;
    let mut cookie_light_type: i64 = 0;

    for raw in meta.lines() {
        let line = raw.strip_prefix('\u{FEFF}').unwrap_or(raw);
        if !line.starts_with(' ') && !line.is_empty() && !line.starts_with('#') {
            let trimmed = line.trim_end();
            if trimmed == "TextureImporter:" {
                in_texture = true;
            } else if in_texture {
                break;
            } else if trimmed.ends_with(':')
                && trimmed != "importerOverride:"
                && !trimmed.starts_with("fileFormatVersion:")
                && !trimmed.starts_with("guid:")
                && !trimmed.starts_with("timeCreated:")
                && !trimmed.starts_with("licenseType:")
                && !trimmed.starts_with("folderAsset:")
            {
                saw_other_importer = true;
            }
            continue;
        }
        if !in_texture {
            continue;
        }
        if let Some(v) = line.strip_prefix("  textureType:") {
            if let Ok(n) = v.trim().parse::<i64>() {
                texture_type = n;
            }
        } else if let Some(v) = line.strip_prefix("  textureShape:") {
            if let Ok(n) = v.trim().parse::<i64>() {
                texture_shape = n;
            }
        } else if let Some(v) = line.strip_prefix("  cookieLightType:")
            && let Ok(n) = v.trim().parse::<i64>()
        {
            cookie_light_type = n;
        }
    }

    if !in_texture && saw_other_importer {
        return None;
    }
    // Cookie textures select Cubemap for Point lights (cookieLightType == 2) and Texture2D
    // otherwise, regardless of textureShape (Unity 6000.0.71f1, tests/projects/maintypeunloaded).
    if texture_type == 4 {
        return Some(if cookie_light_type == 2 {
            crate::texture::TextureShape::Cube
        } else {
            crate::texture::TextureShape::Texture2D
        });
    }
    Some(match texture_shape {
        2 => crate::texture::TextureShape::Cube,
        4 => crate::texture::TextureShape::Texture2DArray,
        8 => crate::texture::TextureShape::Texture3D,
        _ => crate::texture::TextureShape::Texture2D,
    })
}

/// Header summary of a native-format asset's main object, read without deserializing `PPtr`
/// references or loading dependent assets.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MainObjectHeader {
    pub class_id: i32,
    pub file_id: i64,
    pub script_guid: Option<String>,
    pub script_file_id: i64,
}

/// Outcome of peeking a native-format asset's main object from disk.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MainObjectPeek {
    Found(MainObjectHeader),
    /// Empty or malformed file with no Unity object documents (imports as `DefaultAsset`).
    EmptyOrInvalid,
    /// Unreadable or binary-serialized `MonoBehaviour` requiring full load fallback.
    Unsupported,
}

/// Class priority order when a multi-object native-format file has no `mainObjectFileID` set in
/// its `.meta` (matches Unity 6000.0.71f1, tests/projects/maintypeunloaded).
const MAIN_OBJECT_CLASS_PRIORITY: &[i32] = &[
    13,         // InputManager
    1001,       // Prefab
    114,        // MonoBehaviour / ScriptableObject
    128,        // Font
    2058629509, // VisualEffectAsset
    21,         // Material
    152,        // MovieTexture
    156,        // TerrainData
    89,         // Cubemap
    28,         // Texture2D
    1029,       // DefaultAsset
    91,         // AnimatorController
    241,        // AudioMixerController
    238,        // NavMeshData
    1120,       // LightingDataAsset
];

/// Peeks the main object's class ID (and `m_Script` reference for class 114) of a YAML or binary
/// native-format asset without constructing a YAML DOM or loading any referenced assets.
pub fn peek_main_object(file: &std::path::Path) -> MainObjectPeek {
    use std::io::{Read, Seek, SeekFrom};
    let Ok(mut f) = std::fs::File::open(file) else {
        return MainObjectPeek::Unsupported;
    };
    let mut head = [0u8; 48];
    let mut head_len = 0;
    while head_len < head.len() {
        let Ok(n) = f.read(&mut head[head_len..]) else {
            return MainObjectPeek::Unsupported;
        };
        if n == 0 {
            break;
        }
        head_len += n;
    }
    if head_len == 0 {
        return MainObjectPeek::EmptyOrInvalid;
    }
    let meta_main_id = main_object_file_id(file);
    let stem = file
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or_default();

    let trimmed_head = head[..head_len]
        .strip_prefix(&[0xEF, 0xBB, 0xBF])
        .unwrap_or(&head[..head_len]);
    let looks_yaml = trimmed_head.starts_with(b"%YAML") || trimmed_head.starts_with(b"--- ");
    if !looks_yaml && head_len >= 20 {
        let version = u32::from_be_bytes([head[8], head[9], head[10], head[11]]);
        if (9..=30).contains(&version) {
            if let Some(bytes) = read_serialized_metadata_prefix(&mut f, &head[..head_len], version)
                && let Ok(sf) = crate::serialized::SerializedFile::parse(&bytes)
            {
                return select_binary_main_object(&sf, meta_main_id);
            }
            if let Ok(bytes) = std::fs::read(file)
                && let Ok(sf) = crate::serialized::SerializedFile::parse(&bytes)
            {
                return select_binary_main_object(&sf, meta_main_id);
            }
        }
    }
    if !looks_yaml && head[..head_len.min(20)].contains(&0) {
        return MainObjectPeek::EmptyOrInvalid;
    }

    if f.seek(SeekFrom::Start(0)).is_err() {
        return MainObjectPeek::Unsupported;
    }
    let mut skipped_for_meta_id = false;
    let first = peek_yaml_main_object_reader(
        std::io::BufReader::with_capacity(64 * 1024, &mut f),
        meta_main_id,
        stem,
        &mut skipped_for_meta_id,
    );
    if skipped_for_meta_id {
        if f.seek(SeekFrom::Start(0)).is_err() {
            return first;
        }
        let mut ignored = false;
        return peek_yaml_main_object_reader(
            std::io::BufReader::with_capacity(64 * 1024, f),
            None,
            stem,
            &mut ignored,
        );
    }
    first
}

/// Reads only the header + metadata prefix of a binary Unity `SerializedFile` (skipping the bulk
/// serialized object payload, e.g. 90+ MB `LightingData.asset` blobs).
fn read_serialized_metadata_prefix(
    file: &mut std::fs::File,
    head: &[u8],
    version: u32,
) -> Option<Vec<u8>> {
    use std::io::Read;
    const MAX_METADATA_PREFIX: usize = 16 * 1024 * 1024;
    // `SerializedFile::parse` reads only the header plus `metadata_size` bytes (48 + metadata_size
    // for v22+, 20 + metadata_size for older versions) and never touches the object data section.
    let meta_end: usize = if version >= 22 {
        if head.len() < 48 {
            return None;
        }
        let metadata_size = u32::from_be_bytes([head[20], head[21], head[22], head[23]]) as usize;
        48usize.checked_add(metadata_size)?
    } else {
        let metadata_size = u32::from_be_bytes([head[0], head[1], head[2], head[3]]) as usize;
        20usize.checked_add(metadata_size)?
    };
    if meta_end == 0 || meta_end > MAX_METADATA_PREFIX {
        return None;
    }
    let mut buf = Vec::with_capacity(meta_end.max(head.len()));
    buf.extend_from_slice(head);
    if buf.len() < meta_end {
        let remaining = meta_end - buf.len();
        file.take(remaining as u64).read_to_end(&mut buf).ok()?;
    }
    Some(buf)
}

fn select_binary_main_object(
    sf: &crate::serialized::SerializedFile<'_>,
    meta_main_id: Option<i64>,
) -> MainObjectPeek {
    if sf.objects.is_empty() {
        return MainObjectPeek::EmptyOrInvalid;
    }
    let chosen = meta_main_id
        .and_then(|id| sf.objects.iter().find(|o| o.path_id == id))
        .or_else(|| (sf.objects.len() == 1).then(|| &sf.objects[0]))
        .or_else(|| {
            MAIN_OBJECT_CLASS_PRIORITY
                .iter()
                .find_map(|&cid| sf.objects.iter().find(|o| o.class_id == cid))
        })
        .or_else(|| sf.objects.iter().min_by_key(|o| o.class_id));
    let Some(obj) = chosen else {
        return MainObjectPeek::EmptyOrInvalid;
    };
    // Binary-serialized MonoBehaviour needs type-tree field decoding for m_Script: fall back.
    if obj.class_id == 114 {
        return MainObjectPeek::Unsupported;
    }
    MainObjectPeek::Found(MainObjectHeader {
        class_id: obj.class_id,
        file_id: obj.path_id,
        script_guid: None,
        script_file_id: 0,
    })
}

#[derive(Debug, Clone)]
struct YamlDocSummary {
    class_id: i32,
    file_id: i64,
    name: String,
    seen_name: bool,
    script_guid: Option<String>,
    script_file_id: i64,
    seen_script: bool,
}

/// Streaming YAML scanner that extracts `MainObjectHeader` without building a full YAML tree.
pub fn peek_yaml_main_object(
    text: &str,
    meta_main_id: Option<i64>,
    file_stem: &str,
) -> MainObjectPeek {
    let mut skipped_for_meta_id = false;
    let first = peek_yaml_main_object_reader(
        std::io::BufReader::new(text.as_bytes()),
        meta_main_id,
        file_stem,
        &mut skipped_for_meta_id,
    );
    if skipped_for_meta_id {
        let mut ignored = false;
        return peek_yaml_main_object_reader(
            std::io::BufReader::new(text.as_bytes()),
            None,
            file_stem,
            &mut ignored,
        );
    }
    first
}

fn peek_yaml_main_object_reader<R: std::io::BufRead>(
    mut reader: R,
    meta_main_id: Option<i64>,
    file_stem: &str,
    skipped_for_meta_id: &mut bool,
) -> MainObjectPeek {
    let mut docs: Vec<YamlDocSummary> = Vec::new();
    let mut current: Option<YamlDocSummary> = None;
    let mut skip_doc = false;
    let mut saw_root_type = false;
    let mut field_indent: Option<usize> = None;
    let mut in_script_block = false;
    let mut script_flow_buf: Option<String> = None;
    let mut raw_bytes: Vec<u8> = Vec::new();
    let mut first_line = true;
    let mut skipped_any_for_meta_id = false;

    loop {
        let mut skip_due_to_meta_id = false;
        let can_skip_body = skip_doc
            || current.as_ref().is_some_and(|d| {
                if in_script_block || script_flow_buf.is_some() {
                    return false;
                }
                let done_fields = d.seen_name && (d.class_id != 114 || d.seen_script);
                if done_fields {
                    return true;
                }
                if meta_main_id.is_some() && meta_main_id != Some(d.file_id) {
                    skip_due_to_meta_id = true;
                    return true;
                }
                false
            });
        if skip_due_to_meta_id {
            skipped_any_for_meta_id = true;
        }
        raw_bytes.clear();
        let n = if can_skip_body {
            let mut saw_nul = false;
            match read_next_yaml_doc_header(&mut reader, &mut raw_bytes, &mut saw_nul) {
                Ok(_) if saw_nul => return MainObjectPeek::EmptyOrInvalid,
                Ok(n) => n,
                Err(_) => return MainObjectPeek::Unsupported,
            }
        } else {
            match reader.read_until(b'\n', &mut raw_bytes) {
                Ok(n) => n,
                Err(_) => return MainObjectPeek::Unsupported,
            }
        };
        if n == 0 {
            break;
        }
        let lossy = String::from_utf8_lossy(&raw_bytes);
        let raw = lossy.trim_end_matches(['\r', '\n']);
        let raw = if first_line {
            first_line = false;
            raw.strip_prefix('\u{FEFF}').unwrap_or(raw)
        } else {
            raw
        };

        if let Some(header) = raw.strip_prefix("--- !u!") {
            if let Some(doc) = current.take() {
                if meta_main_id == Some(doc.file_id) {
                    return MainObjectPeek::Found(MainObjectHeader {
                        class_id: doc.class_id,
                        file_id: doc.file_id,
                        script_guid: doc.script_guid,
                        script_file_id: doc.script_file_id,
                    });
                }
                docs.push(doc);
            }
            in_script_block = false;
            script_flow_buf = None;
            saw_root_type = false;
            field_indent = None;
            skip_doc = false;

            let mut parts = header.split_whitespace();
            let class_id = parts.next().and_then(|s| s.parse::<i32>().ok());
            let file_id = parts
                .next()
                .and_then(|s| s.strip_prefix('&'))
                .and_then(|s| s.parse::<i64>().ok());
            let stripped = parts.next() == Some("stripped");
            match (class_id, file_id, stripped) {
                (Some(cid), Some(fid), false) => {
                    // Fast path: when .meta names this exact non-MonoBehaviour document, the
                    // header line alone already determines its class and file ID.
                    if meta_main_id == Some(fid) && cid != 114 {
                        return MainObjectPeek::Found(MainObjectHeader {
                            class_id: cid,
                            file_id: fid,
                            script_guid: None,
                            script_file_id: 0,
                        });
                    }
                    current = Some(YamlDocSummary {
                        class_id: cid,
                        file_id: fid,
                        name: String::new(),
                        seen_name: false,
                        script_guid: None,
                        script_file_id: 0,
                        seen_script: false,
                    });
                }
                _ => {
                    skip_doc = true;
                }
            }
            continue;
        }

        if skip_doc {
            continue;
        }
        let Some(doc) = current.as_mut() else {
            continue;
        };

        // Continue a multi-line flow m_Script: { ... } reference.
        if let Some(ref mut buf) = script_flow_buf {
            buf.push(' ');
            buf.push_str(raw.trim());
            if raw.contains('}') {
                parse_script_flow(buf, doc);
                script_flow_buf = None;
                if meta_main_id == Some(doc.file_id) && doc.seen_script {
                    return MainObjectPeek::Found(MainObjectHeader {
                        class_id: doc.class_id,
                        file_id: doc.file_id,
                        script_guid: doc.script_guid.take(),
                        script_file_id: doc.script_file_id,
                    });
                }
            }
            continue;
        }

        let trimmed_start = raw.trim_start();
        if trimmed_start.is_empty() || trimmed_start.starts_with('#') {
            continue;
        }

        let indent = raw.bytes().take_while(|&b| b == b' ').count();
        if !saw_root_type {
            if indent == 0 && raw.trim_end().ends_with(':') {
                saw_root_type = true;
            }
            continue;
        }

        let top_indent = match field_indent {
            Some(i) => i,
            None if indent > 0 => {
                field_indent = Some(indent);
                indent
            }
            None => continue,
        };

        if in_script_block {
            if indent > top_indent {
                let trimmed = raw[indent..].trim();
                if let Some(v) = trimmed.strip_prefix("fileID:") {
                    if let Ok(id) = strip_yaml_inline_comment(v).trim().parse::<i64>() {
                        doc.script_file_id = id;
                    }
                } else if let Some(v) = trimmed.strip_prefix("guid:") {
                    let g = unquote_yaml_scalar(strip_yaml_inline_comment(v).trim());
                    if !g.is_empty() {
                        doc.script_guid = Some(g);
                    }
                }
                continue;
            }
            in_script_block = false;
            doc.seen_script = true;
            if meta_main_id == Some(doc.file_id) {
                return MainObjectPeek::Found(MainObjectHeader {
                    class_id: doc.class_id,
                    file_id: doc.file_id,
                    script_guid: doc.script_guid.take(),
                    script_file_id: doc.script_file_id,
                });
            }
        }

        if indent != top_indent {
            continue;
        }
        let field = &raw[top_indent..];
        if field.starts_with('-') {
            continue;
        }
        if doc.class_id == 114
            && !doc.seen_script
            && let Some(rest) = field.strip_prefix("m_Script:")
        {
            let value = strip_yaml_inline_comment(rest).trim();
            if value.is_empty() {
                in_script_block = true;
            } else if value.starts_with('{') {
                if value.contains('}') {
                    parse_script_flow(value, doc);
                    if meta_main_id == Some(doc.file_id) && doc.seen_script {
                        return MainObjectPeek::Found(MainObjectHeader {
                            class_id: doc.class_id,
                            file_id: doc.file_id,
                            script_guid: doc.script_guid.take(),
                            script_file_id: doc.script_file_id,
                        });
                    }
                } else {
                    script_flow_buf = Some(value.to_string());
                }
            }
        } else if !doc.seen_name
            && let Some(rest) = field.strip_prefix("m_Name:")
        {
            doc.name = unquote_yaml_scalar(strip_yaml_inline_comment(rest).trim());
            doc.seen_name = true;
        }
    }

    if let Some(mut doc) = current.take() {
        if in_script_block {
            doc.seen_script = true;
        }
        if meta_main_id == Some(doc.file_id) {
            return MainObjectPeek::Found(MainObjectHeader {
                class_id: doc.class_id,
                file_id: doc.file_id,
                script_guid: doc.script_guid,
                script_file_id: doc.script_file_id,
            });
        }
        docs.push(doc);
    }

    if docs.is_empty() {
        return MainObjectPeek::EmptyOrInvalid;
    }
    if skipped_any_for_meta_id {
        *skipped_for_meta_id = true;
    }
    let chosen = if docs.len() == 1 {
        &docs[0]
    } else {
        select_yaml_main_doc(&docs, file_stem)
    };
    MainObjectPeek::Found(MainObjectHeader {
        class_id: chosen.class_id,
        file_id: chosen.file_id,
        script_guid: chosen.script_guid.clone(),
        script_file_id: chosen.script_file_id,
    })
}

/// Scans directly through buffered bytes until the next line starting with `--- !u!`, avoiding
/// per-line UTF-8 decoding and YAML field parsing across large animation/font/terrain bodies.
fn read_next_yaml_doc_header<R: std::io::BufRead>(
    reader: &mut R,
    out: &mut Vec<u8>,
    saw_nul: &mut bool,
) -> std::io::Result<usize> {
    let mut at_line_start = true;
    loop {
        let buf = reader.fill_buf()?;
        if buf.is_empty() {
            return Ok(0);
        }
        if at_line_start && buf[0] == b'-' {
            out.clear();
            let n = reader.read_until(b'\n', out)?;
            if out.contains(&0) {
                *saw_nul = true;
                return Ok(0);
            }
            if n == 0 || out.starts_with(b"--- !u!") {
                return Ok(n);
            }
            at_line_start = out.ends_with(b"\n");
            continue;
        }
        if let Some(nl) = buf.iter().position(|&b| b == b'\n') {
            if buf[..nl].contains(&0) {
                *saw_nul = true;
                return Ok(0);
            }
            reader.consume(nl + 1);
            at_line_start = true;
        } else {
            if buf.contains(&0) {
                *saw_nul = true;
                return Ok(0);
            }
            let len = buf.len();
            reader.consume(len);
            at_line_start = false;
        }
    }
}

fn select_yaml_main_doc<'a>(docs: &'a [YamlDocSummary], file_stem: &str) -> &'a YamlDocSummary {
    for &cid in MAIN_OBJECT_CLASS_PRIORITY {
        let mut first_of_class: Option<&YamlDocSummary> = None;
        for doc in docs {
            if doc.class_id != cid {
                continue;
            }
            if !file_stem.is_empty() && doc.name == file_stem {
                return doc;
            }
            if first_of_class.is_none() {
                first_of_class = Some(doc);
            }
        }
        if let Some(doc) = first_of_class {
            return doc;
        }
    }
    // No object matched the priority list: select lowest class ID (ties broken by document order).
    docs.iter().min_by_key(|d| d.class_id).unwrap_or(&docs[0])
}

fn strip_yaml_inline_comment(s: &str) -> &str {
    let bytes = s.as_bytes();
    let mut in_single = false;
    let mut in_double = false;
    let mut i = 0;
    while i < bytes.len() {
        let b = bytes[i];
        if in_single {
            if b == b'\'' {
                if i + 1 < bytes.len() && bytes[i + 1] == b'\'' {
                    i += 2;
                    continue;
                }
                in_single = false;
            }
        } else if in_double {
            if b == b'\\' {
                i += 2;
                continue;
            }
            if b == b'"' {
                in_double = false;
            }
        } else {
            match b {
                b'\'' => in_single = true,
                b'"' => in_double = true,
                b'#' if i == 0 || bytes[i - 1].is_ascii_whitespace() => return &s[..i],
                _ => {}
            }
        }
        i += 1;
    }
    s
}

fn parse_script_flow(value: &str, doc: &mut YamlDocSummary) {
    let inner = match (value.find('{'), value.rfind('}')) {
        (Some(open), Some(close)) if open < close => &value[open + 1..close],
        _ => value.trim().trim_start_matches('{').trim_end_matches('}'),
    };
    for part in inner.split(',') {
        let part = part.trim();
        if let Some(v) = part.strip_prefix("fileID:") {
            if let Ok(id) = strip_yaml_inline_comment(v).trim().parse::<i64>() {
                doc.script_file_id = id;
            }
        } else if let Some(v) = part.strip_prefix("guid:") {
            let g = unquote_yaml_scalar(strip_yaml_inline_comment(v).trim());
            if !g.is_empty() {
                doc.script_guid = Some(g);
            }
        }
    }
    doc.seen_script = true;
}

fn unquote_yaml_scalar(s: &str) -> String {
    if s.len() >= 2 && s.starts_with('\'') && s.ends_with('\'') {
        return s[1..s.len() - 1].replace("''", "'");
    }
    if s.len() >= 2 && s.starts_with('"') && s.ends_with('"') {
        let mut out = String::with_capacity(s.len() - 2);
        let mut chars = s[1..s.len() - 1].chars();
        while let Some(c) = chars.next() {
            if c == '\\' {
                match chars.next() {
                    Some('n') => out.push('\n'),
                    Some('r') => out.push('\r'),
                    Some('t') => out.push('\t'),
                    Some('"') => out.push('"'),
                    Some('\\') => out.push('\\'),
                    Some(other) => out.push(other),
                    None => break,
                }
            } else {
                out.push(c);
            }
        }
        return out;
    }
    s.to_string()
}

/// The importer section of a parsed `.meta` (`TextureImporter`, ...), or [`Value::Null`].
pub fn importer<'a>(meta: &'a Value, name: &str) -> &'a Value {
    static NULL: Value = Value::Null;
    meta.get(name).unwrap_or(&NULL)
}

pub(crate) fn int(v: &Value, path: &str) -> Option<i64> {
    v.path(path)?.as_i64()
}

pub(crate) fn float(v: &Value, path: &str) -> Option<f32> {
    v.path(path)?.as_f64().map(|f| f as f32)
}

pub(crate) fn boolean(v: &Value, path: &str) -> Option<bool> {
    v.path(path)?.as_bool()
}

/// `{x: 1, y: 2}`, also written as a block mapping in old metas.
pub(crate) fn vec2(v: Option<&Value>) -> Option<[f32; 2]> {
    let v = v?;
    Some([float(v, "x")?, float(v, "y")?])
}

/// `{x, y, z, w}`.
pub(crate) fn vec4(v: Option<&Value>) -> Option<[f32; 4]> {
    let v = v?;
    Some([
        float(v, "x")?,
        float(v, "y")?,
        float(v, "z")?,
        float(v, "w")?,
    ])
}

/// Outlines: a list of polygons, each a list of `{x, y}`.
pub(crate) fn polygons(v: Option<&Value>) -> Vec<Vec<[f32; 2]>> {
    let Some(seq) = v.and_then(Value::as_seq) else {
        return Vec::new();
    };
    seq.iter()
        .map(|poly| {
            poly.as_seq()
                .unwrap_or_default()
                .iter()
                .filter_map(|p| vec2(Some(p)))
                .collect()
        })
        .collect()
}

/// Execute the importers' metadata readers without decoding or converting source files.
/// New fields read by these routines are automatically included in diagnostic coverage.
pub fn read_inputs(meta: &Value, target: &str) {
    if let Some(imp) = meta.get("TextureImporter") {
        let settings = crate::TextureSettings::read(meta, target);
        let _ = crate::sprite::read_sprites(imp, &settings.sprite, "", (1, 1), (1, 1));
    }
    if meta.get("ModelImporter").is_some() {
        let _ = crate::ModelSettings::read(meta);
        crate::model::read_metadata_inputs(importer(meta, "ModelImporter"));
    }
    if meta.get("AudioImporter").is_some() {
        let _ = crate::AudioSettings::read(meta, target);
    }
    if meta.get("TrueTypeFontImporter").is_some() {
        let _ = crate::font::FontSettings::read(meta);
    }
}

/// Where a sub-asset's fileID came from.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum FileIdSource {
    /// A fixed ID (Texture2D 2800000, a single sprite 21300000, ...).
    Fixed,
    /// Listed in the `.meta` (`fileIDToRecycleName`, `internalIDToNameTable`, `internalID`).
    Meta,
    /// Not listed: derived the way Unity would for a meta of this layout, as far as known. Scenes
    /// referencing such objects are rare (Unity writes the table when it imports); a mismatch
    /// shows up as a missing reference.
    Derived,
}

/// One named object of the sub-asset tables.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileIdEntry {
    pub class_id: i32,
    pub file_id: i64,
    pub name: String,
}

/// The `fileIDToRecycleName` / `internalIDToNameTable` entries of an importer section.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileIdTable {
    pub entries: Vec<FileIdEntry>,
    /// The meta uses the pre-2019.3 layout (`fileIDToRecycleName`).
    pub legacy: bool,
}

impl FileIdTable {
    pub fn read(importer: &Value) -> Self {
        let mut table = FileIdTable::default();
        if let Some(map) = importer.get("fileIDToRecycleName").and_then(Value::as_map) {
            table.legacy = true;
            for (key, name) in map.iter() {
                let (Ok(file_id), Some(name)) = (key.trim().parse::<i64>(), name.as_str()) else {
                    continue;
                };
                table.entries.push(FileIdEntry {
                    class_id: (file_id / 100_000) as i32,
                    file_id,
                    name: name.to_string(),
                });
            }
        }
        if let Some(seq) = importer
            .get("internalIDToNameTable")
            .and_then(Value::as_seq)
        {
            for item in seq {
                let Some(first) = item.get("first").and_then(Value::as_map) else {
                    continue;
                };
                let name = item.get("second").and_then(Value::as_str).unwrap_or("");
                for (class, id) in first.iter() {
                    let (Ok(class_id), Some(file_id)) = (class.trim().parse(), id.as_i64()) else {
                        continue;
                    };
                    table.entries.push(FileIdEntry {
                        class_id,
                        file_id,
                        name: name.to_string(),
                    });
                }
            }
        }
        table
    }

    /// The fileIDs listed for `(class, name)`, in table order.
    pub fn find<'s>(&'s self, class_id: i32, name: &'s str) -> impl Iterator<Item = i64> + 's {
        self.entries
            .iter()
            .filter(move |e| e.class_id == class_id && e.name == name)
            .map(|e| e.file_id)
    }
}

/// Hands out fileIDs for the objects an importer creates: from the table when listed (the n-th
/// object of a class with a given name gets the n-th listed ID), else a derived ID that no other
/// object uses.
pub struct FileIdAllocator<'a> {
    table: &'a FileIdTable,
    used: HashSet<i64>,
    taken: HashMap<(i32, String), usize>,
}

/// The ID Unity 2019.3+ gives an imported object its meta does not list: the xxHash64 of
/// `Type:<class name>-><name><index>`, the index counting earlier objects of that class and name
/// (measured on the 6000.0 Editor: every object of `fileIdsGeneration: 1` models, the
/// meshes, materials and clips of `fileIdsGeneration: 2` ones).
pub fn hashed_file_id(class_name: &str, name: &str, index: u32) -> i64 {
    twox_hash::XxHash64::oneshot(0, format!("Type:{class_name}->{name}{index}").as_bytes()) as i64
}

/// The `spriteID` the Editor gives a sprite whose file id is `file_id`: a GUID of the id's low and
/// high 32 bits and the word 0x80, in Unity's GUID text (each word's hex digits lowest first)
/// (matches the Unity 6000.0.71f1 Editor, tests/projects/spritemeta).
pub fn sprite_id(file_id: i64) -> String {
    let id = file_id as u64;
    [id as u32, (id >> 32) as u32, SPRITE_ID_WORD, 0]
        .iter()
        .map(|word| format!("{word:08x}").chars().rev().collect::<String>())
        .collect()
}

/// The third word of an Editor-made sprite ID.
const SPRITE_ID_WORD: u32 = 0x80;

impl<'a> FileIdAllocator<'a> {
    pub fn new(table: &'a FileIdTable) -> Self {
        Self {
            used: table.entries.iter().map(|e| e.file_id).collect(),
            table,
            taken: HashMap::new(),
        }
    }

    /// Marks an ID as used by an object that carries its own ID.
    pub fn reserve(&mut self, id: i64) {
        self.used.insert(id);
    }

    /// The listed ID of the next object of `(class, name)`, if any.
    pub fn listed(&mut self, class_id: i32, name: &str) -> Option<i64> {
        let n = self.taken.entry((class_id, name.to_string())).or_default();
        let id = self.table.find(class_id, name).nth(*n)?;
        *n += 1;
        Some(id)
    }

    /// An object's ID: listed, or Unity's hash of its class and name ([`hashed_file_id`]).
    pub fn hashed(&mut self, class_id: i32, class_name: &str, name: &str) -> (i64, FileIdSource) {
        if let Some(id) = self.listed(class_id, name) {
            return (id, FileIdSource::Meta);
        }
        let free = (0..64)
            .map(|index| hashed_file_id(class_name, name, index))
            .find(|id| !self.used.contains(id));
        self.id(class_id, name, free)
    }

    /// The listed ID, else `derived` when it is free, else the first free legacy-style ID.
    pub fn id(&mut self, class_id: i32, name: &str, derived: Option<i64>) -> (i64, FileIdSource) {
        if let Some(id) = self.listed(class_id, name) {
            return (id, FileIdSource::Meta);
        }
        if let Some(id) = derived.filter(|id| !self.used.contains(id)) {
            self.used.insert(id);
            return (id, FileIdSource::Derived);
        }
        let id = (0..)
            .map(|i| legacy_file_id(class_id, i))
            .find(|id| !self.used.contains(id))
            .expect("free id");
        self.used.insert(id);
        (id, FileIdSource::Derived)
    }
}

#[cfg(test)]
mod tests {
    /// The sprite IDs the Editor gave a single sprite (any texture: its sprite's name is empty)
    /// and a 2D project's new texture's sprite `New_0` (tests/projects/spritemeta).
    #[test]
    fn sprite_ids_are_the_editors() {
        assert_eq!(
            super::sprite_id(super::hashed_file_id("Sprite", "", 0)),
            "5e97eb03825dee720800000000000000"
        );
        assert_eq!(
            super::hashed_file_id("Sprite", "New_0", 0),
            7349830768230865535
        );
        assert_eq!(
            super::sprite_id(7349830768230865535),
            "f7a13a38428dff560800000000000000"
        );
        assert_eq!(
            super::sprite_id(-2708432719997058213),
            "b53c7828ac6b96ad0800000000000000"
        );
    }

    /// An importer override is the `importerOverride:` section SetImporterOverride writes
    /// (tests/projects/importselfload set_override.meta), not a ScriptedImporter section.
    #[test]
    fn an_importer_override_is_its_own_section() {
        let dir = std::env::temp_dir().join(format!("unbound-override-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let asset = dir.join("Plain.ovr2");
        let meta = dir.join("Plain.ovr2.meta");
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 1\nimporterOverride:\n  nativeImporterType: 2089858483\nDefaultImporter:\n  userData: \n",
        )
        .unwrap();
        assert!(super::has_importer_override(&asset));
        // A `.meta` of CRLF endings, and a key with trailing spaces, as both readers take them.
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 1\nimporterOverride:  \n  nativeImporterType: 2089858483\n  scriptedImporterType:\n    serializedVersion: 2\n    Hash: 104ddd7902d5b6bcff8d6316c3d1f5bc\nDefaultImporter:\n  userData: \n",
        )
        .unwrap();
        assert!(super::has_importer_override(&asset));
        assert_eq!(
            super::importer_override_hash(&asset).as_deref(),
            Some("104ddd7902d5b6bcff8d6316c3d1f5bc")
        );
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\r\nguid: 1\r\nimporterOverride:\r\n  nativeImporterType: 2089858483\r\n  scriptedImporterType:\r\n    serializedVersion: 2\r\n    Hash: 104ddd7902d5b6bcff8d6316c3d1f5bc\r\nDefaultImporter:\r\n  userData: \r\n",
        )
        .unwrap();
        assert!(super::has_importer_override(&asset));
        assert_eq!(
            super::importer_override_hash(&asset).as_deref(),
            Some("104ddd7902d5b6bcff8d6316c3d1f5bc")
        );
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 1\nScriptedImporter:\n  script: {fileID: 11500000, guid: 2, type: 3}\n",
        )
        .unwrap();
        assert!(!super::has_importer_override(&asset));
        assert!(!super::has_importer_override(&dir.join("Missing.ovr2")));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// The ScriptedImporter an override names, by its type hash (importselfload set_override.meta,
    /// spaced.meta); none for another importer type or without the hash.
    #[test]
    fn an_importer_overrides_type_hash_is_read() {
        let meta = |native: &str, hash: &str| {
            format!(
                "fileFormatVersion: 2\nguid: 1\nimporterOverride:\n  nativeImporterType: {native}\n  scriptedImporterType:\n    serializedVersion: 2\n    Hash: {hash}\nDefaultImporter:\n  userData: \n"
            )
        };
        assert_eq!(
            super::override_hash_in(&meta("2089858483", "104DDD7902d5b6bcff8d6316c3d1f5bc"))
                .as_deref(),
            Some("104ddd7902d5b6bcff8d6316c3d1f5bc")
        );
        assert_eq!(
            super::override_hash_in(&meta("1055", "104ddd7902d5b6bcff8d6316c3d1f5bc")),
            None
        );
        assert_eq!(super::override_hash_in(&meta("2089858483", "nothex")), None);
        assert_eq!(
            super::override_hash_in(
                "fileFormatVersion: 2\nguid: 1\nimporterOverride:\n  nativeImporterType: 2089858483\nDefaultImporter:\n    Hash: 104ddd7902d5b6bcff8d6316c3d1f5bc\n"
            ),
            None
        );
        assert_eq!(
            super::override_hash_in(
                "fileFormatVersion: 2\nguid: 1\nDefaultImporter:\n  userData: \n"
            ),
            None
        );
    }

    #[test]
    fn main_object_file_id_comes_from_the_native_format_importer() {
        let meta = "fileFormatVersion: 2\nguid: 0123\nNativeFormatImporter:\n  externalObjects: {}\n  mainObjectFileID: 9100000\n  userData: \n";
        assert_eq!(super::main_object_file_id_in(meta), Some(9100000));
        let other = "fileFormatVersion: 2\nguid: 0123\nDefaultImporter:\n  mainObjectFileID: 5\n";
        assert_eq!(super::main_object_file_id_in(other), None);
        let missing = "fileFormatVersion: 2\nNativeFormatImporter:\n  externalObjects: {}\n";
        assert_eq!(super::main_object_file_id_in(missing), None);
        let unset = "fileFormatVersion: 2\nNativeFormatImporter:\n  mainObjectFileID: 0\n";
        assert_eq!(super::main_object_file_id_in(unset), None);
        let unset = "fileFormatVersion: 2\nNativeFormatImporter:\n  mainObjectFileID: -1\n";
        assert_eq!(super::main_object_file_id_in(unset), None);
    }

    #[test]
    fn a_controller_without_a_named_main_object_has_its_conventional_one() {
        let text = "%YAML 1.1\n--- !u!1101 &-6770969529484014324\nAnimatorStateTransition:\n--- !u!1102 &-8021527611943241081\nAnimatorState:\n--- !u!91 &9100000\nAnimatorController:\n";
        assert_eq!(super::conventional_main_file_id(text), Some(9100000));
        assert_eq!(
            super::conventional_main_file_id("--- !u!1102 &5\nAnimatorState:\n"),
            None
        );
    }

    #[test]
    fn peeks_texture_meta_shape_including_cookie_light_type() {
        use crate::texture::TextureShape;
        assert_eq!(
            super::peek_texture_meta_shape_in(
                "fileFormatVersion: 2\nTextureImporter:\n  textureType: 0\n  textureShape: 2\n"
            ),
            Some(TextureShape::Cube)
        );
        assert_eq!(
            super::peek_texture_meta_shape_in(
                "fileFormatVersion: 2\nTextureImporter:\n  textureType: 1\n  textureShape: 4\n"
            ),
            Some(TextureShape::Texture2DArray)
        );
        assert_eq!(
            super::peek_texture_meta_shape_in(
                "fileFormatVersion: 2\nTextureImporter:\n  textureType: 10\n  textureShape: 8\n"
            ),
            Some(TextureShape::Texture3D)
        );
        // Cookie textures follow cookieLightType (Point = 2 -> Cube, else Texture2D).
        assert_eq!(
            super::peek_texture_meta_shape_in(
                "fileFormatVersion: 2\nTextureImporter:\n  textureType: 4\n  textureShape: 2\n  cookieLightType: 0\n"
            ),
            Some(TextureShape::Texture2D)
        );
        assert_eq!(
            super::peek_texture_meta_shape_in(
                "fileFormatVersion: 2\nTextureImporter:\n  textureType: 4\n  textureShape: 1\n  cookieLightType: 2\n"
            ),
            Some(TextureShape::Cube)
        );
        // GUID-only meta defaults to Texture2D; another importer section falls back.
        assert_eq!(
            super::peek_texture_meta_shape_in("fileFormatVersion: 2\nguid: abcdef\n"),
            Some(TextureShape::Texture2D)
        );
        assert_eq!(
            super::peek_texture_meta_shape_in(
                "fileFormatVersion: 2\nguid: abcdef\nScriptedImporter:\n  userData:\n"
            ),
            None
        );
    }

    #[test]
    fn peeks_yaml_main_object_across_single_multi_nested_and_invalid_cases() {
        use super::{MainObjectHeader, MainObjectPeek};

        // Explicit mainObjectFileID picks the second document and ignores nested m_Script fields.
        let multi = "\u{FEFF}%YAML 1.1\r\n%TAG !u! tag:unity3d.com,2011:\r\n--- !u!114 &101\r\nMonoBehaviour:\r\n  m_Script: {fileID: 11500000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\r\n  m_Name: Sub\r\n--- !u!114 &202\r\nMonoBehaviour:\r\n  nested:\r\n    m_Script: {fileID: 11500000, guid: ffffffffffffffffffffffffffffffff, type: 3}\r\n  m_Script: {fileID: 11500000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 3}\r\n  m_Name: Main\r\n";
        assert_eq!(
            super::peek_yaml_main_object(multi, Some(202), "Main"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 202,
                script_guid: Some("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".to_string()),
                script_file_id: 11500000,
            })
        );

        // Unset mainObjectFileID prefers MonoBehaviour over Material.
        let priority = "%YAML 1.1\n--- !u!21 &101\nMaterial:\n  m_Name: SubMat\n--- !u!114 &202\nMonoBehaviour:\n  m_Script: {fileID: 11500000, guid: cccccccccccccccccccccccccccccccc, type: 3}\n  m_Name: Other\n";
        assert_eq!(
            super::peek_yaml_main_object(priority, None, "AssetName"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 202,
                script_guid: Some("cccccccccccccccccccccccccccccccc".to_string()),
                script_file_id: 11500000,
            })
        );

        // Unset mainObjectFileID with two MonoBehaviours prefers the one matching filename stem.
        assert_eq!(
            super::peek_yaml_main_object(multi, None, "Main"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 202,
                script_guid: Some("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".to_string()),
                script_file_id: 11500000,
            })
        );

        // Unset mainObjectFileID with neither class in priority list picks smallest class ID.
        let fallback = "%YAML 1.1\n--- !u!74 &101\nAnimationClip:\n  m_Name: Clip\n--- !u!43 &202\nMesh:\n  m_Name: Mesh\n";
        assert_eq!(
            super::peek_yaml_main_object(fallback, None, "Either"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 43,
                file_id: 202,
                script_guid: None,
                script_file_id: 0,
            })
        );

        // Block-style and multi-line flow m_Script + stripped doc skipped.
        let block = "%YAML 1.1\n--- !u!114 &99 stripped\nMonoBehaviour:\n  m_Script: {fileID: 11500000, guid: 11111111111111111111111111111111, type: 3}\n--- !u!114 &-500\nMonoBehaviour:\n  m_Script:\n    fileID: 12001\n    guid: 0000000000000000e000000000000000\n  m_Name: 'Skin'\n";
        assert_eq!(
            super::peek_yaml_main_object(block, None, "Skin"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: -500,
                script_guid: Some("0000000000000000e000000000000000".to_string()),
                script_file_id: 12001,
            })
        );

        let wrapped = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {fileID: 11500000,\n    guid: dddddddddddddddddddddddddddddddd, type: 3}\n";
        assert_eq!(
            super::peek_yaml_main_object(wrapped, Some(11400000), "Wrapped"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400000,
                script_guid: Some("dddddddddddddddddddddddddddddddd".to_string()),
                script_file_id: 11500000,
            })
        );

        // Malformed and empty YAML report EmptyOrInvalid.
        assert_eq!(
            super::peek_yaml_main_object("not valid yaml ::: [", None, "Bad"),
            MainObjectPeek::EmptyOrInvalid
        );
        assert_eq!(
            super::peek_yaml_main_object("", None, "Empty"),
            MainObjectPeek::EmptyOrInvalid
        );
    }

    use super::*;

    #[test]
    fn reads_the_importer_from_an_assets_meta_file() {
        let dir = std::env::temp_dir().join(format!("unbound-meta-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let tree = dir.join("Tree.st9");
        std::fs::write(&tree, [0xff, 0xfe, 0x00]).unwrap();
        std::fs::write(
            dir.join("Tree.st9.meta"),
            format!("fileFormatVersion: 2\nScriptedImporter:\n  script: {{fileID: 12405, guid: {BUILTIN_SCRIPT_GUID}, type: 0}}\n"),
        )
        .unwrap();
        assert_eq!(
            scripted_importer_of(&tree),
            Some((BUILTIN_SCRIPT_GUID.to_string(), 12405))
        );
        // Without a meta, or with an importer Unbound reproduces by file type.
        assert_eq!(scripted_importer_of(&dir.join("Missing.st9")), None);
        let sheet = dir.join("Style.uss");
        std::fs::write(&sheet, "a {}").unwrap();
        std::fs::write(
            dir.join("Style.uss.meta"),
            format!("fileFormatVersion: 2\nScriptedImporter:\n  script: {{fileID: 12385, guid: {BUILTIN_SCRIPT_GUID}, type: 0}}\n"),
        )
        .unwrap();
        assert_eq!(scripted_importer_of(&sheet), None);
        let data = dir.join("Thing.probedata");
        std::fs::write(&data, "x").unwrap();
        std::fs::write(
            dir.join("Thing.probedata.meta"),
            "fileFormatVersion: 2\nScriptedImporter:\n  script: {fileID: 11500000, guid: 4dd1a3e1c2b5a4b4aa7e8b1c3b1e5d00, type: 3}\n",
        )
        .unwrap();
        assert_eq!(
            scripted_importer_of(&data),
            Some(("4dd1a3e1c2b5a4b4aa7e8b1c3b1e5d00".to_string(), 11500000))
        );
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn runs_project_importers_and_the_editors_scripted_ones_it_implements() {
        assert!(runs_as_scripted_importer(BUILTIN_SCRIPT_GUID, 12405));
        // The Editor's style sheet importer (`.uss`): Unbound imports those by file type.
        assert!(!runs_as_scripted_importer(BUILTIN_SCRIPT_GUID, 12385));
        assert!(runs_as_scripted_importer(
            "4dd1a3e1c2b5a4b4aa7e8b1c3b1e5d00",
            11500000
        ));
        assert!(!runs_as_scripted_importer(
            "4dd1a3e1c2b5a4b4aa7e8b1c3b1e5d00",
            12405
        ));
    }

    fn importer_of(text: &str) -> Value {
        let meta = unbound_yaml::parse_value(text).unwrap();
        importer(&meta, "ModelImporter").clone()
    }

    #[test]
    fn reads_the_legacy_table() {
        let imp = importer_of(
            "fileFormatVersion: 2\nModelImporter:\n  fileIDToRecycleName:\n    100000: //RootNode\n    100002: eye_l\n    4300000: aisberg\n    2100000: lambert1\n  serializedVersion: 19\n",
        );
        let table = FileIdTable::read(&imp);
        assert!(table.legacy);
        assert_eq!(table.entries.len(), 4);
        assert_eq!(table.find(class::GAME_OBJECT, "eye_l").next(), Some(100002));
        assert_eq!(table.find(class::MESH, "aisberg").next(), Some(4300000));
        assert_eq!(
            table.find(class::MATERIAL, "lambert1").next(),
            Some(2100000)
        );
    }

    #[test]
    fn reads_the_internal_id_table() {
        let imp = importer_of(
            "ModelImporter:\n  internalIDToNameTable:\n  - first:\n      1: 919132149155446097\n    second: //RootNode\n  - first:\n      43: -2413806693520163455\n    second: Cube\n  externalObjects: {}\n",
        );
        let table = FileIdTable::read(&imp);
        assert!(!table.legacy);
        assert_eq!(
            table.find(class::GAME_OBJECT, "//RootNode").next(),
            Some(919132149155446097)
        );
        assert_eq!(
            table.find(class::MESH, "Cube").next(),
            Some(-2413806693520163455)
        );
    }

    #[test]
    fn allocates_listed_then_free_ids() {
        let imp = importer_of(
            "ModelImporter:\n  fileIDToRecycleName:\n    4300000: a\n    4300002: a\n    4300004: b\n",
        );
        let table = FileIdTable::read(&imp);
        let mut ids = FileIdAllocator::new(&table);
        assert_eq!(
            ids.id(class::MESH, "a", None),
            (4300000, FileIdSource::Meta)
        );
        assert_eq!(
            ids.id(class::MESH, "a", None),
            (4300002, FileIdSource::Meta)
        );
        // A third "a" and an unlisted "c" get the first free legacy IDs.
        assert_eq!(
            ids.id(class::MESH, "a", None),
            (4300006, FileIdSource::Derived)
        );
        assert_eq!(
            ids.id(class::MESH, "c", None),
            (4300008, FileIdSource::Derived)
        );
        assert_eq!(
            ids.id(class::MESH, "b", None),
            (4300004, FileIdSource::Meta)
        );
        assert_eq!(
            ids.id(class::MESH, "d", Some(7)),
            (7, FileIdSource::Derived)
        );
    }

    #[test]
    fn peeks_yaml_with_non_utf8_bytes_comments_and_trailing_spaces() {
        // Corrupt non-UTF-8 binary .asset without a valid SerializedFile header -> EmptyOrInvalid.
        let dir = std::env::temp_dir().join(format!("unbound-meta-bin-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let corrupt = dir.join("Corrupt.asset");
        std::fs::write(&corrupt, [0xFF, 0xFE, 0x00, 0x80, 0x99, 0xAB, 0xCD]).unwrap();
        assert_eq!(peek_main_object(&corrupt), MainObjectPeek::EmptyOrInvalid);

        // Valid YAML with a stray non-UTF-8 byte in a comment still resolves its main object.
        let mut yaml_with_bad_utf8 = Vec::new();
        yaml_with_bad_utf8
            .extend_from_slice(b"%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:   \n  # stray ");
        yaml_with_bad_utf8.push(0xFF);
        yaml_with_bad_utf8.extend_from_slice(
            b"\n  m_Script: {fileID: 11500000, guid: aabbccddeeff00112233445566778899, type: 3} # inline\n  m_Name: Ok\n",
        );
        let stray = dir.join("Stray.asset");
        std::fs::write(&stray, &yaml_with_bad_utf8).unwrap();
        assert_eq!(
            peek_main_object(&stray),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400000,
                script_guid: Some("aabbccddeeff00112233445566778899".into()),
                script_file_id: 11500000,
            })
        );
        std::fs::remove_dir_all(&dir).unwrap();

        // Blank/whitespace-only and comment lines inside a block m_Script mapping must not end it.
        let block_with_blanks = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour: \n  m_Script:\n    fileID: 11500000\n  \n    # comment\n    guid: 11223344556677889900aabbccddeeff\n  m_Name: Block\n";
        assert_eq!(
            peek_yaml_main_object(block_with_blanks, Some(11400000), "Block"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400000,
                script_guid: Some("11223344556677889900aabbccddeeff".into()),
                script_file_id: 11500000,
            })
        );

        // Inline comments on m_Script:, block fileID/guid, quoted flow GUIDs, and invalid fileID.
        let block_inline_comments = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: # plugin script\n    fileID: -1902389345 # md4 id\n    guid: \"1234567890abcdef1234567890abcdef\" # dll guid\n  m_Name: Commented\n";
        assert_eq!(
            peek_yaml_main_object(block_inline_comments, None, "Commented"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400000,
                script_guid: Some("1234567890abcdef1234567890abcdef".into()),
                script_file_id: -1902389345,
            })
        );

        let quoted_flow = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {fileID: 19283746, guid: \"abcdef0123456789abcdef0123456789\", type: 3}\n";
        assert_eq!(
            peek_yaml_main_object(quoted_flow, None, "QuotedFlow"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400000,
                script_guid: Some("abcdef0123456789abcdef0123456789".into()),
                script_file_id: 19283746,
            })
        );

        let bad_block_file_id = "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script:\n    fileID: not_a_number\n    guid: 1234567890abcdef1234567890abcdef\n";
        assert_eq!(
            peek_yaml_main_object(bad_block_file_id, None, "BadId"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400000,
                script_guid: Some("1234567890abcdef1234567890abcdef".into()),
                script_file_id: 0,
            })
        );
    }

    #[test]
    fn parse_summary_matches_individual_meta_readers() {
        let dir = std::env::temp_dir().join(format!("unbound-meta-summary-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let scripted = dir.join("Graph.shadergraph");
        let scripted_meta = "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nimporterOverride:\n  nativeImporterType: 2089858483\n  scriptedImporterType:\n    Hash: aabbccddeeff00112233445566778899\nScriptedImporter:\n  script: {fileID: 11500000, guid: 99887766554433221100ffeeddccbbaa, type: 3}\n";
        std::fs::write(&scripted, "").unwrap();
        std::fs::write(format!("{}.meta", scripted.display()), scripted_meta).unwrap();
        let summary = parse_summary(scripted_meta);
        assert_eq!(summary.scripted_importer, scripted_importer_of(&scripted));
        assert_eq!(
            summary.has_importer_override,
            has_importer_override(&scripted)
        );
        assert_eq!(
            summary.importer_override_hash,
            importer_override_hash(&scripted)
        );
        assert_eq!(summary.main_object_file_id, main_object_file_id(&scripted));
        assert!(summary.has_importer_override);
        assert_eq!(
            summary.importer_override_hash.as_deref(),
            Some("aabbccddeeff00112233445566778899")
        );

        let native = dir.join("Mat.mat");
        let native_meta = "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nNativeFormatImporter:\n  mainObjectFileID: 2100000\n";
        std::fs::write(&native, "").unwrap();
        std::fs::write(format!("{}.meta", native.display()), native_meta).unwrap();
        let summary = parse_summary(native_meta);
        assert_eq!(summary.scripted_importer, None);
        assert!(!summary.has_importer_override);
        assert_eq!(summary.importer_override_hash, None);
        assert_eq!(summary.main_object_file_id, Some(2100000));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn peek_main_object_skips_large_yaml_bodies_and_binary_payloads() {
        let dir =
            std::env::temp_dir().join(format!("unbound-meta-peek-fast-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        // 1. Multi-doc YAML with a large body in doc 1 before doc 2 (matches file stem).
        let mut yaml = String::from(
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400001\nMonoBehaviour:\n  m_Name: Helper\n  m_Script: {fileID: 11500000, guid: 11111111111111111111111111111111, type: 3}\n  m_Curve:\n",
        );
        for i in 0..4000 {
            yaml.push_str(&format!("  - time: {i}\n    value: 1.5\n"));
        }
        yaml.push_str(
            "--- !u!114 &11400002\nMonoBehaviour:\n  m_Name: Target\n  m_Script: {fileID: 11500000, guid: 22222222222222222222222222222222, type: 3}\n",
        );
        let multi = dir.join("Target.asset");
        std::fs::write(&multi, yaml.as_bytes()).unwrap();
        assert_eq!(
            peek_main_object(&multi),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400002,
                script_guid: Some("22222222222222222222222222222222".into()),
                script_file_id: 11500000,
            })
        );

        // 1b. Stale/unmatched mainObjectFileID in .meta falls back to full scan without losing
        // file_stem matching or MonoBehaviour m_Script references.
        let stale_meta = dir.join("Target.asset.meta");
        std::fs::write(
            &stale_meta,
            "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nNativeFormatImporter:\n  mainObjectFileID: 99999999\n",
        )
        .unwrap();
        assert_eq!(
            peek_main_object(&multi),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400002,
                script_guid: Some("22222222222222222222222222222222".into()),
                script_file_id: 11500000,
            })
        );
        assert_eq!(
            peek_yaml_main_object(&yaml, Some(99999999), "Target"),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 114,
                file_id: 11400002,
                script_guid: Some("22222222222222222222222222222222".into()),
                script_file_id: 11500000,
            })
        );
        let _ = std::fs::remove_file(&stale_meta);

        // 2. NUL byte inside the skipped body still reports EmptyOrInvalid.
        let mut bad_yaml = Vec::from(
            b"%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: Bad\n  m_Padding: " as &[u8],
        );
        bad_yaml.extend_from_slice(&vec![b'a'; 1024]);
        bad_yaml.push(0);
        bad_yaml.extend_from_slice(b"\n");
        let bad_path = dir.join("Bad.mat");
        std::fs::write(&bad_path, &bad_yaml).unwrap();
        assert_eq!(peek_main_object(&bad_path), MainObjectPeek::EmptyOrInvalid);

        // 3. Binary v22 SerializedFile with a 1 MiB payload after metadata: prefix read succeeds.
        let mut meta = Vec::new();
        meta.extend_from_slice(b"6000.0.71f1\0");
        meta.extend_from_slice(&5u32.to_le_bytes()); // target platform
        meta.push(0); // enable_type_tree = false
        meta.extend_from_slice(&1u32.to_le_bytes()); // 1 type
        meta.extend_from_slice(&1120i32.to_le_bytes()); // LightingDataAsset class_id
        meta.push(0); // is_stripped
        meta.extend_from_slice(&(-1i16).to_le_bytes()); // script_type_index
        meta.extend_from_slice(&[0u8; 16]); // old_type_hash
        meta.extend_from_slice(&1u32.to_le_bytes()); // 1 object
        while !meta.len().is_multiple_of(4) {
            meta.push(0);
        }
        meta.extend_from_slice(&112000000i64.to_le_bytes()); // path_id
        meta.extend_from_slice(&0u64.to_le_bytes()); // byte_start
        meta.extend_from_slice(&(1024u32 * 1024).to_le_bytes()); // byte_size = 1 MiB
        meta.extend_from_slice(&0u32.to_le_bytes()); // type_index
        meta.extend_from_slice(&0u32.to_le_bytes()); // script_types
        meta.extend_from_slice(&0u32.to_le_bytes()); // externals
        meta.extend_from_slice(&0u32.to_le_bytes()); // ref_types
        meta.push(0); // user_information

        let header_and_meta = 48usize + meta.len();
        let data_offset = header_and_meta.next_multiple_of(16) as u64;
        let payload_len = 1024usize * 1024;
        let file_size = data_offset + payload_len as u64;
        let mut bin = Vec::with_capacity(file_size as usize);
        bin.extend_from_slice(&0u32.to_be_bytes());
        bin.extend_from_slice(&0u32.to_be_bytes());
        bin.extend_from_slice(&22u32.to_be_bytes()); // version 22
        bin.extend_from_slice(&0u32.to_be_bytes());
        bin.push(0); // little-endian
        bin.extend_from_slice(&[0u8; 3]);
        bin.extend_from_slice(&(meta.len() as u32).to_be_bytes());
        bin.extend_from_slice(&file_size.to_be_bytes());
        bin.extend_from_slice(&data_offset.to_be_bytes());
        bin.extend_from_slice(&0u64.to_be_bytes());
        bin.extend_from_slice(&meta);
        bin.resize(data_offset as usize + payload_len, 0xCC);
        let bin_path = dir.join("LightingData.asset");
        std::fs::write(&bin_path, &bin).unwrap();
        assert_eq!(
            peek_main_object(&bin_path),
            MainObjectPeek::Found(MainObjectHeader {
                class_id: 1120,
                file_id: 112000000,
                script_guid: None,
                script_file_id: 0,
            })
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}
