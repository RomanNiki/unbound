//! The Editor's own resources (`Data/Resources/unity editor resources`), where UI Toolkit's default
//! theme, its images and fonts live (`EditorGUIUtility.Load` paths such as
//! `StyleSheets/Generated/Default.tss.asset`). Objects are read by their type trees and handed to
//! the managed side as JSON, references as `{fileID, guid}` with the built-in GUIDs of the files.
//! The install's other built-in resource files (`unity default resources`, `unity_builtin_extra`)
//! are read the same way, by their built-in GUID and an object's file id.
use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use serde_json::{Map as JsonMap, Value as Json, json};
use std::collections::{BTreeMap, BTreeSet, HashMap, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use unbound_assets::serialized::SerializedFile;
use unbound_project::assetdb::AssetDb;
use unbound_yaml::Value;

/// The GUID references into `unity editor resources` use.
pub const EDITOR_GUID: &str = "0000000000000000d000000000000000";
/// `unity default resources` (built-in MonoScripts, fonts).
pub const DEFAULT_GUID: &str = "0000000000000000e000000000000000";
/// `unity_builtin_extra`.
pub const EXTRA_GUID: &str = "0000000000000000f000000000000000";

/// Relative path under `<Data>/` where standalone builds store the baked UI Toolkit default theme
/// subset extracted from `unity editor resources` at build time.
pub const BAKED_UI_THEME_REL_PATH: &str = "Resources/ui_default_theme.bin";
const BAKED_EDITOR_RESOURCES_MAGIC: &[u8; 4] = b"UER1";
const MAX_BAKED_EDITOR_RESOURCES_BYTES: usize = 64 * 1024 * 1024;

#[derive(Serialize, Deserialize)]
struct BakedEditorResourcesData {
    /// Lower-case container path -> `(path_id, class_id)`.
    paths: BTreeMap<String, (i64, i32)>,
    /// `path_id` -> `{ "classId": i32, "fields": { ... } }`.
    objects: BTreeMap<i64, Json>,
}

struct BakedEditorResources {
    paths: HashMap<String, (i64, i32)>,
    objects: HashMap<i64, Json>,
    names: OnceLock<HashMap<String, (i64, i32)>>,
}

struct EditorResources {
    file: SerializedFile<'static>,
    /// Lower-case container path → path id.
    container: HashMap<String, i64>,
    /// Lower-case file name without its extension → path id (the first path in sorted order).
    names: OnceLock<HashMap<String, i64>>,
}

enum ResourceSource {
    Installed(EditorResources),
    Baked(BakedEditorResources),
}

fn resources(unity_data: &Path) -> Result<&'static ResourceSource> {
    type Cache = HashMap<PathBuf, Result<&'static ResourceSource, String>>;
    static RESOURCES: OnceLock<Mutex<Cache>> = OnceLock::new();
    let mut map = RESOURCES
        .get_or_init(Default::default)
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    let entry =
        map.entry(unity_data.to_path_buf())
            .or_insert_with(|| match load_source(unity_data) {
                Ok(src) => Ok(Box::leak(Box::new(src))),
                Err(e) => Err(format!("{e:#}")),
            });
    match entry {
        Ok(src) => Ok(*src),
        Err(e) => Err(anyhow::anyhow!("unity editor resources: {e}")),
    }
}

fn load_source(unity_data: &Path) -> Result<ResourceSource> {
    let installed_path = unity_data.join("Resources/unity editor resources");
    if installed_path.is_file() {
        return Ok(ResourceSource::Installed(load(&installed_path)?));
    }
    let baked_path = unity_data.join(BAKED_UI_THEME_REL_PATH);
    if baked_path.is_file() {
        let bytes = std::fs::read(&baked_path)
            .with_context(|| format!("reading {}", baked_path.display()))?;
        let raw = unbound_bundle::udoc::decompress_lz4_envelope(
            BAKED_EDITOR_RESOURCES_MAGIC,
            &bytes,
            MAX_BAKED_EDITOR_RESOURCES_BYTES,
        )
        .with_context(|| format!("decoding {}", baked_path.display()))?;
        let parsed: BakedEditorResourcesData = serde_json::from_slice(&raw)
            .with_context(|| format!("parsing {}", baked_path.display()))?;
        return Ok(ResourceSource::Baked(BakedEditorResources {
            paths: parsed.paths.into_iter().collect(),
            objects: parsed.objects.into_iter().collect(),
            names: OnceLock::new(),
        }));
    }
    load(&installed_path).map(ResourceSource::Installed)
}

fn load(path: &Path) -> Result<EditorResources> {
    let file = std::fs::File::open(path).with_context(|| format!("opening {}", path.display()))?;
    // Mapped once for the process: the file is large and only a few objects are read.
    let map = unsafe { memmap2::Mmap::map(&file) }?;
    let data: &'static [u8] = Box::leak(Box::new(map));
    let file = SerializedFile::parse(data)?;
    let mut container = HashMap::new();
    if let Some(bundle) = file.objects.iter().find(|o| o.class_id == 142) {
        let value = file.read(bundle.path_id)?;
        if let Some(entries) = value.get("m_Container").and_then(Value::as_seq) {
            for entry in entries {
                let key = entry.get("first").and_then(Value::as_str);
                let id = entry
                    .path("second.asset.m_PathID")
                    .and_then(Value::as_str)
                    .and_then(|s| s.parse::<i64>().ok());
                if let (Some(key), Some(id)) = (key, id) {
                    container.insert(key.to_lowercase(), id);
                }
            }
        }
    }
    Ok(EditorResources {
        file,
        container,
        names: OnceLock::new(),
    })
}

/// The resources by bare name: every path's file name without its extension, as the Editor's
/// `EditorGUIUtility.Load` finds a resource named without its folder (`toggle on` is
/// `builtin skins/darkskin/images/toggle on.png`). A name several paths share takes the first path
/// in sorted order (which of them the Editor takes is unmeasured).
fn name_index(r: &EditorResources) -> &HashMap<String, i64> {
    r.names.get_or_init(|| {
        let mut paths: Vec<(&String, &i64)> = r.container.iter().collect();
        paths.sort();
        let mut names = HashMap::new();
        for (path, &id) in paths {
            let file = path.rsplit('/').next().unwrap_or(path);
            let stem = file.rsplit_once('.').map_or(file, |(stem, _)| stem);
            names.entry(stem.to_string()).or_insert(id);
        }
        names
    })
}

/// The resource a bare name names (case-insensitively, without folder or extension):
/// `{pathId, classId}` or null.
pub fn find_by_name(unity_data: &Path, name: &str) -> Result<Json> {
    let key = name.to_lowercase();
    match resources(unity_data)? {
        ResourceSource::Installed(r) => Ok(match name_index(r).get(&key) {
            Some(&id) => {
                let class_id = r.file.info(id).map(|o| o.class_id).unwrap_or(0);
                json!({ "pathId": id, "classId": class_id })
            }
            None => Json::Null,
        }),
        ResourceSource::Baked(b) => {
            let names = b.names.get_or_init(|| {
                let mut paths: Vec<(&String, &(i64, i32))> = b.paths.iter().collect();
                paths.sort_by(|a, b| a.0.cmp(b.0));
                let mut out = HashMap::new();
                for (path, &pair) in paths {
                    let file = path.rsplit('/').next().unwrap_or(path);
                    let stem = file.rsplit_once('.').map_or(file, |(stem, _)| stem);
                    out.entry(stem.to_string()).or_insert(pair);
                }
                out
            });
            Ok(match names.get(&key) {
                Some(&(id, class_id)) => json!({ "pathId": id, "classId": class_id }),
                None => Json::Null,
            })
        }
    }
}

/// The object a resource path names: `{pathId, classId}` or null.
pub fn find(unity_data: &Path, path: &str) -> Result<Json> {
    let key = path.replace('\\', "/").to_lowercase();
    match resources(unity_data)? {
        ResourceSource::Installed(r) => Ok(match r.container.get(&key) {
            Some(&id) => {
                let class_id = r.file.info(id).map(|o| o.class_id).unwrap_or(0);
                json!({ "pathId": id, "classId": class_id })
            }
            None => Json::Null,
        }),
        ResourceSource::Baked(b) => Ok(match b.paths.get(&key) {
            Some(&(id, class_id)) => json!({ "pathId": id, "classId": class_id }),
            None => Json::Null,
        }),
    }
}

/// An object's fields as JSON (scalars as strings, byte arrays as hex, references as `{fileID, guid}`).
pub fn object(unity_data: &Path, path_id: i64) -> Result<Json> {
    match resources(unity_data)? {
        ResourceSource::Installed(r) => object_of(&r.file, path_id, EDITOR_GUID),
        ResourceSource::Baked(b) => b
            .objects
            .get(&path_id)
            .cloned()
            .with_context(|| format!("baked editor resource object {path_id} not found")),
    }
}

/// An object of an installed built-in resource file by its built-in `guid` and `file_id`:
/// `{classId, fields}` as [`object`] answers it, references within the file carrying that file's
/// GUID. The Editor's resources (`0000000000000000d000000000000000`) answer exactly as by path id;
/// `unity default resources` (`…e000…`) and `unity_builtin_extra` (`…f000…`) are found through the
/// serialized-file routing the other built-in readers use. Any other GUID, a missing file or a
/// missing object is an error naming it.
pub fn builtin_object(db: &AssetDb, unity_data: &Path, guid: &str, file_id: i64) -> Result<Json> {
    if guid.eq_ignore_ascii_case(EDITOR_GUID) {
        return object(unity_data, file_id);
    }
    let self_guid = if guid.eq_ignore_ascii_case(DEFAULT_GUID) {
        DEFAULT_GUID
    } else if guid.eq_ignore_ascii_case(EXTRA_GUID) {
        EXTRA_GUID
    } else {
        anyhow::bail!(
            "`{guid}` is not a built-in resource file (unity editor resources, unity default \
             resources or unity_builtin_extra)"
        );
    };
    let path = crate::lighting::serialized_file(db, unity_data, self_guid)?;
    let file = builtin_file(&path)?;
    object_of(file, file_id, self_guid)
        .with_context(|| format!("built-in object {file_id} of {}", path.display()))
}

/// A built-in resource file, mapped and parsed once for the process (the files are large and only
/// a few objects are read). A file that cannot be read stays an error for the process.
pub(crate) fn builtin_file(path: &Path) -> Result<&'static SerializedFile<'static>> {
    type Files = HashMap<PathBuf, Result<&'static SerializedFile<'static>, String>>;
    static FILES: OnceLock<Mutex<Files>> = OnceLock::new();
    let mut files = FILES
        .get_or_init(Default::default)
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    files
        .entry(path.to_path_buf())
        .or_insert_with(|| map_builtin_file(path).map_err(|e| format!("{e:#}")))
        .clone()
        .map_err(|e| anyhow::anyhow!("{e}"))
}

fn map_builtin_file(path: &Path) -> Result<&'static SerializedFile<'static>> {
    let handle =
        std::fs::File::open(path).with_context(|| format!("opening {}", path.display()))?;
    let map = unsafe { memmap2::Mmap::map(&handle) }
        .with_context(|| format!("mapping {}", path.display()))?;
    let data: &'static [u8] = Box::leak(Box::new(map));
    let file =
        SerializedFile::parse(data).with_context(|| format!("reading {}", path.display()))?;
    let file: &'static SerializedFile<'static> = Box::leak(Box::new(file));
    Ok(file)
}

/// An object of `file` as `{classId, fields}`, references with `m_FileID` 0 carrying `self_guid`.
fn object_of(file: &SerializedFile, path_id: i64, self_guid: &str) -> Result<Json> {
    let info = file.info(path_id)?;
    let value = file.read(path_id)?;
    let externals: Vec<String> = file
        .externals
        .iter()
        .map(|e| guid_of_external(&e.path).to_string())
        .collect();
    Ok(json!({ "classId": info.class_id, "fields": to_json(&value, &externals, self_guid) }))
}

/// The raw bytes of a font's `m_FontData`.
pub fn font_data(unity_data: &Path, path_id: i64) -> Result<Vec<u8>> {
    match resources(unity_data)? {
        ResourceSource::Installed(r) => {
            let value = r.file.read(path_id)?;
            let hex = value
                .get("m_FontData")
                .and_then(Value::as_str)
                .context("the object has no font data")?;
            decode_hex_bytes(hex)
        }
        ResourceSource::Baked(b) => {
            let obj = b
                .objects
                .get(&path_id)
                .with_context(|| format!("baked editor resource font {path_id} not found"))?;
            let hex = obj
                .get("fields")
                .and_then(|f| f.get("m_FontData"))
                .and_then(Json::as_str)
                .context("the baked object has no font data")?;
            decode_hex_bytes(hex)
        }
    }
}

fn decode_hex_bytes(hex: &str) -> Result<Vec<u8>> {
    let bytes = hex.as_bytes();
    if !bytes.len().is_multiple_of(2) {
        anyhow::bail!("bad font data: odd hex length");
    }
    let mut out = Vec::with_capacity(bytes.len() / 2);
    for pair in bytes.chunks_exact(2) {
        let s = std::str::from_utf8(pair).context("bad font data: non-utf8 hex")?;
        out.push(u8::from_str_radix(s, 16).context("bad font data")?);
    }
    Ok(out)
}

/// The OS font family names listed in a font's `m_FontNames` (used by OS-referenced Editor fonts
/// such as `System Warning` or `System Normal Bold` that carry no embedded glyph data).
pub fn font_names(unity_data: &Path, path_id: i64) -> Result<Vec<String>> {
    match resources(unity_data)? {
        ResourceSource::Installed(r) => {
            let value = r.file.read(path_id)?;
            let Some(seq) = value.get("m_FontNames").and_then(Value::as_seq) else {
                return Ok(Vec::new());
            };
            Ok(seq
                .iter()
                .filter_map(|v| v.as_str().map(str::to_string))
                .collect())
        }
        ResourceSource::Baked(b) => {
            let Some(arr) = b
                .objects
                .get(&path_id)
                .and_then(|o| o.get("fields"))
                .and_then(|f| f.get("m_FontNames"))
                .and_then(Json::as_array)
            else {
                return Ok(Vec::new());
            };
            Ok(arr
                .iter()
                .filter_map(|v| v.as_str().map(str::to_string))
                .collect())
        }
    }
}

/// Extracts a compact LZ4-compressed `UER1` subset of `unity editor resources` containing the
/// transitive closure of `root_paths` (including internal `EDITOR_GUID` object references and
/// UI Toolkit StyleSheet `ResourcePath` + `@2x` assets) so standalone players can resolve
/// `unity-theme://default` without an installed Unity Editor.
pub fn export_baked_subset(unity_data: &Path, root_paths: &[&str]) -> Result<Vec<u8>> {
    let mut paths: BTreeMap<String, (i64, i32)> = BTreeMap::new();
    let mut objects: BTreeMap<i64, Json> = BTreeMap::new();
    let mut path_queue: VecDeque<String> = VecDeque::new();
    let mut seen_paths: BTreeSet<String> = BTreeSet::new();
    let mut id_queue: VecDeque<i64> = VecDeque::new();
    let mut seen_ids: BTreeSet<i64> = BTreeSet::new();

    for &p in root_paths {
        let key = p.replace('\\', "/").to_lowercase();
        if seen_paths.insert(key.clone()) {
            path_queue.push_back(key);
        }
    }

    loop {
        while let Some(path_key) = path_queue.pop_front() {
            let found = find(unity_data, &path_key)?;
            let Some(id) = found.get("pathId").and_then(Json::as_i64) else {
                continue;
            };
            let class_id = found.get("classId").and_then(Json::as_i64).unwrap_or(0) as i32;
            paths.insert(path_key, (id, class_id));
            if id != 0 && seen_ids.insert(id) {
                id_queue.push_back(id);
            }
        }
        let Some(id) = id_queue.pop_front() else {
            break;
        };
        let Ok(obj) = object(unity_data, id) else {
            continue;
        };
        collect_editor_refs_from_json(&obj, &mut seen_ids, &mut id_queue);
        collect_stylesheet_resource_paths(&obj, &mut seen_paths, &mut path_queue);
        objects.insert(id, obj);
    }

    let payload = serde_json::to_vec(&BakedEditorResourcesData { paths, objects })?;
    unbound_bundle::udoc::compress_lz4_envelope(BAKED_EDITOR_RESOURCES_MAGIC, &payload)
}

fn collect_editor_refs_from_json(val: &Json, seen: &mut BTreeSet<i64>, queue: &mut VecDeque<i64>) {
    match val {
        Json::Array(arr) => {
            for item in arr {
                collect_editor_refs_from_json(item, seen, queue);
            }
        }
        Json::Object(map) => {
            if let (Some(fid), Some(guid)) = (
                map.get("fileID").and_then(Json::as_i64),
                map.get("guid").and_then(Json::as_str),
            ) && fid != 0
                && guid.eq_ignore_ascii_case(EDITOR_GUID)
                && seen.insert(fid)
            {
                queue.push_back(fid);
            }
            for v in map.values() {
                collect_editor_refs_from_json(v, seen, queue);
            }
        }
        _ => {}
    }
}

fn collect_stylesheet_resource_paths(
    obj: &Json,
    seen_paths: &mut BTreeSet<String>,
    queue: &mut VecDeque<String>,
) {
    let Some(fields) = obj.get("fields") else {
        return;
    };
    let Some(strings) = fields.get("strings").and_then(Json::as_array) else {
        return;
    };
    let Some(rules) = fields.get("m_Rules").and_then(Json::as_array) else {
        return;
    };
    let mut enqueue_path = |raw: &str| {
        let key = raw.replace('\\', "/").to_lowercase();
        if !key.is_empty() && seen_paths.insert(key.clone()) {
            queue.push_back(key.clone());
        }
        // Also queue `@2x` high-DPI sibling for textures (matching UiResources.ResolveResourcePaths).
        if let Some(dot) = key.rfind('.')
            && !key[..dot].ends_with("@2x")
        {
            let hi = format!("{}@2x{}", &key[..dot], &key[dot..]);
            if seen_paths.insert(hi.clone()) {
                queue.push_back(hi);
            }
        }
    };
    for rule in rules {
        let Some(props) = rule.get("m_Properties").and_then(Json::as_array) else {
            continue;
        };
        for prop in props {
            let Some(vals) = prop.get("m_Values").and_then(Json::as_array) else {
                continue;
            };
            for v in vals {
                // StyleValueType.ResourcePath == 5
                let is_res_path = v.get("m_ValueType").and_then(|vt| {
                    vt.as_str()
                        .and_then(|s| s.parse::<i64>().ok())
                        .or_else(|| vt.as_i64())
                }) == Some(5);
                if !is_res_path {
                    continue;
                }
                let Some(idx) = v.get("valueIndex").and_then(|vi| {
                    vi.as_str()
                        .and_then(|s| s.parse::<usize>().ok())
                        .or_else(|| vi.as_u64().map(|u| u as usize))
                }) else {
                    continue;
                };
                if let Some(res_path) = strings.get(idx).and_then(Json::as_str) {
                    enqueue_path(res_path);
                }
            }
        }
    }
}

fn guid_of_external(path: &str) -> &'static str {
    let lower = path.to_lowercase();
    if lower.ends_with("unity default resources") {
        DEFAULT_GUID
    } else if lower.ends_with("unity_builtin_extra") {
        EXTRA_GUID
    } else if lower.ends_with("unity editor resources") {
        EDITOR_GUID
    } else {
        ""
    }
}

/// `value` as JSON; references with `m_FileID` 0 point into the file itself (`self_guid`), others
/// into its `externals` (GUIDs, `m_FileID` 1 first).
fn to_json(value: &Value, externals: &[String], self_guid: &str) -> Json {
    match value {
        Value::Null => Json::Null,
        Value::Scalar(s) => Json::String(s.clone()),
        Value::Seq(items) => Json::Array(
            items
                .iter()
                .map(|v| to_json(v, externals, self_guid))
                .collect(),
        ),
        Value::Map(map) => {
            if map.0.len() == 2
                && let (Some(file), Some(path)) = (map.get("m_FileID"), map.get("m_PathID"))
            {
                let file: i64 = file.as_str().and_then(|s| s.parse().ok()).unwrap_or(0);
                let path: i64 = path.as_str().and_then(|s| s.parse().ok()).unwrap_or(0);
                if path == 0 {
                    return json!({ "fileID": 0 });
                }
                let guid = if file == 0 {
                    self_guid.to_string()
                } else {
                    externals
                        .get(file as usize - 1)
                        .cloned()
                        .unwrap_or_default()
                };
                return json!({ "fileID": path, "guid": guid });
            }
            let mut out = JsonMap::new();
            for (k, v) in &map.0 {
                out.insert(k.clone(), to_json(v, externals, self_guid));
            }
            Json::Object(out)
        }
    }
}

#[cfg(test)]
mod tests {
    //! Built-in objects by `{guid, fileId}`. The installed-file tests read the resources of the
    //! 6000.0.71f1 install and are skipped without it, or when a file's length is not the length
    //! the expected values were read from; a file of the bound length must read with the bound
    //! embedded version string and object count (a Native asset-state observation of that install,
    //! not a measured API readout). The others are mechanism tests over constructed values or a
    //! missing install.
    use super::*;
    use unbound_yaml::Map;

    /// The bound install files: name, length, embedded version string, object count.
    const BOUND: &[(&str, u64, &str, usize)] = &[
        ("unity default resources", 11_609_424, "6000.0.67f1", 85),
        ("unity_builtin_extra", 162_986_456, "6000.0.71f1", 238),
    ];

    fn installed() -> Option<PathBuf> {
        let Some(data) = unbound_project::install::installed_data("6000.0.71f1") else {
            eprintln!("no 6000.0.71f1 install: skipped");
            return None;
        };
        for &(name, len, version, objects) in BOUND {
            let path = data.join("Resources").join(name);
            let Ok(meta) = std::fs::metadata(&path) else {
                eprintln!("the 6000.0.71f1 install has no {name}: skipped");
                return None;
            };
            if meta.len() != len {
                eprintln!(
                    "the 6000.0.71f1 install's {name} is not the bound file ({} bytes; bound \
                     {len}): skipped",
                    meta.len()
                );
                return None;
            }
            // The bound file is present: reading it is what these tests check, so a read or
            // parse failure, or a header that is not the bound one, fails instead of skipping.
            let file = builtin_file(&path)
                .unwrap_or_else(|e| panic!("the bound {name} cannot be read: {e:#}"));
            assert_eq!(file.unity_version, version, "{name}");
            assert_eq!(file.objects.len(), objects, "{name}");
        }
        Some(data)
    }

    fn get(data: &Path, guid: &str, file_id: i64) -> Result<Json> {
        builtin_object(&AssetDb::default(), data, guid, file_id)
    }

    /// The game skin of `unity default resources` (a GUISkin MonoBehaviour), its script and font
    /// references pointing into that file.
    #[test]
    fn a_default_resources_object_answers_its_fields() {
        let Some(data) = installed() else { return };
        let answer = get(&data, DEFAULT_GUID, 11000).unwrap();
        assert_eq!(answer["classId"], 114);
        let fields = &answer["fields"];
        assert_eq!(fields["m_Name"], "GameSkin");
        assert_eq!(
            fields["m_Script"],
            json!({ "fileID": 12001, "guid": DEFAULT_GUID })
        );
        assert_eq!(
            fields["m_Font"],
            json!({ "fileID": 10102, "guid": DEFAULT_GUID })
        );
        let font = get(&data, DEFAULT_GUID, 10102).unwrap();
        assert_eq!(font["classId"], 128);
        assert_eq!(font["fields"]["m_Name"], "LegacyRuntime");
        let texture = get(&data, DEFAULT_GUID, 11001).unwrap();
        assert_eq!(texture["classId"], 28);
        assert_eq!(texture["fields"]["m_Name"], "box");
    }

    /// `unity_builtin_extra` by its GUID in either case, the material's shader within that file.
    #[test]
    fn a_builtin_extra_object_answers_its_fields() {
        let Some(data) = installed() else { return };
        for guid in [EXTRA_GUID.to_string(), EXTRA_GUID.to_uppercase()] {
            let answer = get(&data, &guid, 10303).unwrap();
            assert_eq!(answer["classId"], 21, "{guid}");
            assert_eq!(answer["fields"]["m_Name"], "Default-Material", "{guid}");
            assert_eq!(
                answer["fields"]["m_Shader"],
                json!({ "fileID": 46, "guid": EXTRA_GUID }),
                "{guid}"
            );
        }
    }

    /// The built-in Materials' records carry the render queue override the install stores, as
    /// text (a Native asset-state observation of the resource files; the managed side reads it
    /// from these records): 3000 and 2000 overrides, -1 for none.
    #[test]
    fn builtin_material_records_carry_their_stored_queue() {
        let Some(data) = installed() else { return };
        for (guid, file_id, name, queue) in [
            (EXTRA_GUID, 10301, "Default-Particle", "-1"),
            (EXTRA_GUID, 10303, "Default-Material", "-1"),
            (EXTRA_GUID, 10304, "Default-Skybox", "-1"),
            (EXTRA_GUID, 10308, "Default-ParticleSystem", "3000"),
            (EXTRA_GUID, 10754, "Sprites-Default", "-1"),
            (EXTRA_GUID, 15302, "SpatialMappingOcclusion", "2000"),
            (EXTRA_GUID, 15303, "SpatialMappingWireframe", "2000"),
            (
                DEFAULT_GUID,
                10756,
                "FrameDebuggerRenderTargetDisplay",
                "-1",
            ),
        ] {
            let answer = get(&data, guid, file_id).unwrap();
            assert_eq!(answer["classId"], 21, "{file_id}");
            assert_eq!(answer["fields"]["m_Name"], name, "{file_id}");
            assert_eq!(answer["fields"]["m_CustomRenderQueue"], queue, "{file_id}");
        }
    }

    /// Resources are found by their bare names, whatever the case: icons and skin images.
    #[test]
    fn resources_are_found_by_bare_name() {
        let Some(data) = installed() else { return };
        for name in ["d_MeshRenderer Icon", "Warning", "toggle on", "_Help"] {
            let found = find_by_name(&data, name).unwrap();
            assert_eq!(found["classId"], 28, "{name}: {found}");
            let texture = object(&data, found["pathId"].as_i64().unwrap()).unwrap();
            assert_eq!(
                texture["fields"]["m_Name"].as_str().map(str::to_lowercase),
                Some(name.to_lowercase()),
                "{name}"
            );
        }
        assert_eq!(find_by_name(&data, "no such icon").unwrap(), Json::Null);
    }

    /// The Editor's resources by GUID answer exactly what the path-id request answers.
    #[test]
    fn the_editor_guid_answers_as_the_path_id_request() {
        let Some(data) = installed() else { return };
        let found = find(&data, "StyleSheets/Generated/Default.tss.asset").unwrap();
        let id = found["pathId"]
            .as_i64()
            .expect("the install's editor resources hold the default theme");
        let by_id = object(&data, id).unwrap();
        for guid in [EDITOR_GUID.to_string(), EDITOR_GUID.to_uppercase()] {
            assert_eq!(get(&data, &guid, id).unwrap(), by_id, "{guid}");
        }
    }

    /// A UXML document of the Editor's resources reads whole: its elements, and the
    /// `[SerializeReference]` attribute data of its managed reference registry, each entry read
    /// with the type tree of the type it names (the first entry is the registry's null entry).
    #[test]
    fn the_toolbar_document_reads_with_its_managed_references() {
        let Some(data) = installed() else { return };
        let found = find(&data, "UXML/Toolbars/MainToolbar.uxml").unwrap();
        assert_eq!(found["classId"], 114);
        let id = found["pathId"].as_i64().unwrap();
        let fields = &object(&data, id).unwrap()["fields"];
        assert_eq!(fields["m_Name"], "MainToolbar");
        let elements = fields["m_VisualElementAssets"].as_array().unwrap();
        let names: Vec<_> = elements
            .iter()
            .map(|e| {
                e["m_Properties"]
                    .get(1)
                    .and_then(Json::as_str)
                    .unwrap_or("")
            })
            .collect();
        assert_eq!(
            names,
            [
                "",
                "ToolbarContainerContent",
                "ToolbarZoneLeftAlign",
                "ToolbarProductCaption",
                "ToolbarZonePlayMode",
                "ToolbarZoneRightAlign"
            ]
        );
        let refs = fields["references"]["RefIds"].as_array().unwrap();
        assert_eq!(refs[0]["rid"], "-2");
        assert_eq!(refs[0]["data"], Json::Null);
        let data_names: Vec<_> = refs[1..]
            .iter()
            .map(|r| {
                assert_eq!(r["type"]["class"], "VisualElement/UxmlSerializedData");
                r["data"]["name"].as_str().unwrap()
            })
            .collect();
        assert_eq!(&data_names[..], &names[1..]);
    }

    /// An id the file does not hold is an error naming the object and the file.
    #[test]
    fn a_missing_object_is_an_error_naming_it() {
        let Some(data) = installed() else { return };
        let error = format!("{:#}", get(&data, DEFAULT_GUID, 1).unwrap_err());
        assert!(error.contains("built-in object 1 of "), "{error}");
        assert!(error.contains("unity default resources"), "{error}");
        assert!(error.contains("no object 1"), "{error}");
    }

    /// A project GUID or another value is refused before any file is read.
    #[test]
    fn only_builtin_resource_guids_are_read() {
        let data = Path::new("/nonexistent-unity-data");
        for guid in ["0123456789abcdef0123456789abcdef", "", "not a guid"] {
            let error = format!("{:#}", get(data, guid, 11000).unwrap_err());
            assert!(error.contains("is not a built-in resource file"), "{error}");
        }
    }

    /// A missing resource file is an error naming the file.
    #[test]
    fn a_missing_resource_file_is_an_error_naming_it() {
        let data = Path::new("/nonexistent-unity-data");
        for (guid, name) in [
            (DEFAULT_GUID, "unity default resources"),
            (EXTRA_GUID, "unity_builtin_extra"),
        ] {
            let error = format!("{:#}", get(data, guid, 11000).unwrap_err());
            assert!(
                error.contains(&format!("opening /nonexistent-unity-data/Resources/{name}")),
                "{error}"
            );
        }
    }

    fn pptr(file: &str, path: &str) -> Value {
        let mut map = Map::default();
        map.0.push(("m_FileID".into(), Value::Scalar(file.into())));
        map.0.push(("m_PathID".into(), Value::Scalar(path.into())));
        Value::Map(map)
    }

    /// References within the file carry the given file's GUID, references to another file its
    /// external's GUID, and a null reference no GUID.
    #[test]
    fn references_carry_the_guid_of_their_file() {
        let mut map = Map::default();
        map.0.push(("local".into(), pptr("0", "12001")));
        map.0.push(("external".into(), pptr("1", "10102")));
        map.0.push(("null".into(), pptr("0", "0")));
        map.0.push((
            "list".into(),
            Value::Seq(vec![pptr("0", "7"), Value::Scalar("3".into())]),
        ));
        let value = Value::Map(map);
        let externals = vec![DEFAULT_GUID.to_string()];
        for self_guid in [EDITOR_GUID, DEFAULT_GUID, EXTRA_GUID] {
            assert_eq!(
                to_json(&value, &externals, self_guid),
                json!({
                    "local": { "fileID": 12001, "guid": self_guid },
                    "external": { "fileID": 10102, "guid": DEFAULT_GUID },
                    "null": { "fileID": 0 },
                    "list": [{ "fileID": 7, "guid": self_guid }, "3"],
                }),
                "{self_guid}"
            );
        }
    }

    #[test]
    fn baked_subset_round_trips_default_theme_without_editor_install() {
        let Some(data) = installed() else { return };
        let baked = export_baked_subset(&data, &["StyleSheets/Generated/Default.tss.asset"])
            .expect("export default theme subset");
        // Compact enough for standalone player packaging (< 2 MiB compressed).
        assert!(
            baked.len() < 2 * 1024 * 1024,
            "unexpectedly large baked UI theme: {} bytes",
            baked.len()
        );
        let dir = std::env::temp_dir().join(format!(
            "unbound-editor-res-baked-test-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let out = dir.join(BAKED_UI_THEME_REL_PATH);
        std::fs::create_dir_all(out.parent().unwrap()).unwrap();
        std::fs::write(&out, &baked).unwrap();

        let ref_found = find(&data, "StyleSheets/Generated/Default.tss.asset").unwrap();
        let cand_found = find(&dir, "StyleSheets/Generated/Default.tss.asset").unwrap();
        assert_eq!(cand_found, ref_found);

        let id = ref_found["pathId"].as_i64().unwrap();
        let ref_obj = object(&data, id).unwrap();
        let cand_obj = object(&dir, id).unwrap();
        assert_eq!(cand_obj, ref_obj);
        assert_eq!(
            builtin_object(&AssetDb::default(), &dir, EDITOR_GUID, id).unwrap(),
            ref_obj
        );
        let _ = std::fs::remove_dir_all(&dir);
    }
}
