//! The import cache: importer outputs stored by a key derived from everything they depend on.
//!
//! Key = blake3 of: [`IMPORTER_FORMAT_VERSION`], [`unbound_source_identity::ASSET_IMPORTERS`], the
//! importer's [`Importer::KIND`], [`Importer::VERSION`] and [`Importer::options_key`], the blake3
//! of the source file's bytes and the blake3 of its `.meta` bytes, and the paths/content hashes of
//! additional authored inputs declared by the importer, including absent files. Any change to an
//! input or producing code is a different key. Old entries are simply left behind (`unbound cache
//! gc` territory).
//!
//! Entries live at `<dir>/<kind>/<key[..2]>/<key>.bin` (for a project, `dir` is
//! `<project>/Library/Unbound/Imports`): a small header, then the postcard encoding of the output,
//! LZ4-compressed. Files are written to a temporary name and renamed, so a reader never sees a
//! partial entry and concurrent importers of the same asset are harmless.
//!
//! Fast path: hashing every source on each start would read the whole project. An index maps each
//! file path to its `(mtime, size)` and content hash; files whose `mtime` and size match are not
//! read. The index is one file, `<dir>/index.bin`, replaced atomically by [`AssetCache::save`]
//! (also on drop).
//!
//! All methods take `&self` and are safe to call from many threads (rayon).
use crate::{IMPORTER_FORMAT_VERSION, Importer};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    fs,
    io::Read,
    path::{Path, PathBuf},
    sync::{
        Arc, Condvar, Mutex, RwLock,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
    },
    time::UNIX_EPOCH,
};
use unbound_yaml::Value;

/// Magic and layout version of an entry file (`[magic: 4][header_len: u32][header][lz4_payload]`).
const ENTRY_MAGIC: &[u8; 4] = b"UAI2";
/// Maximum accepted uncompressed header size when reading a cache entry's fast header.
const MAX_HEADER_BYTES: usize = 1024 * 1024;
/// Layout version of the index file; a mismatch discards the index.
const INDEX_VERSION: u32 = 1;

/// Whether a request was served from the cache.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Hit,
    Imported,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize)]
struct FileStamp {
    mtime_ns: u128,
    size: u64,
    hash: [u8; 32],
}

#[derive(Default, Serialize, Deserialize)]
struct Index {
    version: u32,
    files: HashMap<String, FileStamp>,
}

/// Number of hash-index shards to avoid cross-thread `RwLock` contention during parallel prewarm.
const INDEX_SHARDS: usize = 64;

fn shard_index(key: &str) -> usize {
    let mut h: u64 = 0xcbf2_9ce4_8422_2325;
    for &b in key.as_bytes() {
        h ^= b as u64;
        h = h.wrapping_mul(0x0000_0100_0000_01b3);
    }
    (h as usize) & (INDEX_SHARDS - 1)
}

pub struct AssetCache {
    dir: PathBuf,
    shards: Box<[RwLock<HashMap<String, FileStamp>>]>,
    dirty: AtomicBool,
    dirty_updates: AtomicUsize,
    /// Settings an asset imports with in this session in place of its `.meta`'s (what the
    /// project's AssetPostprocessors' preprocessors set), by `.meta` path, with their hash.
    settings: Mutex<HashMap<PathBuf, (Arc<Value>, [u8; 32])>>,
    /// Per-`(kind, key)` singleflight coordination so concurrent prefetch/atlas threads do not
    /// redundantly import and compress the same uncached asset simultaneously.
    in_flight: Mutex<HashMap<(String, String), Arc<(Mutex<bool>, Condvar)>>>,
}

struct InFlightGuard<'a> {
    cache: &'a AssetCache,
    key: (String, String),
    state: Arc<(Mutex<bool>, Condvar)>,
}

impl Drop for InFlightGuard<'_> {
    fn drop(&mut self) {
        let mut map = self
            .cache
            .in_flight
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        map.remove(&self.key);
        drop(map);
        let (done_lock, cvar) = &*self.state;
        *done_lock.lock().unwrap_or_else(|e| e.into_inner()) = true;
        cvar.notify_all();
    }
}

impl AssetCache {
    /// A cache rooted at `dir` (created on first write). Loads the file index if there is one.
    pub fn new(dir: impl Into<PathBuf>) -> Self {
        let dir = dir.into();
        let loaded = fs::read(dir.join("index.bin"))
            .ok()
            .and_then(|bytes| postcard::from_bytes::<Index>(&bytes).ok())
            .filter(|index| index.version == INDEX_VERSION)
            .map(|index| index.files)
            .unwrap_or_default();
        let mut buckets: Vec<HashMap<String, FileStamp>> =
            (0..INDEX_SHARDS).map(|_| HashMap::new()).collect();
        for (path, stamp) in loaded {
            let s = shard_index(&path);
            buckets[s].insert(path, stamp);
        }
        let shards = buckets
            .into_iter()
            .map(RwLock::new)
            .collect::<Vec<_>>()
            .into_boxed_slice();
        Self {
            dir,
            shards,
            dirty: AtomicBool::new(false),
            dirty_updates: AtomicUsize::new(0),
            settings: Mutex::new(HashMap::new()),
            in_flight: Mutex::new(HashMap::new()),
        }
    }

    /// The cache of a project: `<project>/Library/Unbound/Imports`.
    pub fn for_project(project_root: &Path) -> Self {
        Self::new(unbound_project::unbound_dir(project_root).join("Imports"))
    }

    pub fn dir(&self) -> &Path {
        &self.dir
    }

    /// From now on the asset whose `.meta` is `meta` imports with `settings` (the whole `.meta`
    /// tree) in place of the file's: part of its entries' keys, so an entry imported with other
    /// settings is never used for it.
    pub fn set_settings(&self, meta: &Path, settings: Value) -> Result<()> {
        let mut hasher = blake3::Hasher::new();
        hasher.update(b"unbound-import-settings\0");
        hasher.update(&postcard::to_allocvec(&settings).context("encoding the import settings")?);
        let hash = *hasher.finalize().as_bytes();
        self.settings
            .lock()
            .unwrap()
            .insert(meta.to_path_buf(), (Arc::new(settings), hash));
        Ok(())
    }

    /// Removes any in-memory `.meta` settings override for `meta` so subsequent imports read the
    /// `.meta` file on disk again.
    pub fn clear_settings(&self, meta: &Path) {
        self.settings.lock().unwrap().remove(meta);
    }

    /// Returns whether an in-memory `.meta` override installed via [`AssetCache::set_settings`] is
    /// currently active for `meta`.
    pub fn has_settings_override(&self, meta: &Path) -> bool {
        self.settings.lock().unwrap().contains_key(meta)
    }

    /// Returns the effective blake3 hash for `meta`: the in-memory [`AssetCache::set_settings`]
    /// override hash when active, otherwise the content hash of `meta` on disk (if present).
    pub fn effective_meta_hash(&self, meta: &Path) -> Option<[u8; 32]> {
        if let Some((_, hash)) = self.settings.lock().unwrap().get(meta) {
            return Some(*hash);
        }
        self.content_hash_of(meta).ok()
    }

    /// The imported `source`, from the cache or by running `importer` (and storing the result).
    /// `meta` is the asset's `.meta` file; a missing `.meta` imports with default settings.
    pub fn get_or_import<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<Arc<I::Output>> {
        self.get_or_import_traced(importer, source, meta)
            .map(|(output, _)| output)
    }

    /// [`AssetCache::get_or_import`], also telling whether the cache had it.
    pub fn get_or_import_traced<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<(Arc<I::Output>, Outcome)> {
        self.get_or_import_internal(importer, source, meta, true)
    }

    /// Like [`AssetCache::get_or_import`], but leaves lazy auxiliary blobs dehydrated so callers
    /// that do not need them (such as GPU-compressed texture uploads) skip reading and
    /// decompressing CPU-only data.
    pub fn get_or_import_shallow<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<Arc<I::Output>> {
        self.get_or_import_shallow_traced(importer, source, meta)
            .map(|(output, _)| output)
    }

    /// [`AssetCache::get_or_import_shallow`], also telling whether the cache had it.
    pub fn get_or_import_shallow_traced<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<(Arc<I::Output>, Outcome)> {
        self.get_or_import_internal(importer, source, meta, false)
    }

    /// Computes the content-addressed cache key once and, unless `already_loaded(&key)` returns
    /// true, fetches or imports the entry (hydrated when `hydrate` is true, shallow otherwise).
    /// Avoids computing the entry key twice in prefetch loops.
    pub fn get_or_import_if_absent<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
        hydrate: bool,
        already_loaded: impl FnOnce(&str) -> bool,
    ) -> Result<Option<(String, Arc<I::Output>)>> {
        let (key, source_bytes, settings, meta_bytes) =
            self.compute_entry_key(importer, source, meta)?;
        if already_loaded(&key) {
            return Ok(None);
        }
        let (output, _) = self.finish_get_or_import(
            importer,
            source,
            meta,
            hydrate,
            key.clone(),
            source_bytes,
            settings,
            meta_bytes,
        )?;
        Ok(Some((key, output)))
    }

    /// Ensures the disk cache blob for `(importer, source, meta)` exists, computing the entry key
    /// only once and returning `(Some(output), key, Outcome::Imported)` when newly imported or
    /// `(None, key, Outcome::Hit)` when the blob is already present on disk.
    ///
    /// Unlike calling `entry_key` followed by `get_or_import_shallow_traced`, this forwards the
    /// source and `.meta` bytes already read while hashing directly into `finish_get_or_import`,
    /// eliminating redundant file reads on cold pre-warm runs.
    pub fn prewarm_traced<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
        hydrate: bool,
    ) -> Result<(Option<Arc<I::Output>>, String, Outcome)> {
        let (key, source_bytes, settings, meta_bytes) =
            self.compute_entry_key(importer, source, meta)?;
        if self.has_blob(I::KIND, &key) {
            return Ok((None, key, Outcome::Hit));
        }
        let (output, outcome) = self.finish_get_or_import(
            importer,
            source,
            meta,
            hydrate,
            key.clone(),
            source_bytes,
            settings,
            meta_bytes,
        )?;
        Ok((Some(output), key, outcome))
    }

    /// Ensures the disk cache blob for `(importer, source, meta)` exists, computing the entry key
    /// only once and skipping disk read/deserialization when the blob is already present.
    pub fn warm_disk_cache<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<()> {
        let _ = self.prewarm_traced(importer, source, meta, true)?;
        Ok(())
    }

    /// Number of newly hashed file-index updates pending since the last [`AssetCache::save`].
    pub fn dirty_updates(&self) -> usize {
        self.dirty_updates.load(Ordering::Relaxed)
    }

    /// Computes the content-addressed cache key for `(importer, source, meta)` without reading or
    /// decoding the cached entry.
    pub fn entry_key<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<String> {
        let (key, _, _, _) = self.compute_entry_key(importer, source, meta)?;
        Ok(key)
    }

    /// Reads the small uncompressed header stored at the front of the cached entry for
    /// `(importer, source, meta)` without reading or decompressing the entry payload. Returns the
    /// cache key and `Some(header)` on a valid cached header hit, or `None` on a miss.
    pub fn get_header<I: Importer, H: for<'de> Deserialize<'de>>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<(String, Option<H>)> {
        let (key, _, _, _) = self.compute_entry_key(importer, source, meta)?;
        let header = self.read_header::<H>(I::KIND, &key);
        Ok((key, header))
    }

    /// Reads only the uncompressed header of the cached entry at `(kind, key)`, returning `None`
    /// when absent, corrupt, or headerless.
    pub fn read_header<H: for<'de> Deserialize<'de>>(&self, kind: &str, key: &str) -> Option<H> {
        let path = self.blob_path(kind, key).ok()?;
        let mut file = fs::File::open(&path).ok()?;
        let mut prefix = [0u8; 8];
        file.read_exact(&mut prefix).ok()?;
        if &prefix[..4] != ENTRY_MAGIC {
            return None;
        }
        let header_len = u32::from_le_bytes(prefix[4..8].try_into().ok()?) as usize;
        if header_len == 0 || header_len > MAX_HEADER_BYTES {
            return None;
        }
        let mut header_bytes = vec![0u8; header_len];
        file.read_exact(&mut header_bytes).ok()?;
        postcard::from_bytes(&header_bytes).ok()
    }

    #[allow(clippy::type_complexity)]
    fn compute_entry_key<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
    ) -> Result<(
        String,
        Option<Vec<u8>>,
        Option<(Arc<Value>, [u8; 32])>,
        Option<Vec<u8>>,
    )> {
        let (source_hash, source_bytes) = self
            .content_hash(source)
            .with_context(|| format!("reading {}", source.display()))?;
        let settings = self.settings.lock().unwrap().get(meta).cloned();
        let (meta_hash, meta_bytes) = match &settings {
            Some((_, hash)) => (*hash, None),
            None if meta.as_os_str().is_empty() => {
                (*blake3::hash(b"").as_bytes(), Some(Vec::new()))
            }
            None => match self.content_hash(meta) {
                Ok(found) => found,
                Err(_) if !meta.exists() => (*blake3::hash(b"").as_bytes(), Some(Vec::new())),
                Err(e) => return Err(e.context(format!("reading {}", meta.display()))),
            },
        };
        let mut inputs = blake3::Hasher::new();
        inputs.update(&source_hash);
        let deps = importer.dependencies(source)?;
        if deps.len() >= 16 {
            use rayon::prelude::*;
            let hashed: Vec<Result<Option<[u8; 32]>>> = deps
                .par_iter()
                .map(|dependency| match self.content_hash(dependency) {
                    Ok((hash, _)) => Ok(Some(hash)),
                    Err(e)
                        if e.downcast_ref::<std::io::Error>()
                            .is_some_and(|e| e.kind() == std::io::ErrorKind::NotFound) =>
                    {
                        Ok(None)
                    }
                    Err(e) => Err(e.context(format!("reading {}", dependency.display()))),
                })
                .collect();
            for (dependency, result) in deps.iter().zip(hashed) {
                let name = dependency.to_string_lossy();
                inputs.update(&(name.len() as u64).to_le_bytes());
                inputs.update(name.as_bytes());
                match result? {
                    Some(hash) => {
                        inputs.update(&[1]);
                        inputs.update(&hash);
                    }
                    None => {
                        inputs.update(&[0]);
                    }
                }
            }
        } else {
            for dependency in deps {
                let name = dependency.to_string_lossy();
                inputs.update(&(name.len() as u64).to_le_bytes());
                inputs.update(name.as_bytes());
                match self.content_hash(&dependency) {
                    Ok((hash, _)) => {
                        inputs.update(&[1]);
                        inputs.update(&hash);
                    }
                    Err(e)
                        if e.downcast_ref::<std::io::Error>()
                            .is_some_and(|e| e.kind() == std::io::ErrorKind::NotFound) =>
                    {
                        inputs.update(&[0]);
                    }
                    Err(e) => return Err(e.context(format!("reading {}", dependency.display()))),
                }
            }
        }
        let tool = importer.source_key(source)?;
        if !tool.is_empty() {
            inputs.update(&(tool.len() as u64).to_le_bytes());
            inputs.update(tool.as_bytes());
        }
        let key = entry_key::<I>(importer, inputs.finalize().as_bytes(), &meta_hash);
        Ok((key, source_bytes, settings, meta_bytes))
    }

    fn get_or_import_internal<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
        hydrate: bool,
    ) -> Result<(Arc<I::Output>, Outcome)> {
        let (key, source_bytes, settings, meta_bytes) =
            self.compute_entry_key(importer, source, meta)?;
        self.finish_get_or_import(
            importer,
            source,
            meta,
            hydrate,
            key,
            source_bytes,
            settings,
            meta_bytes,
        )
    }

    fn try_read_cached<I: Importer>(
        &self,
        importer: &I,
        path: &Path,
        hydrate: bool,
    ) -> Option<I::Output> {
        let bytes = fs::read(path).ok()?;
        match decode_entry::<I::Output>(bytes) {
            Ok(mut output) if importer.is_cache_valid_in(&output, self) => {
                if hydrate {
                    match importer.hydrate(&mut output, self) {
                        Ok(()) => Some(output),
                        Err(e) => {
                            tracing::warn!(
                                "reimporting cache entry {} whose auxiliary blob failed to decode: {e:#}",
                                path.display()
                            );
                            None
                        }
                    }
                } else {
                    Some(output)
                }
            }
            Ok(_) => {
                tracing::warn!(
                    "reimporting cache entry {} with missing auxiliary data",
                    path.display()
                );
                None
            }
            Err(e) => {
                tracing::warn!("discarding cache entry {}: {e:#}", path.display());
                None
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn finish_get_or_import<I: Importer>(
        &self,
        importer: &I,
        source: &Path,
        meta: &Path,
        hydrate: bool,
        key: String,
        mut source_bytes: Option<Vec<u8>>,
        settings: Option<(Arc<Value>, [u8; 32])>,
        meta_bytes: Option<Vec<u8>>,
    ) -> Result<(Arc<I::Output>, Outcome)> {
        let path = self.entry_path(I::KIND, &key);

        if let Some(hit) = self.try_read_cached(importer, &path, hydrate) {
            return Ok((Arc::new(hit), Outcome::Hit));
        }

        // Deduplicate concurrent cold imports of the same `(kind, key)` across worker threads
        // (e.g., overlapping scene texture prefetch and sprite-atlas source packing).
        let flight_key = (I::KIND.to_string(), key.clone());
        let _leader_guard = loop {
            let wait_for = {
                let mut map = self.in_flight.lock().unwrap_or_else(|e| e.into_inner());
                if let Some(existing) = map.get(&flight_key) {
                    Some(Arc::clone(existing))
                } else {
                    let state = Arc::new((Mutex::new(false), Condvar::new()));
                    map.insert(flight_key.clone(), Arc::clone(&state));
                    break InFlightGuard {
                        cache: self,
                        key: flight_key,
                        state,
                    };
                }
            };
            if let Some(state) = wait_for {
                let (done_lock, cvar) = &*state;
                let mut done = done_lock.lock().unwrap_or_else(|e| e.into_inner());
                while !*done {
                    done = cvar.wait(done).unwrap_or_else(|e| e.into_inner());
                }
                if let Some(hit) = self.try_read_cached(importer, &path, hydrate) {
                    return Ok((Arc::new(hit), Outcome::Hit));
                }
            }
        };

        // Re-check disk once after acquiring leadership in case a prior leader just published it.
        if let Some(hit) = self.try_read_cached(importer, &path, hydrate) {
            return Ok((Arc::new(hit), Outcome::Hit));
        }

        // Release raw source bytes and parsed `.meta` YAML before cache encoding/compression so
        // large images (e.g. 64–133 MB TIFF/TGA) do not overlap with serialized/LZ4 cache buffers.
        let mut output = {
            let source_bytes = match source_bytes.take() {
                Some(bytes) => bytes,
                None => {
                    fs::read(source).with_context(|| format!("reading {}", source.display()))?
                }
            };
            let parsed;
            let meta_value: &Value = match &settings {
                Some((value, _)) => value,
                None => {
                    let meta_bytes = match meta_bytes {
                        Some(bytes) => bytes,
                        None => {
                            fs::read(meta).with_context(|| format!("reading {}", meta.display()))?
                        }
                    };
                    parsed = parse_meta(meta, &meta_bytes)
                        .with_context(|| format!("parsing {}", meta.display()))?;
                    &parsed
                }
            };
            importer.import_with_hydrate(source, &source_bytes, meta_value, hydrate)?
        };
        drop(settings);
        let header = importer.cache_header(&output);
        match importer.encode_for_cache(&mut output, self, hydrate) {
            Ok(payload) => {
                if let Err(e) = encode_payload(header.as_deref().unwrap_or(&[]), &payload)
                    .and_then(|bytes| self.write_atomic(&path, &bytes))
                {
                    tracing::warn!("cannot write cache entry {}: {e:#}", path.display());
                }
            }
            Err(e) => tracing::warn!("cannot encode cache entry {}: {e:#}", path.display()),
        }
        Ok((Arc::new(output), Outcome::Imported))
    }

    /// The content hash of `path`, from the index when its mtime and size are unchanged; else the
    /// file is read (and its bytes returned, so the caller need not read it again).
    fn content_hash(&self, path: &Path) -> Result<([u8; 32], Option<Vec<u8>>)> {
        let stat = fs::metadata(path)?;
        let mtime_ns = stat
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let size = stat.len();
        if mtime_ns != 0
            && let Some(hash) = self.cached_hash(path, mtime_ns, size)
        {
            return Ok((hash, None));
        }
        let bytes = fs::read(path)?;
        let hash = *blake3::hash(&bytes).as_bytes();
        // A file rewritten between the stat and the read gets a fresh stat next time.
        if bytes.len() as u64 == size {
            let name = path.to_string_lossy().into_owned();
            let shard = shard_index(&name);
            self.shards[shard].write().unwrap().insert(
                name,
                FileStamp {
                    mtime_ns,
                    size,
                    hash,
                },
            );
            self.dirty.store(true, Ordering::Relaxed);
            self.dirty_updates.fetch_add(1, Ordering::Relaxed);
        }
        Ok((hash, Some(bytes)))
    }

    /// Returns a cached BLAKE3 hash for `path` if the index holds a matching `(mtime_ns, size)`.
    pub fn cached_hash(&self, path: &Path, mtime_ns: u128, size: u64) -> Option<[u8; 32]> {
        if mtime_ns == 0 {
            return None;
        }
        let key: std::borrow::Cow<'_, str> = match path.to_str() {
            Some(s) => std::borrow::Cow::Borrowed(s),
            None => path.to_string_lossy(),
        };
        let shard = shard_index(key.as_ref());
        let map = self.shards[shard].read().unwrap();
        let stamp = map.get(key.as_ref())?;
        (stamp.mtime_ns == mtime_ns && stamp.size == size).then_some(stamp.hash)
    }

    /// Batch-inserts freshly computed `(path, mtime_ns, size, blake3_hash)` entries into the index.
    pub fn record_hashes(&self, stamps: impl IntoIterator<Item = (String, u128, u64, [u8; 32])>) {
        let mut grouped: Vec<Vec<(String, FileStamp)>> =
            (0..INDEX_SHARDS).map(|_| Vec::new()).collect();
        let mut added = 0usize;
        for (path, mtime_ns, size, hash) in stamps {
            if mtime_ns == 0 {
                continue;
            }
            let s = shard_index(&path);
            grouped[s].push((
                path,
                FileStamp {
                    mtime_ns,
                    size,
                    hash,
                },
            ));
            added += 1;
        }
        if added == 0 {
            return;
        }
        for (s, batch) in grouped.into_iter().enumerate() {
            if batch.is_empty() {
                continue;
            }
            let mut map = self.shards[s].write().unwrap();
            map.reserve(batch.len());
            for (path, stamp) in batch {
                match map.entry(path) {
                    std::collections::hash_map::Entry::Occupied(mut existing) => {
                        if existing.get().mtime_ns <= stamp.mtime_ns {
                            existing.insert(stamp);
                        }
                    }
                    std::collections::hash_map::Entry::Vacant(vacant) => {
                        vacant.insert(stamp);
                    }
                }
            }
        }
        self.dirty.store(true, Ordering::Relaxed);
        self.dirty_updates.fetch_add(added, Ordering::Relaxed);
    }

    /// Returns the blake3 content hash of `path`, reusing the `(mtime, size)` fast path in the
    /// index when unchanged.
    pub fn content_hash_of(&self, path: &Path) -> Result<[u8; 32]> {
        self.content_hash(path).map(|(hash, _)| hash)
    }

    /// Stores a blob under `<dir>/<kind>/<key[..2]>/<key>.bin` using an explicit 64-hex key.
    pub fn put_keyed_blob<T: Serialize>(&self, kind: &str, key: &str, value: &T) -> Result<()> {
        let path = self.blob_path(kind, key)?;
        let payload = postcard::to_allocvec(value)?;
        let bytes = encode_payload(&[], &payload)?;
        drop(payload);
        self.write_atomic(&path, &bytes)
    }

    /// Stores a blob with an uncompressed fast-read header (readable via [`AssetCache::read_header`]
    /// without decompressing the payload) under `<dir>/<kind>/<key[..2]>/<key>.bin`.
    pub fn put_keyed_blob_with_header<H: Serialize, T: Serialize>(
        &self,
        kind: &str,
        key: &str,
        header: &H,
        value: &T,
    ) -> Result<()> {
        let path = self.blob_path(kind, key)?;
        let header_bytes = postcard::to_allocvec(header)?;
        if header_bytes.is_empty() || header_bytes.len() > MAX_HEADER_BYTES {
            bail!(
                "cache blob header size {} out of bounds (1..={MAX_HEADER_BYTES})",
                header_bytes.len()
            );
        }
        let payload = postcard::to_allocvec(value)?;
        let bytes = encode_payload(&header_bytes, &payload)?;
        drop(payload);
        self.write_atomic(&path, &bytes)
    }

    /// Stores a content-addressed auxiliary blob under `<dir>/<kind>/<key[..2]>/<key>.bin` and
    /// returns its 64-character hex key.
    ///
    /// The key hashes [`IMPORTER_FORMAT_VERSION`], [`unbound_source_identity::ASSET_IMPORTERS`],
    /// `kind`, `version`, and the encoded payload, so format, layout, or producer changes produce a
    /// distinct key and never read stale data.
    pub fn put_blob<T: Serialize>(&self, kind: &str, version: u32, value: &T) -> Result<String> {
        let payload = postcard::to_allocvec(value)?;
        let key = blob_key_with_identity(
            kind,
            version,
            &payload,
            unbound_source_identity::ASSET_IMPORTERS,
        );
        let path = self.entry_path(kind, &key);
        if path.is_file() {
            return Ok(key);
        }
        let bytes = encode_payload(&[], &payload)?;
        drop(payload);
        self.write_atomic(&path, &bytes)?;
        Ok(key)
    }

    /// Reads an auxiliary blob previously stored with [`AssetCache::put_blob`].
    /// Removes the file if decoding fails so a subsequent re-import's `put_blob` can self-heal.
    pub fn get_blob<T: for<'de> Deserialize<'de>>(&self, kind: &str, key: &str) -> Result<T> {
        let path = self.blob_path(kind, key)?;
        let bytes =
            fs::read(&path).with_context(|| format!("reading cache blob {}", path.display()))?;
        match decode_entry(bytes) {
            Ok(value) => Ok(value),
            Err(e) => {
                let _ = fs::remove_file(&path);
                Err(e).with_context(|| format!("decoding cache blob {}", path.display()))
            }
        }
    }

    /// Returns whether an auxiliary blob for `kind` and `key` exists on disk.
    pub fn has_blob(&self, kind: &str, key: &str) -> bool {
        self.blob_path(kind, key).is_ok_and(|path| path.is_file())
    }

    /// Returns the on-disk size in bytes of the cached entry or auxiliary blob for `(kind, key)`,
    /// or `None` if the key is invalid or the file does not exist.
    pub fn blob_size(&self, kind: &str, key: &str) -> Option<u64> {
        let path = self.blob_path(kind, key).ok()?;
        fs::metadata(path)
            .ok()
            .filter(|m| m.is_file())
            .map(|m| m.len())
    }

    fn blob_path(&self, kind: &str, key: &str) -> Result<PathBuf> {
        if key.len() != 64 || !key.bytes().all(|b| b.is_ascii_hexdigit()) {
            bail!("invalid cache blob key");
        }
        Ok(self.entry_path(kind, key))
    }

    fn entry_path(&self, kind: &str, key: &str) -> PathBuf {
        self.dir
            .join(kind)
            .join(&key[..2])
            .join(format!("{key}.bin"))
    }

    /// Writes `bytes` to a temporary file next to `path` and renames it into place.
    fn write_atomic(&self, path: &Path, bytes: &[u8]) -> Result<()> {
        static TEMP_COUNTER: AtomicU64 = AtomicU64::new(0);
        let dir = path.parent().context("cache path has no parent")?;
        fs::create_dir_all(dir)?;
        let temp = dir.join(format!(
            ".{}.{}.{}.tmp",
            path.file_name().unwrap().to_string_lossy(),
            std::process::id(),
            TEMP_COUNTER.fetch_add(1, Ordering::Relaxed)
        ));
        fs::write(&temp, bytes)?;
        fs::rename(&temp, path).inspect_err(|_| {
            let _ = fs::remove_file(&temp);
        })?;
        Ok(())
    }

    /// Writes the file index if it changed, merging with any existing on-disk index so multiple
    /// cache handles (such as background prewarm and runtime asset loading) never clobber each
    /// other's file-hash stamps.
    pub fn save(&self) -> Result<()> {
        static INDEX_SAVE_LOCK: Mutex<()> = Mutex::new(());
        if !self.dirty.swap(false, Ordering::Relaxed) {
            return Ok(());
        }
        let _save_guard = INDEX_SAVE_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let index_path = self.dir.join("index.bin");
        let mut merged = fs::read(&index_path)
            .ok()
            .and_then(|bytes| postcard::from_bytes::<Index>(&bytes).ok())
            .filter(|index| index.version == INDEX_VERSION)
            .unwrap_or_else(|| Index {
                version: INDEX_VERSION,
                files: HashMap::new(),
            });
        for shard in self.shards.iter() {
            let map = shard.read().unwrap();
            merged.files.reserve(map.len());
            for (path, stamp) in map.iter() {
                match merged.files.get(path) {
                    Some(existing) if existing.mtime_ns > stamp.mtime_ns => {}
                    _ => {
                        merged.files.insert(path.clone(), *stamp);
                    }
                }
            }
        }
        let bytes = postcard::to_allocvec(&merged)?;
        let res = self
            .write_atomic(&index_path, &bytes)
            .inspect_err(|_| self.dirty.store(true, Ordering::Relaxed));
        if res.is_ok() {
            self.dirty_updates.store(0, Ordering::Relaxed);
        }
        res
    }
}

impl Drop for AssetCache {
    fn drop(&mut self) {
        if let Err(e) = self.save() {
            tracing::warn!("cannot save the import cache index: {e:#}");
        }
    }
}

fn blob_key_with_identity(
    kind: &str,
    version: u32,
    payload: &[u8],
    source_identity: &str,
) -> String {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-assets-blob\0");
    hasher.update(&IMPORTER_FORMAT_VERSION.to_le_bytes());
    hasher.update(source_identity.as_bytes());
    hasher.update(b"\0");
    hasher.update(kind.as_bytes());
    hasher.update(b"\0");
    hasher.update(&version.to_le_bytes());
    hasher.update(payload);
    hasher.finalize().to_hex().to_string()
}

fn entry_key<I: Importer>(importer: &I, source_hash: &[u8; 32], meta_hash: &[u8; 32]) -> String {
    entry_key_with_identity::<I>(
        importer,
        source_hash,
        meta_hash,
        unbound_source_identity::ASSET_IMPORTERS,
    )
}

fn entry_key_with_identity<I: Importer>(
    importer: &I,
    source_hash: &[u8; 32],
    meta_hash: &[u8; 32],
    source_identity: &str,
) -> String {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-assets\0");
    hasher.update(&IMPORTER_FORMAT_VERSION.to_le_bytes());
    hasher.update(source_identity.as_bytes());
    hasher.update(b"\0");
    hasher.update(I::KIND.as_bytes());
    hasher.update(b"\0");
    hasher.update(&I::VERSION.to_le_bytes());
    hasher.update(importer.options_key().as_bytes());
    hasher.update(b"\0");
    hasher.update(source_hash);
    hasher.update(meta_hash);
    hasher.finalize().to_hex().to_string()
}

fn encode_payload(header_bytes: &[u8], payload: &[u8]) -> Result<Vec<u8>> {
    let header_len =
        u32::try_from(header_bytes.len()).context("cache header exceeds 4 GiB limit")?;
    if header_bytes.len() > MAX_HEADER_BYTES {
        bail!("cache header exceeds {MAX_HEADER_BYTES} bytes");
    }
    let uncompressed_len =
        u32::try_from(payload.len()).context("cache entry exceeds LZ4 4 GiB size header")?;
    let max_compressed = lz4_flex::block::get_maximum_output_size(payload.len());
    let prefix_len = ENTRY_MAGIC.len() + 4 + header_bytes.len();
    let payload_offset = prefix_len + 4;
    let mut bytes = vec![0u8; payload_offset + max_compressed];
    bytes[..ENTRY_MAGIC.len()].copy_from_slice(ENTRY_MAGIC);
    bytes[ENTRY_MAGIC.len()..ENTRY_MAGIC.len() + 4].copy_from_slice(&header_len.to_le_bytes());
    bytes[ENTRY_MAGIC.len() + 4..prefix_len].copy_from_slice(header_bytes);
    bytes[prefix_len..payload_offset].copy_from_slice(&uncompressed_len.to_le_bytes());
    let written = lz4_flex::block::compress_into(payload, &mut bytes[payload_offset..])?;
    bytes.truncate(payload_offset + written);
    Ok(bytes)
}

fn decode_entry<T: for<'de> Deserialize<'de>>(bytes: Vec<u8>) -> Result<T> {
    let payload = {
        let Some(rest) = bytes.strip_prefix(ENTRY_MAGIC.as_slice()) else {
            bail!("not a cache entry");
        };
        if rest.len() < 4 {
            bail!("truncated cache entry header");
        }
        let header_len = u32::from_le_bytes(rest[..4].try_into().unwrap()) as usize;
        if header_len > MAX_HEADER_BYTES || rest.len() < 4 + header_len {
            bail!("invalid cache entry header length");
        }
        let compressed = &rest[4 + header_len..];
        lz4_flex::decompress_size_prepended(compressed)?
    };
    // Free the compressed file buffer before deserializing the output struct.
    drop(bytes);
    Ok(postcard::from_bytes(&payload)?)
}

fn parse_meta(meta: &Path, bytes: &[u8]) -> Result<Value> {
    if bytes.is_empty() {
        return Ok(Value::Null);
    }
    let text = std::str::from_utf8(bytes).context("not UTF-8")?;
    let (value, recovered) = unbound_yaml::parse_meta_value_with_recovery(text)?;
    if recovered {
        tracing::warn!(
            "'{}' contains merge conflict markers; recovered its GUID and fell back to default importer settings",
            meta.display()
        );
    }
    Ok(value)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicUsize;

    /// Counts its imports; the output is the source length and the meta's `n`.
    struct Counting(AtomicUsize);

    impl Importer for Counting {
        type Output = (usize, i64);
        const KIND: &'static str = "test";
        const VERSION: u32 = 1;

        fn import(&self, _: &Path, bytes: &[u8], meta: &Value) -> Result<(usize, i64)> {
            self.0.fetch_add(1, Ordering::SeqCst);
            Ok((
                bytes.len(),
                meta.get("n").and_then(Value::as_i64).unwrap_or(-1),
            ))
        }
    }

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "unbound-assets-cache-{name}-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn imports_once_and_tracks_inputs() {
        let dir = temp_dir("inputs");
        let (source, meta) = (dir.join("a.png"), dir.join("a.png.meta"));
        fs::write(&source, b"12345").unwrap();
        fs::write(&meta, "n: 7\n").unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache_dir = dir.join("cache");

        let cache = AssetCache::new(&cache_dir);
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((5, 7), Outcome::Imported));
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((5, 7), Outcome::Hit));
        drop(cache);

        // A new process: the index and the entry are reused.
        let cache = AssetCache::new(&cache_dir);
        assert_eq!(cache.index_snapshot().len(), 2);
        let (_, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Hit);
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);

        // Changing the meta (size changes too) is a new key.
        fs::write(&meta, "n: 42\n").unwrap();
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((5, 42), Outcome::Imported));

        // A missing meta imports with defaults.
        fs::remove_file(&meta).unwrap();
        let out = cache.get_or_import(&importer, &source, &meta).unwrap();
        assert_eq!(*out, (5, -1));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn session_settings_replace_the_meta_and_key_their_own_entries() {
        let dir = temp_dir("settings");
        let (source, meta) = (dir.join("a.png"), dir.join("a.png.meta"));
        fs::write(&source, b"12345").unwrap();
        fs::write(&meta, "n: 7\n").unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache = AssetCache::new(dir.join("cache"));
        assert_eq!(
            *cache.get_or_import(&importer, &source, &meta).unwrap(),
            (5, 7)
        );
        // A preprocessor's settings: imported with them, not with the file's.
        cache
            .set_settings(&meta, unbound_yaml::parse_value("n: 9\n").unwrap())
            .unwrap();
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((5, 9), Outcome::Imported));
        let (_, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Hit);
        // Settings equal to the file's own still key their own entry; another session without
        // settings uses the file's entry again.
        cache
            .set_settings(&meta, unbound_yaml::parse_value("n: 7\n").unwrap())
            .unwrap();
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((5, 7), Outcome::Imported));
        let fresh = AssetCache::new(dir.join("cache"));
        let (out, outcome) = fresh
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((5, 7), Outcome::Hit));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn corrupt_entries_are_reimported() {
        let dir = temp_dir("corrupt");
        let (source, meta) = (dir.join("a.wav"), dir.join("a.wav.meta"));
        fs::write(&source, b"abc").unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache = AssetCache::new(dir.join("cache"));
        cache.get_or_import(&importer, &source, &meta).unwrap();
        for entry in walkdir::WalkDir::new(dir.join("cache/test")) {
            let entry = entry.unwrap();
            if entry.file_type().is_file() {
                fs::write(entry.path(), b"UAI1garbage").unwrap();
            }
        }
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!((*out, outcome), ((3, -1), Outcome::Imported));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn auxiliary_blobs_roundtrip_version_and_validate_keys() {
        let dir = temp_dir("blobs");
        let cache = AssetCache::new(dir.join("cache"));
        let value = vec![1u8, 2, 3, 4, 250, 251, 252, 253];

        let key_v1 = cache.put_blob("test-blobs", 1, &value).unwrap();
        let key_v2 = cache.put_blob("test-blobs", 2, &value).unwrap();
        assert_ne!(key_v1, key_v2);
        assert!(cache.has_blob("test-blobs", &key_v1));
        assert_eq!(
            cache.get_blob::<Vec<u8>>("test-blobs", &key_v1).unwrap(),
            value
        );

        // Encoding matches ENTRY_MAGIC + header_len(0) + lz4_flex::compress_prepend_size byte for byte.
        let payload = postcard::to_allocvec(&value).unwrap();
        let mut expected = Vec::new();
        expected.extend_from_slice(ENTRY_MAGIC);
        expected.extend_from_slice(&0u32.to_le_bytes());
        expected.extend_from_slice(&lz4_flex::compress_prepend_size(&payload));
        assert_eq!(encode_payload(&[], &payload).unwrap(), expected);

        // Invalid keys and missing blobs fail cleanly.
        assert!(!cache.has_blob("test-blobs", "../escape"));
        assert!(!cache.has_blob("test-blobs", "short"));
        assert!(
            cache
                .get_blob::<Vec<u8>>("test-blobs", "../escape")
                .is_err()
        );
        assert!(
            cache
                .get_blob::<Vec<u8>>("test-blobs", &"0".repeat(64))
                .is_err()
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn invalid_cache_entry_is_reimported() {
        struct Validated {
            imports: AtomicUsize,
            valid: AtomicBool,
        }
        impl Importer for Validated {
            type Output = usize;
            const KIND: &'static str = "validated";
            const VERSION: u32 = 1;

            fn import(&self, _: &Path, bytes: &[u8], _: &Value) -> Result<usize> {
                self.imports.fetch_add(1, Ordering::SeqCst);
                Ok(bytes.len())
            }

            fn is_cache_valid(&self, _: &usize) -> bool {
                self.valid.load(Ordering::SeqCst)
            }
        }

        let dir = temp_dir("validated");
        let (source, meta) = (dir.join("a.bin"), dir.join("a.bin.meta"));
        fs::write(&source, b"hello").unwrap();
        let cache = AssetCache::new(dir.join("cache"));
        let importer = Validated {
            imports: AtomicUsize::new(0),
            valid: AtomicBool::new(true),
        };

        let (_, first) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(first, Outcome::Imported);
        let (_, second) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(second, Outcome::Hit);

        importer.valid.store(false, Ordering::SeqCst);
        let (_, third) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(third, Outcome::Imported);
        assert_eq!(importer.imports.load(Ordering::SeqCst), 2);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn header_fast_path_and_shallow_blob_offload_invalidate_cleanly() {
        #[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
        struct Summary {
            len: usize,
            tag: i64,
        }

        #[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
        struct Output {
            summary: Summary,
            #[serde(default)]
            blob_key: Option<String>,
            #[serde(default)]
            heavy: Vec<u8>,
        }

        struct LazyImporter(AtomicUsize);
        impl Importer for LazyImporter {
            type Output = Output;
            const KIND: &'static str = "lazy";
            const VERSION: u32 = 1;

            fn import(&self, _: &Path, bytes: &[u8], meta: &Value) -> Result<Output> {
                self.0.fetch_add(1, Ordering::SeqCst);
                let tag = meta.get("n").and_then(Value::as_i64).unwrap_or(-1);
                Ok(Output {
                    summary: Summary {
                        len: bytes.len(),
                        tag,
                    },
                    blob_key: None,
                    heavy: bytes.repeat(4),
                })
            }

            fn cache_header(&self, output: &Output) -> Option<Vec<u8>> {
                postcard::to_allocvec(&output.summary).ok()
            }

            fn encode_for_cache(
                &self,
                output: &mut Output,
                cache: &AssetCache,
                keep_in_memory: bool,
            ) -> Result<Vec<u8>> {
                let key = cache.put_blob("lazy-heavy", 1, &output.heavy)?;
                output.blob_key = Some(key);
                let saved = std::mem::take(&mut output.heavy);
                let encoded = postcard::to_allocvec(output)?;
                if keep_in_memory {
                    output.heavy = saved;
                }
                Ok(encoded)
            }

            fn hydrate(&self, output: &mut Output, cache: &AssetCache) -> Result<()> {
                if output.heavy.is_empty()
                    && let Some(key) = output.blob_key.as_deref()
                {
                    output.heavy = cache.get_blob("lazy-heavy", key)?;
                }
                Ok(())
            }

            fn is_cache_valid_in(&self, output: &Output, cache: &AssetCache) -> bool {
                output
                    .blob_key
                    .as_deref()
                    .is_none_or(|key| cache.has_blob("lazy-heavy", key))
            }
        }

        let dir = temp_dir("header-lazy");
        let (source, meta) = (dir.join("a.bin"), dir.join("a.bin.meta"));
        fs::write(&source, b"abcdef").unwrap();
        fs::write(&meta, "n: 42\n").unwrap();
        let cache = AssetCache::new(dir.join("cache"));
        let importer = LazyImporter(AtomicUsize::new(0));

        // Miss before first import.
        let (_, missing) = cache
            .get_header::<_, Summary>(&importer, &source, &meta)
            .unwrap();
        assert_eq!(missing, None);

        // Cold shallow import writes header + offloaded blob and drops heavy bytes in memory.
        let (shallow, outcome) = cache
            .get_or_import_shallow_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Imported);
        assert!(shallow.heavy.is_empty());
        let blob_key = shallow.blob_key.clone().expect("blob key stored");

        // Header fast path hits without importing or decoding the payload.
        let (key, header) = cache
            .get_header::<_, Summary>(&importer, &source, &meta)
            .unwrap();
        assert_eq!(header, Some(Summary { len: 6, tag: 42 }));
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);

        // Warm full import hydrates the offloaded blob from disk.
        let (full, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Hit);
        assert_eq!(full.heavy, b"abcdef".repeat(4));
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);

        // Deleting the auxiliary blob forces a clean re-import on the next lookup.
        let blob_path = cache.entry_path("lazy-heavy", &blob_key);
        fs::remove_file(&blob_path).unwrap();
        let (rebuilt, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Imported);
        assert_eq!(rebuilt.heavy, b"abcdef".repeat(4));
        assert_eq!(importer.0.load(Ordering::SeqCst), 2);

        // Corrupting the auxiliary blob triggers re-import, removes the corrupt file, and
        // self-heals so the subsequent lookup hits the cache cleanly.
        fs::write(&blob_path, b"corrupt-aux-blob").unwrap();
        let (repaired, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Imported);
        assert_eq!(repaired.heavy, b"abcdef".repeat(4));
        assert_eq!(importer.0.load(Ordering::SeqCst), 3);
        let (after_repair, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Hit);
        assert_eq!(after_repair.heavy, b"abcdef".repeat(4));
        assert_eq!(importer.0.load(Ordering::SeqCst), 3);

        // Overwriting the entry with a stale UAI1 prefix causes both header and payload reads to reject it.
        let entry_path = cache.entry_path(LazyImporter::KIND, &key);
        fs::write(&entry_path, b"UAI1stale-payload").unwrap();
        assert_eq!(cache.read_header::<Summary>(LazyImporter::KIND, &key), None);
        let (_, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(outcome, Outcome::Imported);
        assert_eq!(importer.0.load(Ordering::SeqCst), 4);

        // Invalid or path-traversal keys are rejected safely without panicking.
        assert_eq!(cache.read_header::<Summary>(LazyImporter::KIND, ""), None);
        assert_eq!(cache.read_header::<Summary>(LazyImporter::KIND, "a"), None);
        assert_eq!(
            cache.read_header::<Summary>(LazyImporter::KIND, "../escape"),
            None
        );
        assert_eq!(cache.read_header::<Summary>(LazyImporter::KIND, "éé"), None);

        // Changing in-memory settings invalidates the header key immediately.
        cache
            .set_settings(&meta, parse_meta(&meta, b"n: 99\n").unwrap())
            .unwrap();
        let (override_key, override_header) = cache
            .get_header::<_, Summary>(&importer, &source, &meta)
            .unwrap();
        assert_ne!(override_key, key);
        assert_eq!(override_header, None);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn imports_asset_when_meta_contains_merge_conflict_markers() {
        let dir = temp_dir("conflict-meta");
        let (source, meta) = (dir.join("model.obj"), dir.join("model.obj.meta"));
        fs::write(&source, b"123456").unwrap();
        fs::write(
            &meta,
            "fileFormatVersion: 2\n<<<<<<< HEAD\nguid: 0123456789abcdef0123456789abcdef\n=======\nguid: fedcba9876543210fedcba9876543210\n>>>>>>> branch\nn: 42\n",
        )
        .unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache = AssetCache::new(dir.join("cache"));
        // Recovers without error and falls back to default settings (`n` omitted -> -1).
        let (out, outcome) = cache
            .get_or_import_traced(&importer, &source, &meta)
            .unwrap();
        assert_eq!(*out, (6, -1));
        assert_eq!(outcome, Outcome::Imported);

        // Control: genuine malformed non-conflict YAML still fails.
        let (bad_src, bad_meta) = (dir.join("bad.obj"), dir.join("bad.obj.meta"));
        fs::write(&bad_src, b"123").unwrap();
        fs::write(
            &bad_meta,
            "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n: [unclosed\n",
        )
        .unwrap();
        assert!(cache.get_or_import(&importer, &bad_src, &bad_meta).is_err());

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn entry_and_blob_keys_invalidate_on_source_identity_and_version_changes() {
        struct CountingV2;
        impl Importer for CountingV2 {
            type Output = (usize, i64);
            const KIND: &'static str = "test";
            const VERSION: u32 = 2;

            fn import(&self, _: &Path, _: &[u8], _: &Value) -> Result<(usize, i64)> {
                Ok((0, 0))
            }
        }

        let importer_v1 = Counting(AtomicUsize::new(0));
        let src = *blake3::hash(b"source").as_bytes();
        let meta = *blake3::hash(b"meta").as_bytes();
        let k_default = entry_key(&importer_v1, &src, &meta);
        let k_explicit = entry_key_with_identity(
            &importer_v1,
            &src,
            &meta,
            unbound_source_identity::ASSET_IMPORTERS,
        );
        assert_eq!(k_default, k_explicit);

        let k_other_id = entry_key_with_identity(&importer_v1, &src, &meta, "different-identity");
        assert_ne!(k_default, k_other_id);

        let k_v2 = entry_key_with_identity(
            &CountingV2,
            &src,
            &meta,
            unbound_source_identity::ASSET_IMPORTERS,
        );
        assert_ne!(k_default, k_v2);

        let blob_a = blob_key_with_identity("aux", 1, b"payload", "id-a");
        let blob_b = blob_key_with_identity("aux", 1, b"payload", "id-b");
        let blob_v2 = blob_key_with_identity("aux", 2, b"payload", "id-a");
        assert_ne!(blob_a, blob_b);
        assert_ne!(blob_a, blob_v2);
    }

    #[test]
    fn concurrent_separate_asset_cache_instances_never_collide_on_temp_files() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-cache-concurrent-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let payload = vec![0x5Au8; 64 * 1024];
        let target = dir.join("shared.bin");
        let handles: Vec<_> = (0..6)
            .map(|_| {
                let dir = dir.clone();
                let target = target.clone();
                let payload = payload.clone();
                std::thread::spawn(move || {
                    let cache = AssetCache::new(&dir);
                    for _ in 0..40 {
                        cache.write_atomic(&target, &payload).unwrap();
                    }
                })
            })
            .collect();
        for h in handles {
            h.join().unwrap();
        }
        assert_eq!(fs::read(&target).unwrap(), payload);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn get_or_import_if_absent_and_warm_disk_cache_compute_key_once_and_track_dirty_updates() {
        let dir = temp_dir("single-key-prefetch");
        let (source, meta) = (dir.join("tex.png"), dir.join("tex.png.meta"));
        fs::write(&source, b"payload-123").unwrap();
        fs::write(&meta, "n: 7\n").unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache = AssetCache::new(dir.join("cache"));

        assert_eq!(cache.dirty_updates(), 0);
        // Skipping via `already_loaded = true` avoids importing or reading the entry.
        let skipped = cache
            .get_or_import_if_absent(&importer, &source, &meta, false, |_| true)
            .unwrap();
        assert!(skipped.is_none());
        assert_eq!(importer.0.load(Ordering::SeqCst), 0);
        assert!(cache.dirty_updates() >= 2); // source + meta hashed

        // Fetching with `already_loaded = false` imports once and returns the entry key + output.
        let (key, value) = cache
            .get_or_import_if_absent(&importer, &source, &meta, true, |_| false)
            .unwrap()
            .expect("should import");
        assert_eq!(*value, (11, 7));
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);
        assert!(cache.has_blob(Counting::KIND, &key));

        // `warm_disk_cache` is a no-op when the blob is already present.
        cache.warm_disk_cache(&importer, &source, &meta).unwrap();
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);

        // `save()` persists index.bin and resets `dirty_updates()`.
        cache.save().unwrap();
        assert_eq!(cache.dirty_updates(), 0);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn prewarm_traced_imports_once_and_invalidates_on_input_change() {
        let dir = temp_dir("prewarm-traced");
        let (source, meta) = (dir.join("a.png"), dir.join("a.png.meta"));
        fs::write(&source, b"hello-world").unwrap();
        fs::write(&meta, "n: 11\n").unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache = AssetCache::new(dir.join("cache"));

        let (out1, key1, outcome1) = cache
            .prewarm_traced(&importer, &source, &meta, false)
            .unwrap();
        assert_eq!(outcome1, Outcome::Imported);
        assert_eq!(*out1.expect("imported output"), (11, 11));
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);

        // Warm hit skips reading/deserializing the entry and returns None + Hit.
        let (out2, key2, outcome2) = cache
            .prewarm_traced(&importer, &source, &meta, false)
            .unwrap();
        assert_eq!(outcome2, Outcome::Hit);
        assert!(out2.is_none());
        assert_eq!(key2, key1);
        assert_eq!(importer.0.load(Ordering::SeqCst), 1);

        // Changing meta invalidates and re-imports once.
        fs::write(&meta, "n: 99\n").unwrap();
        let (out3, key3, outcome3) = cache
            .prewarm_traced(&importer, &source, &meta, false)
            .unwrap();
        assert_eq!(outcome3, Outcome::Imported);
        assert_eq!(*out3.expect("reimported output"), (11, 99));
        assert_ne!(key3, key1);
        assert_eq!(importer.0.load(Ordering::SeqCst), 2);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn concurrent_cache_handles_merge_index_entries_on_save() {
        let dir = temp_dir("merge-index");
        let (a_src, a_meta) = (dir.join("a.png"), dir.join("a.png.meta"));
        let (b_src, b_meta) = (dir.join("b.png"), dir.join("b.png.meta"));
        fs::write(&a_src, b"aaaa").unwrap();
        fs::write(&a_meta, "n: 1\n").unwrap();
        fs::write(&b_src, b"bbbb").unwrap();
        fs::write(&b_meta, "n: 2\n").unwrap();
        let importer = Counting(AtomicUsize::new(0));
        let cache_dir = dir.join("cache");

        // Two separate cache handles (e.g. background prewarm and RuntimeState) open the same
        // directory before either writes index.bin.
        let prewarm = AssetCache::new(&cache_dir);
        let runtime = AssetCache::new(&cache_dir);

        prewarm.get_or_import(&importer, &a_src, &a_meta).unwrap();
        prewarm.save().unwrap();

        runtime.get_or_import(&importer, &b_src, &b_meta).unwrap();
        runtime.save().unwrap();

        // Both a and b stamps must survive in index.bin (runtime.save must not clobber prewarm).
        let reloaded = AssetCache::new(&cache_dir);
        {
            let files = reloaded.index_snapshot();
            assert!(files.contains_key(a_src.to_string_lossy().as_ref()));
            assert!(files.contains_key(a_meta.to_string_lossy().as_ref()));
            assert!(files.contains_key(b_src.to_string_lossy().as_ref()));
            assert!(files.contains_key(b_meta.to_string_lossy().as_ref()));
        }

        // Monotonic stamp preservation: saving an older stamp for a_src must not overwrite a newer
        // stamp already persisted on disk.
        let newer_stamp = FileStamp {
            mtime_ns: u128::MAX - 1,
            size: 99,
            hash: [7u8; 32],
        };
        reloaded.record_hashes([(
            a_src.to_string_lossy().into_owned(),
            newer_stamp.mtime_ns,
            newer_stamp.size,
            newer_stamp.hash,
        )]);
        reloaded.save().unwrap();

        prewarm.dirty.store(true, Ordering::Relaxed);
        prewarm.save().unwrap();

        let check = AssetCache::new(&cache_dir);
        let kept = check.index_snapshot()[a_src.to_string_lossy().as_ref()];
        assert_eq!(kept.mtime_ns, newer_stamp.mtime_ns);
        assert_eq!(kept.hash, newer_stamp.hash);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn parallel_cache_handles_save_concurrently_without_losing_entries() {
        let dir = temp_dir("parallel-save-merge");
        let cache_dir = dir.join("cache");
        let thread_count = 8usize;
        let files: Vec<(PathBuf, PathBuf)> = (0..thread_count)
            .map(|i| {
                let src = dir.join(format!("item_{i}.png"));
                let meta = dir.join(format!("item_{i}.png.meta"));
                fs::write(&src, format!("payload-{i}")).unwrap();
                fs::write(&meta, format!("n: {i}\n")).unwrap();
                (src, meta)
            })
            .collect();

        let barrier = Arc::new(std::sync::Barrier::new(thread_count));
        std::thread::scope(|scope| {
            for (src, meta) in &files {
                let cache_dir = &cache_dir;
                let barrier = barrier.clone();
                scope.spawn(move || {
                    let handle = AssetCache::new(cache_dir);
                    let importer = Counting(AtomicUsize::new(0));
                    handle.get_or_import(&importer, src, meta).unwrap();
                    barrier.wait();
                    handle.save().unwrap();
                });
            }
        });

        let reloaded = AssetCache::new(&cache_dir);
        let index = reloaded.index_snapshot();
        for (src, meta) in &files {
            assert!(
                index.contains_key(src.to_string_lossy().as_ref()),
                "missing source stamp for {}",
                src.display()
            );
            assert!(
                index.contains_key(meta.to_string_lossy().as_ref()),
                "missing meta stamp for {}",
                meta.display()
            );
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn concurrent_cold_imports_deduplicate_and_recover_on_error() {
        struct SlowImporter {
            calls: AtomicUsize,
            fail_first: AtomicBool,
            entered: Arc<(Mutex<bool>, Condvar)>,
            release: Arc<(Mutex<bool>, Condvar)>,
        }
        impl Importer for SlowImporter {
            type Output = String;
            const KIND: &'static str = "slow-singleflight";
            const VERSION: u32 = 1;

            fn import(&self, _source: &Path, bytes: &[u8], _meta: &Value) -> Result<String> {
                let n = self.calls.fetch_add(1, Ordering::SeqCst);
                if n == 0 {
                    let (lk, cv) = &*self.entered;
                    *lk.lock().unwrap() = true;
                    cv.notify_all();
                    let (rlk, rcv) = &*self.release;
                    let mut go = rlk.lock().unwrap();
                    while !*go {
                        go = rcv.wait(go).unwrap();
                    }
                    if self.fail_first.load(Ordering::SeqCst) {
                        bail!("transient import failure");
                    }
                }
                Ok(String::from_utf8_lossy(bytes).into_owned())
            }
        }

        // 1. Concurrent cold import of the same key imports once and serves the waiter as a Hit.
        let dir = temp_dir("singleflight-dedup");
        let src = dir.join("shared.bin");
        let meta = dir.join("shared.bin.meta");
        fs::write(&src, b"shared-payload").unwrap();
        fs::write(&meta, b"guid: 1\n").unwrap();
        let cache = AssetCache::new(dir.join("cache"));
        let entered = Arc::new((Mutex::new(false), Condvar::new()));
        let release = Arc::new((Mutex::new(false), Condvar::new()));
        let importer = SlowImporter {
            calls: AtomicUsize::new(0),
            fail_first: AtomicBool::new(false),
            entered: Arc::clone(&entered),
            release: Arc::clone(&release),
        };
        let (o1, o2) = std::thread::scope(|s| {
            let t1 = s.spawn(|| cache.get_or_import_traced(&importer, &src, &meta).unwrap());
            let (lk, cv) = &*entered;
            let mut inside = lk.lock().unwrap();
            while !*inside {
                inside = cv.wait(inside).unwrap();
            }
            let t2 = s.spawn(|| cache.get_or_import_traced(&importer, &src, &meta).unwrap());
            // Give t2 a moment to queue behind t1 on in_flight, then release t1.
            std::thread::sleep(std::time::Duration::from_millis(20));
            let (rlk, rcv) = &*release;
            *rlk.lock().unwrap() = true;
            rcv.notify_all();
            (t1.join().unwrap(), t2.join().unwrap())
        });
        assert_eq!(importer.calls.load(Ordering::SeqCst), 1);
        assert_eq!(*o1.0, "shared-payload");
        assert_eq!(*o2.0, "shared-payload");
        assert_eq!(o1.1, Outcome::Imported);
        assert_eq!(o2.1, Outcome::Hit);

        // 2. Control: if the leader errors, the waiter wakes cleanly and imports without deadlock.
        let src2 = dir.join("fail_first.bin");
        let meta2 = dir.join("fail_first.bin.meta");
        fs::write(&src2, b"recovered").unwrap();
        fs::write(&meta2, b"guid: 2\n").unwrap();
        let entered2 = Arc::new((Mutex::new(false), Condvar::new()));
        let release2 = Arc::new((Mutex::new(false), Condvar::new()));
        let importer2 = SlowImporter {
            calls: AtomicUsize::new(0),
            fail_first: AtomicBool::new(true),
            entered: Arc::clone(&entered2),
            release: Arc::clone(&release2),
        };
        let (r1, r2) = std::thread::scope(|s| {
            let t1 = s.spawn(|| cache.get_or_import_traced(&importer2, &src2, &meta2));
            let (lk, cv) = &*entered2;
            let mut inside = lk.lock().unwrap();
            while !*inside {
                inside = cv.wait(inside).unwrap();
            }
            let t2 = s.spawn(|| cache.get_or_import_traced(&importer2, &src2, &meta2));
            std::thread::sleep(std::time::Duration::from_millis(20));
            let (rlk, rcv) = &*release2;
            *rlk.lock().unwrap() = true;
            rcv.notify_all();
            (t1.join().unwrap(), t2.join().unwrap())
        });
        assert!(r1.is_err());
        let (val, outcome) = r2.unwrap();
        assert_eq!(*val, "recovered");
        assert_eq!(outcome, Outcome::Imported);
        assert_eq!(importer2.calls.load(Ordering::SeqCst), 2);

        let _ = fs::remove_dir_all(&dir);
    }

    impl AssetCache {
        fn index_snapshot(&self) -> HashMap<String, FileStamp> {
            let mut out = HashMap::new();
            for shard in self.shards.iter() {
                for (k, v) in shard.read().unwrap().iter() {
                    out.insert(k.clone(), *v);
                }
            }
            out
        }
    }
}
