//! The asset database: every asset of `Assets/` and the resolved packages, by GUID and by path.
use rayon::prelude::*;
use std::{
    collections::HashMap,
    ffi::OsString,
    path::{Path, PathBuf},
    sync::atomic::{AtomicU64, Ordering},
};
use unbound_yaml::Guid;

#[derive(Debug, Clone)]
pub struct Asset {
    pub guid: Guid,
    /// The path Unity shows: `Assets/...` or `Packages/<name>/...`.
    pub path: String,
    pub file: PathBuf,
    pub is_folder: bool,
    /// The asset labels its `.meta` lists (`labels:`).
    pub labels: Vec<String>,
    /// The importer its `.meta` names (`NativeFormatImporter:`, ...), if it names one.
    pub importer: Option<String>,
    /// The AssetBundle name and variant its `.meta` gives it, in lower case ("" for none).
    pub bundle: Bundle,
    /// `MonoImporter.executionOrder` for script assets (`0` otherwise).
    pub execution_order: i64,
    /// Metadata fields parsed from the asset's `.meta` for `asset-list` / `asset-info`.
    pub info: MetaInfoFields,
}

/// Summary fields parsed from a `.meta` file during `AssetDb` scanning so `asset-list` can
/// populate `asset-info` metadata without re-reading every `.meta` file from disk.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct MetaInfoFields {
    /// Raw `(guid, file_id)` from a `ScriptedImporter:` section's `script:` reference, if present.
    pub scripted_importer: Option<(String, i64)>,
    /// Whether the `.meta` declares an `importerOverride:` section.
    pub has_importer_override: bool,
    /// Lowercase 32-hex `scriptedImporterType.Hash` when `nativeImporterType == 2089858483`.
    pub importer_override_hash: Option<String>,
    /// `NativeFormatImporter.mainObjectFileID` when present and neither `0` nor `-1`.
    pub main_object_file_id: Option<i64>,
}

/// An asset's AssetBundle name and variant, in lower case as the Editor holds them ("" for none).
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct Bundle {
    pub name: String,
    pub variant: String,
}

/// What `AssetDb` reads of a `.meta`: its GUID, labels, importer section, AssetBundle name,
/// script execution order, and summary fields for `asset-info`.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct MetaHeader {
    pub guid: Option<Guid>,
    pub labels: Vec<String>,
    pub importer: Option<String>,
    pub bundle: Bundle,
    pub execution_order: i64,
    pub info: MetaInfoFields,
}

#[derive(Debug, Default, Clone)]
pub struct AssetDb {
    assets: Vec<Asset>,
    /// `(mtime_ns, len, ino)` of each asset's `.meta` file when recorded (parallel to `assets`),
    /// used by [`changes`] to skip re-reading unchanged `.meta` files whose mtime is older than
    /// the racy filesystem-tick window.
    meta_stamps: Vec<Option<(u128, u64, u64)>>,
    /// Wall-clock nanoseconds (`UNIX_EPOCH`) when this database snapshot was recorded.
    recorded_at_ns: u128,
    by_guid: HashMap<Guid, usize>,
    by_path: HashMap<String, usize>,
    /// Assets whose `.meta` has no readable GUID, or a GUID another asset has.
    pub problems: Vec<String>,
}

/// Files whose mtime is within this window of the database snapshot are always re-read during
/// [`changes`] so same-tick, same-length edits can never be missed.
const RACY_MTIME_MARGIN_NS: u128 = 2_000_000_000;

const ASSET_META_CACHE_MAGIC: &[u8; 4] = b"UAMC";
/// Bump whenever [`MetaHeader`] or [`authored_meta_guid_from_text`] parsing semantics change.
const ASSET_META_CACHE_VERSION: u32 = 2;
const ASSET_META_CACHE_FILE: &str = "asset-meta-cache-v2.bin";

#[derive(Debug, Clone)]
pub(crate) struct CachedMetaHeader {
    pub(crate) mtime_ns: u128,
    pub(crate) len: u64,
    pub(crate) ino: u64,
    pub(crate) header: MetaHeader,
    pub(crate) authored_guid: Option<Guid>,
}

/// Persistent versioned binary cache of parsed `.meta` headers keyed by `(path, mtime_ns, len, ino)`
/// so warm boots avoid opening and parsing tens of thousands of unchanged `.meta` YAML files.
pub(crate) struct MetaHeaderCache {
    path: PathBuf,
    recorded_at_ns: u128,
    entries: HashMap<String, CachedMetaHeader>,
    dirty: bool,
}

impl MetaHeaderCache {
    pub(crate) fn load(unbound_dir: &Path) -> Self {
        let path = unbound_dir.join(ASSET_META_CACHE_FILE);
        let mut cache = Self {
            path,
            recorded_at_ns: 0,
            entries: HashMap::new(),
            dirty: false,
        };
        let Ok(bytes) = std::fs::read(&cache.path) else {
            return cache;
        };
        if let Some((recorded_at_ns, entries)) = decode_meta_cache(&bytes) {
            cache.recorded_at_ns = recorded_at_ns;
            cache.entries = entries;
        }
        cache
    }

    pub(crate) fn lookup(
        &self,
        meta_path_key: &str,
        stamp: (u128, u64, u64),
    ) -> Option<(&MetaHeader, Option<Guid>)> {
        let entry = self.entries.get(meta_path_key)?;
        if self.recorded_at_ns.saturating_sub(entry.mtime_ns) < RACY_MTIME_MARGIN_NS {
            return None;
        }
        if entry.mtime_ns == stamp.0 && entry.len == stamp.1 && entry.ino == stamp.2 {
            Some((&entry.header, entry.authored_guid))
        } else {
            None
        }
    }

    pub(crate) fn insert(&mut self, meta_path_key: String, entry: CachedMetaHeader) {
        self.entries.insert(meta_path_key, entry);
        self.dirty = true;
    }

    pub(crate) fn save(&mut self) -> std::io::Result<()> {
        static SAVE_SEQ: AtomicU64 = AtomicU64::new(0);
        if !self.dirty {
            return Ok(());
        }
        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let recorded_at_ns = now_unix_ns();
        let bytes = encode_meta_cache(recorded_at_ns, &self.entries);
        let seq = SAVE_SEQ.fetch_add(1, Ordering::Relaxed);
        let tmp = self
            .path
            .with_extension(format!("bin.tmp.{}.{seq}", std::process::id()));
        if let Err(err) =
            std::fs::write(&tmp, &bytes).and_then(|()| std::fs::rename(&tmp, &self.path))
        {
            let _ = std::fs::remove_file(&tmp);
            return Err(err);
        }
        self.recorded_at_ns = recorded_at_ns;
        self.dirty = false;
        Ok(())
    }
}

fn push_str(buf: &mut Vec<u8>, s: &str) {
    buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
    buf.extend_from_slice(s.as_bytes());
}

fn push_opt_str(buf: &mut Vec<u8>, s: Option<&str>) {
    match s {
        Some(s) => {
            buf.push(1);
            push_str(buf, s);
        }
        None => buf.push(0),
    }
}

fn push_opt_guid(buf: &mut Vec<u8>, g: Option<Guid>) {
    match g {
        Some(g) => {
            buf.push(1);
            buf.extend_from_slice(&g.0.to_le_bytes());
        }
        None => buf.push(0),
    }
}

fn encode_meta_cache(recorded_at_ns: u128, entries: &HashMap<String, CachedMetaHeader>) -> Vec<u8> {
    let mut out = Vec::with_capacity(28 + entries.len() * 140);
    out.extend_from_slice(ASSET_META_CACHE_MAGIC);
    out.extend_from_slice(&ASSET_META_CACHE_VERSION.to_le_bytes());
    out.extend_from_slice(&recorded_at_ns.to_le_bytes());
    out.extend_from_slice(&(entries.len() as u32).to_le_bytes());
    for (key, entry) in entries {
        push_str(&mut out, key);
        out.extend_from_slice(&entry.mtime_ns.to_le_bytes());
        out.extend_from_slice(&entry.len.to_le_bytes());
        out.extend_from_slice(&entry.ino.to_le_bytes());
        push_opt_guid(&mut out, entry.header.guid);
        out.extend_from_slice(&(entry.header.labels.len() as u32).to_le_bytes());
        for label in &entry.header.labels {
            push_str(&mut out, label);
        }
        push_opt_str(&mut out, entry.header.importer.as_deref());
        push_str(&mut out, &entry.header.bundle.name);
        push_str(&mut out, &entry.header.bundle.variant);
        out.extend_from_slice(&entry.header.execution_order.to_le_bytes());
        match &entry.header.info.scripted_importer {
            Some((guid, file_id)) => {
                out.push(1);
                push_str(&mut out, guid);
                out.extend_from_slice(&file_id.to_le_bytes());
            }
            None => out.push(0),
        }
        out.push(u8::from(entry.header.info.has_importer_override));
        push_opt_str(
            &mut out,
            entry.header.info.importer_override_hash.as_deref(),
        );
        match entry.header.info.main_object_file_id {
            Some(id) => {
                out.push(1);
                out.extend_from_slice(&id.to_le_bytes());
            }
            None => out.push(0),
        }
        push_opt_guid(&mut out, entry.authored_guid);
    }
    out
}

fn read_bytes<'a>(slice: &mut &'a [u8], n: usize) -> Option<&'a [u8]> {
    if slice.len() < n {
        return None;
    }
    let (head, tail) = slice.split_at(n);
    *slice = tail;
    Some(head)
}

fn read_u8(slice: &mut &[u8]) -> Option<u8> {
    Some(read_bytes(slice, 1)?[0])
}

fn read_u32(slice: &mut &[u8]) -> Option<u32> {
    Some(u32::from_le_bytes(read_bytes(slice, 4)?.try_into().ok()?))
}

fn read_u64(slice: &mut &[u8]) -> Option<u64> {
    Some(u64::from_le_bytes(read_bytes(slice, 8)?.try_into().ok()?))
}

fn read_i64(slice: &mut &[u8]) -> Option<i64> {
    Some(i64::from_le_bytes(read_bytes(slice, 8)?.try_into().ok()?))
}

fn read_u128(slice: &mut &[u8]) -> Option<u128> {
    Some(u128::from_le_bytes(read_bytes(slice, 16)?.try_into().ok()?))
}

fn read_str(slice: &mut &[u8]) -> Option<String> {
    let len = read_u32(slice)? as usize;
    let bytes = read_bytes(slice, len)?;
    std::str::from_utf8(bytes).ok().map(str::to_owned)
}

fn read_opt_str(slice: &mut &[u8]) -> Option<Option<String>> {
    match read_u8(slice)? {
        0 => Some(None),
        1 => Some(Some(read_str(slice)?)),
        _ => None,
    }
}

fn read_opt_guid(slice: &mut &[u8]) -> Option<Option<Guid>> {
    match read_u8(slice)? {
        0 => Some(None),
        1 => Some(Some(Guid(read_u128(slice)?))),
        _ => None,
    }
}

fn decode_meta_cache(mut bytes: &[u8]) -> Option<(u128, HashMap<String, CachedMetaHeader>)> {
    if read_bytes(&mut bytes, 4)? != ASSET_META_CACHE_MAGIC {
        return None;
    }
    if read_u32(&mut bytes)? != ASSET_META_CACHE_VERSION {
        return None;
    }
    let recorded_at_ns = read_u128(&mut bytes)?;
    let count = read_u32(&mut bytes)? as usize;
    let mut entries = HashMap::with_capacity(count.min(1 << 20));
    for _ in 0..count {
        let key = read_str(&mut bytes)?;
        let mtime_ns = read_u128(&mut bytes)?;
        let len = read_u64(&mut bytes)?;
        let ino = read_u64(&mut bytes)?;
        let guid = read_opt_guid(&mut bytes)?;
        let label_count = read_u32(&mut bytes)? as usize;
        let mut labels = Vec::with_capacity(label_count.min(1024));
        for _ in 0..label_count {
            labels.push(read_str(&mut bytes)?);
        }
        let importer = read_opt_str(&mut bytes)?;
        let bundle_name = read_str(&mut bytes)?;
        let bundle_variant = read_str(&mut bytes)?;
        let execution_order = read_i64(&mut bytes)?;
        let scripted_importer = match read_u8(&mut bytes)? {
            0 => None,
            1 => Some((read_str(&mut bytes)?, read_i64(&mut bytes)?)),
            _ => return None,
        };
        let has_importer_override = match read_u8(&mut bytes)? {
            0 => false,
            1 => true,
            _ => return None,
        };
        let importer_override_hash = read_opt_str(&mut bytes)?;
        let main_object_file_id = match read_u8(&mut bytes)? {
            0 => None,
            1 => Some(read_i64(&mut bytes)?),
            _ => return None,
        };
        let authored_guid = read_opt_guid(&mut bytes)?;
        entries.insert(
            key,
            CachedMetaHeader {
                mtime_ns,
                len,
                ino,
                header: MetaHeader {
                    guid,
                    labels,
                    importer,
                    bundle: Bundle {
                        name: bundle_name,
                        variant: bundle_variant,
                    },
                    execution_order,
                    info: MetaInfoFields {
                        scripted_importer,
                        has_importer_override,
                        importer_override_hash,
                        main_object_file_id,
                    },
                },
                authored_guid,
            },
        );
    }
    if !bytes.is_empty() {
        return None;
    }
    Some((recorded_at_ns, entries))
}

/// Checks whether following symlink directory `link_path` (with target metadata `target_meta`)
/// would cycle back to `root` or any ancestor directory (including ancestors above `root`).
pub fn is_symlink_dir_cycle(
    _root: &Path,
    link_path: &Path,
    target_meta: &std::fs::Metadata,
) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        let target_id = (target_meta.dev(), target_meta.ino());
        let check_ancestors = |start: &Path| -> bool {
            let mut cur = Some(start);
            while let Some(ancestor) = cur {
                if ancestor.as_os_str().is_empty() {
                    break;
                }
                if let Ok(meta) = std::fs::metadata(ancestor)
                    && (meta.dev(), meta.ino()) == target_id
                {
                    return true;
                }
                cur = ancestor.parent();
            }
            false
        };
        let Some(parent) = link_path.parent() else {
            return false;
        };
        if check_ancestors(parent) {
            return true;
        }
        // Also walk the canonicalized parent up to filesystem root so relative `link_path`s
        // or symlinks through intermediate linked directories still detect ancestors above `root`.
        let canon_start = if parent.as_os_str().is_empty() {
            std::fs::canonicalize(".")
        } else {
            std::fs::canonicalize(parent)
        };
        canon_start.is_ok_and(|canon| check_ancestors(&canon))
    }
    #[cfg(not(unix))]
    {
        let _ = target_meta;
        let Ok(target_canon) = std::fs::canonicalize(link_path) else {
            return true;
        };
        let Some(parent) = link_path.parent() else {
            return false;
        };
        let mut cur = Some(parent);
        while let Some(ancestor) = cur {
            if ancestor.as_os_str().is_empty() {
                break;
            }
            if std::fs::canonicalize(ancestor).is_ok_and(|c| c == target_canon) {
                return true;
            }
            cur = ancestor.parent();
        }
        let canon_parent = if parent.as_os_str().is_empty() {
            std::fs::canonicalize(".")
        } else {
            std::fs::canonicalize(parent)
        };
        canon_parent.is_ok_and(|canon| canon.ancestors().any(|a| a == target_canon))
    }
}

pub(crate) fn now_unix_ns() -> u128 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_nanos())
}

pub(crate) fn meta_file_stamp(meta: &Path) -> Option<(u128, u64, u64)> {
    let stat = std::fs::metadata(meta).ok()?;
    let mtime_ns = stat
        .modified()
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map_or(0, |d| d.as_nanos());
    #[cfg(unix)]
    let ino = {
        use std::os::unix::fs::MetadataExt;
        stat.ino()
    };
    #[cfg(not(unix))]
    let ino = 0u64;
    (mtime_ns != 0).then_some((mtime_ns, stat.len(), ino))
}

fn meta_stamp_for_asset(asset: &Asset) -> Option<(u128, u64, u64)> {
    if asset.is_root() {
        return None;
    }
    let mut meta = asset.file.as_os_str().to_owned();
    meta.push(".meta");
    meta_file_stamp(Path::new(&meta))
}

/// The GUID the Editor gives the project's `Assets` folder, which has no `.meta` (matches the
/// Unity 6000.0.71f1 Editor, tests/projects/defaultasset `folder.assetsRoot.guid`).
pub const ASSETS_ROOT_GUID: Guid = Guid(0x0000_0000_0000_0000_1000_0000_0000_0000);

/// The path of the project's own assets root.
pub const ASSETS_ROOT_PATH: &str = "Assets";

impl Asset {
    /// The project's `Assets` folder itself: listed like a folder, with no `.meta` of its own.
    pub fn is_assets_root(&self) -> bool {
        self.guid == ASSETS_ROOT_GUID
    }

    /// A root folder without a `.meta` of its own: `Assets`, or a package's root
    /// (`Packages/<name>`).
    pub fn is_root(&self) -> bool {
        self.is_assets_root() || is_package_root_path(&self.path)
    }
}

/// Whether the path is a package's root folder, `Packages/<name>`.
pub fn is_package_root_path(path: &str) -> bool {
    path.strip_prefix("Packages/")
        .is_some_and(|name| !name.is_empty() && !name.contains('/'))
}

/// The GUID the Editor gives a package's root folder, which has no `.meta`: the MD4 of the
/// package's name, written as Unity writes GUIDs (each byte's low nibble first). Matches the Unity
/// 6000.0.71f1 Editor for a built-in package (tests/projects/packagefolders `guid.builtinRoot`); a
/// registry package's root gets another GUID there, whose derivation is not known.
pub fn package_root_guid(name: &str) -> Guid {
    let digest = crate::md4::md4(name.as_bytes());
    Guid(digest.iter().fold(0u128, |guid, &byte| {
        (guid << 8) | u128::from((byte & 0x0f) << 4 | byte >> 4)
    }))
}

/// A root of the database: a directory and the path Unity gives it.
pub struct Root<'a> {
    pub dir: &'a Path,
    pub virtual_path: String,
}

/// Top-level `Assets/` trees whose files the Editor imports with `DefaultImporter` as
/// `DefaultAsset` instead of their extension's importer, the root's name matched in any case
/// (matches the Unity 6000.0.71f1 Editor, `tests/projects/defaultasset`: `Assets/StreamingAssets/`,
/// `Assets/WebGLTemplates/`, `Assets/webplayertemplates/`; a nested `Assets/Data/StreamingAssets/`
/// is not special).
pub fn is_special_default_imported_folder(path: &str) -> bool {
    const ROOTS: [&str; 3] = [
        "assets/streamingassets/",
        "assets/webgltemplates/",
        "assets/webplayertemplates/",
    ];
    ROOTS.iter().any(|root| {
        path.len() > root.len()
            && path
                .as_bytes()
                .get(..root.len())
                .is_some_and(|prefix| prefix.eq_ignore_ascii_case(root.as_bytes()))
    })
}

/// Unity skips hidden names: a leading `.`, a trailing `~`, `cvs`, and `.tmp` files.
pub fn is_hidden(name: &str) -> bool {
    name.starts_with('.')
        || name.ends_with('~')
        || name.eq_ignore_ascii_case("cvs")
        || name.ends_with(".tmp")
}

fn collect_metas_in_dir(
    root_dir: &Path,
    virtual_path: &str,
    dir: &Path,
) -> Vec<(PathBuf, PathBuf, String, Option<bool>)> {
    let Ok(read_dir) = std::fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut siblings: HashMap<OsString, bool> = HashMap::new();
    let mut raw_metas: Vec<(OsString, PathBuf)> = Vec::new();
    let mut subdirs: Vec<PathBuf> = Vec::new();

    for entry in read_dir.flatten() {
        let name = entry.file_name();
        if is_hidden(&name.to_string_lossy()) {
            continue;
        }
        let Ok(ft) = entry.file_type() else {
            continue;
        };
        let path = entry.path();
        let (is_dir, is_file) = if ft.is_symlink() {
            let Ok(meta) = std::fs::metadata(&path) else {
                continue;
            };
            let is_dir = meta.is_dir();
            if is_dir && is_symlink_dir_cycle(root_dir, &path, &meta) {
                continue;
            }
            (is_dir, meta.is_file())
        } else {
            (ft.is_dir(), ft.is_file())
        };

        if is_file && name.to_string_lossy().ends_with(".meta") {
            raw_metas.push((name, path));
            continue;
        }
        if is_dir {
            subdirs.push(path);
        }
        siblings.insert(name, is_dir);
    }

    let mut out = Vec::with_capacity(raw_metas.len());
    for (meta_name, meta_path) in raw_metas {
        let file = meta_path.with_extension("");
        let sibling_is_dir = file
            .file_name()
            .and_then(|asset_name| siblings.get(asset_name).copied());
        let relative = file.strip_prefix(root_dir).unwrap_or(&file);
        let asset_virtual = format!("{virtual_path}/{}", crate::unity_path(relative));
        let _ = meta_name;
        out.push((meta_path, file, asset_virtual, sibling_is_dir));
    }

    if subdirs.len() > 1 {
        let nested: Vec<Vec<_>> = subdirs
            .into_par_iter()
            .map(|sub| collect_metas_in_dir(root_dir, virtual_path, &sub))
            .collect();
        for mut batch in nested {
            out.append(&mut batch);
        }
    } else if let Some(sub) = subdirs.into_iter().next() {
        let mut batch = collect_metas_in_dir(root_dir, virtual_path, &sub);
        out.append(&mut batch);
    }
    out
}

impl AssetDb {
    pub fn scan(roots: &[Root<'_>]) -> Self {
        Self::scan_with_cache(roots, None)
    }

    /// Scans `roots` in parallel, optionally reusing and updating `<unbound_dir>/asset-meta-cache-v1.bin`
    /// to skip re-reading unchanged `.meta` files across warm launches.
    pub fn scan_with_cache(roots: &[Root<'_>], unbound_dir: Option<&Path>) -> Self {
        let recorded_at_ns = now_unix_ns();
        let per_root: Vec<Vec<_>> = roots
            .par_iter()
            .map(|root| collect_metas_in_dir(root.dir, &root.virtual_path, root.dir))
            .collect();
        let mut metas = Vec::new();
        for mut batch in per_root {
            metas.append(&mut batch);
        }
        let mut cache = unbound_dir.map(MetaHeaderCache::load);
        let read: Vec<_> = metas
            .into_par_iter()
            .map(|(meta, file, path, sibling_is_dir)| {
                let stamp = meta_file_stamp(&meta);
                let key = meta.to_string_lossy();
                let cached = cache
                    .as_ref()
                    .zip(stamp)
                    .and_then(|(c, st)| c.lookup(key.as_ref(), st).map(|(h, _)| h.clone()));
                let (header, miss) = match cached {
                    Some(header) => (header, None),
                    None => {
                        let text = std::fs::read_to_string(&meta).ok();
                        let header = text
                            .as_deref()
                            .map(|t| read_meta_header_from_text(&meta, t))
                            .unwrap_or_default();
                        let authored = text.as_deref().and_then(authored_meta_guid_from_text);
                        let update = stamp.map(|(mtime_ns, len, ino)| {
                            (
                                key.into_owned(),
                                CachedMetaHeader {
                                    mtime_ns,
                                    len,
                                    ino,
                                    header: header.clone(),
                                    authored_guid: authored,
                                },
                            )
                        });
                        (header, update)
                    }
                };
                let is_folder = if header.guid.is_some() {
                    sibling_is_dir.or_else(|| std::fs::metadata(&file).ok().map(|m| m.is_dir()))
                } else {
                    None
                };
                (header, stamp, is_folder, file, path, miss)
            })
            .collect();
        let mut entries = Vec::with_capacity(read.len());
        for (header, stamp, is_folder, file, path, miss) in read {
            if let (Some(cache), Some((key, cached_entry))) = (cache.as_mut(), miss) {
                cache.insert(key, cached_entry);
            }
            entries.push((header, stamp, is_folder, file, path));
        }
        if let Some(mut cache) = cache
            && let Err(err) = cache.save()
        {
            tracing::debug!("cannot save asset meta header cache: {err}");
        }
        Self::from_scanned(roots, recorded_at_ns, entries)
    }

    pub(crate) fn from_scanned(
        roots: &[Root<'_>],
        recorded_at_ns: u128,
        read: Vec<(
            MetaHeader,
            Option<(u128, u64, u64)>,
            Option<bool>,
            PathBuf,
            String,
        )>,
    ) -> Self {
        let mut db = AssetDb {
            recorded_at_ns,
            ..AssetDb::default()
        };
        // The `Assets` folder is an asset of its own (GetAllAssetPaths lists it; it loads as a
        // folder), under a fixed GUID instead of one from a `.meta`.
        if let Some(root) = roots.iter().find(|r| r.virtual_path == ASSETS_ROOT_PATH) {
            db.insert(Asset {
                guid: ASSETS_ROOT_GUID,
                path: ASSETS_ROOT_PATH.to_string(),
                file: root.dir.to_path_buf(),
                is_folder: true,
                labels: Vec::new(),
                importer: Some("DefaultImporter".to_string()),
                bundle: Bundle::default(),
                execution_order: 0,
                info: MetaInfoFields::default(),
            });
        }
        // So is each package's root folder (GetAllAssetPaths lists it, it loads as a folder),
        // under a GUID of its name.
        for root in roots {
            let Some(name) = root.virtual_path.strip_prefix("Packages/") else {
                continue;
            };
            if is_package_root_path(&root.virtual_path) {
                db.insert(Asset {
                    guid: package_root_guid(name),
                    path: root.virtual_path.clone(),
                    file: root.dir.to_path_buf(),
                    is_folder: true,
                    labels: Vec::new(),
                    importer: Some("DefaultImporter".to_string()),
                    bundle: Bundle::default(),
                    execution_order: 0,
                    info: MetaInfoFields::default(),
                });
            }
        }
        for (header, stamp, is_folder, file, path) in read {
            let MetaHeader {
                guid,
                labels,
                importer,
                bundle,
                execution_order,
                info,
            } = header;
            let Some(guid) = guid else {
                db.problems.push(format!("{path}: .meta has no guid"));
                continue;
            };
            let Some(is_folder) = is_folder else {
                continue; // an orphaned .meta: Unity deletes these
            };
            if let Some(&other) = db.by_guid.get(&guid) {
                db.problems.push(format!(
                    "{path}: guid {guid} already used by {}",
                    db.assets[other].path
                ));
                continue;
            }
            let index = db.assets.len();
            db.by_guid.insert(guid, index);
            db.by_path.insert(normalize_path_key(&path), index);
            db.assets.push(Asset {
                guid,
                is_folder,
                path,
                file,
                labels,
                importer,
                bundle,
                execution_order,
                info,
            });
            db.meta_stamps.push(stamp);
        }
        db
    }

    fn meta_stamp_unchanged(&self, path: &str, meta: &Path) -> bool {
        let Some(&index) = self.by_path.get(&normalize_path_key(path)) else {
            return false;
        };
        if self.assets[index].path != path {
            return false;
        }
        let Some((recorded_mtime, recorded_len, recorded_ino)) =
            self.meta_stamps.get(index).copied().flatten()
        else {
            return false;
        };
        if self.recorded_at_ns.saturating_sub(recorded_mtime) < RACY_MTIME_MARGIN_NS {
            return false;
        }
        meta_file_stamp(meta) == Some((recorded_mtime, recorded_len, recorded_ino))
    }

    pub fn len(&self) -> usize {
        self.assets.len()
    }

    pub fn is_empty(&self) -> bool {
        self.assets.is_empty()
    }

    pub fn by_guid(&self, guid: Guid) -> Option<&Asset> {
        self.by_guid.get(&guid).map(|&i| &self.assets[i])
    }

    /// Unity paths compare case-insensitively and normalize Windows backslashes to `/`.
    pub fn by_path(&self, path: &str) -> Option<&Asset> {
        self.by_path
            .get(&normalize_path_key(path))
            .map(|&i| &self.assets[i])
    }

    pub fn iter(&self) -> impl Iterator<Item = &Asset> {
        self.assets.iter()
    }

    /// Gives the asset at `path` what its `.meta` holds now (a script's save wrote it): its
    /// labels, importer section and AssetBundle name, as a rescan would read them (its GUID is
    /// kept); the asset, or None for a path of no asset.
    pub fn set_header(&mut self, path: &str, header: MetaHeader) -> Option<&Asset> {
        let &i = self.by_path.get(&normalize_path_key(path))?;
        let asset = &mut self.assets[i];
        asset.labels = header.labels;
        asset.importer = header.importer;
        asset.bundle = header.bundle;
        asset.execution_order = header.execution_order;
        asset.info = header.info;
        let stamp = meta_stamp_for_asset(asset);
        if let Some(slot) = self.meta_stamps.get_mut(i) {
            *slot = stamp;
        }
        Some(&self.assets[i])
    }

    /// Lists `asset`, in place of what had its GUID or its path.
    pub fn insert(&mut self, asset: Asset) {
        if let Some(&index) = self.by_guid.get(&asset.guid) {
            let path = self.assets[index].path.clone();
            self.remove_path(&path);
        }
        self.remove_path(&asset.path);
        let stamp = meta_stamp_for_asset(&asset);
        let index = self.assets.len();
        self.by_guid.insert(asset.guid, index);
        self.by_path.insert(normalize_path_key(&asset.path), index);
        self.assets.push(asset);
        self.meta_stamps.push(stamp);
    }

    /// Drops the asset at `path` (Unity paths compare case-insensitively), if any.
    pub fn remove_path(&mut self, path: &str) {
        let Some(index) = self.by_path.remove(&normalize_path_key(path)) else {
            return;
        };
        let removed = self.assets.swap_remove(index);
        if index < self.meta_stamps.len() {
            self.meta_stamps.swap_remove(index);
        }
        self.by_guid.remove(&removed.guid);
        if let Some(moved) = self.assets.get(index) {
            self.by_guid.insert(moved.guid, index);
            self.by_path.insert(normalize_path_key(&moved.path), index);
        }
    }
}

/// Normalizes a Unity asset path lookup key (ASCII lowercase, `\` converted to `/`).
fn normalize_path_key(path: &str) -> String {
    let mut key = path.to_ascii_lowercase();
    if key.as_bytes().contains(&b'\\') {
        key = key.replace('\\', "/");
    }
    key
}

/// What changed on disk under `roots` since `db` was made: the asset paths whose `.meta` is new or
/// says something else (a GUID, labels) than `db` has, and the assets of `db` under those roots
/// whose file is gone. Hidden names and what is inside a folder plug-in (`is_folder_plugin`) are
/// not assets; a `.meta` without its asset is no asset either.
pub fn changes(
    db: &AssetDb,
    roots: &[Root<'_>],
    is_folder_plugin: impl Fn(&Path) -> bool,
) -> (Vec<String>, Vec<Asset>) {
    // The walk lists the `.meta` files in name order; they are read in parallel, as `scan` does.
    let mut metas = Vec::new();
    for root in roots {
        let mut walker = walkdir::WalkDir::new(root.dir)
            .follow_links(true)
            .sort_by_file_name()
            .into_iter()
            .filter_entry(|e| e.depth() == 0 || !is_hidden(&e.file_name().to_string_lossy()));
        while let Some(entry) = walker.next() {
            let Ok(entry) = entry else { continue };
            if entry.file_type().is_dir() && entry.depth() > 0 && is_folder_plugin(entry.path()) {
                walker.skip_current_dir();
            }
            let name = entry.file_name().to_string_lossy();
            if !entry.file_type().is_file() || !name.ends_with(".meta") {
                continue;
            }
            let file = entry.path().with_extension("");
            let relative = file.strip_prefix(root.dir).unwrap_or(&file);
            let path = format!("{}/{}", root.virtual_path, crate::unity_path(relative));
            metas.push((path, entry.into_path(), file));
        }
    }
    let results: Vec<(Option<String>, Option<PathBuf>)> = metas
        .into_par_iter()
        .map(|(path, meta, file)| {
            if !file.exists() {
                return (None, None);
            }
            if db.meta_stamp_unchanged(&path, &meta) {
                return (None, Some(file));
            }
            let header = read_meta_header(&meta);
            let same = db.by_path(&path).is_some_and(|known| {
                Some(known.guid) == header.guid
                    && known.labels == header.labels
                    && known.importer == header.importer
                    && known.bundle == header.bundle
                    && known.execution_order == header.execution_order
                    && known.info == header.info
                    && known.path == path
            });
            ((!same).then_some(path), Some(file))
        })
        .collect();
    let mut changed = Vec::new();
    let mut seen_existing = std::collections::HashSet::with_capacity(results.len());
    for (chg, existing) in results {
        if let Some(p) = chg {
            changed.push(p);
        }
        if let Some(f) = existing {
            seen_existing.insert(f);
        }
    }
    let candidates: Vec<&Asset> = db
        .iter()
        .filter(|asset| {
            roots.iter().any(|root| asset.file.starts_with(root.dir))
                && !seen_existing.contains(&asset.file)
        })
        .collect();
    let gone = candidates
        .into_par_iter()
        .filter(|asset| !asset.file.exists())
        .cloned()
        .collect();
    (changed, gone)
}

/// The `guid:`, the `labels:`, the importer section's name and its AssetBundle name and variant
/// of a `.meta`; the rest is parsed by the importer that needs it.
///
/// Files with merge conflict markers recover the first valid `guid:` line and omit damaged
/// importer settings; files with unrecoverable YAML syntax errors are ignored (empty header),
/// matching the Unity 6000.0.71f1 Editor (`tests/projects/metayamlresilience`).
pub fn read_meta_header(meta: &Path) -> MetaHeader {
    let Ok(text) = std::fs::read_to_string(meta) else {
        return MetaHeader::default();
    };
    read_meta_header_from_text(meta, &text)
}

pub(crate) fn read_meta_header_from_text(meta: &Path, text: &str) -> MetaHeader {
    if meta_needs_yaml_validation(text) {
        match unbound_yaml::parse_meta_value_with_recovery(text) {
            Ok((value, recovered)) => {
                if recovered {
                    tracing::warn!(
                        "The GUID inside '{}' cannot be extracted by the YAML Parser. Attempting to extract it via string matching instead.",
                        meta.display()
                    );
                    let (guid, _) = meta_header(&value);
                    let importer = value.as_map().and_then(|m| {
                        m.iter()
                            .find(|(k, _)| k.ends_with("Importer"))
                            .map(|(k, _)| k.to_string())
                    });
                    return MetaHeader {
                        guid,
                        labels: Vec::new(),
                        importer,
                        bundle: Bundle::default(),
                        execution_order: 0,
                        info: parse_meta_info_fields(text),
                    };
                }
                let (guid, labels) = meta_header(&value);
                let execution_order = value
                    .get("MonoImporter")
                    .and_then(|m| m.get("executionOrder"))
                    .and_then(unbound_yaml::Value::as_i64)
                    .unwrap_or(0);
                return MetaHeader {
                    guid,
                    labels,
                    importer: importer_section(text),
                    bundle: bundle(text),
                    execution_order,
                    info: parse_meta_info_fields(text),
                };
            }
            Err(err) => {
                tracing::warn!(
                    "The contents of '{}' could not be parsed ({err:#}); ignoring asset.",
                    meta.display()
                );
                return MetaHeader::default();
            }
        }
    }
    let (guid, labels) = header(text);
    let importer = importer_section(text);
    let execution_order = if importer.as_deref() == Some("MonoImporter") {
        mono_execution_order(text)
    } else {
        0
    };
    MetaHeader {
        guid,
        labels,
        importer,
        bundle: bundle(text),
        execution_order,
        info: parse_meta_info_fields(text),
    }
}

/// Extracts `MetaInfoFields` from a `.meta` file in a single linear pass, matching
/// `unbound_assets::meta::parse_summary` (raw `ScriptedImporter` script ref without filtering).
fn parse_meta_info_fields(meta: &str) -> MetaInfoFields {
    const SCRIPTED_IMPORTER_CLASS_ID: i64 = 2089858483;
    let mut info = MetaInfoFields::default();
    let mut section: u8 = 0; // 1 = ScriptedImporter, 2 = NativeFormatImporter, 3 = importerOverride
    let mut override_native: Option<i64> = None;
    let mut override_hash: Option<String> = None;
    for raw in meta.lines() {
        let line = raw.trim_end_matches('\r');
        if !line.starts_with(' ') {
            if section == 3 && override_native == Some(SCRIPTED_IMPORTER_CLASS_ID) {
                if let Some(h) = override_hash.take() {
                    info.importer_override_hash = Some(h);
                }
            }
            override_native = None;
            override_hash = None;
            let trimmed_end = line.trim_end();
            if line == "ScriptedImporter:" {
                section = 1;
            } else if line == "NativeFormatImporter:" {
                section = 2;
            } else if trimmed_end == "importerOverride:" {
                info.has_importer_override = true;
                section = 3;
            } else {
                section = 0;
            }
            continue;
        }
        match section {
            1 => {
                if info.scripted_importer.is_none()
                    && let Some(fields) = line.strip_prefix("  script: {")
                {
                    let mut guid: Option<&str> = None;
                    let mut file_id: Option<i64> = None;
                    for part in fields.split([',', '}']) {
                        let p = part.trim();
                        if let Some(v) = p.strip_prefix("guid:") {
                            guid = Some(v.trim());
                        } else if let Some(v) = p.strip_prefix("fileID:") {
                            file_id = v.trim().parse().ok();
                        }
                    }
                    if let (Some(g), Some(id)) = (guid, file_id) {
                        info.scripted_importer = Some((g.to_string(), id));
                    }
                }
            }
            2 => {
                if info.main_object_file_id.is_none()
                    && let Some(v) = line.strip_prefix("  mainObjectFileID: ")
                    && let Ok(id) = v.trim().parse::<i64>()
                    && id != 0
                    && id != -1
                {
                    info.main_object_file_id = Some(id);
                }
            }
            3 => {
                if let Some(v) = line.strip_prefix("  nativeImporterType:") {
                    override_native = v.trim().parse::<i64>().ok();
                } else if let Some(v) = line.strip_prefix("    Hash:") {
                    let h = v.trim();
                    if h.len() == 32 && h.bytes().all(|b| b.is_ascii_hexdigit()) {
                        override_hash = Some(h.to_ascii_lowercase());
                    }
                }
            }
            _ => {}
        }
    }
    if section == 3 && override_native == Some(SCRIPTED_IMPORTER_CLASS_ID) {
        if let Some(h) = override_hash {
            info.importer_override_hash = Some(h);
        }
    }
    info
}

/// Reads `MonoImporter.executionOrder` directly from a valid `.meta` text without full YAML
/// parsing, falling back to YAML parsing when the value is non-numeric (quoted or commented).
fn mono_execution_order(text: &str) -> i64 {
    let mut in_mono = false;
    let mut child_indent: Option<usize> = None;
    for raw in text.lines() {
        let line = raw.trim_end_matches('\r');
        if !in_mono {
            if line == "MonoImporter:" {
                in_mono = true;
            }
            continue;
        }
        if line.is_empty() {
            continue;
        }
        let trimmed = line.trim_start_matches(' ');
        let indent = line.len() - trimmed.len();
        if indent == 0 {
            if trimmed.starts_with('#') {
                continue;
            }
            break;
        }
        if trimmed.starts_with('#') {
            continue;
        }
        let expected = *child_indent.get_or_insert(indent);
        if indent != expected {
            continue;
        }
        if let Some(rest) = trimmed.strip_prefix("executionOrder:") {
            let value = rest.trim();
            if let Ok(order) = value.parse::<i64>() {
                return order;
            }
            return unbound_yaml::parse_meta_value(text)
                .ok()
                .and_then(|v| v.get("MonoImporter")?.get("executionOrder")?.as_i64())
                .unwrap_or(0);
        }
    }
    0
}

/// Fast linear check for lines that need YAML validation or merge-conflict recovery: conflict
/// markers, leading tabs or `:`, column-0 non-mapping lines, unclosed quotes, or unbalanced flow
/// brackets (`[...]` / `{...}`).
fn meta_needs_yaml_validation(text: &str) -> bool {
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    let mut brackets: i32 = 0;
    let mut braces: i32 = 0;
    for raw in text.lines() {
        let line = raw.trim_end_matches('\r');
        if unbound_yaml::is_conflict_marker_line(line) {
            return true;
        }
        if line.starts_with('\t') {
            return true;
        }
        let trimmed = line.trim_start_matches(' ');
        if trimmed.is_empty() || trimmed.starts_with('#') {
            continue;
        }
        if trimmed.starts_with('\t') || trimmed.starts_with(':') {
            return true;
        }
        if brackets == 0
            && braces == 0
            && line.len() == trimmed.len()
            && trimmed != "---"
            && trimmed != "..."
            && trimmed != "-"
            && !trimmed.starts_with("- ")
            && !trimmed.starts_with(']')
            && !trimmed.starts_with('}')
            && !trimmed.contains(':')
        {
            return true;
        }
        let mut quote: Option<u8> = None;
        let bytes = trimmed.as_bytes();
        let mut i = 0;
        while i < bytes.len() {
            let b = bytes[i];
            match quote {
                Some(q) => {
                    if b == b'\\' && q == b'"' {
                        i += 2;
                        continue;
                    }
                    if b == q {
                        if q == b'\'' && bytes.get(i + 1) == Some(&b'\'') {
                            i += 2;
                            continue;
                        }
                        quote = None;
                    }
                }
                None => match b {
                    b'\'' | b'"'
                        if i == 0
                            || matches!(
                                bytes[i - 1],
                                b' ' | b'\t' | b':' | b'-' | b',' | b'[' | b'{'
                            ) =>
                    {
                        quote = Some(b);
                    }
                    b'#' if i == 0 || matches!(bytes[i - 1], b' ' | b'\t') => break,
                    b'[' => brackets += 1,
                    b']' => {
                        brackets -= 1;
                        if brackets < 0 {
                            return true;
                        }
                    }
                    b'{' => braces += 1,
                    b'}' => {
                        braces -= 1;
                        if braces < 0 {
                            return true;
                        }
                    }
                    _ => {}
                },
            }
            i += 1;
        }
        if quote.is_some() {
            return true;
        }
    }
    brackets != 0 || braces != 0
}

/// The importer section's `assetBundleName` and `assetBundleVariant` (the keys every importer's
/// section ends with), in lower case as the Editor reads them (tests/projects/assetqueries
/// bundles.all: `Mixed-Case` lists as `mixed-case`; ASCII letters, as the managed importer lowers
/// them: other letters are not measured).
fn bundle(text: &str) -> Bundle {
    let value = |key: &str| {
        text.lines()
            .find_map(|line| {
                line.strip_prefix("  ")?
                    .strip_prefix(key)?
                    .strip_prefix(':')
            })
            .map(|value| value.trim().trim_matches(['\'', '"']).to_ascii_lowercase())
            .unwrap_or_default()
    };
    Bundle {
        name: value("assetBundleName"),
        variant: value("assetBundleVariant"),
    }
}

/// The name of a `.meta`'s importer section: its top-level key ending in `Importer`.
pub fn importer_section(text: &str) -> Option<String> {
    text.lines().find_map(|line| {
        let key = line.strip_suffix(':')?;
        (!key.starts_with([' ', '\t']) && key.ends_with("Importer")).then(|| key.to_string())
    })
}

/// Reads only the `guid:` line; the rest of a `.meta` is parsed by the importer that needs it.
pub fn read_meta_guid(meta: &Path) -> Option<Guid> {
    let text = std::fs::read_to_string(meta).ok()?;
    text.lines()
        .find_map(|line| line.strip_prefix("guid:"))
        .and_then(|guid| Guid::parse(guid.trim()))
}

/// Reads the authored GUID for collision checks, including one that needs YAML reserialization.
pub(crate) fn authored_meta_guid(meta: &Path) -> Option<Guid> {
    let text = std::fs::read_to_string(meta).ok()?;
    authored_meta_guid_from_text(&text)
}

pub(crate) fn authored_meta_guid_from_text(text: &str) -> Option<Guid> {
    let scalar = text.scalar("guid")?;
    Guid::parse(scalar).or_else(|| meta_header(&unbound_yaml::parse_meta_value(text).ok()?).0)
}

/// The database metadata reader, shared with field coverage. The file scanner retains its
/// lightweight envelope reader; diagnostics supply tracked nodes to the same field accesses.
pub fn meta_header(value: &unbound_yaml::Value) -> (Option<Guid>, Vec<String>) {
    header(value)
}

trait Header {
    fn scalar(&self, key: &str) -> Option<&str>;
    fn strings(&self, key: &str) -> Vec<String>;
}

fn header(source: &(impl Header + ?Sized)) -> (Option<Guid>, Vec<String>) {
    (
        source.scalar("guid").and_then(Guid::parse),
        source.strings("labels"),
    )
}

impl Header for str {
    fn scalar(&self, key: &str) -> Option<&str> {
        self.lines()
            .find_map(|line| line.strip_prefix(key)?.strip_prefix(':'))
            .map(str::trim)
    }
    fn strings(&self, key: &str) -> Vec<String> {
        self.lines()
            .skip_while(|line| line.strip_suffix(':') != Some(key))
            .skip(1)
            .map_while(|line| line.strip_prefix("- "))
            .map(|label| label.trim().trim_matches('\'').to_string())
            .collect()
    }
}

impl Header for unbound_yaml::Value {
    fn scalar(&self, key: &str) -> Option<&str> {
        self.get(key)?.as_str()
    }
    fn strings(&self, key: &str) -> Vec<String> {
        self.get(key)
            .and_then(unbound_yaml::Value::as_seq)
            .unwrap_or_default()
            .iter()
            .filter_map(unbound_yaml::Value::as_str)
            .map(String::from)
            .collect()
    }
}

#[cfg(test)]
mod header_tests {
    use super::*;

    #[test]
    fn the_bundle_name_and_variant_are_the_importer_sections_in_lower_case() {
        let text = "fileFormatVersion: 2\nguid: 1\nTextScriptImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: Mixed-Case\n  assetBundleVariant: HD\n";
        assert_eq!(
            bundle(text),
            Bundle {
                name: "mixed-case".into(),
                variant: "hd".into()
            }
        );
        assert_eq!(
            bundle("guid: 1\nDefaultImporter:\n  assetBundleName: \n  assetBundleVariant: \n"),
            Bundle::default()
        );
        // A nested key of the same name is not the section's.
        assert_eq!(
            bundle("guid: 1\nX:\n  a:\n    assetBundleName: no\n").name,
            ""
        );
    }

    #[test]
    fn envelope_scan_and_tracked_metadata_share_the_same_field_reader() {
        let text = "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nModelImporter:\n  ignored: 0\nlabels:\n- first\n- 'second label'\n";
        let mut value = unbound_yaml::parse_value(text).unwrap();
        let reads = unbound_yaml::reads::FieldReads::default();
        reads.track(&mut value);
        assert_eq!(header(text), meta_header(&value));
        assert_eq!(header(text).1, ["first", "second label"]);
        assert_eq!(reads.paths(), ["guid".into(), "labels".into()].into());
        // An importer can reject its body without hiding the asset's envelope identity.
        let malformed = "guid: 11111111111111111111111111111111\nModelImporter:\n  invalid: [\n";
        assert_eq!(header(malformed).0, header(text).0);
        assert_eq!(importer_section(text).as_deref(), Some("ModelImporter"));
        assert_eq!(
            importer_section(malformed).as_deref(),
            Some("ModelImporter")
        );
        // A .meta without an importer section, and nested keys that only end like one.
        assert_eq!(
            importer_section("guid: 1\nfolderAsset: yes\nsettings:\n  ScriptedImporter:\n"),
            None
        );
    }
}

#[cfg(test)]
mod db_tests {
    use super::*;

    #[test]
    fn an_assets_header_changes_with_its_meta_without_a_new_scan() {
        // A .meta of its GUID alone that a save gave its importer's section and a name.
        let dir = std::env::temp_dir().join(format!("unbound-db-header-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let meta = dir.join("T.png.meta");
        std::fs::write(&meta, "fileFormatVersion: 2\nguid: 00000000000000000000000000000001\nlabels:\n- Keep\nTextureImporter:\n  serializedVersion: 13\n  userData: \n  assetBundleName: ui\n  assetBundleVariant: hd\n").unwrap();
        let mut db = AssetDb::default();
        db.insert(asset(1, "Assets/T.png"));
        let header = read_meta_header(&meta);
        let asset = db.set_header("assets/t.png", header.clone()).unwrap();
        assert_eq!(asset.importer.as_deref(), Some("TextureImporter"));
        assert_eq!(asset.labels, ["Keep"]);
        assert_eq!(
            asset.bundle,
            Bundle {
                name: "ui".into(),
                variant: "hd".into()
            }
        );
        assert_eq!(asset.guid, Guid(1));
        assert!(db.set_header("Assets/B.txt", header).is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn changes_list_new_edited_and_gone_assets_only() {
        let dir = std::env::temp_dir().join(format!("unbound-db-changes-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("Plug.bundle/Contents")).unwrap();
        let meta = |guid: u128, labels: &str| {
            format!("fileFormatVersion: 2\nguid: {guid:032x}\n{labels}TextScriptImporter:\n")
        };
        for (name, guid) in [("Kept.txt", 1u128), ("Edited.txt", 2), ("Gone.txt", 3)] {
            std::fs::write(dir.join(name), "x").unwrap();
            std::fs::write(dir.join(format!("{name}.meta")), meta(guid, "")).unwrap();
        }
        std::fs::write(dir.join("Plug.bundle/Contents/Inner.txt"), "x").unwrap();
        std::fs::write(dir.join("Plug.bundle/Contents/Inner.txt.meta"), meta(9, "")).unwrap();
        let roots = [Root {
            dir: &dir,
            virtual_path: "Assets".into(),
        }];
        let db = AssetDb::scan(&roots);
        let plugin = |p: &Path| p.extension().is_some_and(|e| e == "bundle");
        // Nothing changed; what is inside the plug-in is not looked at.
        let (changed, gone) = changes(&db, &roots, plugin);
        assert!(changed.is_empty() && gone.is_empty());
        // Outside the AssetDatabase: labels edited, a file gone, a copy with the original's .meta.
        std::fs::write(dir.join("Edited.txt.meta"), meta(2, "labels:\n- outside\n")).unwrap();
        std::fs::remove_file(dir.join("Gone.txt")).unwrap();
        std::fs::copy(dir.join("Kept.txt"), dir.join("Copy.txt")).unwrap();
        std::fs::copy(dir.join("Kept.txt.meta"), dir.join("Copy.txt.meta")).unwrap();
        let (mut changed, gone) = changes(&db, &roots, plugin);
        changed.sort();
        assert_eq!(changed, ["Assets/Copy.txt", "Assets/Edited.txt"]);
        assert_eq!(
            gone.iter().map(|a| a.path.as_str()).collect::<Vec<_>>(),
            ["Assets/Gone.txt"]
        );
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn the_assets_folder_is_listed_under_its_fixed_guid() {
        let dir = std::env::temp_dir().join(format!("unbound-assetdb-root-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("Assets/Sub")).unwrap();
        std::fs::write(
            dir.join("Assets/Sub.meta"),
            "fileFormatVersion: 2\nguid: 0000000000000000000000000000abcd\nfolderAsset: yes\n",
        )
        .unwrap();
        let assets = dir.join("Assets");
        let package = dir.join("Package");
        std::fs::create_dir_all(&package).unwrap();
        let db = AssetDb::scan(&[
            Root {
                dir: &assets,
                virtual_path: "Assets".into(),
            },
            Root {
                dir: &package,
                virtual_path: "Packages/com.probe".into(),
            },
        ]);
        let root = db.by_guid(ASSETS_ROOT_GUID).unwrap();
        assert!(root.is_assets_root() && root.is_folder && root.file == assets);
        assert_eq!(root.path, "Assets");
        // Unity paths compare case-insensitively.
        assert_eq!(db.by_path("assets").unwrap().guid, ASSETS_ROOT_GUID);
        assert_eq!(db.by_path("Assets/Sub").unwrap().guid, Guid(0xabcd));
        // A package's root is a folder asset of its own, under the GUID of its name.
        assert_eq!(
            db.by_path("Packages/com.probe").unwrap().guid,
            package_root_guid("com.probe")
        );
        assert_eq!(db.len(), 3);
        // Nothing changed on disk: the roots, which have no .meta, are neither new nor gone.
        let roots = [
            Root {
                dir: &assets,
                virtual_path: "Assets".into(),
            },
            Root {
                dir: &package,
                virtual_path: "Packages/com.probe".into(),
            },
        ];
        let (changed, gone) = changes(&db, &roots, |_| false);
        assert!(changed.is_empty() && gone.is_empty());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn a_package_root_is_listed_under_the_guid_of_its_name() {
        // As the Unity 6000.0.71f1 Editor gives com.unity.modules.audio's root
        // (tests/projects/packagefolders guid.builtinRoot).
        assert_eq!(
            package_root_guid("com.unity.modules.audio").to_string(),
            "2d6ba5cbe47e6ad3c87474c56174d4e0"
        );
        let dir =
            std::env::temp_dir().join(format!("unbound-assetdb-package-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let package = dir.join("com.x.y");
        std::fs::create_dir_all(package.join("Runtime")).unwrap();
        std::fs::write(
            package.join("Runtime.meta"),
            "fileFormatVersion: 2\nguid: 0000000000000000000000000000abcd\nfolderAsset: yes\n",
        )
        .unwrap();
        let db = AssetDb::scan(&[Root {
            dir: &package,
            virtual_path: "Packages/com.x.y".to_string(),
        }]);
        let root = db.by_path("Packages/com.x.y").unwrap();
        assert!(root.is_folder && root.is_root() && !root.is_assets_root());
        assert_eq!(root.guid, package_root_guid("com.x.y"));
        assert!(!db.by_path("Packages/com.x.y/Runtime").unwrap().is_root());
        assert!(!is_package_root_path("Packages/"));
        assert!(!is_package_root_path("Packages/a/b"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    fn asset(guid: u128, path: &str) -> Asset {
        Asset {
            guid: Guid(guid),
            path: path.into(),
            file: PathBuf::from(path),
            is_folder: false,
            labels: Vec::new(),
            importer: None,
            bundle: Bundle::default(),
            execution_order: 0,
            info: MetaInfoFields::default(),
        }
    }

    #[test]
    fn inserting_and_removing_keeps_both_indexes() {
        let mut db = AssetDb::default();
        for (guid, path) in [
            (1, "Assets/A.asset"),
            (2, "Assets/B.asset"),
            (3, "Assets/C.asset"),
        ] {
            db.insert(asset(guid, path));
        }
        // Removing the first moves the last into its place; both lookups follow.
        db.remove_path("assets/a.ASSET");
        assert!(db.by_guid(Guid(1)).is_none() && db.by_path("Assets/A.asset").is_none());
        assert_eq!(db.by_guid(Guid(3)).unwrap().path, "Assets/C.asset");
        assert_eq!(db.by_path("Assets/C.asset").unwrap().guid, Guid(3));
        // A move: the GUID's old path goes, the new one answers.
        db.insert(asset(2, "Assets/Moved.asset"));
        assert!(db.by_path("Assets/B.asset").is_none());
        assert_eq!(db.by_path("Assets/Moved.asset").unwrap().guid, Guid(2));
        // A new asset at a listed path replaces it.
        db.insert(asset(4, "Assets/C.asset"));
        assert!(db.by_guid(Guid(3)).is_none());
        assert_eq!(db.len(), 2);
        db.remove_path("Assets/Nothing.asset");
        assert_eq!(db.len(), 2);
    }

    #[test]
    fn read_meta_header_recovers_conflict_markers_and_ignores_malformed_yaml() {
        let dir =
            std::env::temp_dir().join(format!("unbound-assetdb-meta-resil-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let conflict_guid = dir.join("ConflictGuid.obj.meta");
        std::fs::write(
            &conflict_guid,
            "fileFormatVersion: 2\n<<<<<<< HEAD\nguid: 00000000000000000000000000000001\n=======\nguid: 00000000000000000000000000000002\n>>>>>>> branch\nModelImporter:\n  meshes:\n    globalScale: 2\n",
        )
        .unwrap();
        let h = read_meta_header(&conflict_guid);
        assert_eq!(h.guid, Some(Guid(1)));
        assert_eq!(h.importer, None);

        let conflict_body = dir.join("ConflictBody.png.meta");
        std::fs::write(
            &conflict_body,
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000003\nTextureImporter:\n<<<<<<< HEAD\n  isReadable: 1\n=======\n  isReadable: 0\n>>>>>>> branch\n",
        )
        .unwrap();
        let h_body = read_meta_header(&conflict_body);
        assert_eq!(h_body.guid, Some(Guid(3)));
        assert_eq!(h_body.importer.as_deref(), Some("TextureImporter"));

        // Control: non-conflict YAML syntax error ignores the asset (no GUID).
        let malformed = dir.join("Malformed.txt.meta");
        std::fs::write(
            &malformed,
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000004\n: [unclosed\n",
        )
        .unwrap();
        assert_eq!(read_meta_header(&malformed).guid, None);

        // Control: valid meta with quoted brackets or plain apostrophe stays on the fast path.
        let valid_quoted = dir.join("ValidQuoted.txt.meta");
        std::fs::write(
            &valid_quoted,
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000005\nTextScriptImporter:\n  userData: '[unclosed in quotes'\n  assetBundleName: hero's_bundle\n",
        )
        .unwrap();
        assert!(!meta_needs_yaml_validation(
            &std::fs::read_to_string(&valid_quoted).unwrap()
        ));
        assert_eq!(read_meta_header(&valid_quoted).guid, Some(Guid(5)));

        // BOM-prefixed merge conflict on line 1 still triggers recovery.
        let bom_conflict = dir.join("BomConflict.txt.meta");
        std::fs::write(
            &bom_conflict,
            "\u{feff}<<<<<<< HEAD\nguid: 00000000000000000000000000000006\n=======\nguid: 00000000000000000000000000000007\n>>>>>>> branch\n",
        )
        .unwrap();
        assert_eq!(read_meta_header(&bom_conflict).guid, Some(Guid(6)));

        // Tab-indented line routes through the full YAML validator instead of the fast path.
        assert!(meta_needs_yaml_validation(
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000009\n\tbad: 1\n"
        ));

        // Malformed non-conflict cases: column-0 bare scalar, unclosed quote, and an apostrophe
        // inside a flow mapping before an unclosed bracket must all be rejected.
        for (name, body) in [
            (
                "BareScalar.txt.meta",
                "fileFormatVersion: 2\nguid: 00000000000000000000000000000008\nnot_valid_yaml\n",
            ),
            (
                "UnclosedQuote.txt.meta",
                "fileFormatVersion: 2\nguid: 0000000000000000000000000000000a\nTextScriptImporter:\n  userData: \"unclosed\n",
            ),
            (
                "ApostropheFlow.txt.meta",
                "fileFormatVersion: 2\nguid: 0000000000000000000000000000000b\nTextScriptImporter:\n  userData: {a: Hero's, b: [unclosed}\n",
            ),
        ] {
            let p = dir.join(name);
            std::fs::write(&p, body).unwrap();
            assert!(meta_needs_yaml_validation(body), "{name}");
            assert_eq!(read_meta_header(&p).guid, None, "{name}");
        }

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn changes_uses_meta_stamp_safely_and_tracks_execution_order() {
        let dir =
            std::env::temp_dir().join(format!("unbound-assetdb-stamp-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let script = dir.join("Mover.cs");
        let meta = dir.join("Mover.cs.meta");
        std::fs::write(&script, "class Mover {}").unwrap();
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 000000000000000000000000000000aa\nMonoImporter:\n  executionOrder: -100\n  userData: \n",
        )
        .unwrap();
        let roots = [Root {
            dir: &dir,
            virtual_path: "Assets".into(),
        }];

        // Freshly written file is within the racy-mtime window, so a same-length edit is still
        // detected by `changes` even if the filesystem mtime tick did not advance.
        let mut db = AssetDb::scan(&roots);
        assert_eq!(db.by_path("Assets/Mover.cs").unwrap().execution_order, -100);
        assert!(!db.meta_stamp_unchanged("Assets/Mover.cs", &meta));

        // Once the snapshot timestamp is past the racy-mtime window, an untouched `.meta` hits
        // the fast stamp skip path.
        db.recorded_at_ns = db
            .recorded_at_ns
            .saturating_add(RACY_MTIME_MARGIN_NS + 1_000_000_000);
        assert!(db.meta_stamp_unchanged("Assets/Mover.cs", &meta));
        let (changed, gone) = changes(&db, &roots, |_| false);
        assert!(changed.is_empty() && gone.is_empty());

        // Editing executionOrder (even with a different length) invalidates the stamp and reports
        // the asset as changed.
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 000000000000000000000000000000aa\nMonoImporter:\n  executionOrder: 2500\n  userData: \n  assetBundleName: \n",
        )
        .unwrap();
        assert!(!db.meta_stamp_unchanged("Assets/Mover.cs", &meta));
        let (changed, gone) = changes(&db, &roots, |_| false);
        assert_eq!(changed, ["Assets/Mover.cs"]);
        assert!(gone.is_empty());

        // Updating the header propagates the new execution order into AssetDb.
        let header = read_meta_header(&meta);
        assert_eq!(header.execution_order, 2500);
        assert_eq!(
            db.set_header("Assets/Mover.cs", header)
                .unwrap()
                .execution_order,
            2500
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn meta_header_cache_persists_hits_on_warm_scan_and_invalidates_on_edit_or_corrupt_file() {
        let dir =
            std::env::temp_dir().join(format!("unbound-meta-header-cache-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let cache_dir = dir.join("UnboundCache");
        std::fs::create_dir_all(&assets).unwrap();
        std::fs::create_dir_all(&cache_dir).unwrap();

        let script = assets.join("Hero.cs");
        let meta = assets.join("Hero.cs.meta");
        std::fs::write(&script, "class Hero {}").unwrap();
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 000000000000000000000000000000cc\nlabels:\n- player\nMonoImporter:\n  executionOrder: -42\n  userData: \n",
        )
        .unwrap();

        let roots = [Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }];
        let first = AssetDb::scan_with_cache(&roots, Some(&cache_dir));
        let hero = first.by_path("Assets/Hero.cs").unwrap();
        assert_eq!(hero.execution_order, -42);
        assert_eq!(hero.labels, ["player"]);
        assert!(cache_dir.join(ASSET_META_CACHE_FILE).is_file());

        // Advance cache's recorded_at_ns past the racy-mtime window and verify lookup hits.
        let mut loaded = MetaHeaderCache::load(&cache_dir);
        let stamp = meta_file_stamp(&meta).unwrap();
        let key = meta.to_string_lossy().into_owned();
        assert!(loaded.lookup(&key, stamp).is_none()); // freshly written -> racy window guard
        loaded.recorded_at_ns = loaded
            .recorded_at_ns
            .saturating_add(RACY_MTIME_MARGIN_NS + 1_000_000_000);
        let (cached_header, _) = loaded
            .lookup(&key, stamp)
            .expect("cache should hit after racy window");
        assert_eq!(cached_header.execution_order, -42);
        assert_eq!(cached_header.labels, ["player"]);

        // Control: editing the .meta file invalidates the cached stamp immediately.
        std::fs::write(
            &meta,
            "fileFormatVersion: 2\nguid: 000000000000000000000000000000cc\nlabels:\n- player\n- updated\nMonoImporter:\n  executionOrder: 99\n  userData: \n",
        )
        .unwrap();
        let updated_stamp = meta_file_stamp(&meta).unwrap();
        assert!(loaded.lookup(&key, updated_stamp).is_none());
        let second = AssetDb::scan_with_cache(&roots, Some(&cache_dir));
        let hero2 = second.by_path("Assets/Hero.cs").unwrap();
        assert_eq!(hero2.execution_order, 99);
        assert_eq!(hero2.labels, ["player", "updated"]);

        // Control: wrong version / corrupt cache file is ignored cleanly and regenerated.
        let mut bad_bytes = std::fs::read(cache_dir.join(ASSET_META_CACHE_FILE)).unwrap();
        bad_bytes[4..8].copy_from_slice(&(ASSET_META_CACHE_VERSION + 1).to_le_bytes());
        std::fs::write(cache_dir.join(ASSET_META_CACHE_FILE), &bad_bytes).unwrap();
        assert!(MetaHeaderCache::load(&cache_dir).entries.is_empty());
        let third = AssetDb::scan_with_cache(&roots, Some(&cache_dir));
        assert_eq!(third.by_path("Assets/Hero.cs").unwrap().execution_order, 99);
        assert!(!MetaHeaderCache::load(&cache_dir).entries.is_empty());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(unix)]
    #[test]
    fn scan_ignores_symlink_pointing_to_ancestor_above_root() {
        use std::os::unix::fs::symlink;

        let dir = std::env::temp_dir().join(format!(
            "unbound-assetdb-parent-cycle-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        std::fs::write(assets.join("Real.txt"), "real").unwrap();
        std::fs::write(
            assets.join("Real.txt.meta"),
            "fileFormatVersion: 2\nguid: 000000000000000000000000000000dd\n",
        )
        .unwrap();
        // Symlink inside Assets pointing to root.parent() (`dir`) must be treated as a cycle
        // immediately so Assets/ is not re-entered and duplicated.
        symlink(&dir, assets.join("ParentCycle")).unwrap();
        std::fs::write(
            assets.join("ParentCycle.meta"),
            "fileFormatVersion: 2\nguid: 000000000000000000000000000000de\n",
        )
        .unwrap();

        let roots = [Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }];
        let db = AssetDb::scan(&roots);
        assert!(db.by_path("Assets/Real.txt").is_some());
        assert!(
            db.by_path("Assets/ParentCycle/Assets/Real.txt").is_none(),
            "symlink to ancestor above root must not re-enter Assets/"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn meta_info_fields_parse_and_round_trip_through_binary_cache_v2() {
        let scripted_meta = "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nimporterOverride:\n  nativeImporterType: 2089858483\n  scriptedImporterType:\n    serializedVersion: 2\n    Hash: AABBCCDDEEFF00112233445566778899\nScriptedImporter:\n  script: {fileID: 11500000, guid: 99887766554433221100ffeeddccbbaa, type: 3}\n";
        let fields = parse_meta_info_fields(scripted_meta);
        assert!(fields.has_importer_override);
        assert_eq!(
            fields.importer_override_hash.as_deref(),
            Some("aabbccddeeff00112233445566778899")
        );
        assert_eq!(
            fields.scripted_importer,
            Some(("99887766554433221100ffeeddccbbaa".into(), 11500000))
        );
        assert_eq!(fields.main_object_file_id, None);

        let yaml_meta = "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nNativeFormatImporter:\n  mainObjectFileID: 2100000\n";
        let yaml_fields = parse_meta_info_fields(yaml_meta);
        assert!(!yaml_fields.has_importer_override);
        assert_eq!(yaml_fields.main_object_file_id, Some(2100000));

        // Zero / -1 mainObjectFileID stays None so asset-info falls back to YAML inspection.
        let zero_meta = "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nNativeFormatImporter:\n  mainObjectFileID: 0\n";
        assert_eq!(parse_meta_info_fields(zero_meta).main_object_file_id, None);

        let mut map = HashMap::new();
        map.insert(
            "Assets/Custom.ext.meta".into(),
            CachedMetaHeader {
                mtime_ns: 12345,
                len: 200,
                ino: 77,
                header: MetaHeader {
                    guid: Guid::parse("11111111111111111111111111111111"),
                    labels: vec!["lbl".into()],
                    importer: Some("ScriptedImporter".into()),
                    bundle: Bundle::default(),
                    execution_order: 0,
                    info: fields.clone(),
                },
                authored_guid: None,
            },
        );
        let encoded = encode_meta_cache(999_000_000_000, &map);
        let (ts, decoded) = decode_meta_cache(&encoded).expect("v2 cache decodes");
        assert_eq!(ts, 999_000_000_000);
        assert_eq!(decoded["Assets/Custom.ext.meta"].header.info, fields);

        // Control: changes() must detect .meta edits that alter only MetaInfoFields
        // (mainObjectFileID / importerOverride) while keeping guid, labels, importer, bundle,
        // and execution_order unchanged.
        let dir = std::env::temp_dir().join(format!(
            "unbound-assetdb-meta-info-changes-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();
        let mat = assets.join("Item.mat");
        let mat_meta = assets.join("Item.mat.meta");
        std::fs::write(&mat, "%YAML 1.1\n").unwrap();
        std::fs::write(
            &mat_meta,
            "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\nNativeFormatImporter:\n  mainObjectFileID: 2100000\n",
        )
        .unwrap();
        let roots = [Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }];
        let mut db = AssetDb::scan(&roots);
        assert!(changes(&db, &roots, |_| false).0.is_empty());

        std::fs::write(
            &mat_meta,
            "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\nNativeFormatImporter:\n  mainObjectFileID: 21000009\n",
        )
        .unwrap();
        let (changed, gone) = changes(&db, &roots, |_| false);
        assert_eq!(changed, vec!["Assets/Item.mat".to_string()]);
        assert!(gone.is_empty());

        let header = read_meta_header(&mat_meta);
        db.set_header("Assets/Item.mat", header);
        assert_eq!(
            db.by_path("Assets/Item.mat")
                .unwrap()
                .info
                .main_object_file_id,
            Some(21000009)
        );
        assert!(changes(&db, &roots, |_| false).0.is_empty());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn by_path_normalizes_windows_backslashes_and_case() {
        let mut db = AssetDb::default();
        let guid = Guid(0x5555_6666_7777_8888_9999_aaaa_bbbb_cccc);
        db.insert(Asset {
            guid,
            path: "Assets/Scenes/Main.unity".into(),
            file: PathBuf::from("/proj/Assets/Scenes/Main.unity"),
            is_folder: false,
            labels: Vec::new(),
            importer: None,
            bundle: Default::default(),
            execution_order: 0,
            info: Default::default(),
        });

        assert_eq!(db.by_path(r"Assets\Scenes\Main.unity").unwrap().guid, guid);
        assert_eq!(db.by_path(r"assets\SCENES\main.unity").unwrap().guid, guid);
        assert!(db.by_path(r"Assets\Scenes\Missing.unity").is_none());

        db.remove_path(r"Assets\Scenes\Main.unity");
        assert!(db.by_path("Assets/Scenes/Main.unity").is_none());
    }
}
