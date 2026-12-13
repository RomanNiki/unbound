//! Pre-preprocess disk cache index: maps raw shader inputs plus the exact content hashes of all
//! resolved `#include` files (and the absence of any higher-priority shadowed candidates) directly
//! to cached pragmas and compiled shader/kernel cache hashes.
//!
//! On a warm lookup, validating the recorded dependencies lets [`crate::ShaderCompiler`] return the
//! cached pragmas or compiled shader directly without running HLSL `#include` expansion or macro
//! preprocessing. Any change to the main source, a direct or transitive `#include`, a shadowing
//! file appearing at a higher-priority include path, a define/keyword, target/device settings, or
//! [`crate::FORMAT_VERSION`] / [`crate::COMPILER`] misses cleanly and falls back to full
//! preprocessing and compilation.

use crate::{
    Includes, Pragmas, Program, Settings, cache_key_hasher, compute, preprocess::ParsedInclude,
    targets,
};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet, HashMap},
    path::{Path, PathBuf},
    sync::{Arc, RwLock},
    time::{Duration, SystemTime},
};

/// Minimum age a file must have since its last modification before an in-memory
/// `(len, mtime, ino, dev) -> blake3` entry may be reused without re-reading the file.
/// Files modified more recently than this are always re-read and re-hashed so rapid edits within a
/// coarse filesystem timestamp tick can never produce a stale hit.
const STABLE_AGE: Duration = Duration::from_secs(2);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileStamp {
    pub len: u64,
    pub modified_secs: u64,
    pub modified_nanos: u32,
    #[cfg(unix)]
    pub ino: u64,
    #[cfg(unix)]
    pub dev: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileDep {
    pub path: PathBuf,
    pub hash: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub stamp: Option<FileStamp>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Deps {
    pub files: Vec<FileDep>,
    pub absent: Vec<PathBuf>,
}

/// Collects every resolved include file (with its BLAKE3 content hash) and every higher-priority
/// candidate path that was probed and not found during one or more preprocessing passes.
#[derive(Default)]
pub struct DepRecorder {
    resolved: BTreeMap<PathBuf, (String, Option<FileStamp>)>,
    absent: BTreeSet<PathBuf>,
}

impl DepRecorder {
    pub fn record_resolved(&mut self, path: PathBuf, content_bytes: &[u8]) {
        self.resolved.entry(path.clone()).or_insert_with(|| {
            let stamp = FileMeta::inspect(&path)
                .flatten()
                .filter(|m| m.len == content_bytes.len() as u64)
                .and_then(FileMeta::to_stamp);
            (blake3::hash(content_bytes).to_hex().to_string(), stamp)
        });
    }

    pub fn record_resolved_hash(&mut self, path: PathBuf, hash: String) {
        self.resolved.entry(path).or_insert((hash, None));
    }

    pub fn record_resolved_hash_with_stamp(
        &mut self,
        path: PathBuf,
        hash: String,
        stamp: Option<FileStamp>,
    ) {
        self.resolved
            .entry(path)
            .and_modify(|(existing_hash, existing_stamp)| {
                if existing_stamp.is_none() && *existing_hash == hash {
                    *existing_stamp = stamp;
                }
            })
            .or_insert((hash, stamp));
    }

    pub fn record_absent(&mut self, path: PathBuf) {
        self.absent.insert(path);
    }

    pub fn merge(&mut self, deps: &Deps) {
        for dep in &deps.files {
            self.record_resolved_hash_with_stamp(dep.path.clone(), dep.hash.clone(), dep.stamp);
        }
        for path in &deps.absent {
            self.absent.insert(path.clone());
        }
    }

    pub fn into_deps(self) -> Deps {
        Deps {
            files: self
                .resolved
                .into_iter()
                .map(|(path, (hash, stamp))| FileDep { path, hash, stamp })
                .collect(),
            absent: self.absent.into_iter().collect(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct CachedPragmas {
    pub(crate) deps: Deps,
    pub(crate) pragmas: Pragmas,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct CachedPragmaLines {
    pub(crate) deps: Deps,
    pub(crate) pragmas: Vec<crate::preprocess::Pragma>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct CachedGraphicsIndex {
    pub(crate) deps: Deps,
    pub(crate) compiled_hash: String,
    pub(crate) has_rw_texture: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct CachedComputePragmas {
    pub(crate) deps: Deps,
    pub(crate) pragmas: compute::ComputePragmas,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct CachedComputeKeywords {
    pub(crate) deps: Deps,
    pub(crate) keywords: Vec<crate::keywords::Declared>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct CachedComputeIndex {
    pub(crate) deps: Deps,
    pub(crate) compiled_hash: String,
    pub(crate) workgroup_size: [u32; 3],
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct FileMeta {
    len: u64,
    modified: SystemTime,
    #[cfg(unix)]
    ino: u64,
    #[cfg(unix)]
    dev: u64,
}

impl FileMeta {
    fn to_stamp(self) -> Option<FileStamp> {
        let dur = self.modified.duration_since(SystemTime::UNIX_EPOCH).ok()?;
        Some(FileStamp {
            len: self.len,
            modified_secs: dur.as_secs(),
            modified_nanos: dur.subsec_nanos(),
            #[cfg(unix)]
            ino: self.ino,
            #[cfg(unix)]
            dev: self.dev,
        })
    }

    /// Reads file metadata if `path` is a regular file, returning `(stable_meta)` where `Some`
    /// means the file is at least [`STABLE_AGE`] old and eligible for metadata-only reuse.
    fn inspect(path: &Path) -> Option<Option<FileMeta>> {
        let meta = std::fs::metadata(path).ok()?;
        if !meta.is_file() {
            return None;
        }
        let modified = meta.modified().ok();
        let stable = modified
            .and_then(|m| SystemTime::now().duration_since(m).ok())
            .is_some_and(|age| age >= STABLE_AGE);
        if stable && let Some(modified) = modified {
            #[cfg(unix)]
            let (ino, dev) = {
                use std::os::unix::fs::MetadataExt;
                (meta.ino(), meta.dev())
            };
            Some(Some(FileMeta {
                len: meta.len(),
                modified,
                #[cfg(unix)]
                ino,
                #[cfg(unix)]
                dev,
            }))
        } else {
            Some(None)
        }
    }
}

#[derive(Debug, Clone)]
struct CachedFileHash {
    meta: FileMeta,
    hash: String,
}

/// Per-compiler-session cache of include-file BLAKE3 hashes keyed by file metadata, guarded by the
/// racy-clean age threshold ([`STABLE_AGE`]).
#[derive(Default)]
pub struct FileHashCache {
    entries: HashMap<PathBuf, CachedFileHash>,
}

impl FileHashCache {
    /// Drops all cached file hashes so modified files on disk are re-hashed on next lookup.
    pub fn clear(&mut self) {
        self.entries.clear();
    }

    pub fn deps_valid(&mut self, deps: &Deps) -> bool {
        for path in &deps.absent {
            if std::fs::metadata(path).is_ok_and(|m| m.is_file()) {
                return false;
            }
        }
        for dep in &deps.files {
            if !self.matches(dep) {
                return false;
            }
        }
        true
    }

    /// Computes (or reuses, when older than [`STABLE_AGE`] with matching metadata) the BLAKE3 hex
    /// hash of `path`, returning `None` if `path` is missing, not a regular file, or unreadable.
    pub fn hash_file(&mut self, path: &Path) -> Option<String> {
        self.hash_file_with_stamp(path).map(|(hash, _)| hash)
    }

    /// Computes (or reuses) the BLAKE3 hex hash of `path` together with its persisted [`FileStamp`]
    /// when the file was already at least [`STABLE_AGE`] old at hash time.
    pub fn hash_file_with_stamp(&mut self, path: &Path) -> Option<(String, Option<FileStamp>)> {
        let Some(stable_meta) = FileMeta::inspect(path) else {
            self.entries.remove(path);
            return None;
        };
        if let Some(meta) = stable_meta
            && let Some(cached) = self.entries.get(path)
            && cached.meta == meta
        {
            return Some((cached.hash.clone(), meta.to_stamp()));
        }
        let Ok(bytes) = std::fs::read(path) else {
            self.entries.remove(path);
            return None;
        };
        let hash = blake3::hash(&bytes).to_hex().to_string();
        let confirmed_meta = stable_meta.filter(|m| m.len == bytes.len() as u64);
        if let Some(meta) = confirmed_meta {
            self.entries.insert(
                path.to_path_buf(),
                CachedFileHash {
                    meta,
                    hash: hash.clone(),
                },
            );
            Some((hash, meta.to_stamp()))
        } else {
            self.entries.remove(path);
            Some((hash, None))
        }
    }

    fn matches(&mut self, dep: &FileDep) -> bool {
        let Some(stable_meta) = FileMeta::inspect(&dep.path) else {
            self.entries.remove(&dep.path);
            return false;
        };
        if let Some(meta) = stable_meta {
            if let Some(cached) = self.entries.get(&dep.path)
                && cached.meta == meta
            {
                return cached.hash == dep.hash;
            }
            if let Some(saved) = dep.stamp
                && meta.to_stamp() == Some(saved)
            {
                self.entries.insert(
                    dep.path.clone(),
                    CachedFileHash {
                        meta,
                        hash: dep.hash.clone(),
                    },
                );
                return true;
            }
        }
        let Ok(bytes) = std::fs::read(&dep.path) else {
            self.entries.remove(&dep.path);
            return false;
        };
        let hash = blake3::hash(&bytes).to_hex().to_string();
        if let Some(meta) = stable_meta.filter(|m| m.len == bytes.len() as u64) {
            self.entries.insert(
                dep.path.clone(),
                CachedFileHash {
                    meta,
                    hash: hash.clone(),
                },
            );
        } else {
            self.entries.remove(&dep.path);
        }
        hash == dep.hash
    }
}

struct CachedInclude {
    /// `Some` when the file was at least [`STABLE_AGE`] old when parsed; `None` forces a fresh
    /// read and content-hash check on the next lookup so rapid edits within a coarse filesystem
    /// timestamp tick are never missed.
    meta: Option<FileMeta>,
    parsed: Arc<ParsedInclude>,
}

/// Thread-safe per-compiler-session cache of pre-parsed `#include` files, validated by file
/// metadata and guarded by [`STABLE_AGE`].
#[derive(Default)]
pub(crate) struct IncludeCache {
    entries: RwLock<HashMap<PathBuf, CachedInclude>>,
    replay_entries: RwLock<HashMap<(PathBuf, String, bool), Arc<ParsedInclude>>>,
}

impl IncludeCache {
    /// Drops all cached include parses so edited `.cginc`/`.hlsl` files reload on next compile.
    pub(crate) fn clear(&self) {
        self.entries
            .write()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .clear();
        self.replay_entries
            .write()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .clear();
    }

    /// Returns the parsed representation of `path`, or `None` if it is missing, not a regular
    /// file, or not valid UTF-8.
    pub(crate) fn get(&self, path: &Path) -> Option<Arc<ParsedInclude>> {
        let Some(stable_meta) = FileMeta::inspect(path) else {
            let needs_remove = self
                .entries
                .read()
                .unwrap_or_else(std::sync::PoisonError::into_inner)
                .contains_key(path);
            if needs_remove {
                self.entries
                    .write()
                    .unwrap_or_else(std::sync::PoisonError::into_inner)
                    .remove(path);
            }
            return None;
        };
        let cached_hit = stable_meta.and_then(|meta| {
            self.entries
                .read()
                .unwrap_or_else(std::sync::PoisonError::into_inner)
                .get(path)
                .filter(|c| c.meta == Some(meta))
                .map(|c| c.parsed.clone())
        });
        if let Some(parsed) = cached_hit {
            return Some(parsed);
        }
        let Ok(text) = std::fs::read_to_string(path) else {
            let needs_remove = self
                .entries
                .read()
                .unwrap_or_else(std::sync::PoisonError::into_inner)
                .contains_key(path);
            if needs_remove {
                self.entries
                    .write()
                    .unwrap_or_else(std::sync::PoisonError::into_inner)
                    .remove(path);
            }
            return None;
        };
        let hash = blake3::hash(text.as_bytes()).to_hex().to_string();
        // Drop the read guard before acquiring the write lock below; holding a read guard in an
        // `if let` scrutinee while taking `.write()` in the body self-deadlocks.
        let existing = self
            .entries
            .read()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .get(path)
            .filter(|c| c.parsed.hash == hash)
            .map(|c| c.parsed.clone());
        if let Some(existing) = existing {
            if let Some(meta) = stable_meta {
                self.entries
                    .write()
                    .unwrap_or_else(std::sync::PoisonError::into_inner)
                    .insert(
                        path.to_path_buf(),
                        CachedInclude {
                            meta: Some(meta),
                            parsed: existing.clone(),
                        },
                    );
            }
            return Some(existing);
        }
        let parsed = Arc::new(ParsedInclude::parse(&text, hash));
        self.entries
            .write()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .insert(
                path.to_path_buf(),
                CachedInclude {
                    meta: stable_meta,
                    parsed: parsed.clone(),
                },
            );
        Some(parsed)
    }

    /// Returns the cached replay-wrapped instancing include for `(path, content_hash, srp)`,
    /// building it once on first use.
    pub(crate) fn get_replay_wrapped(
        &self,
        path: &Path,
        content_hash: &str,
        srp: bool,
        wrap: impl FnOnce(&str) -> String,
    ) -> Option<Arc<ParsedInclude>> {
        let key = (path.to_path_buf(), content_hash.to_string(), srp);
        let hit = self
            .replay_entries
            .read()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .get(&key)
            .cloned();
        if let Some(hit) = hit {
            return Some(hit);
        }
        let text = std::fs::read_to_string(path).ok()?;
        let actual_hash = blake3::hash(text.as_bytes()).to_hex().to_string();
        let wrapped = wrap(&text);
        let parsed = Arc::new(ParsedInclude::parse(&wrapped, actual_hash.clone()));
        // Only cache under the verified hash of the bytes we actually wrapped, and prune
        // superseded hashes for the same `(path, srp)`.
        let insert_key = (path.to_path_buf(), actual_hash, srp);
        let mut entries = self
            .replay_entries
            .write()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        entries.retain(|(p, _, s), _| !(p == path && *s == srp));
        entries.insert(insert_key, parsed.clone());
        Some(parsed)
    }
}

/// Source identity of the built-in shader declaration/source producer.
pub const BUILTIN_SHADERS_IDENTITY: &str = unbound_source_identity::BUILTIN_SHADERS;

/// Content-addressed subdirectory keyed by format version and producer identity.
pub fn keyed_dir(parent: &Path, format: u32, identity: &str) -> PathBuf {
    unbound_source_identity::keyed_dir(parent, format, identity)
}

/// Length-prefixed BLAKE3 key builder for disk cache entries that share the shader compiler's
/// versioning and settings encoding.
pub struct KeyHasher(blake3::Hasher);

impl KeyHasher {
    pub fn new(tag: &[u8]) -> Self {
        let mut h = cache_key_hasher();
        hash_bytes(&mut h, tag);
        Self(h)
    }

    pub fn u8(&mut self, v: u8) {
        self.0.update(&[v]);
    }

    pub fn u32(&mut self, v: u32) {
        self.0.update(&v.to_le_bytes());
    }

    pub fn str(&mut self, s: &str) {
        hash_str(&mut self.0, s);
    }

    pub fn path(&mut self, p: &Path) {
        hash_path(&mut self.0, p);
    }

    pub fn settings(&mut self, settings: &Settings) {
        hash_common_settings(&mut self.0, settings);
        self.u8(settings.opengl_shading_language as u8);
    }

    pub fn finish_hex(self) -> String {
        self.0.finalize().to_hex().to_string()
    }
}

fn hash_bytes(h: &mut blake3::Hasher, bytes: &[u8]) {
    h.update(&(bytes.len() as u64).to_le_bytes());
    h.update(bytes);
}

fn hash_str(h: &mut blake3::Hasher, s: &str) {
    hash_bytes(h, s.as_bytes());
}

fn hash_opt_str(h: &mut blake3::Hasher, s: Option<&str>) {
    match s {
        Some(v) => {
            h.update(&[1]);
            hash_str(h, v);
        }
        None => {
            h.update(&[0]);
        }
    }
}

fn hash_path(h: &mut blake3::Hasher, p: &Path) {
    hash_bytes(h, p.as_os_str().as_encoded_bytes());
}

fn hash_includes(h: &mut blake3::Hasher, includes: &Includes) {
    hash_path(h, &includes.project);
    h.update(&(includes.packages.len() as u64).to_le_bytes());
    for (name, root) in &includes.packages {
        hash_str(h, name);
        hash_path(h, root);
    }
    match &includes.cg_includes {
        Some(cg) => {
            h.update(&[1]);
            hash_path(h, cg);
        }
        None => {
            h.update(&[0]);
        }
    }
}

fn hash_common_settings(h: &mut blake3::Hasher, settings: &Settings) {
    hash_str(h, settings.device.name());
    h.update(&settings.unity_version.to_le_bytes());
    h.update(&(settings.platform_defines.len() as u64).to_le_bytes());
    for d in &settings.platform_defines {
        hash_str(h, d);
    }
    hash_includes(h, &settings.includes);
}

fn hash_program(h: &mut blake3::Hasher, program: &Program) {
    hash_path(h, &program.file);
    hash_str(h, &program.source);
    h.update(&[program.cg as u8]);
    hash_opt_str(h, program.light_mode.as_deref());
}

pub(crate) fn pragmas_key(settings: &Settings, program: &Program, linear: bool) -> String {
    let mut h = cache_key_hasher();
    h.update(b"pre-pragmas-v1");
    hash_common_settings(&mut h, settings);
    hash_program(&mut h, program);
    h.update(&[linear as u8]);
    h.finalize().to_hex().to_string()
}

pub(crate) fn pragma_lines_key(settings: &Settings, program: &Program) -> String {
    let mut h = cache_key_hasher();
    h.update(b"pre-pragma-lines-v1");
    hash_common_settings(&mut h, settings);
    hash_program(&mut h, program);
    h.finalize().to_hex().to_string()
}

pub(crate) fn graphics_key(
    settings: &Settings,
    program: &Program,
    selected: &[String],
    linear: bool,
    uav_formats: &[(u32, String)],
    pragmas: &Pragmas,
    variant: &targets::Variant,
) -> String {
    let mut h = cache_key_hasher();
    h.update(b"pre-gfx-v1");
    hash_common_settings(&mut h, settings);
    h.update(&[settings.opengl_shading_language as u8]);
    hash_program(&mut h, program);
    h.update(&[linear as u8]);
    h.update(&(selected.len() as u64).to_le_bytes());
    for k in selected {
        hash_str(&mut h, k);
    }
    h.update(&(uav_formats.len() as u64).to_le_bytes());
    for (reg, fmt) in uav_formats {
        h.update(&reg.to_le_bytes());
        hash_str(&mut h, fmt);
    }
    hash_opt_str(&mut h, pragmas.vertex.as_deref());
    hash_opt_str(&mut h, pragmas.hull.as_deref());
    hash_opt_str(&mut h, pragmas.domain.as_deref());
    hash_opt_str(&mut h, pragmas.geometry.as_deref());
    hash_opt_str(&mut h, pragmas.fragment.as_deref());
    match &pragmas.surface {
        Some(words) => {
            h.update(&[1]);
            h.update(&(words.len() as u64).to_le_bytes());
            for w in words {
                hash_str(&mut h, w);
            }
        }
        None => {
            h.update(&[0]);
        }
    }
    h.update(&(pragmas.instancing_options.len() as u64).to_le_bytes());
    for opt in &pragmas.instancing_options {
        hash_str(&mut h, opt);
    }
    h.update(&variant.target.to_le_bytes());
    h.update(&variant.available.bits().to_le_bytes());
    h.finalize().to_hex().to_string()
}

pub(crate) fn compute_pragmas_key(
    settings: &Settings,
    program: &compute::ComputeProgram,
) -> String {
    let mut h = cache_key_hasher();
    h.update(b"pre-compute-pragmas-v1");
    hash_common_settings(&mut h, settings);
    hash_path(&mut h, &program.file);
    hash_str(&mut h, &program.source);
    h.finalize().to_hex().to_string()
}

pub(crate) fn compute_keywords_key(
    settings: &Settings,
    program: &compute::ComputeProgram,
) -> String {
    let mut h = cache_key_hasher();
    h.update(b"pre-compute-keywords-v1");
    hash_common_settings(&mut h, settings);
    hash_path(&mut h, &program.file);
    hash_str(&mut h, &program.source);
    h.finalize().to_hex().to_string()
}

pub(crate) fn compute_kernel_key(
    settings: &Settings,
    program: &compute::ComputeProgram,
    kernel: &str,
    kernel_defines: &[(String, String)],
    selected: &[String],
    storage_formats: &[(String, String)],
) -> String {
    let mut h = cache_key_hasher();
    h.update(b"pre-kernel-v1");
    hash_common_settings(&mut h, settings);
    h.update(&[settings.opengl_shading_language as u8]);
    hash_path(&mut h, &program.file);
    hash_str(&mut h, &program.source);
    hash_str(&mut h, kernel);
    h.update(&(kernel_defines.len() as u64).to_le_bytes());
    for (k, v) in kernel_defines {
        hash_str(&mut h, k);
        hash_str(&mut h, v);
    }
    h.update(&(selected.len() as u64).to_le_bytes());
    for k in selected {
        hash_str(&mut h, k);
    }
    h.update(&(storage_formats.len() as u64).to_le_bytes());
    for (name, fmt) in storage_formats {
        hash_str(&mut h, name);
        hash_str(&mut h, fmt);
    }
    h.finalize().to_hex().to_string()
}

pub fn read_json<T: for<'de> Deserialize<'de>>(path: &Path) -> Option<T> {
    let text = std::fs::read_to_string(path).ok()?;
    serde_json::from_str(&text).ok()
}

pub fn write_json<T: Serialize>(path: &Path, value: &T) -> bool {
    static NEXT_TEMP: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    if let Some(dir) = path.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    let Ok(bytes) = serde_json::to_vec(value) else {
        return false;
    };
    let seq = NEXT_TEMP.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let temp = path.with_extension(format!("{}.{}.tmp", std::process::id(), seq));
    if std::fs::write(&temp, bytes).is_err() || std::fs::rename(&temp, path).is_err() {
        let _ = std::fs::remove_file(&temp);
        return false;
    }
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn include_cache_promotes_unstable_entry_to_stable_without_deadlock() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-include-cache-promote-{}",
            std::process::id()
        ));
        let _ = std::fs::create_dir_all(&dir);
        let file = dir.join("common.hlsl");
        std::fs::write(&file, "#define FOO 42\nfloat bar() { return FOO; }\n").unwrap();

        let cache = IncludeCache::default();
        // First read sees a newly written file (age < STABLE_AGE), storing meta: None.
        let first = cache.get(&file).expect("first parse");
        assert!(
            cache
                .entries
                .read()
                .unwrap()
                .get(&file)
                .unwrap()
                .meta
                .is_none()
        );

        // Age the file past STABLE_AGE without changing content, then hit the hash-matched
        // metadata-promotion path concurrently from multiple threads.
        let old = SystemTime::now() - (STABLE_AGE + Duration::from_secs(5));
        std::fs::OpenOptions::new()
            .write(true)
            .open(&file)
            .unwrap()
            .set_modified(old)
            .unwrap();

        let (a, b) = std::thread::scope(|s| {
            let h = s.spawn(|| cache.get(&file).expect("thread A"));
            let b = cache.get(&file).expect("thread B");
            (h.join().unwrap(), b)
        });
        assert!(Arc::ptr_eq(&first, &a));
        assert!(Arc::ptr_eq(&first, &b));
        assert!(
            cache
                .entries
                .read()
                .unwrap()
                .get(&file)
                .unwrap()
                .meta
                .is_some()
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}
