//! Background, pure-native prefetching of assets referenced by an incoming scene.
//!
//! Scans the incoming scene file and its transitively referenced YAML files (prefabs, materials,
//! ScriptableObjects, controllers, animations) for external asset GUIDs, then pre-warms textures,
//! sprite atlas pages, audio metadata + compacted PCM, and large flattened YAML documents in
//! parallel on a bounded worker pool. No managed callbacks are ever invoked off the main thread.
//!
//! Prefetched entries sit in a strictly bounded, generation-tagged [`ScenePrefetchCache`]. Each
//! entry is moved out on first consumption (avoiding duplicate copies in RAM) and any unconsumed
//! entries are dropped as soon as the scene load completes (or on session teardown).
use crate::audio::mixer::PreparedClipPcm;
use rustc_hash::{FxHashMap, FxHashSet};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    path::{Path, PathBuf},
    sync::{
        Arc, OnceLock, RwLock,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::UNIX_EPOCH,
};
use unbound_assets::texture::ImportedTexture;
use unbound_yaml::Guid;

/// Maximum RAM retained in the transient texture handoff map.
const MAX_PREFETCH_TEXTURE_BYTES: usize = 96 << 20;
/// Maximum RAM retained in the transient sprite-atlas-page handoff map.
const MAX_PREFETCH_ATLAS_PAGE_BYTES: usize = 64 << 20;
/// Maximum RAM retained in the transient compacted audio PCM handoff map.
const MAX_PREFETCH_AUDIO_PCM_BYTES: usize = 96 << 20;
/// Maximum RAM retained in the transient pre-flattened document handoff map.
const MAX_PREFETCH_DOCUMENT_BYTES: usize = 32 << 20;

/// Maximum number of YAML files traversed during transitive GUID discovery.
pub(crate) const MAX_SCAN_FILES: usize = 512;
/// Maximum size of an individual YAML file read during raw GUID discovery.
pub(crate) const MAX_SCAN_FILE_BYTES: u64 = 16 << 20;
/// Maximum BFS depth from the root scene file when discovering referenced assets.
pub(crate) const MAX_SCAN_DEPTH: usize = 5;

/// Shared bounded thread pool for parallel scene asset prefetching.
pub(crate) fn prefetch_pool() -> &'static rayon::ThreadPool {
    static POOL: OnceLock<rayon::ThreadPool> = OnceLock::new();
    POOL.get_or_init(|| {
        let workers = std::thread::available_parallelism()
            .map_or(4, |n| n.get().saturating_sub(2).clamp(2, 12));
        rayon::ThreadPoolBuilder::new()
            .num_threads(workers)
            .thread_name(|i| format!("unbound-prefetch-{i}"))
            .build()
            .expect("creating scene prefetch rayon pool")
    })
}

/// A transitive dependency recorded when pre-flattening a YAML scene or asset off the main thread.
#[derive(Debug, Clone)]
pub(crate) enum PrefetchedDocDep {
    Missing {
        guid: Guid,
    },
    File {
        guid: Guid,
        path: PathBuf,
        hash: [u8; 32],
        meta_hash: Option<[u8; 32]>,
        was_scripted: bool,
    },
}

/// Pre-encoded `YBinary` documents with their recorded transitive dependencies for validation on
/// main-thread handoff.
#[derive(Debug, Clone)]
pub(crate) struct PrefetchedDocs {
    pub(crate) bytes: Vec<u8>,
    pub(crate) deps: Vec<PrefetchedDocDep>,
}

/// Lock-free cancellation handle for an in-flight prefetch generation so rayon workers can check
/// cancellation without contending on the `ScenePrefetchCache` mutex.
#[derive(Clone)]
pub(crate) struct CancelToken {
    generation: u64,
    cleared_through: Arc<AtomicU64>,
    cancelled: Arc<AtomicBool>,
}

impl CancelToken {
    #[inline]
    pub(crate) fn is_cancelled(&self) -> bool {
        self.generation <= self.cleared_through.load(Ordering::Acquire)
            || self.cancelled.load(Ordering::Acquire)
    }
}

/// Strictly bounded, generation-tagged warm-handoff cache populated by background scene prefetching
/// and consumed once during `LoadDocuments`, `import_texture`, and `load_audio_clip_data`.
pub(crate) struct ScenePrefetchCache {
    next_generation: AtomicU64,
    cleared_through: Arc<AtomicU64>,
    in_flight: HashMap<u64, Arc<AtomicBool>>,
    cancelled: HashSet<u64>,
    documents: HashMap<(PathBuf, [u8; 32]), (u64, PrefetchedDocs)>,
    document_bytes: usize,
    textures: HashMap<String, (u64, ImportedTexture)>,
    texture_bytes: usize,
    atlas_pages: HashMap<String, (u64, ImportedTexture)>,
    atlas_page_bytes: usize,
    audio_pcm: HashMap<String, (u64, PreparedClipPcm)>,
    audio_pcm_bytes: usize,
}

impl Default for ScenePrefetchCache {
    fn default() -> Self {
        Self {
            next_generation: AtomicU64::new(0),
            cleared_through: Arc::new(AtomicU64::new(0)),
            in_flight: HashMap::new(),
            cancelled: HashSet::new(),
            documents: HashMap::new(),
            document_bytes: 0,
            textures: HashMap::new(),
            texture_bytes: 0,
            atlas_pages: HashMap::new(),
            atlas_page_bytes: 0,
            audio_pcm: HashMap::new(),
            audio_pcm_bytes: 0,
        }
    }
}

impl ScenePrefetchCache {
    /// Allocates a new prefetch generation id and lock-free cancellation token, marking it
    /// in-flight until [`Self::finish_generation`] is called.
    pub(crate) fn begin_generation_with_token(&mut self) -> (u64, CancelToken) {
        let generation = self.next_generation.fetch_add(1, Ordering::SeqCst) + 1;
        let flag = Arc::new(AtomicBool::new(false));
        self.in_flight.insert(generation, flag.clone());
        let token = CancelToken {
            generation,
            cleared_through: self.cleared_through.clone(),
            cancelled: flag,
        };
        (generation, token)
    }

    /// Allocates a new prefetch generation id and marks it in-flight until
    /// [`Self::finish_generation`] is called.
    #[cfg(test)]
    pub(crate) fn begin_generation(&mut self) -> u64 {
        self.begin_generation_with_token().0
    }

    /// Marks a prefetch generation's background work complete, releasing its cancellation tracking.
    pub(crate) fn finish_generation(&mut self, generation: u64) {
        self.in_flight.remove(&generation);
        self.cancelled.remove(&generation);
    }

    /// Returns whether `generation` has already been cancelled or cleared.
    pub(crate) fn is_cancelled(&self, generation: u64) -> bool {
        generation <= self.cleared_through.load(Ordering::SeqCst)
            || self.cancelled.contains(&generation)
    }

    /// Inserts pre-encoded `YBinary` documents for `(file, root_hash)` if still active and within
    /// budget.
    pub(crate) fn insert_documents(
        &mut self,
        generation: u64,
        file: PathBuf,
        root_hash: [u8; 32],
        docs: PrefetchedDocs,
    ) {
        if self.is_cancelled(generation) {
            return;
        }
        let size = docs.bytes.len();
        if size > MAX_PREFETCH_DOCUMENT_BYTES {
            return;
        }
        if let Some((_, old)) = self.documents.remove(&(file.clone(), root_hash)) {
            self.document_bytes = self.document_bytes.saturating_sub(old.bytes.len());
        }
        if self.document_bytes + size > MAX_PREFETCH_DOCUMENT_BYTES {
            return;
        }
        self.document_bytes += size;
        self.documents.insert((file, root_hash), (generation, docs));
    }

    pub(crate) fn take_documents(
        &mut self,
        file: &Path,
        root_hash: &[u8; 32],
    ) -> Option<PrefetchedDocs> {
        let (_, docs) = self.documents.remove(&(file.to_path_buf(), *root_hash))?;
        self.document_bytes = self.document_bytes.saturating_sub(docs.bytes.len());
        Some(docs)
    }

    pub(crate) fn contains_texture(&self, entry_key: &str) -> bool {
        self.textures.contains_key(entry_key)
    }

    pub(crate) fn insert_texture(
        &mut self,
        generation: u64,
        entry_key: String,
        texture: ImportedTexture,
    ) {
        if self.is_cancelled(generation) {
            return;
        }
        let size = estimate_texture_bytes(&texture);
        if size > MAX_PREFETCH_TEXTURE_BYTES {
            return;
        }
        if let Some((_, old)) = self.textures.remove(&entry_key) {
            self.texture_bytes = self
                .texture_bytes
                .saturating_sub(estimate_texture_bytes(&old));
        }
        if self.texture_bytes + size > MAX_PREFETCH_TEXTURE_BYTES {
            return;
        }
        self.texture_bytes += size;
        self.textures.insert(entry_key, (generation, texture));
    }

    pub(crate) fn take_texture(&mut self, entry_key: &str) -> Option<ImportedTexture> {
        let (_, texture) = self.textures.remove(entry_key)?;
        self.texture_bytes = self
            .texture_bytes
            .saturating_sub(estimate_texture_bytes(&texture));
        Some(texture)
    }

    pub(crate) fn contains_atlas_page(&self, blob: &str) -> bool {
        self.atlas_pages.contains_key(blob)
    }

    pub(crate) fn insert_atlas_page(
        &mut self,
        generation: u64,
        blob: String,
        texture: ImportedTexture,
    ) {
        if self.is_cancelled(generation) {
            return;
        }
        let size = estimate_texture_bytes(&texture);
        if size > MAX_PREFETCH_ATLAS_PAGE_BYTES {
            return;
        }
        if let Some((_, old)) = self.atlas_pages.remove(&blob) {
            self.atlas_page_bytes = self
                .atlas_page_bytes
                .saturating_sub(estimate_texture_bytes(&old));
        }
        if self.atlas_page_bytes + size > MAX_PREFETCH_ATLAS_PAGE_BYTES {
            return;
        }
        self.atlas_page_bytes += size;
        self.atlas_pages.insert(blob, (generation, texture));
    }

    pub(crate) fn take_atlas_page(&mut self, blob: &str) -> Option<ImportedTexture> {
        let (_, texture) = self.atlas_pages.remove(blob)?;
        self.atlas_page_bytes = self
            .atlas_page_bytes
            .saturating_sub(estimate_texture_bytes(&texture));
        Some(texture)
    }

    pub(crate) fn contains_audio_pcm(&self, entry_key: &str) -> bool {
        self.audio_pcm.contains_key(entry_key)
    }

    pub(crate) fn insert_audio_pcm(
        &mut self,
        generation: u64,
        entry_key: String,
        pcm: PreparedClipPcm,
    ) {
        if self.is_cancelled(generation) {
            return;
        }
        let size = estimate_pcm_bytes(&pcm);
        if size > MAX_PREFETCH_AUDIO_PCM_BYTES {
            return;
        }
        if let Some((_, old)) = self.audio_pcm.remove(&entry_key) {
            self.audio_pcm_bytes = self
                .audio_pcm_bytes
                .saturating_sub(estimate_pcm_bytes(&old));
        }
        if self.audio_pcm_bytes + size > MAX_PREFETCH_AUDIO_PCM_BYTES {
            return;
        }
        self.audio_pcm_bytes += size;
        self.audio_pcm.insert(entry_key, (generation, pcm));
    }

    pub(crate) fn take_audio_pcm(&mut self, entry_key: &str) -> Option<PreparedClipPcm> {
        let (_, pcm) = self.audio_pcm.remove(entry_key)?;
        self.audio_pcm_bytes = self
            .audio_pcm_bytes
            .saturating_sub(estimate_pcm_bytes(&pcm));
        Some(pcm)
    }

    /// Drops entries belonging to `generation` (or all entries when `generation == 0`, also
    /// cancelling every in-flight prefetch batch so none can repopulate stale entries).
    pub(crate) fn clear(&mut self, generation: u64) {
        if generation == 0 {
            let current = self.next_generation.fetch_add(1, Ordering::SeqCst) + 1;
            self.cleared_through.store(current, Ordering::SeqCst);
            self.cancelled.clear();
            self.documents.clear();
            self.document_bytes = 0;
            self.textures.clear();
            self.texture_bytes = 0;
            self.atlas_pages.clear();
            self.atlas_page_bytes = 0;
            self.audio_pcm.clear();
            self.audio_pcm_bytes = 0;
            return;
        }
        if let Some(flag) = self.in_flight.get(&generation) {
            flag.store(true, Ordering::Release);
            self.cancelled.insert(generation);
        }
        self.documents.retain(|_, (g, _)| *g != generation);
        self.document_bytes = self.documents.values().map(|(_, d)| d.bytes.len()).sum();
        self.textures.retain(|_, (g, _)| *g != generation);
        self.texture_bytes = self
            .textures
            .values()
            .map(|(_, t)| estimate_texture_bytes(t))
            .sum();
        self.atlas_pages.retain(|_, (g, _)| *g != generation);
        self.atlas_page_bytes = self
            .atlas_pages
            .values()
            .map(|(_, t)| estimate_texture_bytes(t))
            .sum();
        self.audio_pcm.retain(|_, (g, _)| *g != generation);
        self.audio_pcm_bytes = self
            .audio_pcm
            .values()
            .map(|(_, p)| estimate_pcm_bytes(p))
            .sum();
    }
}

fn estimate_texture_bytes(texture: &ImportedTexture) -> usize {
    let mips: usize = texture.mips.iter().map(|m| m.data.len()).sum();
    let bc7: usize = texture
        .bc7
        .as_ref()
        .map_or(0, |levels| levels.iter().map(|b| b.len()).sum());
    let blocks: usize = texture
        .blocks
        .as_ref()
        .map_or(0, |b| b.mips.iter().map(|m| m.len()).sum());
    let crunched: usize = texture.crunched.as_ref().map_or(0, |c| c.data.len());
    mips + bc7 + blocks + crunched + 1024
}

fn estimate_pcm_bytes(pcm: &PreparedClipPcm) -> usize {
    match pcm {
        PreparedClipPcm::Empty => 0,
        PreparedClipPcm::I16(v) => v.len() * 2,
        PreparedClipPcm::F32(v) => v.len() * 4,
    }
}

/// Whether a YAML line ending before `guid:` is PrefabInstance structural metadata (`m_SourcePrefab`,
/// `m_CorrespondingSourceObject`, `m_PrefabInstance`, `m_PrefabAsset`, `target`,
/// `targetCorrespondingSourceObject`). Prefabs referenced only through these metadata lines are
/// expanded inline by `unbound-scene` and never loaded as standalone managed `LoadedFile` assets.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum GuidRefKind {
    Direct,
    SourcePrefab,
    PrefabMeta,
}

fn classify_guid_line(bytes: &[u8], guid_pos: usize) -> GuidRefKind {
    let mut line_start = guid_pos;
    while line_start > 0 && bytes[line_start - 1] != b'\n' && bytes[line_start - 1] != b'\r' {
        line_start -= 1;
    }
    let mut p = line_start;
    while p < guid_pos && (bytes[p] == b' ' || bytes[p] == b'\t') {
        p += 1;
    }
    if p + 1 < guid_pos && bytes[p] == b'-' && (bytes[p + 1] == b' ' || bytes[p + 1] == b'\t') {
        p += 1;
        while p < guid_pos && (bytes[p] == b' ' || bytes[p] == b'\t') {
            p += 1;
        }
    }
    let prefix = &bytes[p..guid_pos];
    if prefix.starts_with(b"m_SourcePrefab:") {
        GuidRefKind::SourcePrefab
    } else if prefix.starts_with(b"m_CorrespondingSourceObject:")
        || prefix.starts_with(b"m_PrefabInstance:")
        || prefix.starts_with(b"m_PrefabAsset:")
        || prefix.starts_with(b"target:")
        || prefix.starts_with(b"targetCorrespondingSourceObject:")
    {
        GuidRefKind::PrefabMeta
    } else {
        GuidRefKind::Direct
    }
}

const REF_DIRECT: u8 = 1 << 0;
const REF_SOURCE_PREFAB: u8 = 1 << 1;
const REF_PREFAB_META: u8 = 1 << 2;

/// Maximum number of per-file YAML GUID scan entries kept in [`YamlGuidCache`].
const MAX_YAML_GUID_CACHE_ENTRIES: usize = 8192;

#[derive(Clone)]
struct CachedYamlGuids {
    mtime_ns: u128,
    size: u64,
    ino: u64,
    is_yaml: bool,
    refs: Arc<[(Guid, u8)]>,
}

/// Stamped per-file cache of external `guid:` references discovered in Unity YAML files.
///
/// Keyed by file path and validated against `(mtime_ns, size, ino)` so repeated `assets-prefetch`
/// and `scene-prefetch` calls reuse scanned dependency edges without re-reading or re-scanning
/// unchanged YAML files from disk, while immediately refreshing any modified file.
#[derive(Default)]
pub(crate) struct YamlGuidCache {
    entries: RwLock<FxHashMap<PathBuf, CachedYamlGuids>>,
}

impl YamlGuidCache {
    fn get(&self, file: &Path, mtime_ns: u128, size: u64, ino: u64) -> Option<CachedYamlGuids> {
        if mtime_ns == 0 {
            return None;
        }
        let guard = self.entries.read().unwrap_or_else(|e| e.into_inner());
        let entry = guard.get(file)?;
        if entry.mtime_ns == mtime_ns && entry.size == size && entry.ino == ino {
            Some(entry.clone())
        } else {
            None
        }
    }

    fn insert(&self, file: PathBuf, entry: CachedYamlGuids) {
        if entry.mtime_ns == 0 {
            return;
        }
        let mut guard = self.entries.write().unwrap_or_else(|e| e.into_inner());
        if guard.len() >= MAX_YAML_GUID_CACHE_ENTRIES && !guard.contains_key(&file) {
            guard.clear();
        }
        guard.insert(file, entry);
    }

    #[cfg(test)]
    pub(crate) fn len(&self) -> usize {
        self.entries.read().unwrap_or_else(|e| e.into_inner()).len()
    }
}

#[inline]
fn hex_val(b: u8) -> u8 {
    match b {
        b'0'..=b'9' => b - b'0',
        b'a'..=b'f' => b - b'a' + 10,
        b'A'..=b'F' => b - b'A' + 10,
        _ => 0xff,
    }
}

/// Parses 32 ASCII hex bytes into a nonzero [`Guid`].
#[inline]
fn parse_hex_guid(bytes: &[u8]) -> Option<Guid> {
    if bytes.len() != 32 {
        return None;
    }
    let mut acc = 0u128;
    for &b in bytes {
        let v = hex_val(b);
        if v == 0xff {
            return None;
        }
        acc = (acc << 4) | u128::from(v);
    }
    (acc != 0).then_some(Guid(acc))
}

fn guid_finder() -> &'static memchr::memmem::Finder<'static> {
    static FINDER: OnceLock<memchr::memmem::Finder<'static>> = OnceLock::new();
    FINDER.get_or_init(|| memchr::memmem::Finder::new(b"guid:"))
}

/// Scans raw Unity YAML bytes for `guid: <32-hex>` references using SIMD substring search,
/// returning deduplicated `(Guid, ref_kind_flags)` pairs in first-seen order.
fn scan_yaml_file_refs(bytes: &[u8]) -> Arc<[(Guid, u8)]> {
    let finder = guid_finder();
    let len = bytes.len();
    let mut out: Vec<(Guid, u8)> = Vec::new();
    let mut index_by_guid: FxHashMap<Guid, usize> = FxHashMap::default();
    let mut pos = 0usize;
    while let Some(rel) = finder.find(&bytes[pos..]) {
        let i = pos + rel;
        let mut j = i + 5;
        while j < len && (bytes[j] == b' ' || bytes[j] == b'\t') {
            j += 1;
        }
        if j + 32 <= len
            && (j + 32 == len || !bytes[j + 32].is_ascii_hexdigit())
            && let Some(guid) = parse_hex_guid(&bytes[j..j + 32])
        {
            let flag = match classify_guid_line(bytes, i) {
                GuidRefKind::Direct => REF_DIRECT,
                GuidRefKind::SourcePrefab => REF_SOURCE_PREFAB,
                GuidRefKind::PrefabMeta => REF_PREFAB_META,
            };
            if let Some(&slot) = index_by_guid.get(&guid) {
                out[slot].1 |= flag;
            } else {
                index_by_guid.insert(guid, out.len());
                out.push((guid, flag));
            }
            pos = j + 32;
        } else {
            pos = i + 5;
        }
    }
    Arc::from(out)
}

/// Scans raw Unity YAML bytes for `guid: <32-hex>` references, appending newly discovered GUIDs to
/// `out` and recording them in `seen`. Also records GUIDs referenced outside PrefabInstance metadata
/// in `direct` and `m_SourcePrefab:` targets in `source_prefabs`.
#[cfg(test)]
fn scan_yaml_guids_classified(
    bytes: &[u8],
    seen: &mut HashSet<Guid>,
    out: &mut Vec<Guid>,
    direct: &mut HashSet<Guid>,
    source_prefabs: &mut HashSet<Guid>,
) {
    for &(guid, flags) in scan_yaml_file_refs(bytes).iter() {
        if seen.insert(guid) {
            out.push(guid);
        }
        if flags & REF_DIRECT != 0 {
            direct.insert(guid);
        }
        if flags & REF_SOURCE_PREFAB != 0 {
            source_prefabs.insert(guid);
        }
    }
}

/// Scans raw Unity YAML bytes for `guid: <32-hex>` references, appending newly discovered GUIDs to
/// `out` and recording them in `seen`.
#[cfg(test)]
pub(crate) fn scan_yaml_guids(bytes: &[u8], seen: &mut HashSet<Guid>, out: &mut Vec<Guid>) {
    let mut direct = HashSet::new();
    let mut source_prefabs = HashSet::new();
    scan_yaml_guids_classified(bytes, seen, out, &mut direct, &mut source_prefabs);
}

/// Returns whether a dependency file extension is a Unity YAML asset whose text may reference other
/// assets that load with the scene (prefabs, materials, ScriptableObjects, controllers, animations,
/// timelines, etc.). Other `.unity` files referenced from a scene or asset are `SceneAsset` metadata
/// placeholders and are never walked transitively.
pub(crate) fn is_scannable_yaml_extension(file: &Path) -> bool {
    file.extension().and_then(|e| e.to_str()).is_some_and(|e| {
        e.eq_ignore_ascii_case("prefab")
            || e.eq_ignore_ascii_case("mat")
            || e.eq_ignore_ascii_case("asset")
            || e.eq_ignore_ascii_case("controller")
            || e.eq_ignore_ascii_case("overrideController")
            || e.eq_ignore_ascii_case("anim")
            || e.eq_ignore_ascii_case("playable")
            || e.eq_ignore_ascii_case("spriteatlasv2")
            || e.eq_ignore_ascii_case("spriteatlas")
            || e.eq_ignore_ascii_case("lighting")
            || e.eq_ignore_ascii_case("renderTexture")
            || e.eq_ignore_ascii_case("mixer")
    })
}

/// Checks whether the first 16 bytes look like a Unity YAML header (`%YAML`).
pub(crate) fn looks_like_yaml_prefix(bytes: &[u8]) -> bool {
    let trimmed = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    trimmed.starts_with(b"%YAML")
}

/// Transitive GUID discovery result for a scene file.
pub(crate) struct DiscoveredGuids {
    /// All transitively reachable GUIDs (including `PrefabInstance` links, used for native prefetch).
    pub(crate) all: Vec<Guid>,
    /// GUIDs referenced outside `PrefabInstance` structural metadata (used to decide which prefabs
    /// are actually loaded as managed `LoadedFile` assets rather than expanded inline).
    pub(crate) direct: HashSet<Guid>,
    /// GUIDs appearing on `m_SourcePrefab:` lines (prefab sources expanded during scene flattening).
    pub(crate) source_prefabs: HashSet<Guid>,
}

/// Discovers transitive external asset GUIDs reachable from `root_file` via YAML `guid:` links.
#[cfg(test)]
pub(crate) fn discover_referenced_guids(
    root_file: &Path,
    locate: impl Fn(Guid) -> Option<PathBuf>,
) -> DiscoveredGuids {
    discover_referenced_guids_from_roots(&[root_file.to_path_buf()], locate)
}

/// Discovers transitive external asset GUIDs reachable from one or more root YAML files via
/// `guid:` links, deduplicating visited files and GUIDs across all roots.
#[cfg(test)]
pub(crate) fn discover_referenced_guids_from_roots(
    roots: &[PathBuf],
    locate: impl Fn(Guid) -> Option<PathBuf>,
) -> DiscoveredGuids {
    discover_referenced_guids_from_roots_cached(roots, None, true, locate)
}

/// Discovers transitive external asset GUIDs reachable from one or more root YAML files, reusing
/// `cache` (when provided) to avoid re-reading and re-scanning unchanged YAML files across calls.
/// When `classify` is `false`, skips populating `direct` and `source_prefabs`.
pub(crate) fn discover_referenced_guids_from_roots_cached(
    roots: &[PathBuf],
    cache: Option<&YamlGuidCache>,
    classify: bool,
    locate: impl Fn(Guid) -> Option<PathBuf>,
) -> DiscoveredGuids {
    discover_referenced_guids_from_roots_with_options(roots, cache, classify, false, locate)
}

/// Discovers transitive external asset GUIDs reachable from one or more root YAML files.
/// When `skip_direct_prefab_descent` is `true`, `.prefab` files referenced solely through direct
/// component/asset fields (rather than `m_SourcePrefab:` embedded instances) are recorded in
/// `all`/`direct` without descending into their transitive dependencies, avoiding eager prefetch
/// of assets owned only by deferred prefab references.
pub(crate) fn discover_referenced_guids_from_roots_with_options(
    roots: &[PathBuf],
    cache: Option<&YamlGuidCache>,
    classify: bool,
    skip_direct_prefab_descent: bool,
    locate: impl Fn(Guid) -> Option<PathBuf>,
) -> DiscoveredGuids {
    let mut seen_guids: FxHashSet<Guid> = FxHashSet::default();
    let mut seen_files: FxHashSet<PathBuf> = FxHashSet::default();
    let mut discovered = Vec::new();
    let mut direct = HashSet::new();
    let mut source_prefabs = HashSet::new();
    let mut queue = VecDeque::new();
    let mut scanned_files = 0usize;
    for root in roots {
        if seen_files.insert(root.clone()) {
            queue.push_back((root.clone(), 0usize));
        }
    }

    while let Some((file, depth)) = queue.pop_front() {
        if scanned_files >= MAX_SCAN_FILES {
            break;
        }
        let Ok(meta) = std::fs::metadata(&file) else {
            continue;
        };
        let size = meta.len();
        if size == 0 || size > MAX_SCAN_FILE_BYTES {
            continue;
        }
        let mtime_ns = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        #[cfg(unix)]
        let ino = std::os::unix::fs::MetadataExt::ino(&meta);
        #[cfg(not(unix))]
        let ino = 0u64;

        let entry = if let Some(cached) = cache.and_then(|c| c.get(&file, mtime_ns, size, ino)) {
            cached
        } else {
            let Ok(bytes) = std::fs::read(&file) else {
                continue;
            };
            let is_yaml = looks_like_yaml_prefix(&bytes);
            let refs = if is_yaml {
                scan_yaml_file_refs(&bytes)
            } else {
                Arc::from(Vec::new())
            };
            let fresh = CachedYamlGuids {
                mtime_ns,
                size,
                ino,
                is_yaml,
                refs,
            };
            if bytes.len() as u64 == size
                && let Some(c) = cache
            {
                c.insert(file.clone(), fresh.clone());
            }
            fresh
        };

        if !entry.is_yaml {
            continue;
        }
        scanned_files += 1;
        for &(g, flags) in entry.refs.iter() {
            let is_new = seen_guids.insert(g);
            if is_new {
                discovered.push(g);
            }
            if depth < MAX_SCAN_DEPTH
                && let Some(dep_file) = locate(g)
                && is_scannable_yaml_extension(&dep_file)
            {
                let is_deferred_direct_prefab = skip_direct_prefab_descent
                    && (flags & REF_SOURCE_PREFAB) == 0
                    && dep_file
                        .extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("prefab"));
                if !is_deferred_direct_prefab && seen_files.insert(dep_file.clone()) {
                    queue.push_back((dep_file, depth + 1));
                }
            }
            if classify {
                if flags & REF_DIRECT != 0 {
                    direct.insert(g);
                }
                if flags & REF_SOURCE_PREFAB != 0 {
                    source_prefabs.insert(g);
                }
            }
        }
    }
    DiscoveredGuids {
        all: discovered,
        direct,
        source_prefabs,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scans_guids_and_skips_zero_and_duplicates() {
        let yaml = b"%YAML 1.1\n\
            m_Texture: {fileID: 2800000, guid: aabbccdd0011223344556677889900ff, type: 3}\n\
            m_Dup: {fileID: 2800000, guid: aabbccdd0011223344556677889900ff, type: 3}\n\
            m_Null: {fileID: 0, guid: 00000000000000000000000000000000, type: 0}\n\
            m_Clip: {fileID: 8300000, guid: 11223344556677889900aabbccddeeff, type: 3}\n\
            m_TooLong: {guid: 11223344556677889900aabbccddeeff0}\n";
        let mut seen = HashSet::new();
        let mut out = Vec::new();
        scan_yaml_guids(yaml, &mut seen, &mut out);
        assert_eq!(out.len(), 2);
        assert_eq!(
            out[0],
            Guid::parse("aabbccdd0011223344556677889900ff").unwrap()
        );
        assert_eq!(
            out[1],
            Guid::parse("11223344556677889900aabbccddeeff").unwrap()
        );
    }

    #[test]
    fn generation_clear_keeps_newer_entries_and_zero_clears_all() {
        let mut cache = ScenePrefetchCache::default();
        let g1 = cache.begin_generation();
        let g2 = cache.begin_generation();
        cache.insert_audio_pcm(g1, "k1".into(), PreparedClipPcm::I16(vec![1, 2, 3]));
        cache.insert_audio_pcm(g2, "k2".into(), PreparedClipPcm::I16(vec![4, 5, 6]));

        cache.clear(g1);
        assert!(cache.is_cancelled(g1));
        assert!(!cache.is_cancelled(g2));
        assert!(cache.take_audio_pcm("k1").is_none());
        assert!(cache.take_audio_pcm("k2").is_some());

        cache.insert_audio_pcm(g2, "k3".into(), PreparedClipPcm::I16(vec![7]));
        cache.clear(0);
        assert!(cache.is_cancelled(g2));
        assert!(cache.take_audio_pcm("k3").is_none());
        assert_eq!(cache.audio_pcm_bytes, 0);
    }

    #[test]
    fn clearing_newer_generation_preserves_older_concurrent_generation() {
        let mut cache = ScenePrefetchCache::default();
        let g1 = cache.begin_generation();
        let g2 = cache.begin_generation();
        cache.insert_audio_pcm(g1, "scene".into(), PreparedClipPcm::I16(vec![1, 2]));
        cache.insert_audio_pcm(g2, "resources".into(), PreparedClipPcm::I16(vec![3, 4]));

        // Clearing the newer Resources.Load generation must not evict or cancel the older
        // in-flight LoadSceneAsync generation.
        cache.clear(g2);
        assert!(cache.is_cancelled(g2));
        assert!(!cache.is_cancelled(g1));
        assert!(cache.take_audio_pcm("resources").is_none());
        assert!(cache.take_audio_pcm("scene").is_some());

        // Finishing releases cancellation tracking cleanly without unbounded set growth.
        cache.finish_generation(g2);
        cache.finish_generation(g1);
        assert!(cache.in_flight.is_empty());
        assert!(cache.cancelled.is_empty());
    }

    #[test]
    fn enforces_byte_budgets_and_rejects_cancelled_inserts() {
        let mut cache = ScenePrefetchCache::default();
        let g = cache.begin_generation();
        // Oversized single entry is rejected without mutating byte accounting.
        cache.insert_documents(
            g,
            PathBuf::from("huge.unity"),
            [1u8; 32],
            PrefetchedDocs {
                bytes: vec![0u8; MAX_PREFETCH_DOCUMENT_BYTES + 1],
                deps: Vec::new(),
            },
        );
        assert_eq!(cache.document_bytes, 0);
        assert!(
            cache
                .take_documents(Path::new("huge.unity"), &[1u8; 32])
                .is_none()
        );

        // Normal entry inserts, accounts bytes, and frees on take.
        cache.insert_documents(
            g,
            PathBuf::from("ok.unity"),
            [2u8; 32],
            PrefetchedDocs {
                bytes: vec![42u8; 1024],
                deps: Vec::new(),
            },
        );
        assert_eq!(cache.document_bytes, 1024);
        assert!(
            cache
                .take_documents(Path::new("ok.unity"), &[2u8; 32])
                .is_some()
        );
        assert_eq!(cache.document_bytes, 0);

        // Cancelled generation rejects late inserts.
        cache.clear(g);
        cache.insert_documents(
            g,
            PathBuf::from("late.unity"),
            [3u8; 32],
            PrefetchedDocs {
                bytes: vec![1u8; 64],
                deps: Vec::new(),
            },
        );
        assert_eq!(cache.document_bytes, 0);
        assert!(
            cache
                .take_documents(Path::new("late.unity"), &[3u8; 32])
                .is_none()
        );
    }

    #[test]
    fn discover_referenced_guids_walks_transitively_and_skips_binary_files() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-prefetch-bfs-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let prefab_g = Guid::parse("11111111111111111111111111111111").unwrap();
        let mat_g = Guid::parse("22222222222222222222222222222222").unwrap();
        let tex_g = Guid::parse("33333333333333333333333333333333").unwrap();
        let bin_g = Guid::parse("44444444444444444444444444444444").unwrap();
        let hidden_g = Guid::parse("55555555555555555555555555555555").unwrap();

        let scene = dir.join("Main.unity");
        let prefab = dir.join("Hero.prefab");
        let mat = dir.join("Hero.mat");
        let tex = dir.join("Hero.png");
        let bin_asset = dir.join("Binary.asset");

        std::fs::write(
            &scene,
            format!(
                "%YAML 1.1\nref: {{fileID: 1, guid: {prefab_g}, type: 3}}\nbin: {{guid: {bin_g}}}\n"
            ),
        )
        .unwrap();
        std::fs::write(
            &prefab,
            format!("%YAML 1.1\nmat: {{fileID: 2100000, guid: {mat_g}, type: 2}}\n"),
        )
        .unwrap();
        std::fs::write(
            &mat,
            format!("%YAML 1.1\ntex: {{fileID: 2800000, guid: {tex_g}, type: 3}}\n"),
        )
        .unwrap();
        std::fs::write(&tex, b"\x89PNG\r\n\x1a\n").unwrap();
        // Binary .asset lacks `%YAML` prefix, so fake guid text inside it is not scanned.
        std::fs::write(&bin_asset, format!("\x00\x00\x00\x01guid: {hidden_g}")).unwrap();

        let map: HashMap<Guid, PathBuf> = [
            (prefab_g, prefab),
            (mat_g, mat),
            (tex_g, tex),
            (bin_g, bin_asset),
        ]
        .into_iter()
        .collect();

        let found = discover_referenced_guids(&scene, |g| map.get(&g).cloned());
        assert!(found.all.contains(&prefab_g));
        assert!(found.all.contains(&mat_g));
        assert!(found.all.contains(&tex_g));
        assert!(found.all.contains(&bin_g));
        assert!(!found.all.contains(&hidden_g));
        assert!(found.direct.contains(&prefab_g));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn discover_referenced_guids_does_not_recurse_into_other_scenes_and_classifies_prefab_refs() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-prefetch-classify-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let other_scene_g = Guid::parse("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa").unwrap();
        let other_only_tex_g = Guid::parse("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb").unwrap();
        let inst_prefab_g = Guid::parse("cccccccccccccccccccccccccccccccc").unwrap();
        let field_prefab_g = Guid::parse("dddddddddddddddddddddddddddddddd").unwrap();
        let dual_prefab_g = Guid::parse("ffffffffffffffffffffffffffffffff").unwrap();
        let inst_tex_g = Guid::parse("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee").unwrap();

        let root_scene = dir.join("Game.unity");
        let other_scene = dir.join("Menu.unity");
        let inst_prefab = dir.join("Placed.prefab");
        let field_prefab = dir.join("Bullet.prefab");
        let dual_prefab = dir.join("Dual.prefab");
        let inst_tex = dir.join("Placed.png");
        let other_tex = dir.join("MenuOnly.png");

        // Include CRLF endings and a prefab referenced first as m_SourcePrefab/target and later as
        // a direct MonoBehaviour field so seen-GUID deduplication cannot suppress direct tagging.
        std::fs::write(
            &root_scene,
            format!(
                "%YAML 1.1\r\n\
                 m_NextScene: {{fileID: 102900000, guid: {other_scene_g}, type: 3}}\r\n\
                 m_Modification:\r\n\
                   m_Modifications:\r\n\
                   - target: {{fileID: 123, guid: {inst_prefab_g}, type: 3}}\r\n\
                 m_SourcePrefab: {{fileID: 100100000, guid: {inst_prefab_g}, type: 3}}\r\n\
                 m_CorrespondingSourceObject: {{fileID: 123, guid: {inst_prefab_g}, type: 3}}\r\n\
                 m_SourcePrefab: {{fileID: 100100000, guid: {dual_prefab_g}, type: 3}}\r\n\
                 - target: {{fileID: 456, guid: {dual_prefab_g}, type: 3}}\r\n\
                 m_SpawnTemplate: {{fileID: 100100000, guid: {dual_prefab_g}, type: 3}}\r\n\
                 m_BulletPrefab: {{fileID: 100100000, guid: {field_prefab_g}, type: 3}}\r\n"
            ),
        )
        .unwrap();
        std::fs::write(
            &other_scene,
            format!("%YAML 1.1\nm_Tex: {{fileID: 2800000, guid: {other_only_tex_g}, type: 3}}\n"),
        )
        .unwrap();
        std::fs::write(
            &inst_prefab,
            format!("%YAML 1.1\nm_Tex: {{fileID: 2800000, guid: {inst_tex_g}, type: 3}}\n"),
        )
        .unwrap();
        std::fs::write(&field_prefab, "%YAML 1.1\n").unwrap();
        std::fs::write(&dual_prefab, "%YAML 1.1\n").unwrap();
        std::fs::write(&inst_tex, b"\x89PNG\r\n\x1a\n").unwrap();
        std::fs::write(&other_tex, b"\x89PNG\r\n\x1a\n").unwrap();

        let map: HashMap<Guid, PathBuf> = [
            (other_scene_g, other_scene),
            (other_only_tex_g, other_tex),
            (inst_prefab_g, inst_prefab),
            (field_prefab_g, field_prefab),
            (dual_prefab_g, dual_prefab),
            (inst_tex_g, inst_tex),
        ]
        .into_iter()
        .collect();

        let found = discover_referenced_guids(&root_scene, |g| map.get(&g).cloned());
        // Other scene GUID is seen as a SceneAsset, but its contents are NOT traversed.
        assert!(found.all.contains(&other_scene_g));
        assert!(!found.all.contains(&other_only_tex_g));
        // Placed PrefabInstance is traversed for its textures and recorded in source_prefabs,
        // but is NOT in direct (so managed preload skips loading it as a standalone PrefabAsset).
        assert!(found.all.contains(&inst_prefab_g));
        assert!(found.all.contains(&inst_tex_g));
        assert!(found.source_prefabs.contains(&inst_prefab_g));
        assert!(!found.direct.contains(&inst_prefab_g));
        // Field-referenced prefab IS in direct.
        assert!(found.direct.contains(&field_prefab_g));
        assert!(!found.source_prefabs.contains(&field_prefab_g));
        // Dual-referenced prefab appears in both source_prefabs and direct.
        assert!(found.source_prefabs.contains(&dual_prefab_g));
        assert!(found.direct.contains(&dual_prefab_g));

        // Multi-root discovery deduplicates shared roots and dependencies cleanly.
        let multi = discover_referenced_guids_from_roots(
            &[
                dir.join("Game.unity"),
                dir.join("Game.unity"),
                dir.join("Placed.prefab"),
            ],
            |g| map.get(&g).cloned(),
        );
        assert!(multi.all.contains(&inst_tex_g));
        assert_eq!(multi.all.iter().filter(|&&g| g == inst_tex_g).count(), 1);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn yaml_guid_cache_reuses_unchanged_files_and_invalidates_on_edit() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-yaml-guid-cache-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let tex_a = Guid::parse("11111111111111111111111111111111").unwrap();
        let tex_b = Guid::parse("22222222222222222222222222222222").unwrap();
        let bin_g = Guid::parse("33333333333333333333333333333333").unwrap();
        let root = dir.join("Hero.prefab");
        let bin_asset = dir.join("Bin.asset");
        std::fs::write(
            &root,
            format!("%YAML 1.1\nm_Tex: {{fileID: 2800000, guid: {tex_a}, type: 3}}\nm_Bin: {{guid: {bin_g}}}\n"),
        )
        .unwrap();
        std::fs::write(
            &bin_asset,
            b"\x00\x01\x02guid: 44444444444444444444444444444444",
        )
        .unwrap();

        let map: HashMap<Guid, PathBuf> = [(bin_g, bin_asset)].into_iter().collect();
        let cache = YamlGuidCache::default();
        assert_eq!(cache.len(), 0);

        let first = discover_referenced_guids_from_roots_cached(
            std::slice::from_ref(&root),
            Some(&cache),
            true,
            |g| map.get(&g).cloned(),
        );
        assert_eq!(first.all, vec![tex_a, bin_g]);
        assert!(first.direct.contains(&tex_a));
        assert_eq!(cache.len(), 2); // root YAML + binary asset cached as non-YAML

        // Second call hits cache with identical result (including unclassified mode).
        let second = discover_referenced_guids_from_roots_cached(
            std::slice::from_ref(&root),
            Some(&cache),
            false,
            |g| map.get(&g).cloned(),
        );
        assert_eq!(second.all, vec![tex_a, bin_g]);
        assert!(second.direct.is_empty());

        // Editing the prefab changes its size/stamp and invalidates the cached entry immediately.
        std::fs::write(
            &root,
            format!(
                "%YAML 1.1\nm_Tex: {{fileID: 2800000, guid: {tex_a}, type: 3}}\nm_Other: {{fileID: 2800000, guid: {tex_b}, type: 3}}\n"
            ),
        )
        .unwrap();
        let updated = discover_referenced_guids_from_roots_cached(
            std::slice::from_ref(&root),
            Some(&cache),
            true,
            |g| map.get(&g).cloned(),
        );
        assert_eq!(updated.all, vec![tex_a, tex_b]);
        assert!(updated.direct.contains(&tex_b));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn cancel_token_tracks_per_generation_and_global_clear_lock_free() {
        let mut cache = ScenePrefetchCache::default();
        let (g1, t1) = cache.begin_generation_with_token();
        let (g2, t2) = cache.begin_generation_with_token();
        assert!(!t1.is_cancelled());
        assert!(!t2.is_cancelled());

        cache.clear(g1);
        assert!(t1.is_cancelled());
        assert!(!t2.is_cancelled());

        cache.clear(0);
        assert!(t2.is_cancelled());

        cache.finish_generation(g1);
        cache.finish_generation(g2);
        assert!(cache.in_flight.is_empty());
    }

    #[test]
    fn skip_direct_prefab_descent_keeps_source_prefabs_and_skips_direct_prefab_children() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_prefetch_defer_test_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let direct_prefab_guid = Guid::parse("11111111111111111111111111111111").unwrap();
        let source_prefab_guid = Guid::parse("22222222222222222222222222222222").unwrap();
        let direct_only_tex = Guid::parse("33333333333333333333333333333333").unwrap();
        let embedded_tex = Guid::parse("44444444444444444444444444444444").unwrap();

        let scene = dir.join("Main.unity");
        let direct_prefab = dir.join("UnusedLevel.prefab");
        let source_prefab = dir.join("EmbeddedProp.prefab");
        let tex1 = dir.join("unused.png");
        let tex2 = dir.join("embedded.png");
        std::fs::write(&tex1, b"png1").unwrap();
        std::fs::write(&tex2, b"png2").unwrap();
        std::fs::write(
            &direct_prefab,
            format!("%YAML 1.1\n  m_Tex: {{fileID: 2800000, guid: {direct_only_tex}, type: 3}}\n"),
        )
        .unwrap();
        std::fs::write(
            &source_prefab,
            format!("%YAML 1.1\n  m_Tex: {{fileID: 2800000, guid: {embedded_tex}, type: 3}}\n"),
        )
        .unwrap();
        std::fs::write(
            &scene,
            format!(
                "%YAML 1.1\n\
                 MonoBehaviour:\n\
                   m_LevelPrefab: {{fileID: 100001, guid: {direct_prefab_guid}, type: 3}}\n\
                 PrefabInstance:\n\
                   m_SourcePrefab: {{fileID: 100100000, guid: {source_prefab_guid}, type: 3}}\n"
            ),
        )
        .unwrap();

        let mut map = HashMap::new();
        map.insert(direct_prefab_guid, direct_prefab);
        map.insert(source_prefab_guid, source_prefab);
        map.insert(direct_only_tex, tex1);
        map.insert(embedded_tex, tex2);

        let found = discover_referenced_guids_from_roots_with_options(
            std::slice::from_ref(&scene),
            None,
            true,
            true,
            |g| map.get(&g).cloned(),
        );
        assert!(found.all.contains(&direct_prefab_guid));
        assert!(found.all.contains(&source_prefab_guid));
        assert!(found.all.contains(&embedded_tex));
        assert!(
            !found.all.contains(&direct_only_tex),
            "should not descend into deferred direct-only prefab"
        );
        assert!(found.source_prefabs.contains(&source_prefab_guid));
        assert!(!found.source_prefabs.contains(&direct_prefab_guid));

        let _ = std::fs::remove_dir_all(&dir);
    }
}
