//! What the native side knows while a game runs: the project, its asset database and loaded
//! documents. The managed engine reaches it through the native API.
use crate::render_protocol::{
    ImportedTextureInfo, NullBackend, RenderBackend, handle, owned, texture_format,
};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex, OnceLock, RwLock,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};
use unbound_assets::{AssetCache, SpriteDef, audio::AudioImporter, texture::TextureImporter};
use unbound_project::{AssetDb, Project};
use unbound_scene::DocumentLoader;
use unbound_yaml::Guid;

type Locator = Box<dyn Fn(Guid) -> Option<PathBuf> + Send + Sync>;

#[cold]
#[inline(never)]
fn warn_poisoned_lock() {
    static WARNED: AtomicBool = AtomicBool::new(false);
    if !WARNED.load(Ordering::Relaxed) && !WARNED.swap(true, Ordering::Relaxed) {
        tracing::warn!(
            target: "unbound_runtime",
            "recovering from a poisoned RuntimeState lock after an earlier panic"
        );
    }
}

trait MutexRecover<T> {
    fn lock_or_recover(&self) -> std::sync::MutexGuard<'_, T>;
}

impl<T> MutexRecover<T> for Mutex<T> {
    #[inline]
    fn lock_or_recover(&self) -> std::sync::MutexGuard<'_, T> {
        self.lock().unwrap_or_else(|poisoned| {
            warn_poisoned_lock();
            poisoned.into_inner()
        })
    }
}

trait RwLockRecover<T> {
    fn read_or_recover(&self) -> std::sync::RwLockReadGuard<'_, T>;
    fn write_or_recover(&self) -> std::sync::RwLockWriteGuard<'_, T>;
}

impl<T> RwLockRecover<T> for RwLock<T> {
    #[inline]
    fn read_or_recover(&self) -> std::sync::RwLockReadGuard<'_, T> {
        self.read().unwrap_or_else(|poisoned| {
            warn_poisoned_lock();
            poisoned.into_inner()
        })
    }

    #[inline]
    fn write_or_recover(&self) -> std::sync::RwLockWriteGuard<'_, T> {
        self.write().unwrap_or_else(|poisoned| {
            warn_poisoned_lock();
            poisoned.into_inner()
        })
    }
}

pub struct RuntimeState {
    pub project_root: PathBuf,
    /// The Unity install's `Editor/Data`: built-in resources (fonts) come from there.
    pub unity_data: PathBuf,
    /// The asset database; editor APIs that create, move or delete assets update it.
    db: RwLock<Arc<AssetDb>>,
    /// Lazily computed blake3 fingerprint of non-folder `(path, guid)` entries in `db`, cleared
    /// whenever `db` mutates, so cached scenes referencing model prefabs invalidate if any asset
    /// (such as an external `.mat` resolved by `models::documents`) is added, removed, or renamed.
    db_fingerprint: RwLock<Option<[u8; 32]>>,
    /// Per-session nonce tagging on-disk session-scoped `yaml-docs-session` blobs so scenes
    /// expanded with active postprocessors/scripted importers reuse their flattened `UYB2` across
    /// `Edit -> Play -> Edit` in the same session without skipping first-load postprocessing in
    /// fresh processes or retaining extra RAM.
    session_nonce: u64,
    /// Monotonic epoch bumped whenever in-memory import settings, prefab writes, postprocessor
    /// hooks, or scripted importer registrations change during a session.
    session_yaml_epoch: AtomicU64,
    pub(crate) loader: DocumentLoader<Locator>,
    /// Lowercased path below a `Resources` folder, without extension → assets.
    resources: RwLock<HashMap<String, Vec<Guid>>>,
    /// The asset database's roots (`Assets` and each package), as the project scanned them.
    asset_roots: Vec<(PathBuf, String)>,
    /// The asset folders the project holds itself (`Project::project_roots`), rescanned on
    /// `AssetDatabase.Refresh`.
    scan_roots: Vec<PathBuf>,
    /// The asset folders where editor APIs may write (`Project::editable_roots`; empty under
    /// `-readonly`).
    editable_roots: Vec<PathBuf>,
    /// Opened with `-readonly`: never create or modify `.meta`, asset or project-settings files.
    read_only: bool,
    /// What new `.meta` files depend on (the installation's platform modules).
    new_meta: unbound_assets::new_meta::MetaContext,
    /// The project's release family's new `.meta` files are measured (6000.0).
    new_meta_measured: bool,
    /// Whether each texture whose `.meta` holds its GUID alone takes its oldest settings
    /// ([`guid_only_cube`]), decided once a session (a warning for each that does not).
    guid_only_cubes: std::sync::Mutex<HashMap<Guid, bool>>,
    /// The project's ScriptedImporters by the extensions they declare (lowercase, no dot): their
    /// script `(guid, file id)`, known once the editor domain loaded ([`effective_scripted_importer`]).
    scripted_extensions: RwLock<Option<ScriptedExtensions>>,
    /// The project's release (for what is measured in another one).
    release: String,
    /// Asset paths whose `.meta` was created as the project opened (before managed code loaded):
    /// drained once by `startup-new-metas` so their preprocessors see `importSettingsMissing`.
    startup_new_metas: std::sync::Mutex<Vec<String>>,
    /// TextCore's COLR layers select native hinting in the measured release family.
    pub(crate) font_colr_native_hinting: bool,
    backend: RwLock<Arc<dyn RenderBackend>>,
    pub(crate) imports: AssetCache,
    /// Imports textures with the active build target's overrides.
    texture_importer: RwLock<TextureImporter>,
    /// Imports models as the project's release does.
    model_importer: unbound_assets::ModelImporter,
    /// Imported textures' sprites by GUID (asked for after the import). Only the name and the
    /// sprites stay: the pixels live on the GPU once uploaded.
    textures: RwLock<HashMap<Guid, TextureSprites>>,
    /// Compact source/import headers of cached textures by their `AssetCache` entry key, so
    /// repeated `texture-source` queries avoid re-opening or decompressing texture entries.
    texture_sources: RwLock<HashMap<String, unbound_assets::texture::TextureSourceHeader>>,
    /// Stamped per-GUID fast cache for `texture-source` queries validated by `(file_stamp,
    /// meta_stamp, texture_importer_rev, gpu_bc)` so warm queries skip `AssetCache::entry_key`
    /// hashing and `TextureImporter` cloning altogether.
    texture_source_by_guid: RwLock<HashMap<Guid, TextureSourceStampEntry>>,
    /// Monotonic revision bumped whenever `texture_importer` settings change (e.g. build target).
    texture_importer_rev: AtomicU64,
    /// Parsed `.meta` summaries keyed by `.meta` path and validated by `(mtime_ns, size, ino)`.
    meta_summaries: RwLock<HashMap<PathBuf, (u128, u64, u64, unbound_assets::meta::MetaSummary)>>,
    /// Cached YAML fallback main object file IDs keyed by asset path and `(mtime_ns, size, ino)`.
    yaml_main_ids: RwLock<HashMap<PathBuf, (u128, u64, u64, i64)>>,
    /// Cached plain-prefab root `(file_id, custom_name)` keyed by asset path and `(mtime_ns, size, ino)`.
    prefab_main_infos: RwLock<HashMap<PathBuf, (u128, u64, u64, Option<(i64, Option<String>)>)>>,
    texture_mip_biases: RwLock<HashMap<u64, f32>>,
    /// Project shaders by declared name, built on first use.
    shaders: RwLock<Option<HashMap<String, Guid>>>,
    /// Process wall-clock time when this `RuntimeState` was constructed, used on the first
    /// `refresh_assets()` call to detect in-place shader edits made since startup without reading
    /// shader files during startup.
    startup_time: std::time::SystemTime,
    /// BLAKE3 fingerprint of shader/include source files under `scan_roots` observed at the most
    /// recent `refresh_assets()` call, so in-place edits without `.meta` changes still invalidate
    /// live shader caches while unrelated asset refreshes leave GPU shaders untouched.
    shader_sources_fingerprint: RwLock<Option<[u8; 32]>>,
    /// The folders of the release's built-in shader sources (`DefaultResources`, ...).
    builtin_shader_roots: Vec<PathBuf>,
    /// Built-in shader sources by declared name, built on first use.
    builtin_shaders: RwLock<Option<HashMap<String, PathBuf>>>,
    /// Imports clips with the active build target's overrides.
    audio_importer: RwLock<AudioImporter>,
    /// Content-addressed audio metadata cache (keyed by `AssetCache::entry_key`) so warm starts
    /// resolve `AudioClipInfo` without decompressing or decoding PCM blobs.
    audio_meta: Mutex<AudioMetaCache>,
    /// Audio asset GUIDs already imported into the active session (skipped by scene prefetch).
    loaded_audio_guids: Mutex<HashSet<Guid>>,
    /// Bounded, generation-tagged warm-handoff cache populated by background scene prefetching.
    scene_prefetch: Mutex<crate::scene_prefetch::ScenePrefetchCache>,
    /// Stamped per-file cache of external GUIDs scanned from Unity YAML files.
    yaml_guid_cache: crate::scene_prefetch::YamlGuidCache,
    /// SpriteAtlas page blob keys already uploaded to the GPU in the active session (skipped by prefetch).
    loaded_atlas_blobs: RwLock<HashSet<String>>,
    models: Mutex<ModelCache>,
    models_non_empty: AtomicBool,
    pub audio: crate::audio::Engine,
    /// The atlases the project's Sprite Packer mode packs for Play mode.
    pub play_mode_atlases: Option<unbound_project::PlayModeAtlases>,
    /// Lightweight YAML-only index of `play_mode_atlases` for on-demand packing and prefetch.
    atlas_index: RwLock<Option<crate::sprite_atlases::AtlasIndex>>,
    /// Serializes incremental Play-mode atlas packing across prefetch and main-thread callers.
    atlas_pack_lock: Mutex<()>,
    /// Those atlases packed (lazily on first use in Play mode, or updated via
    /// SpriteAtlasUtility.PackAtlases).
    atlases: RwLock<Option<crate::sprite_atlases::AtlasSet>>,
    /// The texels of the imported texture traced last (Sprite.Create often cuts many sprites
    /// from one texture).
    traced_texels: std::sync::Mutex<Option<(String, Arc<Texels>)>>,
    /// Textures scripts generated (TextureGenerator.GenerateTexture) by their `generated:` key:
    /// they have no file to import again, so their texels stay until the texture is destroyed.
    generated: RwLock<HashMap<String, Arc<unbound_assets::texture::ImportedTexture>>>,
    /// Lazy shader/compute declaration and pass resolver configured for the running session.
    shader_declarations: RwLock<Option<Arc<crate::shader_declarations::ShaderDeclarations>>>,
    /// Active `Shader.globalRenderPipeline` tag tracked from submitted render commands so
    /// host-side `shader-passes` queries match the renderer without blocking on the render thread.
    render_pipeline: RwLock<String>,
}

/// The key prefix of a texture a script generated: `generated:` and a GUID's 32 hex digits.
pub const GENERATED_KEY_PREFIX: &str = "generated:";

/// The GUID a texture key stands for: an asset's GUID, or a generated texture's own.
fn texture_guid(key: &str) -> Result<Guid> {
    Guid::parse(key.strip_prefix(GENERATED_KEY_PREFIX).unwrap_or(key)).context("bad guid")
}

/// Byte budget for the in-memory `ImportedModel` LRU cache. Large 3D scenes can import
/// hundreds of megabytes of model geometry; bounding the cache and evicting models once their
/// meshes are uploaded or idle keeps steady-state and peak native RAM low while keeping
/// back-to-back queries for the same model hot. Evicted entries transparently reload from the
/// on-disk LZ4 `AssetCache`.
const MODEL_CACHE_MAX_BYTES: usize = 32 * 1024 * 1024;
/// Idle duration after which unreferenced cached models are evicted from RAM.
const MODEL_CACHE_IDLE_SECS: u64 = 2;

struct CachedModel {
    model: Arc<unbound_assets::ImportedModel>,
    bytes: usize,
    last_used: u64,
    last_used_at: Instant,
    /// Mesh indices already uploaded via `upload-model-mesh`. Once every mesh in the model has
    /// been uploaded to the GPU, the entry is evicted immediately.
    uploaded_meshes: HashSet<usize>,
}

pub(crate) struct ModelCache {
    entries: HashMap<Guid, CachedModel>,
    total_bytes: usize,
    clock: u64,
    max_bytes: usize,
    /// Models whose import warnings have already been logged in this session, so reloading an
    /// evicted model from disk never emits duplicate log lines.
    warned: HashSet<Guid>,
}

impl ModelCache {
    pub(crate) fn new(max_bytes: usize) -> Self {
        Self {
            entries: HashMap::new(),
            total_bytes: 0,
            clock: 0,
            max_bytes,
            warned: HashSet::new(),
        }
    }

    pub(crate) fn get(&mut self, guid: Guid) -> Option<Arc<unbound_assets::ImportedModel>> {
        let entry = self.entries.get_mut(&guid)?;
        self.clock += 1;
        entry.last_used = self.clock;
        entry.last_used_at = Instant::now();
        Some(entry.model.clone())
    }

    pub(crate) fn insert(&mut self, guid: Guid, model: Arc<unbound_assets::ImportedModel>) {
        let bytes = estimate_model_bytes(&model);
        if let Some(old) = self.entries.remove(&guid) {
            self.total_bytes = self.total_bytes.saturating_sub(old.bytes);
        }
        self.clock += 1;
        self.total_bytes = self.total_bytes.saturating_add(bytes);
        self.entries.insert(
            guid,
            CachedModel {
                model,
                bytes,
                last_used: self.clock,
                last_used_at: Instant::now(),
                uploaded_meshes: HashSet::new(),
            },
        );
        self.evict_over_budget(Some(guid));
    }

    fn evict_over_budget(&mut self, keep: Option<Guid>) {
        while self.total_bytes > self.max_bytes {
            let victim = self
                .entries
                .iter()
                .filter(|(g, _)| Some(**g) != keep)
                .min_by_key(|(_, entry)| entry.last_used)
                .map(|(g, _)| *g);
            let Some(victim) = victim else {
                break;
            };
            if let Some(removed) = self.entries.remove(&victim) {
                self.total_bytes = self.total_bytes.saturating_sub(removed.bytes);
            }
        }
    }

    fn mark_mesh_uploaded(&mut self, guid: Guid, index: usize) -> bool {
        let should_evict = if let Some(entry) = self.entries.get_mut(&guid) {
            entry.last_used_at = Instant::now();
            if index < entry.model.meshes.len() {
                entry.uploaded_meshes.insert(index);
            }
            !entry.model.meshes.is_empty()
                && entry.uploaded_meshes.len() >= entry.model.meshes.len()
        } else {
            false
        };
        if should_evict && let Some(removed) = self.entries.remove(&guid) {
            self.total_bytes = self.total_bytes.saturating_sub(removed.bytes);
            return true;
        }
        false
    }

    fn invalidate(&mut self, guid: Guid) {
        if let Some(removed) = self.entries.remove(&guid) {
            self.total_bytes = self.total_bytes.saturating_sub(removed.bytes);
        }
        self.warned.remove(&guid);
    }

    fn mark_warned(&mut self, guid: Guid) -> bool {
        self.warned.insert(guid)
    }

    fn trim_if_idle(&mut self, idle_after: Duration) -> usize {
        if self.entries.is_empty() {
            return 0;
        }
        let now = Instant::now();
        let before = self.total_bytes;
        self.entries.retain(|_, entry| {
            let keep = now.saturating_duration_since(entry.last_used_at) < idle_after;
            if !keep {
                self.total_bytes = self.total_bytes.saturating_sub(entry.bytes);
            }
            keep
        });
        before.saturating_sub(self.total_bytes)
    }

    fn stats(&self) -> (usize, usize) {
        (self.entries.len(), self.total_bytes)
    }

    fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }
}

fn estimate_model_bytes(model: &unbound_assets::ImportedModel) -> usize {
    use std::mem::size_of;
    let mut bytes = size_of::<unbound_assets::ImportedModel>()
        + model.name.capacity()
        + model.nodes.capacity() * size_of::<unbound_assets::model::ModelNode>()
        + model.file_order.capacity() * size_of::<u32>()
        + model.meshes.capacity() * size_of::<unbound_assets::model::ModelMesh>()
        + model.materials.capacity() * size_of::<unbound_assets::model::ModelMaterial>()
        + model.clips.capacity() * size_of::<unbound_assets::model::ModelClip>();
    for mesh in &model.meshes {
        bytes += mesh.name.capacity()
            + mesh.positions.capacity() * size_of::<[f32; 3]>()
            + mesh.normals.capacity() * size_of::<[f32; 3]>()
            + mesh.tangents.capacity() * size_of::<[f32; 4]>()
            + mesh.colors.capacity() * size_of::<[f32; 4]>()
            + mesh.bone_weights.capacity() * size_of::<unbound_assets::model::BoneWeight>()
            + mesh.bind_poses.capacity() * size_of::<[f32; 16]>();
        for uv in &mesh.uvs {
            bytes += uv.capacity() * size_of::<[f32; 2]>();
        }
        for sub in &mesh.submeshes {
            bytes += sub.capacity() * size_of::<u32>();
        }
        for bs in &mesh.blend_shapes {
            bytes += bs.name.capacity()
                + bs.frames.capacity() * size_of::<unbound_assets::model::ModelBlendFrame>();
            for frame in &bs.frames {
                bytes += (frame.vertices.capacity()
                    + frame.normals.capacity()
                    + frame.tangents.capacity())
                    * size_of::<[f32; 3]>();
            }
        }
    }
    for clip in &model.clips {
        bytes += clip.name.capacity();
        for nc in &clip.curves {
            bytes += nc.path.capacity()
                + nc.positions.capacity() * size_of::<(f32, [f32; 3])>()
                + nc.rotations.capacity() * size_of::<(f32, [f32; 4])>()
                + nc.scales.capacity() * size_of::<(f32, [f32; 3])>()
                + nc.position_slopes.capacity() * size_of::<([f32; 3], [f32; 3])>()
                + nc.rotation_slopes.capacity() * size_of::<([f32; 4], [f32; 4])>()
                + nc.scale_slopes.capacity() * size_of::<([f32; 3], [f32; 3])>();
        }
        for fc in &clip.floats {
            bytes += fc.path.capacity()
                + fc.attribute.capacity()
                + fc.keys.capacity() * size_of::<(f32, [f32; 1])>();
        }
    }
    bytes
}

/// Evicts idle cached `ImportedModel` entries when no model has been accessed recently.
/// Fast-paths with a single acquire atomic load when the cache is already empty.
pub(crate) fn maybe_trim_idle_models() {
    let Some(s) = STATE.get() else {
        return;
    };
    if !s.models_non_empty.load(Ordering::Acquire) {
        return;
    }
    if let Ok(mut cache) = s.models.try_lock() {
        cache.trim_if_idle(Duration::from_secs(MODEL_CACHE_IDLE_SECS));
        if cache.is_empty() {
            s.models_non_empty.store(false, Ordering::Release);
        }
    }
}

const AUDIO_META_CACHE_VERSION: u32 = 1;
const AUDIO_META_CACHE_FILE: &str = "audio-meta-v1.json";

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct CachedAudioMeta {
    frames: i32,
    channels: i32,
    frequency: i32,
    load_type: i32,
    preload: i32,
    load_in_background: i32,
    ambisonic: i32,
    compression_format: i32,
    is_tracker: i32,
}

impl From<crate::audio::protocol::AudioClipInfo> for CachedAudioMeta {
    fn from(v: crate::audio::protocol::AudioClipInfo) -> Self {
        Self {
            frames: v.frames,
            channels: v.channels,
            frequency: v.frequency,
            load_type: v.load_type,
            preload: v.preload,
            load_in_background: v.load_in_background,
            ambisonic: v.ambisonic,
            compression_format: v.compression_format,
            is_tracker: v.is_tracker,
        }
    }
}

impl From<CachedAudioMeta> for crate::audio::protocol::AudioClipInfo {
    fn from(v: CachedAudioMeta) -> Self {
        Self {
            frames: v.frames,
            channels: v.channels,
            frequency: v.frequency,
            load_type: v.load_type,
            preload: v.preload,
            load_in_background: v.load_in_background,
            ambisonic: v.ambisonic,
            compression_format: v.compression_format,
            is_tracker: v.is_tracker,
        }
    }
}

#[derive(Default, serde::Serialize, serde::Deserialize)]
struct AudioMetaIndex {
    version: u32,
    entries: HashMap<String, CachedAudioMeta>,
}

pub(crate) struct AudioMetaCache {
    path: PathBuf,
    entries: HashMap<String, CachedAudioMeta>,
    dirty: bool,
    dirty_updates: usize,
}

impl AudioMetaCache {
    pub(crate) fn load(imports_dir: &Path) -> Self {
        let path = imports_dir.join(AUDIO_META_CACHE_FILE);
        let entries = std::fs::read(&path)
            .ok()
            .and_then(|bytes| serde_json::from_slice::<AudioMetaIndex>(&bytes).ok())
            .filter(|idx| idx.version == AUDIO_META_CACHE_VERSION)
            .map(|idx| idx.entries)
            .unwrap_or_default();
        Self {
            path,
            entries,
            dirty: false,
            dirty_updates: 0,
        }
    }

    pub(crate) fn get(&self, key: &str) -> Option<crate::audio::protocol::AudioClipInfo> {
        self.entries.get(key).copied().map(Into::into)
    }

    pub(crate) fn contains(&self, key: &str) -> bool {
        self.entries.contains_key(key)
    }

    pub(crate) fn dirty_updates(&self) -> usize {
        self.dirty_updates
    }

    pub(crate) fn insert(&mut self, key: String, info: crate::audio::protocol::AudioClipInfo) {
        let meta = CachedAudioMeta::from(info);
        if self.entries.get(&key) != Some(&meta) {
            self.entries.insert(key, meta);
            self.dirty = true;
            self.dirty_updates += 1;
        }
    }

    pub(crate) fn save(&mut self) -> Result<()> {
        static SAVE_SEQ: AtomicU64 = AtomicU64::new(0);
        static AUDIO_META_SAVE_LOCK: Mutex<()> = Mutex::new(());
        if !self.dirty {
            return Ok(());
        }
        let _save_guard = AUDIO_META_SAVE_LOCK
            .lock()
            .unwrap_or_else(|p| p.into_inner());
        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let mut entries = std::fs::read(&self.path)
            .ok()
            .and_then(|bytes| serde_json::from_slice::<AudioMetaIndex>(&bytes).ok())
            .filter(|idx| idx.version == AUDIO_META_CACHE_VERSION)
            .map(|idx| idx.entries)
            .unwrap_or_default();
        entries.extend(self.entries.iter().map(|(k, v)| (k.clone(), *v)));
        let index = AudioMetaIndex {
            version: AUDIO_META_CACHE_VERSION,
            entries,
        };
        let bytes = serde_json::to_vec(&index)?;
        let seq = SAVE_SEQ.fetch_add(1, Ordering::Relaxed);
        let tmp = self
            .path
            .with_extension(format!("json.tmp.{}.{seq}", std::process::id()));
        if let Err(err) =
            std::fs::write(&tmp, &bytes).and_then(|()| std::fs::rename(&tmp, &self.path))
        {
            let _ = std::fs::remove_file(&tmp);
            return Err(err.into());
        }
        self.dirty = false;
        self.dirty_updates = 0;
        Ok(())
    }
}

pub(crate) fn audio_clip_info_from_imported(
    imported: &unbound_assets::ImportedAudio,
) -> crate::audio::protocol::AudioClipInfo {
    use unbound_assets::audio::LoadType;
    let settings = &imported.settings;
    crate::audio::protocol::AudioClipInfo {
        frames: imported.frames() as i32,
        channels: imported.channels as i32,
        frequency: imported.sample_rate as i32,
        load_type: match settings.sample.load_type {
            LoadType::DecompressOnLoad => 0,
            LoadType::CompressedInMemory => 1,
            LoadType::Streaming => 2,
        },
        preload: settings.sample.preload_audio_data as i32,
        load_in_background: settings.load_in_background as i32,
        ambisonic: settings.ambisonic as i32,
        compression_format: settings.sample.compression_format,
        is_tracker: imported.is_tracker as i32,
    }
}

/// What stays of an imported texture after its upload.
struct TextureSprites {
    name: String,
    sprites: Vec<SpriteDef>,
    /// Polygon sprite mode: each sprite's outline is its mesh's boundary.
    polygon: bool,
}

static STATE: OnceLock<RuntimeState> = OnceLock::new();
static STARTUP_NEW_METAS: std::sync::Mutex<Vec<PathBuf>> = std::sync::Mutex::new(Vec::new());

/// Records files whose `.meta` was written as the project opened, before [`initialize`] runs.
pub fn record_startup_new_metas(files: Vec<PathBuf>) {
    *STARTUP_NEW_METAS.lock_or_recover() = files;
}

pub fn state() -> &'static RuntimeState {
    STATE.get().expect("the runtime state is not initialized")
}

/// Enables or disables zero-alloc per-group and master VU/peak metering in the native audio mixer.
pub fn set_audio_meter_enabled(enabled: bool) {
    if let Some(s) = STATE.get() {
        s.audio.set_meter_enabled(enabled);
    }
}

/// Reads the latest master and per-group linear peak amplitudes `(master_l, master_r, [(handle, l, r)])`.
pub fn read_audio_meter_peaks() -> (f32, f32, Vec<(u64, f32, f32)>) {
    STATE
        .get()
        .map_or_else(|| (0.0, 0.0, Vec::new()), |s| s.audio.read_meter_peaks())
}

/// Refreshes the native asset database (generating `.meta` files for new assets and rescanning
/// external disk changes), returning the refreshed asset records.
pub fn refresh_assets() -> Vec<serde_json::Value> {
    STATE.get().map_or_else(Vec::new, |s| s.refresh_assets())
}

/// Persists the runtime import cache's file-hash index (`Imports/index.bin`) if dirty.
/// `RuntimeState` lives in a process-global `OnceLock` whose `Drop` does not run at exit, so
/// callers flush the index explicitly after startup and on shutdown.
pub fn save_import_cache() {
    if let Some(s) = STATE.get() {
        if let Err(e) = s.imports.save() {
            tracing::warn!("cannot save the import cache index: {e:#}");
        }
        if let Err(e) = s.audio_meta.lock_or_recover().save() {
            tracing::warn!("cannot save the audio metadata cache: {e:#}");
        }
    }
}

/// The `Resources` keys of every asset of `db`.
fn resources_of(db: &AssetDb) -> HashMap<String, Vec<Guid>> {
    let mut resources: HashMap<String, Vec<Guid>> = HashMap::new();
    for asset in db.iter() {
        if asset.is_folder {
            continue;
        }
        for key in resources_keys(&asset.path) {
            resources.entry(key).or_default().push(asset.guid);
        }
    }
    resources
}

impl RuntimeState {
    /// The asset database as it is now.
    pub fn db(&self) -> Arc<AssetDb> {
        self.db.read_or_recover().clone()
    }

    /// Changes the asset database and what follows from it (the `Resources` index).
    /// Changes the asset database; the `Resources` index follows when `resources` (a change of an
    /// asset below a `Resources` folder, or a new scan).
    fn update_db(&self, resources: bool, change: impl FnOnce(&mut AssetDb)) {
        let mut db = self.db.write_or_recover();
        change(Arc::make_mut(&mut db));
        if resources {
            *self.resources.write_or_recover() = resources_of(&db);
        }
        self.meta_summaries.write_or_recover().clear();
        self.yaml_main_ids.write_or_recover().clear();
        self.prefab_main_infos.write_or_recover().clear();
        self.texture_source_by_guid.write_or_recover().clear();
        *self.db_fingerprint.write_or_recover() = None;
    }

    fn db_fingerprint(&self) -> [u8; 32] {
        if let Some(fp) = *self.db_fingerprint.read_or_recover() {
            return fp;
        }
        // Hold `self.db` read lock across the `db_fingerprint` write (same lock order `db` ->
        // `db_fingerprint` as `update_db`) so a concurrent `update_db` cannot race and get
        // overwritten with a stale fingerprint.
        let db = self.db.read_or_recover();
        let fp = compute_db_fingerprint(&db);
        *self.db_fingerprint.write_or_recover() = Some(fp);
        fp
    }

    /// The asset path (`Assets/...`, `Packages/<name>/...`) of a file or folder of the project's
    /// asset roots (not a root itself: `Assets` and a package's root folder, which have no `.meta`
    /// and are never imported or written).
    fn file_of(&self, asset_path: &str) -> Option<PathBuf> {
        self.asset_roots.iter().find_map(|(dir, root)| {
            let head = asset_path.get(..root.len())?;
            let rest = asset_path[root.len()..].strip_prefix('/')?;
            (head.eq_ignore_ascii_case(root) && !rest.is_empty()).then(|| dir.join(rest))
        })
    }

    /// Brings the database up to date for the assets at `paths` as the Editor imports them: a
    /// file or folder without a `.meta` gets one (`main` the main object's file id of a native
    /// asset an API created), one that is gone leaves the database, and one with a `.meta` is
    /// listed as its `.meta` says; a `.meta` whose GUID another asset has (a copied file) gets a
    /// new one, as the Editor gives it. Hidden names and what is inside a folder plug-in are no
    /// assets. Each path's result says what it is now (an empty GUID: not an asset) or why it
    /// was not imported; one path's failure does not stop the others.
    fn import_paths(&self, paths: &[ImportPath]) -> Vec<serde_json::Value> {
        let mut found = Vec::with_capacity(paths.len());
        let mut entries: Vec<(String, Option<unbound_project::assetdb::Asset>)> =
            Vec::with_capacity(paths.len());
        let mut taken: HashMap<Guid, String> = HashMap::new();
        let db = self.db();
        for request in paths {
            match self.import_path(request, &db, &taken) {
                Ok(Some((asset, conflict, own_section, new_meta))) => {
                    let mut result = json!({
                        "guid": asset.guid.to_string(),
                        "kind": listed_kind(&asset),
                        "importer": asset_importer(&asset),
                        "labels": asset.labels,
                        "bundle": asset.bundle.name,
                        "variant": asset.bundle.variant,
                    });
                    if let Some((guid, owner)) = conflict {
                        result["conflict"] = json!({ "guid": guid.to_string(), "owner": owner });
                    }
                    if own_section {
                        result["ownSection"] = json!(true);
                    }
                    if new_meta {
                        result["newMeta"] = json!(true);
                    }
                    found.push(result);
                    taken.insert(asset.guid, request.path.to_ascii_lowercase());
                    entries.push((request.path.clone(), Some(asset)));
                }
                Ok(None) => {
                    found.push(json!({ "guid": "" }));
                    entries.push((request.path.clone(), None));
                }
                Err(e) => found.push(json!({ "guid": "", "error": format!("{e:#}") })),
            }
        }
        let resources = entries
            .iter()
            .any(|(path, _)| !resources_keys(path).is_empty());
        let prefabs = entries
            .iter()
            .any(|(path, _)| path.to_ascii_lowercase().ends_with(".prefab"));
        let shaders_changed = entries.iter().any(|(path, _)| is_shader_source_path(path));
        let had_entries = !entries.is_empty();
        self.update_db(resources, |db| {
            for (path, asset) in entries {
                db.remove_path(&path);
                if let Some(asset) = asset {
                    db.insert(asset);
                }
            }
        });
        if prefabs {
            self.loader.invalidate(None);
            crate::imported_prefabs::forget_preprocessed_prefab(None);
        }
        if shaders_changed {
            self.invalidate_shaders();
        }
        if had_entries {
            self.scene_prefetch.lock_or_recover().clear(0);
            *self.atlas_index.write_or_recover() = None;
            self.loaded_atlas_blobs.write_or_recover().clear();
        }
        found
    }

    /// One path of [`Self::import_paths`]: the asset it is now (with the GUID it had and the
    /// asset that holds it when that GUID was another's), None when nothing is there.
    #[allow(clippy::type_complexity)]
    fn import_path(
        &self,
        request: &ImportPath,
        db: &AssetDb,
        taken: &HashMap<Guid, String>,
    ) -> Result<
        Option<(
            unbound_project::assetdb::Asset,
            Option<(Guid, String)>,
            bool,
            bool,
        )>,
    > {
        let file = self
            .file_of(&request.path)
            .with_context(|| format!("{} is no asset of the project", request.path))?;
        let mut segments = request.path.split('/').skip(1).peekable();
        while let Some(segment) = segments.next() {
            anyhow::ensure!(
                !unbound_project::assetdb::is_hidden(segment),
                "{}: a hidden name is no asset",
                request.path
            );
            anyhow::ensure!(
                segments.peek().is_none()
                    || !unbound_assets::new_meta::is_folder_plugin(Path::new(segment)),
                "{}: what is inside a folder plug-in is no asset of its own",
                request.path
            );
        }
        if !file.exists() {
            return Ok(None);
        }
        let meta = unbound_assets::new_meta::meta_path(&file);
        // A new .meta naming a project's ScriptedImporter, whose fields the managed side writes.
        let mut own_section = false;
        let new_meta = !meta.exists();
        if new_meta {
            anyhow::ensure!(
                self.editable_roots
                    .iter()
                    .any(|root| file.starts_with(root)),
                "{} is in a read-only package: the Editor imports nothing there",
                request.path
            );
            anyhow::ensure!(
                self.new_meta_measured,
                "Unbound has not measured the .meta files this release's Editor writes: {} is left without one",
                request.path
            );
            let importer = match request.main {
                Some(main) => unbound_assets::new_meta::NewImporter::NativeFormat { main },
                None => {
                    let rejected_uitk = !file.is_dir() && is_rejected_uitk(self, &file);
                    let special_default = !file.is_dir()
                        && unbound_project::assetdb::is_special_default_imported_folder(
                            &request.path,
                        );
                    if special_default {
                        Some(unbound_assets::new_meta::NewImporter::Default)
                    } else if rejected_uitk {
                        None
                    } else {
                        unbound_assets::new_meta::importer_for(&file, file.is_dir()).or_else(|| {
                            (!file.is_dir())
                                .then(|| project_new_importer(&file))
                                .flatten()
                        })
                    }
                    .with_context(|| {
                        format!(
                            "Unbound does not know the .meta file the Editor writes for {} yet",
                            request.path
                        )
                    })?
                }
            };
            own_section = matches!(
                importer,
                unbound_assets::new_meta::NewImporter::ProjectScripted { .. }
            );
            if request.baked
                && self.new_meta.mode_2d
                && importer == unbound_assets::new_meta::NewImporter::Texture
            {
                tracing::warn!(
                    "{}: in a 2D project the Editor imports a new texture as sprites; what it writes for a bake's image is not measured, so Unbound gives it a Default texture's .meta",
                    request.path
                );
            }
            let guid = unbound_assets::new_meta::new_guid();
            // A new texture ImportAsset or a Refresh imports gets the sprites of the 2D mode as at
            // the project's import (matches the Unity 6000.0.71f1 Editor, tests/projects/spritemeta
            // session.*); a bake's image a Default texture's section (unmeasured in the 2D mode).
            let context = if request.baked {
                self.new_meta.in_3d()
            } else {
                self.new_meta.clone()
            };
            std::fs::write(
                &meta,
                unbound_assets::new_meta::text(importer, guid, &file, &context),
            )?;
        }
        let unbound_project::assetdb::MetaHeader {
            guid,
            labels,
            importer,
            bundle,
            execution_order,
            info,
        } = unbound_project::assetdb::read_meta_header(&meta);
        let mut guid = guid.with_context(|| format!("{}.meta has no guid", request.path))?;
        let path = request.path.to_ascii_lowercase();
        let owner = db
            .by_guid(guid)
            .filter(|other| other.path.to_ascii_lowercase() != path && other.file.exists())
            .map(|other| other.path.clone())
            .or_else(|| taken.get(&guid).filter(|other| **other != path).cloned());
        let mut conflict = None;
        if let Some(owner) = owner {
            anyhow::ensure!(
                !self.read_only,
                "cannot rewrite duplicate GUID {} for {} (already owned by {}) in read-only project",
                guid,
                request.path,
                owner
            );
            let fresh = unbound_assets::new_meta::new_guid();
            // Written again with LF, as the Editor writes a .meta (tests/projects/projectwrites 06.crlf).
            let text = std::fs::read_to_string(&meta)?.replace("\r\n", "\n");
            let (line, rest) = text
                .match_indices("guid: ")
                .map(|(at, _)| at)
                .find(|&at| at == 0 || text.as_bytes()[at - 1] == b'\n')
                .map(|at| text.split_at(at))
                .context("no guid line")?;
            let after = rest.find(['\r', '\n']).unwrap_or(rest.len());
            std::fs::write(&meta, format!("{line}guid: {fresh}{}", &rest[after..]))?;
            conflict = Some((guid, owner));
            guid = fresh;
        }
        Ok(Some((
            unbound_project::assetdb::Asset {
                guid,
                path: request.path.clone(),
                is_folder: file.is_dir(),
                file,
                labels,
                importer,
                bundle,
                execution_order,
                info,
            },
            conflict,
            own_section,
            new_meta,
        )))
    }

    /// Writes the `.meta` of every file and folder of the project's own assets that has none, as
    /// the Editor imports them (the project's ScriptedImporters taking the extensions they
    /// declare, once known: [`project_new_importer`]), the files left without one warned when
    /// `warn`. Returns the files given one, and those whose `.meta` names a project's
    /// ScriptedImporter (its fields for the managed side to write).
    fn write_new_metas(&self, warn: bool) -> (Vec<PathBuf>, std::collections::HashSet<PathBuf>) {
        let own_sections = std::cell::RefCell::new(std::collections::HashSet::new());
        if !self.new_meta_measured || self.read_only {
            return (Vec::new(), Default::default());
        }
        let project = |file: &Path| {
            let importer = project_new_importer(file);
            if matches!(
                importer,
                Some(unbound_assets::new_meta::NewImporter::ProjectScripted { .. })
            ) {
                own_sections.borrow_mut().insert(file.to_path_buf());
            }
            importer
        };
        let skip_builtin = |file: &Path| is_rejected_uitk(self, file);
        let written = if warn {
            unbound_assets::new_meta::import_roots_with(
                &self.editable_roots,
                &self.new_meta,
                unbound_project::assetdb::is_hidden,
                &project,
                &skip_builtin,
            )
            .written
        } else {
            self.editable_roots
                .iter()
                .filter(|root| root.is_dir())
                .flat_map(|root| {
                    unbound_assets::new_meta::import_new_with(
                        root,
                        &self.new_meta,
                        unbound_project::assetdb::is_hidden,
                        &project,
                        &skip_builtin,
                    )
                    .written
                })
                .collect()
        };
        let files = written.iter().map(|meta| meta.with_extension("")).collect();
        (files, own_sections.into_inner())
    }

    /// `result` of importing `path` marked when the path's new `.meta` names a project's
    /// ScriptedImporter (`own_sections`: [`Self::write_new_metas`]).
    fn mark_own_section(
        &self,
        path: &str,
        result: &mut serde_json::Value,
        own_sections: &std::collections::HashSet<PathBuf>,
    ) {
        if result.get("error").is_none()
            && self
                .file_of(path)
                .is_some_and(|file| own_sections.contains(&file))
        {
            result["ownSection"] = json!(true);
        }
    }

    /// The files left without a `.meta` as the project opened whose importer the project's
    /// ScriptedImporters decide, now that they are known: given their `.meta` and listed (the
    /// other assets are not read again). Each result names its path.
    fn import_found(&self) -> Vec<serde_json::Value> {
        // What still gets none was warned of as the project opened.
        let (files, own_sections) = self.write_new_metas(false);
        let new_files: std::collections::HashSet<PathBuf> = files.iter().cloned().collect();
        let requests: Vec<ImportPath> = files
            .iter()
            .filter_map(|file| {
                self.asset_roots.iter().find_map(|(dir, root)| {
                    let rest = file.strip_prefix(dir).ok()?;
                    Some(format!(
                        "{root}/{}",
                        rest.to_string_lossy().replace('\\', "/")
                    ))
                })
            })
            .map(|path| ImportPath {
                path,
                main: None,
                baked: false,
            })
            .collect();
        let results = self.import_paths(&requests);
        requests
            .iter()
            .zip(results)
            .map(|(request, mut result)| {
                result["path"] = json!(request.path);
                self.mark_own_section(&request.path, &mut result, &own_sections);
                if result.get("error").is_none()
                    && self
                        .file_of(&request.path)
                        .is_some_and(|file| new_files.contains(&file))
                {
                    result["newMeta"] = json!(true);
                }
                result
            })
            .collect()
    }

    /// AssetDatabase.Refresh as the Editor refreshes: every new file and folder of the project's
    /// own assets imported (a `.meta` written), and what changed on disk without the
    /// AssetDatabase imported again (assets deleted, copied with their `.meta`, `.meta` files
    /// edited: tests/projects/projectwrites 07.outside), a copy whose `.meta` repeats another
    /// asset's GUID getting a new one. Read-only packages do not change in a session and are not
    /// looked at. Returns each path that changed: what it is now, or for a gone asset its former
    /// GUID as `removed` (none when the GUID is listed again elsewhere: the asset moved).
    fn refresh_assets(&self) -> Vec<serde_json::Value> {
        let (new_files_vec, own_sections) = self.write_new_metas(true);
        let new_files: std::collections::HashSet<PathBuf> = new_files_vec.into_iter().collect();
        let roots: Vec<_> = self
            .asset_roots
            .iter()
            .filter(|(dir, _)| self.scan_roots.contains(dir))
            .map(|(dir, path)| unbound_project::assetdb::Root {
                dir,
                virtual_path: path.clone(),
            })
            .collect();
        let (changed, gone) = unbound_project::assetdb::changes(
            &self.db(),
            &roots,
            unbound_assets::new_meta::is_folder_plugin,
        );
        let requests: Vec<ImportPath> = changed
            .into_iter()
            .chain(gone.iter().map(|asset| asset.path.clone()))
            .map(|path| ImportPath {
                path,
                main: None,
                baked: false,
            })
            .collect();
        let results = self.import_paths(&requests);
        let shaders_invalidated = requests
            .iter()
            .zip(&results)
            .any(|(req, res)| res.get("error").is_none() && is_shader_source_path(&req.path));
        self.sync_shader_sources_after_refresh(shaders_invalidated);
        let gone: HashMap<&str, Guid> = gone
            .iter()
            .map(|asset| (asset.path.as_str(), asset.guid))
            .collect();
        let listed: std::collections::HashSet<String> = results
            .iter()
            .filter_map(|r| {
                r["guid"]
                    .as_str()
                    .filter(|g| !g.is_empty())
                    .map(str::to_string)
            })
            .collect();
        requests
            .iter()
            .zip(results)
            .map(|(request, mut result)| {
                result["path"] = json!(request.path);
                self.mark_own_section(&request.path, &mut result, &own_sections);
                if result.get("error").is_none()
                    && self
                        .file_of(&request.path)
                        .is_some_and(|file| new_files.contains(&file))
                {
                    result["newMeta"] = json!(true);
                }
                if let Some(guid) = gone
                    .get(request.path.as_str())
                    .filter(|_| result.get("error").is_none())
                {
                    let guid = guid.to_string();
                    if !listed.contains(&guid) {
                        result["removed"] = json!(guid);
                    }
                }
                result
            })
            .collect()
    }
}

#[derive(Deserialize)]
struct ImportPath {
    path: String,
    #[serde(default)]
    main: Option<i64>,
    /// A bake's image (a lightmap's, a reflection's), whose importer the bake sets next.
    #[serde(default)]
    baked: bool,
}

pub fn set_texture_mip_bias(handle: u64, bias: f32) {
    state()
        .texture_mip_biases
        .write_or_recover()
        .insert(handle, bias);
    backend().texture_mip_bias(handle, bias);
}

pub fn release_texture_sampler(handle: u64) {
    state()
        .texture_mip_biases
        .write_or_recover()
        .remove(&handle);
}

/// Returns the active [`AssetDb`] if runtime state has been initialized.
pub fn current_db() -> Option<Arc<AssetDb>> {
    STATE.get().map(RuntimeState::db)
}

/// Sets up the state for a project; once per process.
pub fn initialize(project: &Project) -> Result<&'static RuntimeState> {
    initialize_with_db(project, project.asset_db())
}

/// Sets up the state for a project using an already-scanned [`AssetDb`]; once per process.
pub fn initialize_with_db(project: &Project, db: AssetDb) -> Result<&'static RuntimeState> {
    let db = Arc::new(db);
    let locator: Locator = Box::new(move |guid| state().db().by_guid(guid).map(|a| a.file.clone()));
    let resources = resources_of(&db);
    let play_mode_atlases = project.settings.play_mode_atlases(
        db.iter()
            .filter(|asset| !asset.is_folder)
            .map(|asset| asset.path.as_str()),
    );
    // The textures SpeedTree 9 trees use import with the settings the trees give them.
    let tree_textures =
        std::sync::Arc::new(unbound_assets::speedtree9_textures::TreeTextures::read(
            db.iter()
                .filter(|asset| !asset.is_folder)
                .map(|asset| (asset.path.as_str(), asset.file.as_path())),
        ));
    let audio = crate::audio::Engine::new_with_output_rules(
        crate::audio::ProjectAudioSettings::read(&project.root),
        true,
        unbound_compat::AudioOutputRules::for_version(project.version),
    );
    let asset_roots: Vec<(PathBuf, String)> = project
        .asset_root_dirs()
        .into_iter()
        .map(|(dir, path)| (dir.to_path_buf(), path))
        .collect();
    let startup_new_metas: Vec<String> = std::mem::take(&mut *STARTUP_NEW_METAS.lock_or_recover())
        .into_iter()
        .filter_map(|file| {
            asset_roots.iter().find_map(|(dir, root)| {
                let rest = file.strip_prefix(dir).ok()?;
                Some(format!(
                    "{root}/{}",
                    rest.to_string_lossy().replace('\\', "/")
                ))
            })
        })
        .collect();
    let state = RuntimeState {
        project_root: project.root.clone(),
        unity_data: project.install.data.clone(),
        asset_roots,
        scan_roots: project
            .project_roots()
            .into_iter()
            .map(Path::to_path_buf)
            .collect(),
        editable_roots: project
            .editable_roots()
            .into_iter()
            .map(Path::to_path_buf)
            .collect(),
        read_only: project.open_options.read_only,
        new_meta_measured: unbound_compat::MeasuredFamily::of(project.version).is_some(),
        guid_only_cubes: Default::default(),
        scripted_extensions: RwLock::new(None),
        release: project.version.to_string(),
        startup_new_metas: std::sync::Mutex::new(startup_new_metas),
        font_colr_native_hinting: project.version.measured_family()
            == Some(unbound_compat::MeasuredFamily::Unity6000_0),
        new_meta: unbound_assets::new_meta::MetaContext::for_install(
            &unbound_project::install::playback_engines(&project.install.data),
        )
        .with_mode_2d(project.settings.tier_defaults.mode_2d),
        db: RwLock::new(db),
        db_fingerprint: RwLock::new(None),
        session_nonce: next_session_nonce(),
        session_yaml_epoch: AtomicU64::new(0),
        loader: DocumentLoader::new(locator)
            .with_synthesizer(Box::new(|guid, file| {
                let is_model = file.extension().and_then(|e| e.to_str()).is_some_and(|e| {
                    unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
                });
                if is_model {
                    return Some(model_documents(guid));
                }
                // Binary assets with type trees (NavMeshData the Editor bakes) read by their trees.
                let is_asset = file
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("asset"));
                if !is_asset {
                    // A ScriptedImporter's prefab (a SpeedTree 9 tree) or a SpeedTree 7/8 tree:
                    // the managed engine runs the importer and writes the documents of its
                    // hierarchy.
                    let is_speedtree = file.extension().is_some_and(|e| {
                        e.eq_ignore_ascii_case("st") || e.eq_ignore_ascii_case("spm")
                    });
                    if is_speedtree {
                        return Some(crate::imported_prefabs::documents(guid));
                    }
                    let asset_path = state().db().by_guid(guid).map(|a| a.path.clone());
                    if effective_scripted_importer(state(), asset_path.as_deref(), file).is_some() {
                        return Some(crate::imported_prefabs::documents(guid));
                    }
                    // A model format Unbound does not import (and no ScriptedImporter takes)
                    // fails as such: it is no text asset.
                    return unbound_assets::model::unsupported_format(file)
                        .map(|reason| Err(anyhow::anyhow!("{reason}")));
                }
                let data = std::fs::read(file).ok()?;
                unbound_assets::serialized::is_binary(&data)
                    .then(|| unbound_assets::serialized::documents(&data))
            }))
            .with_postprocessor(Box::new(crate::imported_prefabs::postprocess)),
        resources: RwLock::new(resources),
        texture_mip_biases: Default::default(),
        backend: RwLock::new(Arc::new(NullBackend)),
        imports: AssetCache::for_project(&project.root),
        texture_importer: RwLock::new(TextureImporter {
            gamma: project_in_gamma_space(project),
            project: unbound_assets::texture::ProjectCompression::read(&project.root),
            tree_textures,
            oldest_settings_measured: unbound_compat::MeasuredFamily::of(project.version).is_some(),
            ..TextureImporter::default()
        }),
        model_importer: unbound_assets::ModelImporter::for_release(&project.version)
            .with_installation(&project.install.data),
        textures: RwLock::new(HashMap::new()),
        texture_sources: RwLock::new(HashMap::new()),
        texture_source_by_guid: RwLock::new(HashMap::new()),
        texture_importer_rev: AtomicU64::new(0),
        meta_summaries: RwLock::new(HashMap::new()),
        yaml_main_ids: RwLock::new(HashMap::new()),
        prefab_main_infos: RwLock::new(HashMap::new()),
        generated: RwLock::new(HashMap::new()),
        shaders: RwLock::new(None),
        startup_time: std::time::SystemTime::now(),
        shader_sources_fingerprint: RwLock::new(None),
        builtin_shader_roots: builtin_shader_roots(
            project.builtin_shaders().map(|b| b.shader_roots()),
            || {
                unbound_assets::builtin_shaders::write_generated(
                    &project.install.data,
                    &unbound_project::cache_root(),
                    &project.version.to_string(),
                )
            },
        ),
        builtin_shaders: RwLock::new(None),
        audio_importer: RwLock::new(AudioImporter {
            guid_only_section: unbound_compat::MeasuredFamily::of(project.version).is_some(),
            output_sample_rate: audio.configuration().sample_rate,
            ..AudioImporter::default()
        }),
        audio_meta: Mutex::new(AudioMetaCache::load(
            &unbound_project::unbound_dir(&project.root).join("Imports"),
        )),
        loaded_audio_guids: Mutex::new(HashSet::new()),
        scene_prefetch: Mutex::new(crate::scene_prefetch::ScenePrefetchCache::default()),
        yaml_guid_cache: crate::scene_prefetch::YamlGuidCache::default(),
        loaded_atlas_blobs: RwLock::new(HashSet::new()),
        models: Mutex::new(ModelCache::new(MODEL_CACHE_MAX_BYTES)),
        models_non_empty: AtomicBool::new(false),
        audio,
        play_mode_atlases,
        atlas_index: RwLock::new(None),
        atlas_pack_lock: Mutex::new(()),
        atlases: RwLock::new(None),
        traced_texels: std::sync::Mutex::new(None),
        shader_declarations: RwLock::new(None),
        render_pipeline: RwLock::new(String::new()),
    };
    if STATE.set(state).is_err() {
        bail!("the runtime state is already initialized");
    }
    Ok(self::state())
}

/// The folders of the release's built-in shader sources (including generated UI Toolkit shaders),
/// none when they are not available: that is reported once, with its cause (an `UNBOUND_OFFLINE`
/// cache miss names how to provide them), since built-in shaders found by name then keep default
/// properties.
fn builtin_shader_roots(
    found: Result<Vec<PathBuf>>,
    generated: impl FnOnce() -> Result<PathBuf>,
) -> Vec<PathBuf> {
    match found {
        Ok(mut roots) => {
            match generated() {
                Ok(dir) => roots.push(dir),
                Err(e) => tracing::warn!("UI Toolkit's built-in shaders are not available: {e:#}"),
            }
            roots
        }
        Err(e) => {
            tracing::warn!("{}", builtin_shaders_unavailable(&e));
            Vec::new()
        }
    }
}

fn builtin_shaders_unavailable(e: &anyhow::Error) -> String {
    format!(
        "Unity's built-in shader sources are not available, so built-in shaders found by name \
         keep default properties: {e:#}"
    )
}

/// `Assets/A/Resources/B/c.png` → `b/c`; every `Resources` folder on the path gives a key.
fn resources_keys(path: &str) -> Vec<String> {
    let mut keys = Vec::new();
    let parts: Vec<&str> = path.split('/').collect();
    for (i, part) in parts.iter().enumerate() {
        if *part == "Resources" && i + 1 < parts.len() {
            let rest = parts[i + 1..].join("/");
            let without_extension = match rest.rfind('.') {
                Some(dot) if !rest[dot..].contains('/') => rest[..dot].to_string(),
                _ => rest,
            };
            keys.push(without_extension.to_lowercase());
        }
    }
    keys
}

/// What the managed side asks about an asset: how it loads.
pub(crate) fn asset_kind(path: &str) -> &'static str {
    if unbound_project::assetdb::is_special_default_imported_folder(path) {
        return "unknown";
    }
    match default_importer(path) {
        "PluginImporter" => return "plugin",
        "NativeFormatImporter" => return "yaml",
        _ => {}
    }
    match path_extension(path).as_str() {
        "prefab" => "prefab",
        "unity" => "scene",
        // A V2 atlas's SpriteAtlasAsset document loads like a native-format file.
        "spriteatlasv2" => "yaml",
        "png" | "jpg" | "jpeg" | "tga" | "psd" | "bmp" | "gif" | "tif" | "tiff" | "exr" | "hdr"
        | "iff" | "pict" | "dds" | "ktx" | "astc" => "texture",
        "wav" | "mp3" | "ogg" | "aif" | "aiff" | "flac" | "mod" | "it" | "s3m" | "xm" => "audio",
        model if unbound_assets::model::is_model_format(model) => "model",
        "txt" | "json" | "bytes" | "xml" | "csv" | "html" | "htm" | "yaml" | "md" | "fnt" => "text",
        "ttf" | "otf" | "ttc" | "dfont" => "font",
        "cs" => "script",
        "shader" | "cginc" | "hlsl" | "shadergraph" => "shader",
        "compute" => "compute",
        "vfx" | "vfxoperator" | "vfxblock" => "vfx",
        "raytrace" => "raytrace",
        // A SpeedTree 7 or 8 tree, which the managed SpeedTreeImporter builds.
        "st" | "spm" => "speedtree",
        "uxml" => "uxml",
        "uss" => "uss",
        "tss" => "tss",
        "mp4" | "webm" | "mov" | "m4v" => "video",
        _ => "unknown",
    }
}

/// The extension of the last name of an asset path, lowercase; empty for a name without one.
fn path_extension(path: &str) -> String {
    let name = path.rsplit('/').next().unwrap_or(path);
    name.rsplit_once('.')
        .map(|(_, e)| e.to_ascii_lowercase())
        .unwrap_or_default()
}

/// The file id of an asset file's first object: its main object.
fn first_file_id_in(text: &str) -> Option<i64> {
    let header = text.lines().find(|l| l.starts_with("--- "))?;
    header
        .split_whitespace()
        .find_map(|p| p.strip_prefix('&'))
        .and_then(|id| id.parse().ok())
}

#[derive(Clone, Copy)]
struct TextureSourceStampEntry {
    file_stamp: (u128, u64, u64),
    meta_stamp: (u128, u64, u64),
    importer_rev: u64,
    compress: bool,
    header: unbound_assets::texture::TextureSourceHeader,
}

#[derive(Deserialize)]
struct AssetInfoRequest<'a> {
    #[serde(borrow)]
    guid: Option<std::borrow::Cow<'a, str>>,
    #[serde(borrow)]
    path: Option<std::borrow::Cow<'a, str>>,
}

fn asset_info_json(s: &RuntimeState, request: &str) -> Result<String> {
    #[derive(serde::Serialize)]
    #[serde(rename_all = "camelCase")]
    struct AssetInfoResponse<'a> {
        guid: String,
        path: &'a str,
        file: &'a Path,
        kind: &'static str,
        main_file_id: i64,
        #[serde(skip_serializing_if = "Option::is_none")]
        main_name: Option<String>,
        importer: Option<&'a str>,
        importer_file_id: i64,
        listed_kind: &'static str,
        importer_override: bool,
        managed: bool,
    }
    let r: AssetInfoRequest<'_> = serde_json::from_str(request)?;
    let db = s.db();
    let asset = match (r.guid.as_deref(), r.path.as_deref()) {
        (Some(guid), _) => db.by_guid(Guid::parse(guid).context("bad guid")?),
        (None, Some(path)) => db.by_path(path),
        _ => None,
    }
    .with_context(|| {
        format!(
            "no asset {}",
            r.guid.as_deref().or(r.path.as_deref()).unwrap_or("")
        )
    })?;
    let summary = (!asset.is_folder).then(|| meta_summary(s, &asset.file));
    let (kind, importer) = effective_kind_with_summary(s, asset, summary.as_ref());
    let (main, main_name) = if kind == "yaml" {
        let id = summary
            .as_ref()
            .and_then(|m| m.main_object_file_id)
            .unwrap_or_else(|| yaml_fallback_main_file_id(s, &asset.file));
        (id, None)
    } else if kind == "prefab" {
        prefab_main_info(s, &asset.file, &asset.path).unwrap_or((0, None))
    } else {
        (0, None)
    };
    let importer_override = summary.as_ref().is_some_and(|m| m.has_importer_override);
    let resp = AssetInfoResponse {
        guid: asset.guid.to_string(),
        path: &asset.path,
        file: &asset.file,
        kind,
        main_file_id: main,
        main_name,
        importer: importer.as_ref().map(|(guid, _)| guid.as_str()),
        importer_file_id: importer.as_ref().map_or(0, |(_, id)| *id),
        // What the asset is without its ScriptedImporter, and whether its .meta sets an
        // importer override (the managed side decides whether that importer imports it).
        listed_kind: listed_kind(asset),
        importer_override,
        managed: kind == "plugin" && unbound_project::plugins::is_managed_assembly(&asset.file),
    };
    Ok(serde_json::to_string(&resp)?)
}

fn meta_summary_from_asset(
    asset: &unbound_project::assetdb::Asset,
) -> unbound_assets::meta::MetaSummary {
    let scripted_importer = asset
        .info
        .scripted_importer
        .as_ref()
        .filter(|(guid, file_id)| unbound_assets::meta::runs_as_scripted_importer(guid, *file_id))
        .cloned();
    unbound_assets::meta::MetaSummary {
        scripted_importer,
        has_importer_override: asset.info.has_importer_override,
        importer_override_hash: asset.info.importer_override_hash.clone(),
        main_object_file_id: asset.info.main_object_file_id,
    }
}

fn asset_list_json(s: &RuntimeState) -> Result<String> {
    #[derive(serde::Serialize)]
    #[serde(rename_all = "camelCase")]
    struct AssetListEntry<'a> {
        guid: String,
        path: &'a str,
        file: &'a Path,
        kind: &'static str,
        importer: &'a str,
        labels: &'a [String],
        bundle: &'a str,
        variant: &'a str,
        effective_kind: &'static str,
        main_file_id: i64,
        #[serde(skip_serializing_if = "Option::is_none")]
        importer_guid: Option<String>,
        importer_file_id: i64,
        importer_override: bool,
        info_complete: bool,
    }
    let db = s.db();
    let list: Vec<AssetListEntry<'_>> = db
        .iter()
        .map(|a| {
            let summary = (!a.is_folder).then(|| meta_summary_from_asset(a));
            let (effective_kind, importer_script) =
                effective_kind_with_summary(s, a, summary.as_ref());
            let main_file_id = if effective_kind == "yaml" {
                summary
                    .as_ref()
                    .and_then(|m| m.main_object_file_id)
                    .unwrap_or(0)
            } else {
                0
            };
            let info_complete = effective_kind != "plugin"
                && effective_kind != "prefab"
                && (effective_kind != "yaml" || main_file_id != 0);
            AssetListEntry {
                guid: a.guid.to_string(),
                path: &a.path,
                file: &a.file,
                kind: listed_kind(a),
                importer: asset_importer(a),
                labels: &a.labels,
                bundle: &a.bundle.name,
                variant: &a.bundle.variant,
                effective_kind,
                main_file_id,
                importer_guid: importer_script.as_ref().map(|(g, _)| g.clone()),
                importer_file_id: importer_script.as_ref().map_or(0, |(_, id)| *id),
                importer_override: summary.as_ref().is_some_and(|m| m.has_importer_override),
                info_complete,
            }
        })
        .collect();
    Ok(serde_json::to_string(&list)?)
}

fn texture_source_json(s: &RuntimeState, request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Request<'a> {
        #[serde(borrow)]
        guid: std::borrow::Cow<'a, str>,
    }
    #[derive(serde::Serialize)]
    #[serde(rename_all = "camelCase")]
    struct TextureSourceResponse {
        width: u32,
        height: u32,
        alpha: bool,
        imported_width: u32,
        imported_height: u32,
        compressed_format: Option<i32>,
    }
    let r: Request<'_> = serde_json::from_str(request)?;
    let header = texture_source_header(s, &r.guid)?;
    Ok(serde_json::to_string(&TextureSourceResponse {
        width: header.original_width,
        height: header.original_height,
        alpha: header.has_alpha,
        imported_width: header.width,
        imported_height: header.height,
        compressed_format: header.compressed_format,
    })?)
}

fn set_import_settings(s: &RuntimeState, request: &str) -> Result<String> {
    // An AssetPostprocessor's preprocessor changed an asset's import settings: the asset
    // imports with them for the rest of the session (the .meta is not written).
    #[derive(Deserialize)]
    struct Request {
        guid: String,
        importer: String,
        settings: serde_json::Value,
    }
    let r: Request = serde_json::from_str(request)?;
    let guid = Guid::parse(&r.guid).context("bad guid")?;
    let db = s.db();
    let asset = db.by_guid(guid).context("no such asset")?;
    let meta_path = PathBuf::from(format!("{}.meta", asset.file.display()));
    let mut meta = match std::fs::read_to_string(&meta_path) {
        Ok(text) => unbound_yaml::parse_meta_value(&text)?,
        Err(_) => unbound_yaml::Value::Map(Default::default()),
    };
    if let unbound_yaml::Value::Map(map) = &mut meta {
        map.insert(&r.importer, json_to_yaml(&r.settings));
    }
    s.imports.set_settings(&meta_path, meta)?;
    s.texture_source_by_guid.write_or_recover().remove(&guid);
    // A model imported or expanded before keeps no stale import.
    {
        let mut cache = s.models.lock_or_recover();
        cache.invalidate(guid);
        if cache.is_empty() {
            s.models_non_empty.store(false, Ordering::Release);
        }
    }
    s.loader.invalidate(Some(guid));
    crate::imported_prefabs::forget_preprocessed_prefab(Some(guid));
    s.scene_prefetch.lock_or_recover().clear(0);
    s.session_yaml_epoch.fetch_add(1, Ordering::AcqRel);
    Ok("{}".to_string())
}

fn clear_import_settings(s: &RuntimeState, request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Request {
        guid: String,
    }
    let r: Request = serde_json::from_str(request)?;
    let guid = Guid::parse(&r.guid).context("bad guid")?;
    let db = s.db();
    if let Some(asset) = db.by_guid(guid) {
        let meta_path = PathBuf::from(format!("{}.meta", asset.file.display()));
        s.imports.clear_settings(&meta_path);
    }
    s.texture_source_by_guid.write_or_recover().remove(&guid);
    {
        let mut cache = s.models.lock_or_recover();
        cache.invalidate(guid);
        if cache.is_empty() {
            s.models_non_empty.store(false, Ordering::Release);
        }
    }
    s.loader.invalidate(Some(guid));
    crate::imported_prefabs::forget_preprocessed_prefab(Some(guid));
    s.scene_prefetch.lock_or_recover().clear(0);
    s.session_yaml_epoch.fetch_add(1, Ordering::AcqRel);
    Ok("{}".to_string())
}

#[derive(Deserialize)]
struct ResourcesRequest {
    path: String,
    folder: bool,
}

pub(crate) fn decode_texture_blocks(
    format: i32,
    width: u32,
    height: u32,
    floats: bool,
    eac16: bool,
    blocks: &[u8],
) -> Result<Vec<u8>> {
    // Signed EAC and PVRTC, which only layered textures keep as blocks: RGBA8, or signed
    // EAC's snorm channels (with `eac16`) for the renderer.
    if unbound_assets::texture::layered::is_layered_block_format(format) {
        use unbound_assets::texture::layered;
        return if eac16 {
            layered::decode_signed_eac_gpu(format, blocks, width, height)
        } else {
            layered::decode_rgba(format, blocks, width, height)
        };
    }
    let block_format = unbound_assets::texture::BlockFormat::from_unity_format(format)
        .with_context(|| format!("texture format {format} is not a block format"))?;
    let rgba = if eac16 {
        anyhow::ensure!(
            block_format.is_eac(),
            "normalized channel decoding requires unsigned EAC blocks"
        );
        let measured = STATE.get().is_some_and(|s| {
            s.texture_importer
                .read_or_recover()
                .project
                .encoders
                .measured_runtime_encoder
        });
        decode_eac_norm_rgba_f32(block_format, blocks, width, height, measured)
    } else if floats {
        let floats = if block_format == unbound_assets::texture::BlockFormat::Bc6h {
            unbound_assets::texture::decode_bc6h_f32(blocks, width, height)
        } else {
            anyhow::ensure!(
                block_format.is_astc_hdr(),
                "float decoding requires BC6H or ASTC HDR blocks"
            );
            unbound_assets::texture::decode_blocks_f32(blocks, width, height, block_format)
        };
        floats.into_iter().flat_map(f32::to_le_bytes).collect()
    } else {
        unbound_assets::texture::decode_blocks(block_format, blocks, width, height)
    };
    Ok(rgba)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn compress_texture_blocks(
    format: i32,
    width: u32,
    height: u32,
    high_quality: bool,
    import: bool,
    quality: Option<i32>,
    srgb: bool,
    rgba: &[u8],
) -> Result<Vec<u8>> {
    let block_format = unbound_assets::texture::BlockFormat::from_unity_format(format)
        .filter(|f| *f != unbound_assets::texture::BlockFormat::Bc6h && !f.is_astc_hdr())
        .with_context(|| format!("texture format {format} is not an 8-bit block format"))?;
    let needed = (width as usize)
        .checked_mul(height as usize)
        .and_then(|px| px.checked_mul(4))
        .context("texture-compress-blocks: image dimensions overflow")?;
    anyhow::ensure!(
        rgba.len() >= needed,
        "texture-compress-blocks: {} bytes for a {}x{} level",
        rgba.len(),
        width,
        height
    );
    let (measured, bc7_compressor) = STATE.get().map_or((false, 0), |s| {
        let imp = s.texture_importer.read_or_recover();
        (
            imp.project.encoders.measured_runtime_encoder,
            imp.project.bc7_compressor,
        )
    });
    let blocks = if let Some(quality) = quality {
        unbound_assets::texture::compress_editor_level(
            block_format,
            rgba,
            width,
            height,
            quality,
            srgb,
            bc7_compressor,
            measured,
        )
    } else if measured && !import {
        unbound_assets::texture::compress_runtime_level(
            block_format,
            rgba,
            width,
            height,
            high_quality,
        )
    } else {
        unbound_assets::texture::compress_level(block_format, rgba, width, height)
    };
    Ok(blocks)
}

pub(crate) fn dispatch_binary(
    method: &str,
    request: &str,
    blob: &[u8],
) -> Result<(String, Vec<u8>)> {
    match method {
        "baked-gi-bake" => {
            let r: crate::baked_gi::BakeRequest = serde_json::from_str(request)?;
            let (json, out_blob) = crate::baked_gi::bake_request_binary(r, blob)?;
            Ok((json.to_string(), out_blob))
        }
        "baked-gi-reflection-image" => {
            let r: crate::baked_gi::DefaultReflectionRequest = serde_json::from_str(request)?;
            let (json, out_blob) = crate::baked_gi::reflection_image_binary(r, blob)?;
            Ok((json.to_string(), out_blob))
        }
        "baked-gi-default-reflection" => {
            let r: crate::baked_gi::DefaultReflectionRequest = serde_json::from_str(request)?;
            let (json, out_blob) = crate::baked_gi::default_reflection_binary(r, blob)?;
            Ok((json.to_string(), out_blob))
        }
        "baked-gi-lighting-data" => {
            let r: crate::baked_gi::LightingDataRequest = serde_json::from_str(request)?;
            let (json, out_blob) = crate::baked_gi::lighting_data_file_binary(r)?;
            Ok((json.to_string(), out_blob))
        }
        "light-transport-populate" => {
            let r: crate::light_transport::PopulateRequest = serde_json::from_str(request)?;
            let json = crate::light_transport::populate_binary(r, blob)?;
            Ok((json.to_string(), Vec::new()))
        }
        "model-clip-curves" => {
            #[derive(Deserialize)]
            struct Request {
                guid: String,
                index: usize,
            }
            let r: Request = serde_json::from_str(request)?;
            let guid = Guid::parse(&r.guid).context("bad guid")?;
            let model = imported_model(guid)?;
            let s = state();
            let db = s.db();
            let path = db.by_guid(guid).map_or("", |a| a.path.as_str());
            let curves = crate::models::model_clip_curves_binary(&model, r.index, path, &db)?;
            Ok(("{}".to_string(), curves))
        }
        "bundle-open" => open_bundle_binary(request, blob).map(|json| (json, Vec::new())),
        "project-imports-stat" => {
            let out = project_imports_stat_binary(blob)?;
            Ok(("{}".to_string(), out))
        }
        "asset-main-types-batch" => {
            let out = asset_main_types_batch_binary(request, blob)?;
            Ok(("{}".to_string(), out))
        }
        other => anyhow::bail!("unknown binary method `{other}`"),
    }
}

pub fn dispatch(method: &str, request: &str) -> Result<String> {
    let s = state();
    match method {
        "scene-prefetch" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                key: String,
                #[serde(default)]
                pack_atlases: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            let (generation, guids, warm_prefabs) =
                prefetch_scene_assets(s, &r.key, r.pack_atlases)?;
            Ok(json!({ "generation": generation, "guids": guids, "warmPrefabs": warm_prefabs })
                .to_string())
        }
        "assets-prefetch" => {
            #[derive(Deserialize)]
            struct Request {
                guids: Vec<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            let generation = prefetch_assets_by_guids_async(s, r.guids);
            Ok(json!({ "generation": generation }).to_string())
        }
        "warm-prefab" => {
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let warmed = if let Some(guid) = Guid::parse(&r.guid) {
                if s.loader.is_prefab_cached(guid) {
                    true
                } else {
                    use unbound_scene::PrefabSource;
                    s.loader.prefab(guid, &mut Vec::new()).is_ok()
                }
            } else {
                false
            };
            Ok(if warmed { "true" } else { "false" }.to_owned())
        }
        "scene-prefetch-clear" => {
            #[derive(Deserialize)]
            struct Request {
                #[serde(default)]
                generation: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            s.scene_prefetch.lock_or_recover().clear(r.generation);
            Ok("true".to_owned())
        }
        "texture-sampling-properties" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                handle: u64,
                filter_mode: i32,
                wrap_u: i32,
                wrap_v: i32,
                wrap_w: i32,
                aniso_level: i32,
            }
            let r: Request = serde_json::from_str(request)?;
            handle::plain(r.handle, method).map_err(anyhow::Error::msg)?;
            anyhow::ensure!(r.handle != 0, "sampler properties require a texture handle");
            backend().texture_sampler(
                r.handle,
                [r.filter_mode, r.wrap_u, r.wrap_v, r.wrap_w, r.aniso_level],
            );
            Ok("true".to_owned())
        }
        "texture-mipmap-limit" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                handle: u64,
                max_drop: u32,
                #[serde(default)]
                fixed: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            handle::plain(r.handle, method).map_err(anyhow::Error::msg)?;
            anyhow::ensure!(r.handle != 0, "a mipmap limit requires a texture handle");
            backend().texture_mip_limit(r.handle, r.max_drop, r.fixed);
            Ok("true".to_owned())
        }
        "texture-sampler-state" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                handle: u64,
                mip_bias: Option<f32>,
            }
            let r: Request = serde_json::from_str(request)?;
            handle::plain(r.handle, method).map_err(anyhow::Error::msg)?;
            if let Some(bias) = r.mip_bias {
                set_texture_mip_bias(r.handle, bias);
            }
            Ok(json!(
                s.texture_mip_biases
                    .read_or_recover()
                    .get(&r.handle)
                    .copied()
                    .unwrap_or(0.0)
            )
            .to_string())
        }
        "lighting-data" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                guid: String,
                file_id: i64,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(
                crate::lighting::lighting_data(&s.db(), &s.unity_data, &r.guid, r.file_id)?
                    .to_string(),
            )
        }
        "realtime-gi-load" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                guid: String,
                file_id: i64,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::realtime_gi::load(&s.db(), &s.unity_data, &r.guid, r.file_id)?.to_string())
        }
        "realtime-gi-bake" => {
            let r: crate::realtime_gi::BakeRequest = serde_json::from_str(request)?;
            Ok(crate::realtime_gi::bake_request(r)?.to_string())
        }
        "baked-gi-reflection-image" => {
            let r: crate::baked_gi::DefaultReflectionRequest = serde_json::from_str(request)?;
            Ok(crate::baked_gi::reflection_image(r)?.to_string())
        }
        "baked-gi-lighting-data" => {
            let r: crate::baked_gi::LightingDataRequest = serde_json::from_str(request)?;
            Ok(crate::baked_gi::lighting_data_file(r)?.to_string())
        }
        "baked-gi-default-reflection" => {
            let r: crate::baked_gi::DefaultReflectionRequest = serde_json::from_str(request)?;
            Ok(crate::baked_gi::default_reflection(r)?.to_string())
        }
        // Why the lightmapper's denoiser cannot be had (null: it can), resolved once per process.
        "baked-gi-denoiser" => Ok(serde_json::json!({
            "unavailable": unbound_project::denoiser::library().err().map(|e| format!("{e:#}")),
        })
        .to_string()),
        "baked-gi-bake" => {
            let r: crate::baked_gi::BakeRequest = serde_json::from_str(request)?;
            Ok(crate::baked_gi::bake_request(r)?.to_string())
        }
        "light-transport-populate" => {
            let r: crate::light_transport::PopulateRequest = serde_json::from_str(request)?;
            Ok(crate::light_transport::populate(r)?.to_string())
        }
        "light-transport-release" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                world_id: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::light_transport::release(r.world_id);
            Ok("null".into())
        }
        "light-transport-integrate" => {
            let r: crate::light_transport::IntegrateRequest = serde_json::from_str(request)?;
            Ok(crate::light_transport::integrate(r)?.to_string())
        }
        "light-transport-dering" => {
            let r: crate::light_transport::DeringRequest = serde_json::from_str(request)?;
            Ok(crate::light_transport::dering(r)?.to_string())
        }
        "light-transport-assign-channels" => {
            let r: crate::light_transport::AssignChannelsRequest = serde_json::from_str(request)?;
            Ok(crate::light_transport::assign_channels(r)?.to_string())
        }
        "realtime-gi-release" => {
            #[derive(serde::Deserialize)]
            struct Request {
                handle: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::realtime_gi::release(r.handle);
            Ok("null".into())
        }
        "mesh-object" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                guid: String,
                file_id: i64,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(
                crate::lighting::mesh_object(&s.db(), &s.unity_data, &r.guid, r.file_id)?
                    .to_string(),
            )
        }
        "load-texture-object" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                guid: String,
                file_id: i64,
                handle: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            let backend = s.backend.read_or_recover();
            Ok(crate::lighting::load_texture_object(
                &s.db(),
                &s.unity_data,
                &r.guid,
                r.file_id,
                r.handle,
                |handle, texture| backend.upload_texture(handle, texture),
            )?
            .to_string())
        }
        "video-probe" => {
            #[derive(serde::Deserialize)]
            struct Request {
                path: String,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::video::probe(&r.path)?.to_string())
        }
        "video-probe-start" => {
            #[derive(serde::Deserialize)]
            struct Request {
                path: String,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(json!({ "id": crate::video::probe_start(&r.path) }).to_string())
        }
        "video-probe-poll" => {
            #[derive(serde::Deserialize)]
            struct Request {
                id: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(match crate::video::probe_poll(r.id) {
                None => json!({ "done": false }),
                Some(Ok(result)) => json!({ "done": true, "result": result }),
                Some(Err(error)) => json!({ "done": true, "error": error }),
            }
            .to_string())
        }
        "video-probe-forget" => {
            #[derive(serde::Deserialize)]
            struct Request {
                id: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::video::probe_forget(r.id);
            Ok("{}".into())
        }
        "video-open" => {
            #[derive(serde::Deserialize)]
            struct Request {
                path: String,
                width: usize,
                height: usize,
                fps: f64,
                #[serde(default)]
                alpha: bool,
                #[serde(default)]
                codec: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let (id, alpha) = crate::video::open(&r.path, r.width, r.height, r.fps, r.alpha, &r.codec);
            Ok(json!({ "id": id, "alpha": alpha }).to_string())
        }
        "video-audio-open" => {
            // A video's audio track decoded by ffmpeg: when `clip != 0`, attached as the data of
            // streamed clip `clip` (AudioSource/Direct); when `clip == 0`, pulled directly by
            // `video_audio_pull` (APIOnly).
            #[derive(serde::Deserialize)]
            struct Request {
                clip: u64,
                path: String,
                track: usize,
                channels: usize,
                rate: u32,
            }
            let r: Request = serde_json::from_str(request)?;
            let (id, stream) = crate::video::audio_open(&r.path, r.track, r.channels, r.rate);
            if r.clip != 0 {
                let provider = crate::audio::StreamProvider(std::sync::Arc::new(move |out: &mut [f32]| stream.provide(out)));
                if !state().audio.set_clip_provider(r.clip, provider) {
                    crate::video::audio_close(id);
                    anyhow::bail!("no streamed clip {} for a video's audio", r.clip);
                }
            }
            Ok(json!({ "id": id }).to_string())
        }
        "video-audio-control" => {
            #[derive(serde::Deserialize)]
            struct Request {
                id: u64,
                playing: Option<bool>,
                speed: Option<f64>,
                restart: Option<f64>,
                sync: Option<f64>,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::video::audio_control(r.id, r.playing, r.speed, r.restart, r.sync)?;
            Ok("{}".into())
        }
        "video-audio-close" => {
            #[derive(serde::Deserialize)]
            struct Request {
                id: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::video::audio_close(r.id);
            Ok("{}".into())
        }
        "video-close" => {
            #[derive(serde::Deserialize)]
            struct Request {
                id: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::video::close(r.id);
            Ok("{}".into())
        }
        "cursor" => crate::cursor::set(request),
        "vsync" => crate::presentation::set(request),
        "screen-resolution" => crate::presentation::set_resolution(request),
        "display-info" => crate::display::query(request),
        "mac-system-info" => crate::mac_sysinfo::query_system_info(),
        "mac-battery" => crate::mac_sysinfo::query_battery(),
        "keyboard-configuration" => Ok(crate::keyboard_config::snapshot()),
        "gamepads-poll" => {
            #[derive(serde::Deserialize)]
            struct Request {
                family: String,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::gamepads::poll(&r.family).to_string())
        }
        "ime-state" => crate::ime::state(request),
        "ime-request" => crate::ime::request(request),
        "stage-profile-counters" => {
            if request == "sync" {
                crate::stage_profile::sync_burst_watermark();
            }
            Ok(crate::stage_profile::format_rpc_counters())
        }
        "bundle-open" => open_bundle(request),
        "bundle-cache-form" => bundle_cache_form(request),
        "bundle-close" => {
            #[derive(serde::Deserialize)]
            struct Request {
                id: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::bundles::close(r.id);
            Ok("{}".into())
        }
        "content-build-inspect-asset" => crate::content_build::inspect_asset(s, request),
        "content-build-write-serialized" => crate::content_build::write_serialized(s, request),
        "content-build-archive-bundle" => crate::content_build::archive_bundle(request),
        "build-player-compile-request" => build_player_compile_request(s, request),
        // What shaders declare, served directly by `RuntimeState` (with or without a renderer).
        "shader-declarations" => s.shader_declarations_req()?.shader_request(request),
        "compute-declarations" => s.shader_declarations_req()?.compute_request(request),
        "shader-list" => Ok(s.shader_declarations_req()?.all_shaders()),
        "shader-messages" => s.shader_declarations_req()?.shader_messages_request(request),
        "compute-messages" => s.shader_declarations_req()?.compute_messages_request(request),
        "graphics-fence" => backend()
            .graphics_fence(request == "insert")
            .map(|sequence| sequence.to_string())
            .map_err(|e| anyhow::anyhow!("{e}")),
        "shader-passes" => dispatch_shader_passes(s, backend().as_ref(), request),
        "shader-warmup" => backend()
            .shader_warmup(serde_json::from_str(request)?)
            .map_err(|e| anyhow::anyhow!("{e}")),
        "compute-kernel-threads" => {
            #[derive(serde::Deserialize)]
            struct Request {
                file: String,
                kernel: String,
                #[serde(default)]
                keywords: Vec<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            dispatch_compute_kernel_threads(s, backend().as_ref(), &r.file, &r.kernel, &r.keywords)
        }
        "asset-info" => asset_info_json(s, request),
        "resources-find" => {
            let r: ResourcesRequest = serde_json::from_str(request)?;
            let key = r.path.to_lowercase();
            let mut found = Vec::new();
            if r.folder {
                let prefix = if key.is_empty() {
                    String::new()
                } else {
                    format!("{key}/")
                };
                for (k, guids) in s.resources.read_or_recover().iter() {
                    if k.starts_with(&prefix) || *k == key {
                        found.extend(guids.iter().copied());
                    }
                }
            } else if let Some(guids) = s.resources.read_or_recover().get(&key) {
                found.extend(guids.iter().copied());
            }
            let db = s.db();
            // A file the DefaultImporter imports as a DefaultAsset (no ScriptedImporter taking
            // it) is no Resources asset, whatever its name shares with other files
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/resourcesnames b, c, d, e, g,
            // h, i). `Load` takes the first that loads, `LoadAll` lists them in order.
            let mut assets: Vec<_> = found
                .into_iter()
                .filter_map(|g| db.by_guid(g))
                .filter(|a| !loads_as_default_asset(effective_kind(s, a).0, asset_importer(a)))
                .collect();
            assets.sort_by(|a, b| resources_order(&a.path).cmp(&resources_order(&b.path)));
            let list: Vec<_> = assets
                .into_iter()
                .map(|a| json!({ "guid": a.guid.to_string(), "path": a.path }))
                .collect();
            Ok(serde_json::Value::Array(list).to_string())
        }
        "asset-import" => {
            // Editor APIs that made, moved or deleted asset files: the database follows.
            #[derive(Deserialize)]
            struct Request {
                paths: Vec<ImportPath>,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(json!({ "assets": s.import_paths(&r.paths) }).to_string())
        }
        "asset-refresh" => Ok(json!({ "assets": s.refresh_assets() }).to_string()),
        "startup-new-metas" => {
            let paths = std::mem::take(&mut *s.startup_new_metas.lock_or_recover());
            Ok(json!(paths).to_string())
        }
        "texture-platforms" => {
            // The installation's platform modules a texture's settings list, with each entry at
            // its defaults (what the Editor adds to a texture's .meta when it saves its settings).
            // Measured for the 6000.0 family only: nothing is added for another.
            let platforms: &[String] = if s.new_meta_measured { &s.new_meta.platforms } else { &[] };
            let entries: Vec<_> = platforms
                .iter()
                .map(|name| json!({ "name": name, "entry": unbound_assets::new_meta::texture_platform_entry(name) }))
                .collect();
            Ok(serde_json::Value::Array(entries).to_string())
        }
        "importer-layout" => {
            // The Editor's layout of an importer's settings, which it writes whole whenever it
            // saves them (tests/projects/importermeta). Measured for the 6000.0 family only.
            #[derive(Deserialize)]
            struct Request {
                importer: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let layout = s
                .new_meta_measured
                .then(|| unbound_assets::new_meta::importer_layout(&r.importer))
                .flatten();
            Ok(match layout {
                Some((section, entry)) => json!({ "section": section, "platformEntry": entry }),
                None => json!({ "section": null, "platformEntry": null }),
            }
            .to_string())
        }
        "script-meta-section" => Ok(json!({
            "section": if s.new_meta_measured { unbound_assets::new_meta::MONO_IMPORTER_SECTION } else { "" }
        })
        .to_string()),
        "asset-roots" => {
            // The asset database's roots, and whether the project holds each (where editor APIs write).
            let roots: Vec<_> = s
                .asset_roots
                .iter()
                .map(|(dir, path)| {
                    json!({
                        "path": path,
                        "editable": s.editable_roots.iter().any(|root| root == dir),
                    })
                })
                .collect();
            Ok(serde_json::Value::Array(roots).to_string())
        }
        "asset-header" => {
            // What a .meta a script's save wrote holds (AssetImporter.assetBundleName, its
            // importer's section): read again into the database as a rescan reads it, without
            // importing the asset; its importer and labels as the listing gives them, null for a
            // path of no asset.
            #[derive(Deserialize)]
            struct Request {
                path: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let Some(file) = s.db().by_path(&r.path).map(|a| a.file.clone()) else {
                return Ok("null".into());
            };
            let mut meta = file.into_os_string();
            meta.push(".meta");
            let header = unbound_project::assetdb::read_meta_header(std::path::Path::new(&meta));
            let mut answer = serde_json::Value::Null;
            s.update_db(false, |db| {
                if let Some(a) = db.set_header(&r.path, header) {
                    answer = json!({
                        "importer": asset_importer(a),
                        "labels": a.labels,
                        "bundle": a.bundle.name,
                        "variant": a.bundle.variant,
                    });
                }
            });
            Ok(answer.to_string())
        }
        "asset-list" => asset_list_json(s),
        "asset-script" => {
            // The script (GUID, fileID) of a YAML asset's first MonoBehaviour (a ScriptableObject's
            // class). Stream line-by-line so multi-MB YAML or binary `.asset` files stop on the
            // header without reading the entire file into RAM.
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let db = s.db();
            let asset = db
                .by_guid(Guid::parse(&r.guid).context("bad guid")?)
                .context("no such asset")?;
            let (script, file_id) = read_asset_script_ref(&asset.file).unwrap_or_default();
            Ok(json!({ "script": script, "fileId": file_id }).to_string())
        }
        "asset-main-type" => {
            // Lightweight header-only inspection of an unloaded texture or native-format asset's
            // main object without decoding pixels, building a YAML DOM or loading PPtr graphs.
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let db = s.db();
            let asset = db
                .by_guid(Guid::parse(&r.guid).context("bad guid")?)
                .context("no such asset")?;
            let (kind, _) = effective_kind(s, asset);
            let answer = match peek_main_type_for_asset(kind, asset) {
                MainTypePeek::Default => json!({ "status": "default" }),
                MainTypePeek::Texture2D => json!({ "status": "texture", "shape": "2d" }),
                MainTypePeek::Cubemap => json!({ "status": "texture", "shape": "cube" }),
                MainTypePeek::Texture2DArray => json!({ "status": "texture", "shape": "2darray" }),
                MainTypePeek::Texture3D => json!({ "status": "texture", "shape": "3d" }),
                MainTypePeek::Object {
                    class_id,
                    file_id,
                    script_guid,
                    script_file_id,
                } => json!({
                    "status": "object",
                    "classId": class_id,
                    "fileId": file_id,
                    "scriptGuid": script_guid,
                    "scriptFileId": script_file_id,
                }),
                MainTypePeek::Fallback => json!({ "status": "fallback" }),
            };
            Ok(answer.to_string())
        }
        "model-mesh" => {
            #[derive(Deserialize)]
            struct Request {
                guid: String,
                index: usize,
            }
            let r: Request = serde_json::from_str(request)?;
            let model = imported_model(Guid::parse(&r.guid).context("bad guid")?)?;
            Ok(model_mesh_json(&model, r.index)?.to_string())
        }
        "upload-model-mesh" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                guid: String,
                index: usize,
            }
            let r: Request = serde_json::from_str(request)?;
            let guid = Guid::parse(&r.guid).context("bad guid")?;
            let model = imported_model(guid)?;
            let mesh = model.meshes.get(r.index).context("no such mesh")?;
            let owned = crate::models::model_mesh_owned(mesh);
            drop(model);
            if let Ok(mut sprite_cache) = unbound_world::sprite_batch::global_cache().write() {
                sprite_cache.remove_mesh(r.handle);
            }
            s.backend.read_or_recover().upload_mesh(r.handle, owned);
            let mut cache = s.models.lock_or_recover();
            cache.mark_mesh_uploaded(guid, r.index);
            if cache.is_empty() {
                s.models_non_empty.store(false, Ordering::Release);
            }
            Ok("{}".to_string())
        }
        "editor-resource" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                path: Option<String>,
                path_id: Option<i64>,
                // A resource by its bare name (no folder, no extension).
                name: Option<String>,
                // An object of a built-in resource file by `{guid, fileId}`.
                guid: Option<String>,
                file_id: Option<i64>,
            }
            let r: Request = serde_json::from_str(request)?;
            if let Some(guid) = r.guid {
                anyhow::ensure!(
                    r.path.is_none() && r.path_id.is_none(),
                    "an editor resource request by guid takes a fileId, not a path or a path id"
                );
                let file_id = r
                    .file_id
                    .context("an editor resource request by guid needs a fileId")?;
                Ok(
                    crate::editor_resources::builtin_object(
                        &s.db(),
                        &s.unity_data,
                        &guid,
                        file_id,
                    )?
                    .to_string(),
                )
            } else if let Some(path) = r.path {
                Ok(crate::editor_resources::find(&s.unity_data, &path)?.to_string())
            } else if let Some(name) = r.name {
                Ok(crate::editor_resources::find_by_name(&s.unity_data, &name)?.to_string())
            } else {
                let id = r
                    .path_id
                    .context("an editor resource request needs a path or a path id")?;
                Ok(crate::editor_resources::object(&s.unity_data, id)?.to_string())
            }
        }
        "builtin-shader-source" => {
            #[derive(Deserialize)]
            struct Request {
                name: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let source = s
                .builtin_shader_file(&r.name)
                .and_then(|f| std::fs::read_to_string(f).ok())
                .unwrap_or_default();
            Ok(json!(source).to_string())
        }
        "shader-find" => {
            #[derive(Deserialize)]
            struct Request {
                name: String,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(json!(
                s.shader_guid(&r.name)
                    .map(|g| g.to_string())
                    .unwrap_or_default()
            )
            .to_string())
        }
        "memory-stats" => {
            let (clips, clip_bytes) = s.audio.clip_memory();
            let sprites = s.textures.read_or_recover().len();
            let (prefabs, prefab_bytes) = s.loader.cached_prefabs();
            let (models, model_bytes) = s.models.lock_or_recover().stats();
            Ok(json!({
                "audioClips": clips,
                "audioBytes": clip_bytes,
                "spriteTextures": sprites,
                "cachedPrefabs": prefabs,
                "cachedPrefabBytes": prefab_bytes,
                "cachedModels": models,
                "cachedModelBytes": model_bytes,
            })
            .to_string())
        }
        "texture-pixels" => {
            // An imported texture's requested mip of one image (an array slice, a cube face; a
            // volume's level holds all its depth slices), rows bottom first, retaining float
            // precision.
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                guid: String,
                #[serde(default)]
                mip: usize,
                #[serde(default)]
                layer: Option<usize>,
                /// The pixels before any compression (what OnPostprocessTexture is given).
                #[serde(default)]
                before_compression: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            let texture = if r.before_compression {
                let guid = Guid::parse(&r.guid).context("bad guid")?;
                let db = s.db();
                let asset = db.by_guid(guid).context("no such asset")?;
                let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                note_guid_only_texture(s, asset, &meta);
                let importer = TextureImporter {
                    before_compression: true,
                    ..texture_importer(s)
                };
                s.imports.get_or_import(&importer, &asset.file, &meta)?
            } else {
                imported_texture(s, &r.guid)?
            };
            let mip = match r.layer {
                // Without a layer: the n-th stored level, as 2D textures always asked.
                None => texture.mips.get(r.mip),
                Some(layer) => texture.level(layer, r.mip),
            }
            .context("the texture has no such mip")?;
            let format = match texture.format {
                unbound_assets::texture::TextureFormat::Rgba8 => 0,
                unbound_assets::texture::TextureFormat::Rgba32F => 2,
            };
            Ok(json!({ "width": mip.width, "height": mip.height, "format": format, "hasAlpha": texture.has_alpha,
                "rgba": crate::models::base64(&mip.data) }).to_string())
        }
        "texture-source" => {
            // What an imported texture's source image is: its size before scaling and whether
            // some pixel is not opaque (TextureImporter.GetSourceTextureWidthAndHeight and
            // DoesSourceTextureHaveAlpha), and the imported size.
            texture_source_json(s, request)
        }
        "texture-raw" => {
            // An imported block-compressed texture's mip chain as stored (none for others).
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let mut texture = imported_texture_shallow(s, &r.guid)?;
            if texture.blocks.is_none()
                && (texture.deferred_block_format.is_some()
                    || texture.deferred_crunch_format.is_some())
            {
                if r.guid.starts_with(crate::sprite_atlases::PAGE_KEY_PREFIX)
                    || r.guid.starts_with(GENERATED_KEY_PREFIX)
                {
                    let mut owned = (*texture).clone();
                    owned.ensure_mips(&s.imports)?;
                    let importer = texture_importer(s);
                    owned.materialize_deferred_blocks(&importer.project)?;
                    texture = Arc::new(owned);
                } else {
                    // Re-import regular asset textures with exact mobile compression on this
                    // thread so real ASTC/ETC2/Crunch blocks are encoded from original source
                    // pixels and cached under the distinct exact cache key.
                    let _guard =
                        unbound_assets::texture::ForceExactMobileCompressionGuard::enter();
                    texture = imported_texture_shallow(s, &r.guid)?;
                }
            }
            let blocks = texture
                .blocks
                .as_ref()
                .context("the texture is not block-compressed")?;
            let raw = if let Some(crunched) = &texture.crunched {
                crate::models::base64(&crunched.data)
            } else {
                crate::models::base64(&concat(&blocks.mips))
            };
            Ok(json!({ "format": blocks.format.unity_format(), "raw": raw }).to_string())
        }
        "texture-crunch-blocks" => {
            #[derive(Deserialize)]
            struct Request {
                data: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let data = crate::fonts::decode_base64(&r.data).context("data is not base64")?;
            let image = unbound_assets::texture::crunch::transcode(&data)?;
            Ok(
                json!({ "format": image.format.unity_format(), "width": image.width,
                "height": image.height, "mips": image.blocks.mips.len(),
                "blocks": crate::models::base64(&concat(&image.blocks.mips)) })
                .to_string(),
            )
        }
        "texture-decode-blocks" => {
            // One level of BC blocks (Unity's TextureFormat `format`) as RGBA8, as GetPixels32
            // reads it; with `floats`, BC6H and ASTC HDR as RGBA floats.
            #[derive(Deserialize)]
            struct Request {
                format: i32,
                width: u32,
                height: u32,
                data: String,
                #[serde(default)]
                floats: bool,
                #[serde(default)]
                eac16: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            let blocks = crate::fonts::decode_base64(&r.data).context("data is not base64")?;
            let rgba =
                decode_texture_blocks(r.format, r.width, r.height, r.floats, r.eac16, &blocks)?;
            Ok(json!({ "rgba": crate::models::base64(&rgba) }).to_string())
        }
        "texture-compress-blocks" => {
            // One RGBA8 level (rows as stored) block-compressed to Unity's TextureFormat
            // `format` (Texture2D.Compress).
            #[derive(Deserialize)]
            struct Request {
                format: i32,
                width: u32,
                height: u32,
                data: String,
                #[serde(default, rename = "highQuality")]
                high_quality: bool,
                /// With the import's encoder (pixels a texture's postprocessor changed).
                #[serde(default)]
                import: bool,
                /// Clamped 0..=100 editor compression quality (`EditorUtility.CompressTexture`).
                #[serde(default)]
                quality: Option<i32>,
                #[serde(default)]
                srgb: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            let rgba = crate::fonts::decode_base64(&r.data).context("data is not base64")?;
            let blocks = compress_texture_blocks(
                r.format,
                r.width,
                r.height,
                r.high_quality,
                r.import,
                r.quality,
                r.srgb,
                &rgba,
            )?;
            Ok(json!({ "blocks": crate::models::base64(&blocks) }).to_string())
        }
        "texture-layers" => {
            // An imported texture's images: slices of an array, depth of a volume, cube faces.
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let guid = Guid::parse(&r.guid).context("bad guid")?;
            let db = s.db();
            let asset = db.by_guid(guid).context("no such asset")?;
            let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
            note_guid_only_texture(s, asset, &meta);
            let texture = s
                .imports
                .get_or_import_shallow(&texture_importer(s), &asset.file, &meta)?;
            Ok(json!({
                "layers": texture.layers,
                "mipCount": texture.mip_count(),
                "dimension": texture.dimension(),
                "mipBias": texture.mip_bias,
            })
            .to_string())
        }
        "sprite-atlases" => {
            let all_guids: Vec<Guid> =
                with_atlas_index(s, |idx| idx.atlases.iter().map(|a| a.guid).collect());
            ensure_play_mode_atlases(s, &all_guids);
            let guard = s.atlases.read_or_recover();
            let json = match guard.as_ref() {
                Some(set) => crate::sprite_atlases::to_json_string(set),
                None => crate::sprite_atlases::to_json_string(
                    &crate::sprite_atlases::AtlasSet::default(),
                ),
            };
            Ok(json)
        }
        "sprite-atlases-index" => Ok(with_atlas_index(
            s,
            crate::sprite_atlases::index_to_json_string,
        )),
        "sprite-atlases-ensure" => {
            #[derive(Deserialize)]
            struct Request {
                #[serde(default)]
                guids: Vec<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            let target_guids: Vec<Guid> = r.guids.iter().filter_map(|g| Guid::parse(g)).collect();
            let requested: HashSet<Guid> = target_guids.iter().copied().collect();
            ensure_play_mode_atlases(s, &target_guids);
            let guard = s.atlases.read_or_recover();
            let json = match guard.as_ref() {
                Some(set) => crate::sprite_atlases::to_json_subset_string(set, &requested),
                None => crate::sprite_atlases::to_json_string(
                    &crate::sprite_atlases::AtlasSet::default(),
                ),
            };
            Ok(json)
        }
        "sprite-atlases-pack" => {
            #[derive(Deserialize)]
            struct Request {
                paths: Vec<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            if r.paths.iter().any(|p| s.db().by_path(p).is_none()) {
                let _ = s.refresh_assets();
            }
            let _pack_guard = s.atlas_pack_lock.lock_or_recover();
            let packed = crate::sprite_atlases::pack_all(
                &r.paths,
                &s.db(),
                &texture_importer(s),
                &s.imports,
            );
            let json = crate::sprite_atlases::to_json_string(&packed);
            let mut guard = s.atlases.write_or_recover();
            guard
                .get_or_insert_with(crate::sprite_atlases::AtlasSet::default)
                .merge(&packed);
            drop(guard);
            *s.atlas_index.write_or_recover() = None;
            s.loaded_atlas_blobs.write_or_recover().clear();
            drop(_pack_guard);
            if packed.cancelled.is_none() {
                let mut recent = s.traced_texels.lock_or_recover();
                if let Some((key, _)) = recent.as_ref()
                    && let Some(page) = key.strip_prefix(crate::sprite_atlases::PAGE_KEY_PREFIX)
                    && let Some((guid, _)) = page.split_once(':')
                    && let Some(guid) = Guid::parse(guid)
                    && packed.atlases.iter().any(|(g, _)| *g == guid)
                {
                    *recent = None;
                }
            }
            Ok(json)
        }
        "sprite-geometry" => {
            // A sprite made at runtime (Sprite.Create), or an imported sprite's fallback outline:
            // its Tight mesh, texture rect and fallback physics shape, traced as the importer
            // traces them.
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                #[serde(flatten)]
                texels: TexelSource,
                rect: [f32; 4],
                pivot: [f32; 2],
                pixels_per_unit: f32,
                extrude: u32,
                tight: bool,
                physics: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            let texels = texel_source(s, &r.texels)?;
            let texture = texels.texture();
            let geometry = unbound_assets::sprite_mesh::sprite_geometry(
                &texture,
                &unbound_assets::sprite_mesh::SpriteSource {
                    rect: r.rect,
                    pivot: r.pivot,
                    pixels_per_unit: r.pixels_per_unit,
                    extrude: r.extrude,
                    tight: r.tight,
                    detail: -1.0,
                    outline: &[],
                    physics_shape: &[],
                    generate_physics_shape: r.physics,
                },
                false,
            );
            Ok(json!({
                "mesh": geometry.mesh,
                "textureRect": geometry.texture_rect,
                "physics": geometry.physics,
            })
            .to_string())
        }
        "sprite-outline" => {
            // SpriteUtility.GenerateOutline; with a sprite's pivot and pixels per unit,
            // SpriteUtility.GenerateOutlineFromSprite.
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                #[serde(flatten)]
                texels: TexelSource,
                rect: [f32; 4],
                detail: f32,
                tolerance: u8,
                holes: bool,
                sprite: Option<SpriteFrame>,
            }
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct SpriteFrame {
                pivot: [f32; 2],
                pixels_per_unit: f32,
            }
            let r: Request = serde_json::from_str(request)?;
            let texels = texel_source(s, &r.texels)?;
            let texture = texels.texture();
            let paths = match r.sprite {
                Some(sprite) => unbound_assets::sprite_mesh::sprite_outline(
                    &texture,
                    r.rect,
                    sprite.pivot,
                    sprite.pixels_per_unit,
                    r.detail,
                    r.tolerance,
                    r.holes,
                ),
                None => unbound_assets::sprite_mesh::rect_outline(
                    &texture,
                    r.rect,
                    r.detail,
                    r.tolerance,
                    r.holes,
                ),
            };
            Ok(json!({ "paths": paths }).to_string())
        }
        "sprite-mesh-boundary" => {
            // A Polygon-mode sprite's SpriteUtility.GenerateOutlineFromSprite: its mesh's boundary.
            #[derive(Deserialize)]
            struct Request {
                vertices: Vec<[f32; 2]>,
                triangles: Vec<u16>,
            }
            let r: Request = serde_json::from_str(request)?;
            let path = unbound_assets::sprite_mesh::mesh_boundary(&r.vertices, &r.triangles);
            let paths: Vec<_> = Some(path).filter(|p| !p.is_empty()).into_iter().collect();
            Ok(json!({ "paths": paths }).to_string())
        }
        "request-script-compilation" => {
            // CompilationPipeline.RequestScriptCompilation: compiled and reloaded between frames.
            crate::game::request_compilation();
            Ok("{}".to_string())
        }
        "has-pending-compile-request" => Ok(json!({
            "pending": crate::game::has_pending_compile_request(),
            "canRestart": crate::game::can_startup_compile_restart(),
        })
        .to_string()),
        "request-startup-compile-restart" => {
            #[derive(Deserialize, Default)]
            struct Request {
                #[serde(rename = "sessionState")]
                session_state: Option<String>,
            }
            let r: Request = serde_json::from_str(request).unwrap_or_default();
            let restarting = crate::game::request_startup_compile_restart(r.session_state);
            Ok(json!({ "restarting": restarting }).to_string())
        }
        "request-script-reload" => {
            // EditorUtility.RequestScriptReload: reloaded without recompilation between frames.
            crate::game::request_script_reload();
            Ok("{}".to_string())
        }
        "import-settings" => set_import_settings(s, request),
        "clear-import-settings" => clear_import_settings(s, request),
        "prefab-written" => {
            // Editor APIs wrote a prefab file: the prefabs and scenes nesting it expand it again.
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let guid = Guid::parse(&r.guid).context("bad guid")?;
            s.loader.invalidate(Some(guid));
            crate::imported_prefabs::forget_preprocessed_prefab(Some(guid));
            s.scene_prefetch.lock_or_recover().clear(0);
            s.session_yaml_epoch.fetch_add(1, Ordering::AcqRel);
            Ok("{}".to_string())
        }
        "postprocessors" => {
            // Which imports the editor domain's AssetPostprocessors change (models: the model
            // callbacks; prefabs: OnPostprocessPrefab; preprocess_prefabs: OnPreprocessAsset
            // without OnPostprocessPrefab); a document-mutating change forgets expanded prefabs.
            #[derive(Deserialize)]
            struct Request {
                models: bool,
                prefabs: bool,
                #[serde(default)]
                preprocess_prefabs: bool,
                #[serde(default)]
                assemblies_hash: Option<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            if crate::imported_prefabs::set_postprocessing_full(
                r.models,
                r.prefabs,
                r.preprocess_prefabs,
                r.assemblies_hash.as_deref(),
            ) {
                s.loader.invalidate(None);
                s.scene_prefetch.lock_or_recover().clear(0);
                s.session_yaml_epoch.fetch_add(1, Ordering::AcqRel);
            }
            Ok("{}".to_string())
        }
        "model-messages" => {
            // The errors a model's import logs (a file whose content does not read: see
            // `unbound_assets::model::ModelReadError`).
            // `root`: the directory the game sees the project in (`Application.dataPath`'s).
            #[derive(Deserialize)]
            struct Request {
                guid: String,
                root: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let guid = Guid::parse(&r.guid).context("bad guid")?;
            let model = imported_model(guid)?;
            let errors: Vec<String> = match &model.read_error {
                Some(error) => {
                    let db = state().db();
                    let asset = db.by_guid(guid).context("no such asset")?;
                    vec![error.message(&r.root, &asset.path)]
                }
                None => Vec::new(),
            };
            Ok(json!({ "errors": errors }).to_string())
        }
        "model-postprocess" => {
            // What a model's postprocessors are given beyond its prefab: the FBX user properties
            // of its nodes, by the nodes' GameObjects, the name the root had in the file when it
            // was its single top-level node, the file's order of the nodes and whether the
            // importer sorts the hierarchy by name.
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let model = imported_model(Guid::parse(&r.guid).context("bad guid")?)?;
            let nodes: Vec<serde_json::Value> = model
                .user_properties
                .iter()
                .filter_map(|(node, properties)| {
                    let game_object = model.nodes.get(*node as usize)?.game_object.id;
                    let properties: Vec<serde_json::Value> = properties
                        .iter()
                        .map(|p| {
                            use unbound_assets::model::UserValue;
                            let (kind, value) = match &p.value {
                                UserValue::Bool(b) => ("bool", json!(b)),
                                UserValue::Int(i) => ("int", json!(i)),
                                UserValue::Float(f) => ("float", json!(f)),
                                UserValue::String(t) => ("string", json!(t)),
                                UserValue::Vector(v) => ("vector", json!(v)),
                                UserValue::Color(c) => ("color", json!(c)),
                            };
                            json!({ "name": p.name, "type": kind, "value": value })
                        })
                        .collect();
                    Some(json!({ "gameObject": game_object.to_string(), "properties": properties }))
                })
                .collect();
            // The GameObjects in the file's depth-first order, which the postprocessors see.
            let file_order: Vec<String> = model
                .file_order
                .iter()
                .filter_map(|i| model.nodes.get(*i as usize))
                .map(|n| n.game_object.id.to_string())
                .collect();
            let serialize_desc = |d: &unbound_assets::model::NodeDescription| {
                json!({
                    "floats": d.floats.iter().map(|(n, v)| json!([n, v])).collect::<Vec<_>>(),
                    "ints": d.ints.iter().map(|(n, v)| json!([n, v])).collect::<Vec<_>>(),
                    "vectors": d.vectors.iter().map(|(n, v)| json!([n, v])).collect::<Vec<_>>(),
                    "strings": d.strings.iter().map(|(n, v)| json!([n, v])).collect::<Vec<_>>(),
                })
            };
            let cameras: Vec<serde_json::Value> = model
                .nodes
                .iter()
                .filter_map(|node| {
                    let cam = node.camera.as_ref()?;
                    Some(json!({
                        "gameObject": node.game_object.id.to_string(),
                        "description": serialize_desc(&cam.description),
                    }))
                })
                .collect();
            let lights: Vec<serde_json::Value> = model
                .nodes
                .iter()
                .filter_map(|node| {
                    let light = node.light.as_ref()?;
                    Some(json!({
                        "gameObject": node.game_object.id.to_string(),
                        "description": serialize_desc(&light.description),
                    }))
                })
                .collect();
            let animated_user_properties: Vec<serde_json::Value> = model
                .animated_user_properties
                .iter()
                .filter_map(|prop| {
                    let go = model.nodes.get(prop.node as usize)?.game_object.id;
                    let keys: Vec<serde_json::Value> = prop
                        .keys
                        .iter()
                        .map(|k| json!([k.time, k.value, k.in_slope, k.out_slope]))
                        .collect();
                    Some(json!({
                        "gameObject": go.to_string(),
                        "take": prop.take,
                        "name": prop.name,
                        "keys": keys,
                    }))
                })
                .collect();
            let takes: Vec<serde_json::Value> = model
                .takes
                .iter()
                .map(|t| {
                    json!({
                        "name": t.name,
                        "firstFrame": t.first_frame,
                        "lastFrame": t.last_frame,
                        "sampleRate": t.sample_rate,
                    })
                })
                .collect();
            let clips: Vec<serde_json::Value> = model
                .clips
                .iter()
                .filter(|c| !c.preview)
                .map(|c| {
                    json!({
                        "name": c.name,
                        "takeStart": c.human_clip_range.map_or(c.take_start, |(s, _)| s),
                        "length": c.length,
                        "sampleRate": c.sample_rate,
                    })
                })
                .collect();
            Ok(json!({
                "nodes": nodes,
                "rootNodeName": model.root_node_name,
                "fileOrder": file_order,
                "sorted": model.settings.sort_hierarchy_by_name,
                "cameras": cameras,
                "lights": lights,
                "animatedUserProperties": animated_user_properties,
                "takes": takes,
                "clips": clips,
            })
            .to_string())
        }
        "model-takes" => {
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let model = imported_model(Guid::parse(&r.guid).context("bad guid")?)?;
            let takes: Vec<serde_json::Value> = model
                .takes
                .iter()
                .map(|t| {
                    json!({
                        "name": t.name,
                        "firstFrame": t.first_frame,
                        "lastFrame": t.last_frame,
                        "sampleRate": t.sample_rate,
                    })
                })
                .collect();
            let clips: Vec<serde_json::Value> = model
                .clips
                .iter()
                .filter(|c| !c.preview)
                .map(|c| {
                    json!({
                        "name": c.name,
                        "takeStart": c.human_clip_range.map_or(c.take_start, |(s, _)| s),
                        "length": c.length,
                        "sampleRate": c.sample_rate,
                    })
                })
                .collect();
            Ok(json!({ "takes": takes, "clips": clips }).to_string())
        }
        "model-child-order" => {
            // The order the importer sorts children with these names into.
            #[derive(Deserialize)]
            struct Request {
                names: Vec<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            let names: Vec<&str> = r.names.iter().map(String::as_str).collect();
            Ok(json!({ "order": unbound_assets::model::hierarchy_name_sort(&names) }).to_string())
        }
        "model-file-ids" => {
            // The fileIDs of a model's hierarchy objects as its postprocessors left them.
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Object {
                class_id: i32,
                class_name: String,
                path: String,
            }
            #[derive(Deserialize)]
            struct Request {
                guid: String,
                objects: Vec<Object>,
            }
            let r: Request = serde_json::from_str(request)?;
            let model = imported_model(Guid::parse(&r.guid).context("bad guid")?)?;
            let objects: Vec<unbound_assets::model::HierarchyObject> = r
                .objects
                .iter()
                .map(|o| unbound_assets::model::HierarchyObject {
                    class_id: o.class_id,
                    class_name: &o.class_name,
                    below_root: &o.path,
                })
                .collect();
            let ids: Vec<String> = model
                .hierarchy_file_ids(&objects)
                .iter()
                .map(|id| id.to_string())
                .collect();
            Ok(json!({ "ids": ids }).to_string())
        }
        "script-reload" => {
            // The reload a locked session deferred (EditorApplication.UnlockReloadAssemblies).
            #[derive(Deserialize)]
            struct Request {
                #[serde(default)]
                optimized: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::game::request_restart(r.optimized);
            Ok("{}".to_string())
        }
        "scripting-defines" => {
            // PlayerSettings.SetScriptingDefineSymbols: the group's defines for the run's
            // compilations (the caller asks for the compilation when the active group changed).
            #[derive(Deserialize)]
            struct Request {
                group: String,
                defines: String,
            }
            let r: Request = serde_json::from_str(request)?;
            crate::game::set_scripting_defines(&r.group, &r.defines);
            Ok("{}".to_string())
        }
        "generated-texture-release" => {
            #[derive(Deserialize)]
            struct Request {
                key: String,
            }
            let r: Request = serde_json::from_str(request)?;
            release_generated_texture(&r.key);
            Ok("{}".to_string())
        }
        "texture-sprites" => {
            #[derive(Deserialize)]
            struct Request {
                guid: String,
            }
            let r: Request = serde_json::from_str(request)?;
            let guid = texture_guid(&r.guid)?;
            let textures = s.textures.read_or_recover();
            let texture = textures.get(&guid).context("the texture is not imported")?;
            let polygon = texture.polygon;
            let sprites: Vec<_> = texture
                .sprites
                .iter()
                .map(|sp| {
                    json!({
                        "fileId": sp.file_id,
                        "name": sp.name,
                        "rect": [sp.texture_rect.x, sp.texture_rect.y, sp.texture_rect.width, sp.texture_rect.height],
                        "pivot": sp.pivot,
                        "border": sp.border,
                        "pixelsPerUnit": sp.texture_pixels_per_unit,
                        "meshType": sp.mesh_type as i32,
                        "polygon": polygon,
                        "mesh": sp.mesh,
                        "textureRectBounds": sp.texture_rect_bounds,
                        "physics": sp.physics,
                        "vertices": sp.vertices,
                        "indices": sp.indices,
                        "weights": sp.weights.iter().map(|w| json!({ "weights": w.weights, "bones": w.bones })).collect::<Vec<_>>(),
                        "bones": sp.bones.iter().map(|b| json!({
                            "name": b.name,
                            "guid": b.guid,
                            "position": b.position,
                            "rotation": b.rotation,
                            "length": b.length,
                            "parentId": b.parent_id,
                            "color": b.color,
                        })).collect::<Vec<_>>(),
                        "secondaryTextures": sp.secondary_textures.iter().map(|t| json!({ "name": t.name, "guid": t.guid })).collect::<Vec<_>>(),
                        "spriteId": sp.sprite_id,
                    })
                })
                .collect();
            Ok(json!({ "name": texture.name, "sprites": sprites }).to_string())
        }
        "font-open" => {
            let r: crate::fonts::OpenRequest = serde_json::from_str(request)?;
            Ok(crate::fonts::open(&r, &s.unity_data)?.to_string())
        }
        "font-face" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::fonts::describe(r.handle)?.to_string())
        }
        "font-strike" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                pixels: i32,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::fonts::strike(r.handle, r.pixels)?.to_string())
        }
        "font-single-adjustments" => {
            let r: crate::fonts::SingleAdjustmentRequest = serde_json::from_str(request)?;
            Ok(crate::fonts::single_adjustments(&r)?.to_string())
        }
        "font-marks" => {
            let r: crate::fonts::MarkRequest = serde_json::from_str(request)?;
            Ok(crate::fonts::marks(&r)?.to_string())
        }
        "font-ligatures" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                glyphs: Option<Vec<u32>>,
                lookup: Option<i32>,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::fonts::ligatures(r.handle, r.glyphs.as_deref(), r.lookup)?.to_string())
        }
        "font-pair-adjustments" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                glyphs: Option<Vec<u32>>,
                lookup: Option<i32>,
                second: Option<u32>,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(
                crate::fonts::pair_adjustments(r.handle, r.glyphs.as_deref(), r.lookup, r.second)?
                    .to_string(),
            )
        }
        "font-legacy-kerning" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                pixels: i32,
                #[serde(default)]
                unscaled: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(crate::fonts::legacy_kerning(r.handle, r.pixels, r.unscaled)?.to_string())
        }
        "font-kerning" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                /// The first glyphs of the pairs; absent: every glyph.
                firsts: Option<Vec<u16>>,
                /// The second glyphs; absent: every glyph.
                seconds: Option<Vec<u16>>,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(
                crate::fonts::kerning(r.handle, r.firsts.as_deref(), r.seconds.as_deref())?
                    .to_string(),
            )
        }
        "font-has-character" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
                codepoint: u32,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(json!(crate::fonts::has_char(r.handle, r.codepoint)).to_string())
        }
        "font-os-fonts" => {
            // Font.GetOSInstalledFontNames, Font.GetPathsToOSFonts and FontEngine's system fonts.
            let fonts = crate::fonts::os_fonts();
            let mut names: Vec<&str> = fonts.iter().map(|f| f.family.as_str()).collect();
            names.dedup();
            let paths: Vec<_> = fonts.iter().map(|f| &f.path).collect();
            let faces: Vec<_> = fonts
                .iter()
                .map(|f| json!({ "family": f.family, "style": f.style, "path": f.path, "index": f.index }))
                .collect();
            Ok(json!({ "names": names, "paths": paths, "faces": faces }).to_string())
        }
        "audio-settings" => {
            // The project's audio settings and the configuration in use.
            Ok(json!({
                "project": s.audio.settings,
                "configuration": s.audio.configuration(),
                "device": s.audio.has_device(),
                // `driverCapabilities` and the layout the mixer runs, which a device narrower
                // than the request lowers while the configuration keeps the request.
                "driverCapabilities": crate::audio::driver_capabilities(s.audio.device_channels()),
                "activeSpeakerMode": s.audio.active_speaker_mode(),
            })
            .to_string())
        }
        "audio-mixer-group" => {
            let group: crate::audio::effects::GroupSpec = serde_json::from_str(request)?;
            s.audio.configure_group(group)?;
            Ok("{}".to_owned())
        }
        "audio-load-clip" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            let ok = load_audio_clip_data(r.handle)?;
            Ok(json!({ "ok": ok }).to_string())
        }
        "audio-unload-clip" => {
            #[derive(Deserialize)]
            struct Request {
                handle: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            let unloaded = unload_audio_clip_data(r.handle);
            Ok(json!({ "unloaded": unloaded }).to_string())
        }
        "audio-reset" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                #[serde(flatten)]
                configuration: crate::audio::AudioConfiguration,
                #[serde(default)]
                finish_capture_buffer: bool,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(json!({ "ok": s.audio.reset_with_capture_tail(r.configuration, r.finish_capture_buffer) }).to_string())
        }
        "audio-renderer-start" => Ok(json!(s.audio.capture_start()).to_string()),
        "audio-renderer-stop" => Ok(json!(s.audio.capture_stop()).to_string()),
        "audio-renderer-count" => {
            let delta_time: f32 = serde_json::from_str(request)?;
            Ok(json!(s.audio.capture_sample_count(delta_time)).to_string())
        }
        "audio-renderer-render" => {
            #[derive(Deserialize)]
            struct Request {
                length: usize,
                sinks: Vec<crate::audio::capture::SinkRequest>,
                #[serde(rename = "deltaTime")]
                delta_time: f32,
            }
            let r: Request = serde_json::from_str(request)?;
            Ok(serde_json::to_string(&s.audio.capture_render(
                r.length,
                r.sinks,
                r.delta_time,
            )?)?)
        }
        "audio-mic-devices" => Ok(json!(s.audio.microphone_devices()).to_string()),
        "audio-mic-caps" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                device_name: Option<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            let (min_freq, max_freq) = s.audio.microphone_caps(r.device_name.as_deref());
            Ok(json!({ "minFreq": min_freq, "maxFreq": max_freq }).to_string())
        }
        "audio-mic-start" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                device_name: Option<String>,
                r#loop: bool,
                length_sec: i32,
                frequency: i32,
                clip_handle: u64,
            }
            let r: Request = serde_json::from_str(request)?;
            match s.audio.microphone_start(
                r.device_name.as_deref(),
                r.r#loop,
                r.length_sec,
                r.frequency,
                r.clip_handle,
            ) {
                Ok(started) => Ok(json!({
                    "ok": true,
                    "channels": started.channels,
                    "frames": started.frames,
                    "frequency": started.frequency,
                })
                .to_string()),
                Err(error) => Ok(json!({ "ok": false, "error": error }).to_string()),
            }
        }
        "audio-mic-end" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                device_name: Option<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            s.audio.microphone_end(r.device_name.as_deref());
            Ok("{}".to_owned())
        }
        "audio-spatializer-names" => Ok(json!(s.audio.spatializer_plugin_names()).to_string()),
        "audio-spatializer-name" => Ok(json!(s.audio.spatializer_plugin_name()).to_string()),
        "audio-spatializer-set" => {
            #[derive(Deserialize)]
            struct Request {
                name: Option<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            let ok = s
                .audio
                .set_spatializer_plugin_name(r.name.as_deref().unwrap_or(""));
            Ok(json!({ "ok": ok }).to_string())
        }
        "audio-mixer-effect-names" => Ok(json!(s.audio.mixer_effect_names()).to_string()),
        "audio-mixer-effect-params" => {
            #[derive(Deserialize)]
            struct Request {
                name: Option<String>,
            }
            #[derive(serde::Serialize)]
            #[serde(rename_all = "camelCase")]
            struct ParamWire<'a> {
                name: &'a str,
                description: &'a str,
                units: &'a str,
                display_scale_bits: u32,
                display_exponent_bits: u32,
                min_range_bits: u32,
                max_range_bits: u32,
                default_value_bits: u32,
            }
            let r: Request = serde_json::from_str(request)?;
            let params = s.audio.mixer_effect_params(r.name.as_deref().unwrap_or(""));
            let wire: Option<Vec<ParamWire<'_>>> = params.as_ref().map(|defs| {
                defs.iter()
                    .map(|p| ParamWire {
                        name: &p.name,
                        description: &p.description,
                        units: &p.units,
                        display_scale_bits: p.display_scale.to_bits(),
                        display_exponent_bits: p.display_exponent.to_bits(),
                        min_range_bits: p.min_range.to_bits(),
                        max_range_bits: p.max_range.to_bits(),
                        default_value_bits: p.default_value.to_bits(),
                    })
                    .collect()
            });
            Ok(json!(wire).to_string())
        }
        "audio-mixer-effect-sidechain" => {
            #[derive(Deserialize)]
            struct Request {
                name: Option<String>,
            }
            let r: Request = serde_json::from_str(request)?;
            let ok = s
                .audio
                .mixer_effect_can_be_sidechain_target(r.name.as_deref().unwrap_or(""));
            Ok(json!({ "ok": ok }).to_string())
        }
        // The PluginImporter section the Editor writes into a plug-in's `.meta` that has no
        // platform settings when it writes the file again; "" when the `.meta` has them.
        "plugin-meta-section" => plugin_default_section(request),
        // The importer section the Editor writes into a `.meta` that holds a GUID alone when it
        // writes the file again (its labels set); "" where that is not measured.
        "label-meta-section" => label_meta_section(request),
        "scripted-importers" => set_scripted_importers(request),
        // The importer the Editor gives an asset's extension (its native importer, the
        // DefaultImporter for an extension none declares), and that importer's section of a new
        // asset where it is measured ("" where not): what a `.meta` naming another importer is
        // written with (tests/projects/importerpick labels.*).
        "extension-importer" => extension_importer(request),
        // A texture's importer section at the Editor's defaults, the installed platforms listed:
        // the order and the values of the settings a texture's section lacks.
        "texture-meta-template" => Ok(json!({
            "section": if s.new_meta_measured {
                meta_section(unbound_assets::new_meta::NewImporter::Texture, Path::new("Texture.png"), &s.new_meta.in_3d())
            } else {
                String::new()
            }
        })
        .to_string()),
        // Batch filter for SpriteImports.Imported: returns the subset of texture asset paths
        // whose .meta may need a Single sprite ID (or could not be fast-skipped).
        "textures-needing-sprite-id" => textures_needing_sprite_id(request),
        // The system clipboard's text (`GUIUtility.systemCopyBuffer`).
        "clipboard-get" => crate::clipboard::get(request),
        "clipboard-set" => crate::clipboard::set(request),
        // Lightweight validation tokens for the opt-in Play Mode decoded-document RAM cache.
        "yaml-docs-stamp" => yaml_docs_stamp(s, request),
        "yaml-docs-stamp-valid" => yaml_docs_stamp_valid(s, request),
        other => bail!("unknown native method `{other}`"),
    }
}

/// Returns true when `key` is an absolute filesystem path on POSIX or Windows
/// (`/foo`, `C:\foo`, `C:/foo`, `\\server\share\foo`, `\\?\C:\foo`), as opposed to a
/// Unity project-relative path (`Assets/...`, `Packages/...`), GUID, or prefixed key.
pub(crate) fn is_absolute_filesystem_path(key: &str) -> bool {
    if Path::new(key).is_absolute()
        || key.starts_with('/')
        || (key.starts_with("\\\\") && key.len() > 2)
    {
        return true;
    }
    let bytes = key.as_bytes();
    bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && matches!(bytes[2], b'\\' | b'/')
}

/// Resolves a document key (32-hex GUID, absolute filesystem path, or project-relative
/// asset path) to its file on disk and optional asset GUID.
fn resolve_document_key(db: &AssetDb, key: &str) -> Option<(PathBuf, Option<Guid>)> {
    if let Some(guid) = Guid::parse(key) {
        db.by_guid(guid).map(|a| (a.file.clone(), Some(a.guid)))
    } else if is_absolute_filesystem_path(key) {
        Some((PathBuf::from(key), None))
    } else {
        db.by_path(key).map(|a| (a.file.clone(), Some(a.guid)))
    }
}

/// The expanded documents of a file named by an `Assets/...` path, a 32-hex GUID or an
/// absolute path, encoded for the managed side.
pub fn load_documents(key: &str) -> Result<Vec<u8>> {
    let s = state();
    if let Some((file_id, target)) = unbound_scene::parse_subdoc_key(key) {
        let (file, guid) =
            resolve_document_key(&s.db(), target).with_context(|| format!("no asset {target}"))?;
        if let Some(guid) = guid
            && file.extension().and_then(|e| e.to_str()).is_some_and(|e| {
                unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
            })
        {
            use unbound_scene::PrefabSource;
            let docs = s.loader.prefab(guid, &mut Vec::new())?;
            if let Some(doc) = docs.iter().find(|d| {
                !d.stripped
                    && d.file_id == file_id
                    && unbound_scene::is_standalone_model_subasset_class(d.class_id)
            }) {
                return Ok(unbound_scene::encode_documents(std::slice::from_ref(doc)));
            }
        }
        return Ok(unbound_scene::empty_uyb2());
    }
    if let Some(inner) = key.strip_prefix("offmain:") {
        return load_documents_off_main(s, inner);
    }
    if let Some(guid) = key.strip_prefix("meta:") {
        return load_importer_settings(guid);
    }
    if let Some(bundle) = key.strip_prefix("bundle:") {
        return crate::bundles::documents(bundle);
    }
    // A model or prefab as its postprocessors get it: expanded, without their changes.
    if let Some(guid) = key.strip_prefix("raw:") {
        let guid = Guid::parse(guid).context("bad guid")?;
        let docs = s.loader.prefab_unprocessed(guid)?;
        return Ok(unbound_scene::encode_documents(&docs));
    }
    let (file, guid) =
        resolve_document_key(&s.db(), key).with_context(|| format!("no asset {key}"))?;
    // A model loads as the prefab it imports to.
    if let Some(guid) = guid
        && file.extension().and_then(|e| e.to_str()).is_some_and(|e| {
            unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
        })
    {
        use unbound_scene::PrefabSource;
        let docs = s.loader.prefab(guid, &mut Vec::new())?;
        return Ok(unbound_scene::encode_documents(&docs));
    }
    // A model format Unbound does not import (and no ScriptedImporter takes) fails as such: it
    // is no text asset.
    let asset_path = guid.and_then(|g| s.db().by_guid(g).map(|a| a.path.clone()));
    if let Some(reason) = unbound_assets::model::unsupported_format(&file)
        && effective_scripted_importer(s, asset_path.as_deref(), &file).is_none()
    {
        return Err(anyhow::anyhow!("{}: {reason}", file.display()));
    }
    // A binary asset (TerrainData, NavMeshData, ...) reads by its type trees and caches its
    // encoded YBinary documents in the import cache keyed by source content hash.
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
        && is_binary_asset_file(&file)?
    {
        match load_binary_asset_documents(&s.imports, &file) {
            Ok(encoded) => return Ok(encoded),
            Err(err) if err.is::<NotBinarySerializedFile>() => {}
            Err(err) => return Err(err),
        }
    }
    load_yaml_documents_cached(s, &file)
}

/// Reads up to 64 leading bytes and the file length, retrying `EINTR` and short reads until 64
/// bytes or EOF so binary header probes do not misclassify partial reads.
fn read_header_prefix(file: &Path) -> Result<(u64, [u8; 64], usize)> {
    use std::io::{ErrorKind, Read};
    let mut f = std::fs::File::open(file).with_context(|| format!("reading {}", file.display()))?;
    let size = f
        .metadata()
        .with_context(|| format!("reading {}", file.display()))?
        .len();
    let mut head = [0u8; 64];
    let mut filled = 0;
    while filled < head.len() {
        match f.read(&mut head[filled..]) {
            Ok(0) => break,
            Ok(n) => filled += n,
            Err(e) if e.kind() == ErrorKind::Interrupted => continue,
            Err(e) => return Err(e).with_context(|| format!("reading {}", file.display())),
        }
    }
    Ok((size, head, filled))
}

/// Checks whether `file` starts with a Unity binary SerializedFile header by reading only its
/// leading 64 bytes (avoiding a redundant full-file read on YAML `.asset` files).
pub(crate) fn is_binary_asset_file(file: &Path) -> Result<bool> {
    let (size, head, n) = read_header_prefix(file)?;
    Ok(unbound_assets::serialized::looks_like_binary_header(
        &head[..n],
        size,
    ))
}

/// Marker error returned when a file passed the 64-byte header probe but is not a valid Unity
/// binary `SerializedFile`, allowing callers to fall back to the YAML loader without swallowing
/// genuine binary deserialization errors.
#[derive(Debug)]
pub(crate) struct NotBinarySerializedFile;

impl std::fmt::Display for NotBinarySerializedFile {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("not a binary serialized file")
    }
}

impl std::error::Error for NotBinarySerializedFile {}

/// Raw byte buffer encoded via serde's byte-slice path for fast postcard serialization.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct RawBytes(pub(crate) Vec<u8>);

impl serde::Serialize for RawBytes {
    fn serialize<S: serde::Serializer>(
        &self,
        serializer: S,
    ) -> std::result::Result<S::Ok, S::Error> {
        serializer.serialize_bytes(&self.0)
    }
}

impl<'de> serde::Deserialize<'de> for RawBytes {
    fn deserialize<D: serde::Deserializer<'de>>(
        deserializer: D,
    ) -> std::result::Result<Self, D::Error> {
        struct Visitor;
        impl<'de> serde::de::Visitor<'de> for Visitor {
            type Value = RawBytes;
            fn expecting(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.write_str("byte buffer")
            }
            fn visit_bytes<E: serde::de::Error>(
                self,
                v: &[u8],
            ) -> std::result::Result<Self::Value, E> {
                Ok(RawBytes(v.to_vec()))
            }
            fn visit_byte_buf<E: serde::de::Error>(
                self,
                v: Vec<u8>,
            ) -> std::result::Result<Self::Value, E> {
                Ok(RawBytes(v))
            }
        }
        deserializer.deserialize_byte_buf(Visitor)
    }
}

/// Content-addressed importer caching pre-encoded `YBinary` bytes of binary `.asset` files.
pub(crate) struct BinaryAssetDocsImporter;

impl unbound_assets::Importer for BinaryAssetDocsImporter {
    type Output = RawBytes;
    const KIND: &'static str = "binary-docs";
    const VERSION: u32 = 1;

    fn options_key(&self) -> String {
        format!(
            "uyb{}-docs{}",
            unbound_scene::BINARY_FORMAT_VERSION,
            unbound_assets::serialized::DOCUMENTS_FORMAT_VERSION
        )
    }

    fn is_cache_valid(&self, output: &RawBytes) -> bool {
        output.0.starts_with(unbound_scene::BINARY_MAGIC)
    }

    fn import(&self, source: &Path, bytes: &[u8], _meta: &unbound_yaml::Value) -> Result<RawBytes> {
        if !unbound_assets::serialized::is_binary(bytes) {
            return Err(NotBinarySerializedFile.into());
        }
        let docs = unbound_assets::serialized::documents(bytes)
            .with_context(|| format!("reading {}", source.display()))?;
        Ok(RawBytes(unbound_scene::encode_documents(&docs)))
    }
}

fn load_binary_asset_documents(cache: &AssetCache, file: &Path) -> Result<Vec<u8>> {
    let encoded = cache.get_or_import(&BinaryAssetDocsImporter, file, Path::new(""))?;
    Ok(Arc::try_unwrap(encoded)
        .map(|raw| raw.0)
        .unwrap_or_else(|shared| shared.0.clone()))
}

/// Cache kind for pre-flattened YAML scenes, prefabs, and large `.asset` documents encoded as
/// `YBinary`.
pub(crate) const YAML_DOCS_CACHE_KIND: &str = "yaml-docs";
/// Session-scoped on-disk cache kind for scenes whose prefab/model dependencies invoke active
/// postprocessors or scripted importers; overwritten per file path and validated by
/// `session_nonce` + `postprocess_key` + `root_hash` + dep hashes so zero extra RAM is retained
/// and fresh processes always run first-load postprocessors.
const YAML_DOCS_SESSION_CACHE_KIND: &str = "yaml-docs-session";
/// Bump whenever [`CachedYamlMeta`] layout, flattening output, or invalidation rules change.
const YAML_DOCS_FORMAT_VERSION: u32 = 11;
/// Minimum source file size (in bytes) for caching non-scene YAML files on disk.
pub(crate) const YAML_DOCS_MIN_CACHE_BYTES: u64 = 16 * 1024;

fn next_session_nonce() -> u64 {
    static COUNTER: AtomicU64 = AtomicU64::new(1);
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0u64, |d| d.as_nanos() as u64);
    let seq = COUNTER.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id() as u64;
    let mixed = nanos ^ (pid.wrapping_mul(0x9E37_79B9_7F4A_7C15)) ^ (seq << 32);
    if mixed == 0 { 1 } else { mixed }
}

#[derive(Clone, Serialize, Deserialize)]
pub(crate) struct CachedMaskDep {
    pub(crate) guid: u128,
    pub(crate) path: Option<PathBuf>,
    pub(crate) hash: Option<[u8; 32]>,
}

#[derive(Clone, Serialize, Deserialize)]
pub(crate) enum CachedYamlDep {
    Prefab {
        guid: u128,
        path: PathBuf,
        hash: [u8; 32],
    },
    Model {
        guid: u128,
        path: PathBuf,
        entry_key: String,
        mask_deps: Vec<CachedMaskDep>,
    },
    SessionFile {
        guid: u128,
        path: PathBuf,
        hash: [u8; 32],
        meta_hash: Option<[u8; 32]>,
        scripted_importer: Option<(String, i64)>,
        model_entry_key: Option<String>,
        mask_deps: Vec<CachedMaskDep>,
    },
    Missing {
        guid: u128,
    },
}

/// Fast-read validation metadata stored in the uncompressed header of `yaml-docs` /
/// `yaml-docs-session` blobs (payload is [`RawBytes`]) and reused as the validation token for
/// the opt-in Play Mode decoded-document RAM cache.
#[derive(Clone, Serialize, Deserialize)]
pub(crate) struct CachedYamlMeta {
    pub(crate) root_hash: [u8; 32],
    pub(crate) deps: Vec<CachedYamlDep>,
    /// Present when `deps` includes at least one [`CachedYamlDep::Model`] or
    /// [`CachedYamlDep::SessionFile`]: captures the `ModelImporter` options key and `AssetDb`
    /// fingerprint used when synthesizing prefab documents.
    pub(crate) model_options_key: Option<String>,
    pub(crate) db_fingerprint: Option<[u8; 32]>,
    /// Present for session-scoped entries (`YAML_DOCS_SESSION_CACHE_KIND`).
    pub(crate) session_nonce: Option<u64>,
    /// Monotonic session epoch guarding in-memory import settings, prefab writes, postprocessors,
    /// and scripted importer registrations.
    pub(crate) session_epoch: Option<u64>,
    pub(crate) postprocess_key: Option<String>,
}

fn yaml_docs_session_cache_key(file: &Path) -> String {
    // Canonicalize so the project view symlink path (`<UnboundDir>/View/Assets/...`) and the
    // real project path (`<ProjectRoot>/Assets/...`) share one session cache slot on Cycle 1.
    let canonical = std::fs::canonicalize(file).unwrap_or_else(|_| file.to_path_buf());
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-yaml-docs-session\0");
    hasher.update(&YAML_DOCS_FORMAT_VERSION.to_le_bytes());
    hasher.update(&unbound_scene::BINARY_FORMAT_VERSION.to_le_bytes());
    hasher.update(canonical.to_string_lossy().as_bytes());
    hasher.finalize().to_hex().to_string()
}

fn is_prefab_file(file: &Path) -> bool {
    file.extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("prefab"))
}

pub(crate) fn should_cache_yaml_file(file: &Path) -> bool {
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("unity"))
    {
        return true;
    }
    std::fs::metadata(file).is_ok_and(|m| m.len() >= YAML_DOCS_MIN_CACHE_BYTES)
}

/// Whether `file` may have an on-disk `yaml-docs` cache entry: scenes, files at or above
/// [`YAML_DOCS_MIN_CACHE_BYTES`], and `.prefab` files (whose variants can be small on disk yet
/// expand large base prefabs or models).
pub(crate) fn may_cache_yaml_file(file: &Path) -> bool {
    is_prefab_file(file) || should_cache_yaml_file(file)
}

pub(crate) fn yaml_docs_cache_key(file: &Path, root_hash: &[u8; 32]) -> String {
    yaml_docs_cache_key_with_version_and_identity(
        file,
        root_hash,
        YAML_DOCS_FORMAT_VERSION,
        unbound_source_identity::YAML_SCENE,
    )
}

fn yaml_docs_cache_key_with_version_and_identity(
    file: &Path,
    root_hash: &[u8; 32],
    format_version: u32,
    source_identity: &str,
) -> String {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-yaml-docs\0");
    hasher.update(&unbound_assets::IMPORTER_FORMAT_VERSION.to_le_bytes());
    hasher.update(
        &<unbound_assets::ModelImporter as unbound_assets::Importer>::VERSION.to_le_bytes(),
    );
    hasher.update(&format_version.to_le_bytes());
    hasher.update(&unbound_scene::BINARY_FORMAT_VERSION.to_le_bytes());
    hasher.update(&unbound_assets::serialized::DOCUMENTS_FORMAT_VERSION.to_le_bytes());
    hasher.update(source_identity.as_bytes());
    hasher.update(b"\0");
    hasher.update(unbound_source_identity::ASSET_IMPORTERS.as_bytes());
    hasher.update(b"\0");
    let is_prefab = file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("prefab"));
    hasher.update(&[u8::from(is_prefab)]);
    if is_prefab && let Some(stem) = file.file_stem().and_then(|s| s.to_str()) {
        hasher.update(&(stem.len() as u64).to_le_bytes());
        hasher.update(stem.as_bytes());
    }
    hasher.update(root_hash);
    hasher.finalize().to_hex().to_string()
}

fn collect_model_mask_deps_from_model(
    imports: &AssetCache,
    db: &AssetDb,
    model: &unbound_assets::ImportedModel,
) -> Vec<CachedMaskDep> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for clip in &model.clips {
        if let unbound_assets::model::ClipMask::Asset {
            guid: mask_guid_str,
            ..
        } = &clip.mask
            && let Some(mask_guid) = Guid::parse(mask_guid_str)
            && seen.insert(mask_guid)
        {
            match db.by_guid(mask_guid) {
                Some(mask_asset) => {
                    let hash = imports.content_hash_of(&mask_asset.file).ok();
                    out.push(CachedMaskDep {
                        guid: mask_guid.0,
                        path: Some(mask_asset.file.clone()),
                        hash,
                    });
                }
                None => out.push(CachedMaskDep {
                    guid: mask_guid.0,
                    path: None,
                    hash: None,
                }),
            }
        }
    }
    out
}

fn collect_model_mask_deps(
    s: &RuntimeState,
    db: &AssetDb,
    guid: Guid,
    file: &Path,
    meta_path: &Path,
) -> Option<Vec<CachedMaskDep>> {
    let model = s.models.lock_or_recover().get(guid).or_else(|| {
        s.imports
            .get_or_import(&s.model_importer, file, meta_path)
            .ok()
    })?;
    Some(collect_model_mask_deps_from_model(&s.imports, db, &model))
}

fn mask_deps_valid_with(imports: &AssetCache, db: &AssetDb, mask_deps: &[CachedMaskDep]) -> bool {
    for mask in mask_deps {
        match (&mask.path, db.by_guid(Guid(mask.guid))) {
            (None, None) => {}
            (Some(expected_path), Some(asset)) => {
                if asset.file != *expected_path {
                    return false;
                }
                if imports.content_hash_of(expected_path).ok() != mask.hash {
                    return false;
                }
            }
            _ => return false,
        }
    }
    true
}

fn mask_deps_valid(s: &RuntimeState, db: &AssetDb, mask_deps: &[CachedMaskDep]) -> bool {
    mask_deps_valid_with(&s.imports, db, mask_deps)
}

/// Validates a persistent `yaml-docs` [`CachedYamlMeta`] header outside an active [`RuntimeState`]
/// (used by upfront pre-warming to verify warm cache entries in O(1) without decompressing).
pub(crate) fn cached_yaml_meta_valid_standalone(
    imports: &AssetCache,
    db: &AssetDb,
    model_importer: &unbound_assets::ModelImporter,
    db_fp: &[u8; 32],
    cached: &CachedYamlMeta,
    expected_root_hash: &[u8; 32],
) -> bool {
    if cached.root_hash != *expected_root_hash
        || cached.session_nonce.is_some()
        || cached.session_epoch.is_some()
        || cached.postprocess_key.is_some()
    {
        return false;
    }
    if let Some(expected_opts) = &cached.model_options_key {
        use unbound_assets::Importer;
        if model_importer.options_key() != *expected_opts {
            return false;
        }
    }
    if let Some(expected_fp) = cached.db_fingerprint
        && *db_fp != expected_fp
    {
        return false;
    }
    for dep in &cached.deps {
        match dep {
            CachedYamlDep::Prefab { guid, path, hash } => {
                let Some(asset) = db.by_guid(Guid(*guid)) else {
                    return false;
                };
                if asset.file != *path || asset.importer.as_deref() == Some("ScriptedImporter") {
                    return false;
                }
                if imports.content_hash_of(path).ok().as_ref() != Some(hash) {
                    return false;
                }
            }
            CachedYamlDep::Model {
                guid,
                path,
                entry_key,
                mask_deps,
            } => {
                let Some(asset) = db.by_guid(Guid(*guid)) else {
                    return false;
                };
                if asset.file != *path || asset.importer.as_deref() == Some("ScriptedImporter") {
                    return false;
                }
                let meta_path = PathBuf::from(format!("{}.meta", path.display()));
                if imports
                    .entry_key(model_importer, path, &meta_path)
                    .ok()
                    .as_deref()
                    != Some(entry_key.as_str())
                {
                    return false;
                }
                if !mask_deps_valid_with(imports, db, mask_deps) {
                    return false;
                }
            }
            CachedYamlDep::SessionFile { .. } => return false,
            CachedYamlDep::Missing { guid } => {
                if db.by_guid(Guid(*guid)).is_some() {
                    return false;
                }
            }
        }
    }
    true
}

/// Builds a persistent `yaml-docs` [`CachedYamlMeta`] header outside an active [`RuntimeState`]
/// for upfront pre-warming. Returns `None` if any dependency cannot be persistently cached (e.g.
/// scripted importers or missing prefab markers).
pub(crate) fn build_standalone_yaml_meta(
    imports: &AssetCache,
    db: &AssetDb,
    model_importer: &unbound_assets::ModelImporter,
    db_fp: [u8; 32],
    root_hash: [u8; 32],
    deps: &[Guid],
    is_prefab_missing: impl Fn(Guid) -> bool,
    lookup_model: impl Fn(Guid, &Path, &Path) -> Option<Arc<unbound_assets::ImportedModel>>,
) -> Option<CachedYamlMeta> {
    let mut cached_deps = Vec::with_capacity(deps.len());
    let mut has_model = false;
    for &guid in deps {
        if is_prefab_missing(guid) {
            return None;
        }
        match db.by_guid(guid) {
            None => cached_deps.push(CachedYamlDep::Missing { guid: guid.0 }),
            Some(asset) => {
                if asset.importer.as_deref() == Some("ScriptedImporter") {
                    return None;
                }
                if asset
                    .file
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("prefab"))
                {
                    let hash = imports.content_hash_of(&asset.file).ok()?;
                    cached_deps.push(CachedYamlDep::Prefab {
                        guid: guid.0,
                        path: asset.file.clone(),
                        hash,
                    });
                    continue;
                }
                let is_model = asset
                    .file
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| {
                        unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
                    });
                if is_model {
                    let meta_path = PathBuf::from(format!("{}.meta", asset.file.display()));
                    let entry_key = imports
                        .entry_key(model_importer, &asset.file, &meta_path)
                        .ok()?;
                    let model = lookup_model(guid, &asset.file, &meta_path)?;
                    let mask_deps = collect_model_mask_deps_from_model(imports, db, &model);
                    has_model = true;
                    cached_deps.push(CachedYamlDep::Model {
                        guid: guid.0,
                        path: asset.file.clone(),
                        entry_key,
                        mask_deps,
                    });
                    continue;
                }
                // Non-prefab, non-model dependency (e.g. SpeedTree): leave for session runtime.
                return None;
            }
        }
    }
    use unbound_assets::Importer;
    Some(CachedYamlMeta {
        root_hash,
        deps: cached_deps,
        model_options_key: has_model.then(|| model_importer.options_key()),
        db_fingerprint: has_model.then_some(db_fp),
        session_nonce: None,
        session_epoch: None,
        postprocess_key: None,
    })
}

fn cached_yaml_meta_valid(
    s: &RuntimeState,
    cached: &CachedYamlMeta,
    expected_root_hash: &[u8; 32],
) -> bool {
    if cached.root_hash != *expected_root_hash {
        return false;
    }
    if let Some(nonce) = cached.session_nonce
        && nonce != s.session_nonce
    {
        return false;
    }
    if let Some(epoch) = cached.session_epoch
        && epoch != s.session_yaml_epoch.load(Ordering::Acquire)
    {
        return false;
    }
    if let Some(expected_pp) = &cached.postprocess_key
        && crate::imported_prefabs::postprocessing_key() != *expected_pp
    {
        return false;
    }
    if let Some(expected_opts) = &cached.model_options_key {
        use unbound_assets::Importer;
        if s.model_importer.options_key() != *expected_opts {
            return false;
        }
    }
    if let Some(expected_fp) = cached.db_fingerprint
        && s.db_fingerprint() != expected_fp
    {
        return false;
    }
    cached_yaml_deps_valid(s, &cached.deps, cached.session_nonce.is_some())
}

fn cached_yaml_deps_valid(s: &RuntimeState, deps: &[CachedYamlDep], session_scoped: bool) -> bool {
    if !session_scoped && !deps.is_empty() && crate::imported_prefabs::postprocesses_prefabs() {
        return false;
    }
    let db = s.db();
    for dep in deps {
        match dep {
            CachedYamlDep::Prefab { guid, path, hash } => {
                let Some(asset) = db.by_guid(Guid(*guid)) else {
                    return false;
                };
                if asset.file != *path {
                    return false;
                }
                if effective_scripted_importer(s, Some(&asset.path), &asset.file).is_some() {
                    return false;
                }
                if s.imports.content_hash_of(path).ok().as_ref() != Some(hash) {
                    return false;
                }
            }
            CachedYamlDep::Model {
                guid,
                path,
                entry_key,
                mask_deps,
            } => {
                if !session_scoped && crate::imported_prefabs::postprocesses_file(path) {
                    return false;
                }
                let Some(asset) = db.by_guid(Guid(*guid)) else {
                    return false;
                };
                if asset.file != *path {
                    return false;
                }
                if effective_scripted_importer(s, Some(&asset.path), &asset.file).is_some() {
                    return false;
                }
                let meta_path = PathBuf::from(format!("{}.meta", path.display()));
                if !session_scoped && s.imports.has_settings_override(&meta_path) {
                    return false;
                }
                if s.imports
                    .entry_key(&s.model_importer, path, &meta_path)
                    .ok()
                    .as_deref()
                    != Some(entry_key.as_str())
                {
                    return false;
                }
                if !mask_deps_valid(s, &db, mask_deps) {
                    return false;
                }
            }
            CachedYamlDep::SessionFile {
                guid,
                path,
                hash,
                meta_hash,
                scripted_importer,
                model_entry_key,
                mask_deps,
            } => {
                if !session_scoped {
                    return false;
                }
                let Some(asset) = db.by_guid(Guid(*guid)) else {
                    return false;
                };
                if asset.file != *path {
                    return false;
                }
                if effective_scripted_importer(s, Some(&asset.path), &asset.file)
                    != *scripted_importer
                {
                    return false;
                }
                if s.imports.content_hash_of(path).ok().as_ref() != Some(hash) {
                    return false;
                }
                let meta_path = PathBuf::from(format!("{}.meta", path.display()));
                if s.imports.effective_meta_hash(&meta_path) != *meta_hash {
                    return false;
                }
                if let Some(expected_key) = model_entry_key
                    && s.imports
                        .entry_key(&s.model_importer, path, &meta_path)
                        .ok()
                        .as_deref()
                        != Some(expected_key.as_str())
                {
                    return false;
                }
                if !mask_deps_valid(s, &db, mask_deps) {
                    return false;
                }
            }
            CachedYamlDep::Missing { guid } => {
                if db.by_guid(Guid(*guid)).is_some() {
                    return false;
                }
            }
        }
    }
    true
}

fn build_cacheable_yaml_deps(
    s: &RuntimeState,
    deps: &[Guid],
) -> Option<(Vec<CachedYamlDep>, bool, bool)> {
    let pp_prefabs = crate::imported_prefabs::postprocesses_prefabs();
    let db = s.db();
    let mut out = Vec::with_capacity(deps.len());
    let mut has_model_or_session = false;
    let mut needs_session_scope = false;
    for &guid in deps {
        if s.loader.is_prefab_missing(guid) {
            return None;
        }
        match db.by_guid(guid) {
            None => out.push(CachedYamlDep::Missing { guid: guid.0 }),
            Some(asset) => {
                let scripted_importer =
                    effective_scripted_importer(s, Some(&asset.path), &asset.file);
                let is_scripted = scripted_importer.is_some();
                let is_plain_prefab = asset
                    .file
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("prefab"));
                if is_plain_prefab && !is_scripted && !pp_prefabs {
                    let hash = s.imports.content_hash_of(&asset.file).ok()?;
                    out.push(CachedYamlDep::Prefab {
                        guid: guid.0,
                        path: asset.file.clone(),
                        hash,
                    });
                    continue;
                }
                let is_model = asset
                    .file
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| {
                        unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
                    });
                let meta_path = PathBuf::from(format!("{}.meta", asset.file.display()));
                let has_override = s.imports.has_settings_override(&meta_path);
                if is_model
                    && !is_scripted
                    && !has_override
                    && !crate::imported_prefabs::postprocesses_file(&asset.file)
                {
                    let entry_key = s
                        .imports
                        .entry_key(&s.model_importer, &asset.file, &meta_path)
                        .ok()?;
                    let mask_deps = collect_model_mask_deps(s, &db, guid, &asset.file, &meta_path)?;
                    has_model_or_session = true;
                    out.push(CachedYamlDep::Model {
                        guid: guid.0,
                        path: asset.file.clone(),
                        entry_key,
                        mask_deps,
                    });
                    continue;
                }
                // Postprocessed prefabs/models, in-memory `set_settings` overrides, and
                // scripted-importer prefabs are cached only in the session-scoped on-disk cache
                // (`YAML_DOCS_SESSION_CACHE_KIND`) so persistent `yaml-docs` is never poisoned.
                let hash = s.imports.content_hash_of(&asset.file).ok()?;
                let meta_hash = s.imports.effective_meta_hash(&meta_path);
                let (model_entry_key, mask_deps) = if is_model && !is_scripted {
                    let key = s
                        .imports
                        .entry_key(&s.model_importer, &asset.file, &meta_path)
                        .ok()?;
                    let masks = collect_model_mask_deps(s, &db, guid, &asset.file, &meta_path)?;
                    (Some(key), masks)
                } else {
                    (None, Vec::new())
                };
                has_model_or_session = true;
                needs_session_scope = true;
                out.push(CachedYamlDep::SessionFile {
                    guid: guid.0,
                    path: asset.file.clone(),
                    hash,
                    meta_hash,
                    scripted_importer,
                    model_entry_key,
                    mask_deps,
                });
            }
        }
    }
    Some((out, has_model_or_session, needs_session_scope))
}

fn write_cached_yaml_docs(
    s: &RuntimeState,
    file: &Path,
    cache_key: &str,
    root_hash: [u8; 32],
    deps: &[Guid],
    encoded: &[u8],
) {
    let Some((cached_deps, has_model_or_session, needs_session_scope)) =
        build_cacheable_yaml_deps(s, deps)
    else {
        return;
    };
    use unbound_assets::Importer;
    let (kind, blob_key) = if needs_session_scope {
        (
            YAML_DOCS_SESSION_CACHE_KIND,
            yaml_docs_session_cache_key(file),
        )
    } else {
        (YAML_DOCS_CACHE_KIND, cache_key.to_string())
    };
    let meta = CachedYamlMeta {
        root_hash,
        deps: cached_deps,
        model_options_key: has_model_or_session.then(|| s.model_importer.options_key()),
        db_fingerprint: has_model_or_session.then(|| s.db_fingerprint()),
        session_nonce: needs_session_scope.then_some(s.session_nonce),
        session_epoch: needs_session_scope.then(|| s.session_yaml_epoch.load(Ordering::Acquire)),
        postprocess_key: needs_session_scope.then(crate::imported_prefabs::postprocessing_key),
    };
    let payload = RawBytes(encoded.to_vec());
    if let Err(e) = s
        .imports
        .put_keyed_blob_with_header(kind, &blob_key, &meta, &payload)
    {
        tracing::warn!("cannot cache yaml documents for {}: {e:#}", file.display());
    }
}

fn read_valid_cached_yaml_meta(
    s: &RuntimeState,
    file: &Path,
    root_hash: &[u8; 32],
) -> Option<(CachedYamlMeta, &'static str, String)> {
    let cache_key = may_cache_yaml_file(file).then(|| yaml_docs_cache_key(file, root_hash))?;
    if let Some(meta) = s
        .imports
        .read_header::<CachedYamlMeta>(YAML_DOCS_CACHE_KIND, &cache_key)
        && cached_yaml_meta_valid(s, &meta, root_hash)
    {
        return Some((meta, YAML_DOCS_CACHE_KIND, cache_key));
    }
    let session_key = yaml_docs_session_cache_key(file);
    if let Some(meta) = s
        .imports
        .read_header::<CachedYamlMeta>(YAML_DOCS_SESSION_CACHE_KIND, &session_key)
        && cached_yaml_meta_valid(s, &meta, root_hash)
    {
        return Some((meta, YAML_DOCS_SESSION_CACHE_KIND, session_key));
    }
    None
}

fn yaml_docs_stamp(s: &RuntimeState, request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Request {
        path: String,
    }
    let r: Request = serde_json::from_str(request)?;
    let file = PathBuf::from(&r.path);
    let Ok(root_hash) = s.imports.content_hash_of(&file) else {
        return Ok(json!({ "token": serde_json::Value::Null }).to_string());
    };
    let Some((mut meta, _, _)) = read_valid_cached_yaml_meta(s, &file, &root_hash) else {
        return Ok(json!({ "token": serde_json::Value::Null }).to_string());
    };
    // Tag the returned RAM-cache token with the current session epoch even for persistent blobs
    // so in-memory import settings, prefab writes, postprocessors, or scripted importer updates
    // invalidate cached RAM documents immediately.
    if meta.session_epoch.is_none() {
        meta.session_epoch = Some(s.session_yaml_epoch.load(Ordering::Acquire));
    }
    match serde_json::to_string(&meta) {
        Ok(token) => Ok(json!({ "token": token }).to_string()),
        Err(_) => Ok(json!({ "token": serde_json::Value::Null }).to_string()),
    }
}

fn yaml_docs_stamp_valid(s: &RuntimeState, request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Request {
        path: String,
        token: String,
    }
    let r: Request = serde_json::from_str(request)?;
    let file = PathBuf::from(&r.path);
    let Ok(root_hash) = s.imports.content_hash_of(&file) else {
        return Ok(json!({ "valid": false }).to_string());
    };
    let Ok(meta) = serde_json::from_str::<CachedYamlMeta>(&r.token) else {
        return Ok(json!({ "valid": false }).to_string());
    };
    let valid = cached_yaml_meta_valid(s, &meta, &root_hash);
    Ok(json!({ "valid": valid }).to_string())
}

fn build_prefetched_doc_deps(
    s: &RuntimeState,
    deps: &[Guid],
) -> Option<Vec<crate::scene_prefetch::PrefetchedDocDep>> {
    use crate::scene_prefetch::PrefetchedDocDep;
    let db = s.db();
    let mut out = Vec::with_capacity(deps.len());
    for &guid in deps {
        if s.loader.is_prefab_missing(guid) {
            return None;
        }
        match db.by_guid(guid) {
            None => out.push(PrefetchedDocDep::Missing { guid }),
            Some(asset) => {
                if crate::imported_prefabs::postprocesses_file(&asset.file) {
                    return None;
                }
                let hash = s.imports.content_hash_of(&asset.file).ok()?;
                let meta_path = PathBuf::from(format!("{}.meta", asset.file.display()));
                let meta_hash = s.imports.effective_meta_hash(&meta_path);
                let was_scripted =
                    effective_scripted_importer(s, Some(&asset.path), &asset.file).is_some();
                out.push(PrefetchedDocDep::File {
                    guid,
                    path: asset.file.clone(),
                    hash,
                    meta_hash,
                    was_scripted,
                });
            }
        }
    }
    Some(out)
}

fn prefetched_doc_deps_valid(
    s: &RuntimeState,
    deps: &[crate::scene_prefetch::PrefetchedDocDep],
) -> bool {
    use crate::scene_prefetch::PrefetchedDocDep;
    let db = s.db();
    for dep in deps {
        match dep {
            PrefetchedDocDep::File {
                guid,
                path,
                hash,
                meta_hash,
                was_scripted,
            } => {
                if crate::imported_prefabs::postprocesses_file(path) {
                    return false;
                }
                let Some(asset) = db.by_guid(*guid) else {
                    return false;
                };
                if asset.file != *path {
                    return false;
                }
                if effective_scripted_importer(s, Some(&asset.path), &asset.file).is_some()
                    != *was_scripted
                {
                    return false;
                }
                if s.imports.content_hash_of(path).ok().as_ref() != Some(hash) {
                    return false;
                }
                let meta_path = PathBuf::from(format!("{}.meta", path.display()));
                if s.imports.effective_meta_hash(&meta_path) != *meta_hash {
                    return false;
                }
            }
            PrefetchedDocDep::Missing { guid } => {
                if db.by_guid(*guid).is_some() {
                    return false;
                }
            }
        }
    }
    true
}

fn can_expand_prefab_off_main(s: &RuntimeState, guid: Guid, file: &Path) -> bool {
    if crate::imported_prefabs::postprocesses_file(file) {
        return false;
    }
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("prefab"))
        && crate::imported_prefabs::preprocesses_prefabs()
        && !crate::imported_prefabs::is_prefab_preprocessed(guid)
    {
        return false;
    }
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("st") || e.eq_ignore_ascii_case("spm"))
    {
        return false;
    }
    let asset_path = s.db().by_guid(guid).map(|a| a.path.clone());
    if effective_scripted_importer(s, asset_path.as_deref(), file).is_some() {
        return false;
    }
    true
}

fn prefetch_yaml_document(
    s: &RuntimeState,
    generation: u64,
    cancel: &crate::scene_prefetch::CancelToken,
    file: &Path,
) {
    use crate::scene_prefetch::{PrefetchedDocDep, PrefetchedDocs};
    if cancel.is_cancelled() {
        return;
    }
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
        && is_binary_asset_file(file).unwrap_or(false)
    {
        let _ = load_binary_asset_documents(&s.imports, file);
        return;
    }
    let Ok(root_hash) = s.imports.content_hash_of(file) else {
        return;
    };
    let cache_key = may_cache_yaml_file(file).then(|| yaml_docs_cache_key(file, &root_hash));
    if let Some(key) = &cache_key
        && let Some(meta) = s
            .imports
            .read_header::<CachedYamlMeta>(YAML_DOCS_CACHE_KIND, key)
        && cached_yaml_meta_valid(s, &meta, &root_hash)
        && let Ok(encoded) = s.imports.get_blob::<RawBytes>(YAML_DOCS_CACHE_KIND, key)
        && encoded.0.starts_with(unbound_scene::BINARY_MAGIC)
    {
        let mut deps = Vec::with_capacity(meta.deps.len());
        let mut deps_ok = true;
        for dep in meta.deps {
            match dep {
                CachedYamlDep::Prefab { guid, path, hash } => {
                    let meta_path = PathBuf::from(format!("{}.meta", path.display()));
                    let meta_hash = s.imports.effective_meta_hash(&meta_path);
                    deps.push(PrefetchedDocDep::File {
                        guid: Guid(guid),
                        path,
                        hash,
                        meta_hash,
                        was_scripted: false,
                    });
                }
                CachedYamlDep::Model { guid, path, .. } => {
                    let Ok(hash) = s.imports.content_hash_of(&path) else {
                        deps_ok = false;
                        break;
                    };
                    let meta_path = PathBuf::from(format!("{}.meta", path.display()));
                    let meta_hash = s.imports.effective_meta_hash(&meta_path);
                    deps.push(PrefetchedDocDep::File {
                        guid: Guid(guid),
                        path,
                        hash,
                        meta_hash,
                        was_scripted: false,
                    });
                }
                CachedYamlDep::SessionFile {
                    guid,
                    path,
                    hash,
                    meta_hash,
                    scripted_importer,
                    ..
                } => deps.push(PrefetchedDocDep::File {
                    guid: Guid(guid),
                    path,
                    hash,
                    meta_hash,
                    was_scripted: scripted_importer.is_some(),
                }),
                CachedYamlDep::Missing { guid } => {
                    deps.push(PrefetchedDocDep::Missing { guid: Guid(guid) });
                }
            }
        }
        if deps_ok {
            s.scene_prefetch.lock_or_recover().insert_documents(
                generation,
                file.to_path_buf(),
                root_hash,
                PrefetchedDocs {
                    bytes: encoded.0,
                    deps,
                },
            );
            return;
        }
    }
    let Ok(Some((docs, deps))) = s
        .loader
        .try_load_with_deps_off_main(file, &|dep_guid, dep_file| {
            can_expand_prefab_off_main(s, dep_guid, dep_file)
        })
    else {
        return;
    };
    if cancel.is_cancelled() {
        return;
    }
    let encoded = unbound_scene::encode_documents(&docs);
    if let Some(key) = &cache_key
        && !docs.is_empty()
    {
        write_cached_yaml_docs(s, file, key, root_hash, &deps, &encoded);
    }
    if let Some(prefetched_deps) = build_prefetched_doc_deps(s, &deps) {
        s.scene_prefetch.lock_or_recover().insert_documents(
            generation,
            file.to_path_buf(),
            root_hash,
            PrefetchedDocs {
                bytes: encoded,
                deps: prefetched_deps,
            },
        );
    }
}

fn prefetch_audio_clip(
    s: &RuntimeState,
    generation: u64,
    cancel: &crate::scene_prefetch::CancelToken,
    importer: &AudioImporter,
    file: &Path,
    meta: &Path,
) {
    if cancel.is_cancelled() {
        return;
    }
    let Ok(Some((entry_key, imported))) =
        s.imports
            .get_or_import_if_absent(importer, file, meta, true, |key| {
                s.scene_prefetch.lock_or_recover().contains_audio_pcm(key)
            })
    else {
        return;
    };
    if cancel.is_cancelled() {
        return;
    }
    let info = audio_clip_info_from_imported(&imported);
    s.audio_meta
        .lock_or_recover()
        .insert(entry_key.clone(), info);
    let samples = match Arc::try_unwrap(imported) {
        Ok(owned) => owned.samples,
        Err(shared) => shared.samples.clone(),
    };
    let pcm = crate::audio::mixer::prepare_clip_pcm(samples);
    s.scene_prefetch
        .lock_or_recover()
        .insert_audio_pcm(generation, entry_key, pcm);
}

/// Pure-native background prefetching of a scene's flattened YAML documents and transitively
/// referenced textures (including uncompressed mips), sprite atlas pages, large YAML assets, and
/// audio clips. Returns `(generation, preload_guids, warm_prefabs)`:
/// - `preload_guids`: leaf-first ordered list of referenced asset GUIDs for main-thread preload
///   (excluding scene-only `PrefabInstance` prefabs that are expanded inline by `unbound-scene`).
/// - `warm_prefabs`: uncached `m_SourcePrefab` GUIDs requiring a main-thread callback before the
///   scene can be expanded off the main thread.
fn prefetch_scene_assets(
    s: &RuntimeState,
    key: &str,
    pack_atlases: bool,
) -> Result<(u64, Vec<String>, Vec<String>)> {
    if key.starts_with("meta:") || key.starts_with("bundle:") || key.starts_with("raw:") {
        return Ok((0, Vec::new(), Vec::new()));
    }
    let db = s.db();
    let Some((scene_file, _)) = resolve_document_key(&db, key) else {
        return Ok((0, Vec::new(), Vec::new()));
    };
    if !scene_file.exists() {
        return Ok((0, Vec::new(), Vec::new()));
    }
    let (generation, cancel) = s
        .scene_prefetch
        .lock_or_recover()
        .begin_generation_with_token();
    let discovered = crate::scene_prefetch::discover_referenced_guids_from_roots_with_options(
        std::slice::from_ref(&scene_file),
        Some(&s.yaml_guid_cache),
        true,
        pack_atlases,
        |g| db.by_guid(g).map(|a| a.file.clone()),
    );

    let loaded_textures: HashSet<Guid> = s.textures.read_or_recover().keys().copied().collect();
    let loaded_audio: HashSet<Guid> = s.loaded_audio_guids.lock_or_recover().clone();
    let loaded_models: HashSet<Guid> = s.models.lock_or_recover().entries.keys().copied().collect();
    let mut texture_assets = Vec::new();
    let mut audio_assets = Vec::new();
    let mut model_assets = Vec::new();
    let mut large_yaml_files = Vec::new();
    let mut seen_yaml = HashSet::new();
    seen_yaml.insert(scene_file.clone());
    let mut preload_entries: Vec<(u8, String)> = Vec::new();
    let mut warm_prefab_entries: Vec<(u8, String)> = Vec::new();

    for &guid in &discovered.all {
        let Some(asset) = db.by_guid(guid) else {
            continue;
        };
        let kind = asset_kind(&asset.path);
        let is_scripted = effective_scripted_importer(s, Some(&asset.path), &asset.file).is_some();
        if discovered.source_prefabs.contains(&guid)
            && !s.loader.is_prefab_cached(guid)
            && !can_expand_prefab_off_main(s, guid, &asset.file)
        {
            let order = if kind == "prefab" { 1u8 } else { 0u8 };
            warm_prefab_entries.push((order, format!("{guid}")));
        }
        if asset.file != scene_file && asset.file.is_file() {
            let ext = path_extension(&asset.path);
            let tier = if is_scripted {
                Some(if ext == "shadersubgraph" { 1u8 } else { 2u8 })
            } else {
                match kind {
                    "texture" | "audio" | "font" | "text" | "model" | "compute" | "video"
                    | "raytrace" | "speedtree" => Some(0u8),
                    "shader" => Some(1u8),
                    "vfx" => Some(2u8),
                    "uss" | "tss" | "uxml" => Some(3u8),
                    "yaml" => Some(if ext == "mat" { 3u8 } else { 4u8 }),
                    // Scene-embedded PrefabInstance sources are expanded inline by unbound-scene
                    // and never loaded as standalone managed LoadedFile assets unless also
                    // referenced by a direct asset/component field.
                    "prefab" if discovered.direct.contains(&guid) => Some(5u8),
                    _ => None,
                }
            };
            if let Some(tier) = tier {
                preload_entries.push((tier, format!("{guid}")));
            }
        }
        match kind {
            "texture" => {
                if !loaded_textures.contains(&guid) && !is_scripted {
                    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                    texture_assets.push((asset.file.clone(), meta));
                }
            }
            "audio" => {
                if !loaded_audio.contains(&guid) {
                    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                    audio_assets.push((asset.file.clone(), meta));
                }
            }
            "model" => {
                if !loaded_models.contains(&guid) && !is_scripted {
                    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                    model_assets.push((asset.file.clone(), meta));
                }
            }
            "yaml" => {
                if large_yaml_files.len() < 64
                    && seen_yaml.insert(asset.file.clone())
                    && should_cache_yaml_file(&asset.file)
                {
                    large_yaml_files.push(asset.file.clone());
                }
            }
            "prefab" if discovered.direct.contains(&guid) && !pack_atlases => {
                if large_yaml_files.len() < 64
                    && seen_yaml.insert(asset.file.clone())
                    && should_cache_yaml_file(&asset.file)
                {
                    large_yaml_files.push(asset.file.clone());
                }
            }
            _ => {}
        }
    }
    preload_entries.sort_by_key(|(tier, _)| *tier);
    let preload_guids: Vec<String> = preload_entries.into_iter().map(|(_, g)| g).collect();
    warm_prefab_entries.sort_by_key(|(order, _)| *order);
    let warm_prefabs: Vec<String> = warm_prefab_entries.into_iter().map(|(_, g)| g).collect();

    let discovered_set: HashSet<Guid> = discovered.all.iter().copied().collect();
    let referenced_atlases: Vec<Guid> = if (pack_atlases || s.atlases.read_or_recover().is_some())
        && has_any_play_mode_atlases(s)
    {
        with_atlas_index(s, |idx| idx.referenced_by(&discovered_set))
    } else {
        Vec::new()
    };

    prefetch_discovered_batch(
        s,
        generation,
        &cancel,
        Some(&scene_file),
        &large_yaml_files,
        &texture_assets,
        &audio_assets,
        &model_assets,
        &referenced_atlases,
        &discovered_set,
        pack_atlases,
    );
    Ok((generation, preload_guids, warm_prefabs))
}

fn has_any_play_mode_atlases(s: &RuntimeState) -> bool {
    s.play_mode_atlases
        .as_ref()
        .is_some_and(|a| !a.paths.is_empty())
        || s.atlas_index
            .read_or_recover()
            .as_ref()
            .is_some_and(|idx| !idx.atlases.is_empty())
}

struct CollectedPrefetchBatch {
    texture_assets: Vec<(PathBuf, PathBuf)>,
    audio_assets: Vec<(PathBuf, PathBuf)>,
    model_assets: Vec<(PathBuf, PathBuf)>,
    referenced_atlases: Vec<Guid>,
    all_guids: HashSet<Guid>,
}

/// Discovers unloaded textures, audio clips, models, and sprite atlases transitively reachable
/// from `raw_guids`. Returns `None` when fewer than two assets and no unpacked atlases need work.
fn collect_prefetch_assets(
    s: &RuntimeState,
    raw_guids: &[String],
) -> Option<CollectedPrefetchBatch> {
    if raw_guids.is_empty() {
        return None;
    }
    let db = s.db();
    let check_atlases = has_any_play_mode_atlases(s);
    let mut yaml_roots: Vec<PathBuf> = Vec::new();
    let mut cand_textures: Vec<Guid> = Vec::new();
    let mut cand_audio: Vec<Guid> = Vec::new();
    let mut cand_models: Vec<Guid> = Vec::new();
    let mut seen_candidates: rustc_hash::FxHashSet<Guid> = rustc_hash::FxHashSet::default();
    let mut all_guids: HashSet<Guid> = if check_atlases {
        HashSet::with_capacity(raw_guids.len())
    } else {
        HashSet::new()
    };

    // Pure in-memory classification by extension: no `stat()`, no `.meta` reads, and no cloning of
    // `s.textures`/`s.loaded_audio_guids`/`s.models`.
    let mut classify_candidate = |guid: Guid, mut collect_yaml_roots: Option<&mut Vec<PathBuf>>| {
        if check_atlases {
            all_guids.insert(guid);
        }
        let Some(asset) = db.by_guid(guid) else {
            return;
        };
        if asset.is_folder {
            return;
        }
        match asset_kind(&asset.path) {
            "texture" => {
                if seen_candidates.insert(guid) {
                    cand_textures.push(guid);
                }
            }
            "audio" => {
                if seen_candidates.insert(guid) {
                    cand_audio.push(guid);
                }
            }
            "model" => {
                if seen_candidates.insert(guid) {
                    cand_models.push(guid);
                }
            }
            _ => {
                if let Some(roots) = collect_yaml_roots.as_deref_mut()
                    && crate::scene_prefetch::is_scannable_yaml_extension(&asset.file)
                {
                    roots.push(asset.file.clone());
                }
            }
        }
    };

    for raw in raw_guids {
        if let Some(guid) = Guid::parse(raw) {
            classify_candidate(guid, Some(&mut yaml_roots));
        }
    }

    if !yaml_roots.is_empty() {
        let discovered = crate::scene_prefetch::discover_referenced_guids_from_roots_cached(
            &yaml_roots,
            Some(&s.yaml_guid_cache),
            false,
            |g| db.by_guid(g).map(|a| a.file.clone()),
        );
        for guid in discovered.all {
            classify_candidate(guid, None);
        }
    }

    // Filter out already-loaded assets under a single short lock per category (no HashSet cloning),
    // and only stat / check `effective_scripted_importer` on actually unloaded texture/model/audio files.
    let mut texture_assets: Vec<(PathBuf, PathBuf)> = Vec::new();
    if !cand_textures.is_empty() {
        let unloaded: Vec<Guid> = {
            let loaded = s.textures.read_or_recover();
            cand_textures
                .into_iter()
                .filter(|g| !loaded.contains_key(g))
                .collect()
        };
        for guid in unloaded {
            if let Some(asset) = db.by_guid(guid)
                && asset.file.is_file()
                && effective_scripted_importer(s, Some(&asset.path), &asset.file).is_none()
            {
                let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                texture_assets.push((asset.file.clone(), meta));
            }
        }
    }

    let mut audio_assets: Vec<(PathBuf, PathBuf)> = Vec::new();
    if !cand_audio.is_empty() {
        let unloaded: Vec<Guid> = {
            let loaded = s.loaded_audio_guids.lock_or_recover();
            cand_audio
                .into_iter()
                .filter(|g| !loaded.contains(g))
                .collect()
        };
        for guid in unloaded {
            if let Some(asset) = db.by_guid(guid)
                && asset.file.is_file()
            {
                let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                audio_assets.push((asset.file.clone(), meta));
            }
        }
    }

    let mut model_assets: Vec<(PathBuf, PathBuf)> = Vec::new();
    if !cand_models.is_empty() {
        let unloaded: Vec<Guid> = {
            let loaded = s.models.lock_or_recover();
            cand_models
                .into_iter()
                .filter(|g| !loaded.entries.contains_key(g))
                .collect()
        };
        for guid in unloaded {
            if let Some(asset) = db.by_guid(guid)
                && asset.file.is_file()
                && effective_scripted_importer(s, Some(&asset.path), &asset.file).is_none()
            {
                let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
                model_assets.push((asset.file.clone(), meta));
            }
        }
    }

    let referenced_atlases: Vec<Guid> = if check_atlases && !all_guids.is_empty() {
        with_atlas_index(s, |idx| idx.referenced_by(&all_guids))
    } else {
        Vec::new()
    };
    let has_unpacked_atlas = if referenced_atlases.is_empty() {
        false
    } else {
        let guard = s.atlases.read_or_recover();
        let cancelled = guard.as_ref().is_some_and(|set| set.cancelled.is_some());
        !cancelled
            && referenced_atlases
                .iter()
                .any(|g| !guard.as_ref().is_some_and(|set| set.is_resolved(*g)))
    };

    if texture_assets.len() + audio_assets.len() + model_assets.len() <= 1 && !has_unpacked_atlas {
        return None;
    }

    Some(CollectedPrefetchBatch {
        texture_assets,
        audio_assets,
        model_assets,
        referenced_atlases,
        all_guids,
    })
}

/// Pure-native parallel prefetch of transitively referenced textures, audio clips, and sprite
/// atlases reachable from one or more root asset GUIDs (`Resources.Load`, `Resources.LoadAll`,
/// or top-level prefab / ScriptableObject loads). Returns `0` immediately when fewer than two
/// textures/audio assets and no unpacked atlases are discovered, avoiding thread-pool overhead on
/// small or already-loaded assets.
#[cfg_attr(not(test), allow(dead_code))]
fn prefetch_assets_by_guids(s: &RuntimeState, raw_guids: &[String]) -> Result<u64> {
    let Some(batch) = collect_prefetch_assets(s, raw_guids) else {
        return Ok(0);
    };

    let (generation, cancel) = s
        .scene_prefetch
        .lock_or_recover()
        .begin_generation_with_token();
    prefetch_discovered_batch(
        s,
        generation,
        &cancel,
        None,
        &[],
        &batch.texture_assets,
        &batch.audio_assets,
        &batch.model_assets,
        &batch.referenced_atlases,
        &batch.all_guids,
        true,
    );
    Ok(generation)
}

/// Non-blocking variant of [`prefetch_assets_by_guids`] for runtime `assets-prefetch` calls:
/// returns a generation handle immediately while discovery and parallel asset pre-warming run on
/// `prefetch_pool()` concurrently with main-thread YAML decoding and `ObjectGraphBuilder`.
fn prefetch_assets_by_guids_async(s: &'static RuntimeState, raw_guids: Vec<String>) -> u64 {
    if raw_guids.is_empty() {
        return 0;
    }
    struct AsyncFinishGuard {
        state: &'static RuntimeState,
        generation: u64,
        armed: bool,
    }
    impl Drop for AsyncFinishGuard {
        fn drop(&mut self) {
            if self.armed {
                self.state
                    .scene_prefetch
                    .lock_or_recover()
                    .finish_generation(self.generation);
            }
        }
    }
    let (generation, cancel) = s
        .scene_prefetch
        .lock_or_recover()
        .begin_generation_with_token();
    crate::scene_prefetch::prefetch_pool().spawn(move || {
        let mut guard = AsyncFinishGuard {
            state: s,
            generation,
            armed: true,
        };
        if cancel.is_cancelled() {
            return;
        }
        let Some(batch) = collect_prefetch_assets(s, &raw_guids) else {
            return;
        };
        if cancel.is_cancelled() {
            return;
        }
        guard.armed = false;
        prefetch_discovered_batch(
            s,
            generation,
            &cancel,
            None,
            &[],
            &batch.texture_assets,
            &batch.audio_assets,
            &batch.model_assets,
            &batch.referenced_atlases,
            &batch.all_guids,
            true,
        );
    });
    generation
}

/// Runs parallel native pre-warming for a scene or asset load batch on `prefetch_pool()`.
#[allow(clippy::too_many_arguments)]
fn prefetch_discovered_batch(
    s: &RuntimeState,
    generation: u64,
    cancel: &crate::scene_prefetch::CancelToken,
    scene_file: Option<&Path>,
    large_yaml_files: &[PathBuf],
    texture_assets: &[(PathBuf, PathBuf)],
    audio_assets: &[(PathBuf, PathBuf)],
    model_assets: &[(PathBuf, PathBuf)],
    referenced_atlases: &[Guid],
    discovered_set: &HashSet<Guid>,
    pack_atlases: bool,
) {
    use rayon::prelude::*;
    struct FinishGuard<'a> {
        state: &'a RuntimeState,
        generation: u64,
    }
    impl Drop for FinishGuard<'_> {
        fn drop(&mut self) {
            self.state
                .scene_prefetch
                .lock_or_recover()
                .finish_generation(self.generation);
        }
    }
    let _finish_guard = FinishGuard {
        state: s,
        generation,
    };

    let tex_importer = texture_importer(s);
    let aud_importer = s.audio_importer.read_or_recover().clone();
    let gpu_bc = GPU_BC.load(std::sync::atomic::Ordering::Relaxed);

    crate::scene_prefetch::prefetch_pool().install(|| {
        rayon::scope(|scope| {
            if let Some(scene_file) = scene_file {
                scope.spawn(|_| {
                    prefetch_yaml_document(s, generation, cancel, scene_file);
                });
            }
            if !audio_assets.is_empty() {
                scope.spawn(|_| {
                    audio_assets.par_iter().for_each(|(file, meta)| {
                        prefetch_audio_clip(s, generation, cancel, &aud_importer, file, meta);
                    });
                });
            }
            if !model_assets.is_empty() {
                scope.spawn(|_| {
                    model_assets.par_iter().for_each(|(file, meta)| {
                        if cancel.is_cancelled() {
                            return;
                        }
                        let _ = s.imports.warm_disk_cache(&s.model_importer, file, meta);
                    });
                });
            }
            if !large_yaml_files.is_empty() {
                scope.spawn(|_| {
                    large_yaml_files.par_iter().for_each(|file| {
                        prefetch_yaml_document(s, generation, cancel, file);
                    });
                });
            }
            if !referenced_atlases.is_empty() {
                scope.spawn(|_| {
                    if cancel.is_cancelled() {
                        return;
                    }
                    if pack_atlases {
                        ensure_play_mode_atlases_inner(s, referenced_atlases, false);
                        if cancel.is_cancelled() {
                            return;
                        }
                    }
                    let mut atlas_page_blobs = Vec::new();
                    {
                        let atlas_guard = s.atlases.read_or_recover();
                        let loaded_blobs = s.loaded_atlas_blobs.read_or_recover();
                        if let Some(set) = atlas_guard.as_ref() {
                            let discovered_u128: HashSet<u128> =
                                discovered_set.iter().map(|g| g.0).collect();
                            let ref_set: HashSet<Guid> =
                                referenced_atlases.iter().copied().collect();
                            let mut seen_blobs = HashSet::new();
                            for (atlas_guid, atlas) in &set.atlases {
                                if !ref_set.contains(atlas_guid) {
                                    continue;
                                }
                                let whole_atlas = discovered_u128.contains(&atlas_guid.0);
                                if whole_atlas {
                                    for page in &atlas.pages {
                                        if !loaded_blobs.contains(&page.blob)
                                            && seen_blobs.insert(page.blob.clone())
                                        {
                                            atlas_page_blobs.push(page.blob.clone());
                                        }
                                        for sec in &page.secondary {
                                            if !loaded_blobs.contains(&sec.blob)
                                                && seen_blobs.insert(sec.blob.clone())
                                            {
                                                atlas_page_blobs.push(sec.blob.clone());
                                            }
                                        }
                                    }
                                } else {
                                    for sprite in &atlas.sprites {
                                        if !discovered_u128.contains(&sprite.texture) {
                                            continue;
                                        }
                                        if let Some(page) = atlas.pages.get(sprite.page as usize) {
                                            if !loaded_blobs.contains(&page.blob)
                                                && seen_blobs.insert(page.blob.clone())
                                            {
                                                atlas_page_blobs.push(page.blob.clone());
                                            }
                                            for prop in &sprite.secondary {
                                                if let Some(sec) = page
                                                    .secondary
                                                    .iter()
                                                    .find(|sec| &sec.property == prop)
                                                    && !loaded_blobs.contains(&sec.blob)
                                                    && seen_blobs.insert(sec.blob.clone())
                                                {
                                                    atlas_page_blobs.push(sec.blob.clone());
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    atlas_page_blobs.par_iter().for_each(|blob| {
                        if cancel.is_cancelled() {
                            return;
                        }
                        if s.scene_prefetch.lock_or_recover().contains_atlas_page(blob) {
                            return;
                        }
                        if let Ok(mut tex) = crate::sprite_atlases::load_page(&s.imports, blob) {
                            if texture_needs_cpu_mips(&tex, gpu_bc) {
                                let _ = tex.ensure_mips(&s.imports);
                            }
                            s.scene_prefetch.lock_or_recover().insert_atlas_page(
                                generation,
                                blob.clone(),
                                tex,
                            );
                        }
                    });
                });
            }
            if !texture_assets.is_empty() {
                scope.spawn(|_| {
                    texture_assets.par_iter().for_each(|(file, meta)| {
                        if cancel.is_cancelled() {
                            return;
                        }
                        let Ok(Some((entry_key, texture))) = s.imports.get_or_import_if_absent(
                            &tex_importer,
                            file,
                            meta,
                            false,
                            |key| s.scene_prefetch.lock_or_recover().contains_texture(key),
                        ) else {
                            return;
                        };
                        if cancel.is_cancelled() {
                            return;
                        }
                        let mut owned =
                            Arc::try_unwrap(texture).unwrap_or_else(|shared| (*shared).clone());
                        if texture_needs_cpu_mips(&owned, gpu_bc) {
                            let _ = owned.ensure_mips(&s.imports);
                        }
                        s.scene_prefetch
                            .lock_or_recover()
                            .insert_texture(generation, entry_key, owned);
                    });
                });
            }
        });
    });

    if !cancel.is_cancelled() {
        const ASSET_BATCH_SAVE_THRESHOLD: usize = 64;
        if scene_file.is_some() || s.imports.dirty_updates() >= ASSET_BATCH_SAVE_THRESHOLD {
            if let Err(e) = s.imports.save() {
                tracing::warn!("cannot save the import cache index after prefetch: {e:#}");
            }
        }
        let mut audio_meta = s.audio_meta.lock_or_recover();
        if scene_file.is_some() || audio_meta.dirty_updates() >= ASSET_BATCH_SAVE_THRESHOLD {
            if let Err(e) = audio_meta.save() {
                tracing::warn!("cannot save the audio metadata cache after prefetch: {e:#}");
            }
        }
    }
}

/// Whether `upload_imported` will require CPU mip pixel buffers (`ensure_mips`) for `texture`.
fn texture_needs_cpu_mips(
    texture: &unbound_assets::texture::ImportedTexture,
    gpu_bc: bool,
) -> bool {
    if let Some(blocks) = &texture.blocks {
        if blocks.format.is_eac() {
            return true;
        }
        if blocks.format.is_bc()
            || blocks.format.is_astc()
            || (blocks.format.is_etc()
                && blocks.format != unbound_assets::texture::BlockFormat::Etc2Rgba1)
        {
            return false;
        }
    }
    !(gpu_bc && texture.bc7.is_some())
}

/// Loads encoded `YBinary` documents for a YAML scene/asset without invoking any main-thread
/// managed callbacks. Returns an empty buffer when a main-thread callback is still required.
fn load_documents_off_main(s: &RuntimeState, key: &str) -> Result<Vec<u8>> {
    if key.starts_with("meta:") || key.starts_with("bundle:") || key.starts_with("raw:") {
        return Ok(Vec::new());
    }
    let db = s.db();
    let Some((file, _)) = resolve_document_key(&db, key) else {
        return Ok(Vec::new());
    };
    if !file.is_file() {
        return Ok(Vec::new());
    }
    if file.extension().and_then(|e| e.to_str()).is_some_and(|e| {
        unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
    }) {
        return Ok(Vec::new());
    }
    if file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
        && is_binary_asset_file(&file).unwrap_or(true)
    {
        return Ok(Vec::new());
    }
    Ok(load_yaml_documents_cached_inner(s, &file, true)?.unwrap_or_default())
}

fn load_yaml_documents_cached(s: &RuntimeState, file: &Path) -> Result<Vec<u8>> {
    Ok(load_yaml_documents_cached_inner(s, file, false)?.unwrap_or_default())
}

fn load_yaml_documents_cached_inner(
    s: &RuntimeState,
    file: &Path,
    off_main: bool,
) -> Result<Option<Vec<u8>>> {
    let may_cache = may_cache_yaml_file(file);
    let root_hash = may_cache
        .then(|| s.imports.content_hash_of(file).ok())
        .flatten();
    if let Some(root_hash) = root_hash
        && let Some(prefetched) = s
            .scene_prefetch
            .lock_or_recover()
            .take_documents(file, &root_hash)
        && prefetched_doc_deps_valid(s, &prefetched.deps)
    {
        if crate::imported_prefabs::preprocesses_prefabs() {
            if off_main {
                let any_pending = prefetched.deps.iter().any(|dep| {
                    matches!(
                        dep,
                        crate::scene_prefetch::PrefetchedDocDep::File { guid, path, .. }
                            if path
                                .extension()
                                .is_some_and(|e| e.eq_ignore_ascii_case("prefab"))
                                && !crate::imported_prefabs::is_prefab_preprocessed(*guid)
                    )
                });
                if any_pending {
                    return Ok(None);
                }
            } else {
                for dep in &prefetched.deps {
                    if let crate::scene_prefetch::PrefetchedDocDep::File { guid, path, .. } = dep
                        && path
                            .extension()
                            .is_some_and(|e| e.eq_ignore_ascii_case("prefab"))
                    {
                        crate::imported_prefabs::preprocess_prefab_if_needed(*guid);
                    }
                }
            }
        }
        return Ok(Some(prefetched.bytes));
    }
    if let Some(rh) = root_hash
        && let Some((meta, kind, blob_key)) = read_valid_cached_yaml_meta(s, file, &rh)
        && let Ok(encoded) = s.imports.get_blob::<RawBytes>(kind, &blob_key)
        && encoded.0.starts_with(unbound_scene::BINARY_MAGIC)
    {
        if crate::imported_prefabs::preprocesses_prefabs() {
            if off_main {
                let any_pending = meta.deps.iter().any(|dep| {
                    matches!(dep, CachedYamlDep::Prefab { guid, .. }
                        if !crate::imported_prefabs::is_prefab_preprocessed(Guid(*guid)))
                });
                if any_pending {
                    return Ok(None);
                }
            } else {
                for dep in &meta.deps {
                    if let CachedYamlDep::Prefab { guid, .. } = dep {
                        crate::imported_prefabs::preprocess_prefab_if_needed(Guid(*guid));
                    }
                }
            }
        }
        return Ok(Some(encoded.0));
    }
    let (docs, deps) = if off_main {
        let Some(pair) = s
            .loader
            .try_load_with_deps_off_main(file, &|dep_guid, dep_file| {
                can_expand_prefab_off_main(s, dep_guid, dep_file)
            })?
        else {
            return Ok(None);
        };
        pair
    } else {
        s.loader.load_with_deps(file)?
    };
    let encoded = unbound_scene::encode_documents(&docs);
    if may_cache
        && !docs.is_empty()
        && let Some(rh) = root_hash
        && (should_cache_yaml_file(file)
            || !deps.is_empty()
            || encoded.len() as u64 >= YAML_DOCS_MIN_CACHE_BYTES)
    {
        let key = yaml_docs_cache_key(file, &rh);
        write_cached_yaml_docs(s, file, &key, rh, &deps, &encoded);
    }
    Ok(Some(encoded))
}

/// A model asset, imported through the import cache and held in a bounded in-memory LRU cache.
fn imported_model(guid: Guid) -> Result<Arc<unbound_assets::ImportedModel>> {
    let s = state();
    if let Some(model) = s.models.lock_or_recover().get(guid) {
        return Ok(model);
    }
    let db = s.db();
    let asset = db.by_guid(guid).context("no such asset")?;
    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
    let model = s
        .imports
        .get_or_import(&s.model_importer, &asset.file, &meta)?;
    let should_warn = s.models.lock_or_recover().mark_warned(guid);
    if should_warn {
        for warning in &model.warnings {
            tracing::warn!("{}: {warning}", asset.path);
        }
        // A model whose .meta names no importer: the Editor imports it with the model importer's
        // oldest settings, a legacy import that also writes its materials into a Materials folder
        // (tests/projects/guidonlymetas open.files, model.*), which Unbound does not do.
        if s.new_meta_measured
            && std::fs::read_to_string(&meta)
                .ok()
                .and_then(|text| unbound_yaml::parse_meta_value(&text).ok())
                .is_some_and(|value| unbound_assets::new_meta::names_no_importer(&value))
        {
            tracing::warn!(
                "{}: its .meta holds its GUID alone; the Editor imports such a model with its oldest settings (a legacy import that writes its materials into a Materials folder, a Legacy animation), which Unbound does not support: it imports the model with a new model's settings",
                asset.path
            );
        }
    }
    {
        let mut cache = s.models.lock_or_recover();
        cache.insert(guid, model.clone());
        s.models_non_empty.store(true, Ordering::Release);
    }
    Ok(model)
}

/// The `model-mesh` answer: a model mesh's geometry ([`crate::models::mesh_json`], unchanged) plus
/// `readable`, the model's Read/Write Enabled import setting. Unity 6000.0 `Mesh.isReadable`: "You
/// can set this value using the Read/Write Enabled checkbox when importing a model to Unity."
/// The flag comes from the imported model's settings, which the import cache keys by the meta's
/// content hash; the managed Mesh adopts it after it has filled the geometry.
fn model_mesh_json(
    model: &unbound_assets::ImportedModel,
    index: usize,
) -> Result<serde_json::Value> {
    let mesh = model.meshes.get(index).context("no such mesh")?;
    let mut answer = crate::models::mesh_json(mesh);
    answer["readable"] = serde_json::Value::Bool(model.settings.is_readable);
    Ok(answer)
}

/// Reads the main `MonoBehaviour`'s `m_Script` `(guid, fileID)` from a YAML asset file via
/// [`unbound_assets::meta::peek_main_object`], returning `None` on binary, non-MonoBehaviour,
/// missing-script, or malformed files.
fn read_asset_script_ref(file: &Path) -> Option<(String, i64)> {
    match unbound_assets::meta::peek_main_object(file) {
        unbound_assets::meta::MainObjectPeek::Found(h)
            if h.class_id == 114 && h.script_file_id != 0 =>
        {
            h.script_guid
                .filter(|g| !g.is_empty())
                .map(|g| (g, h.script_file_id))
        }
        _ => None,
    }
}

/// The documents of a model's prefab.
pub(crate) fn model_documents_for_guid(guid: Guid) -> Result<Vec<unbound_yaml::Document>> {
    model_documents(guid)
}

/// Self-contained documents of a model's prefab for AssetBundle serialization (serialized `Mesh`
/// vertex streams written into `res_s_buf` and eager `AnimationClip` curves).
pub(crate) fn model_documents_for_bundle(
    guid: Guid,
    res_s_internal: &str,
    res_s_buf: &mut Vec<u8>,
) -> Result<Vec<unbound_yaml::Document>> {
    let model = imported_model(guid)?;
    let s = state();
    let db = s.db();
    let path = db.by_guid(guid).map_or("", |a| a.path.as_str());
    Ok(crate::models::documents_for_bundle(
        guid,
        path,
        &model,
        &db,
        res_s_internal,
        res_s_buf,
    ))
}

fn model_documents(guid: Guid) -> Result<Vec<unbound_yaml::Document>> {
    let model = imported_model(guid)?;
    let s = state();
    let db = s.db();
    let path = db.by_guid(guid).map_or("", |a| a.path.as_str());
    Ok(crate::models::documents_for_runtime(
        guid, path, &model, &db,
    ))
}

fn file_stamp(path: &Path) -> Option<(u128, u64, u64)> {
    let stat = std::fs::metadata(path).ok()?;
    let mtime_ns = stat
        .modified()
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    #[cfg(unix)]
    let ino = std::os::unix::fs::MetadataExt::ino(&stat);
    #[cfg(not(unix))]
    let ino = 0;
    Some((mtime_ns, stat.len(), ino))
}

fn meta_summary(s: &RuntimeState, file: &Path) -> unbound_assets::meta::MetaSummary {
    let mut meta_path = file.as_os_str().to_owned();
    meta_path.push(".meta");
    let meta_path = PathBuf::from(meta_path);
    let Some((mtime_ns, size, ino)) = file_stamp(&meta_path) else {
        return unbound_assets::meta::MetaSummary::default();
    };
    if mtime_ns != 0
        && let Some((cached_mtime, cached_size, cached_ino, summary)) =
            s.meta_summaries.read_or_recover().get(&meta_path)
        && *cached_mtime == mtime_ns
        && *cached_size == size
        && *cached_ino == ino
    {
        return summary.clone();
    }
    let summary = std::fs::read_to_string(&meta_path)
        .map(|text| unbound_assets::meta::parse_summary(&text))
        .unwrap_or_default();
    if mtime_ns != 0 {
        s.meta_summaries
            .write_or_recover()
            .insert(meta_path, (mtime_ns, size, ino, summary.clone()));
    }
    summary
}

fn yaml_fallback_main_file_id(s: &RuntimeState, file: &Path) -> i64 {
    let Some((mtime_ns, size, ino)) = file_stamp(file) else {
        return 0;
    };
    if mtime_ns != 0
        && let Some((cached_mtime, cached_size, cached_ino, id)) =
            s.yaml_main_ids.read_or_recover().get(file)
        && *cached_mtime == mtime_ns
        && *cached_size == size
        && *cached_ino == ino
    {
        return *id;
    }
    let id = (|| -> Option<i64> {
        let (file_size, head, n) = read_header_prefix(file).ok()?;
        if unbound_assets::serialized::looks_like_binary_header(&head[..n], file_size) {
            return Some(0);
        }
        let text = std::fs::read_to_string(file).ok()?;
        unbound_assets::meta::conventional_main_file_id(&text).or_else(|| first_file_id_in(&text))
    })()
    .unwrap_or(0);
    if mtime_ns != 0 {
        s.yaml_main_ids
            .write_or_recover()
            .insert(file.to_path_buf(), (mtime_ns, size, ino, id));
    }
    id
}

/// Scans a plain (non-variant) `.prefab` YAML file for its unique unparented root `GameObject`'s
/// `(file_id, custom_name)` without expanding nested `PrefabInstance`s or parsing full YAML trees.
/// Returns `None` for binary assets, Prefab Variants (a `PrefabInstance` with `m_TransformParent:
/// {fileID: 0}`), multi-root prefabs, or quoted/escaped `m_Name` values so callers fall back to
/// eager full loading.
fn scan_plain_prefab_root(text: &str, unity_path: &str) -> Option<(i64, Option<String>)> {
    let trimmed = text.strip_prefix('\u{feff}').unwrap_or(text);
    if !trimmed.starts_with("%YAML") {
        return None;
    }

    #[derive(Clone, Copy, PartialEq, Eq)]
    enum DocKind {
        Other,
        GameObject(i64),
        Transform,
        PrefabInstance,
    }

    let mut kind = DocKind::Other;
    let mut game_objects: HashMap<i64, &str> = HashMap::new();
    let mut tr_owner: i64 = 0;
    let mut tr_father: i64 = -1;
    let mut root_owner: Option<i64> = None;
    let mut root_count: usize = 0;

    let finish_transform =
        |tr_owner: i64, tr_father: i64, root_owner: &mut Option<i64>, root_count: &mut usize| {
            if tr_father == 0 && tr_owner != 0 {
                *root_owner = Some(tr_owner);
                *root_count += 1;
            }
        };

    fn parse_inline_file_id(rest: &str) -> Option<i64> {
        let idx = rest.find("fileID:")?;
        let after = rest[idx + "fileID:".len()..].trim_start();
        let end = after
            .find(|c: char| !(c.is_ascii_digit() || c == '-'))
            .unwrap_or(after.len());
        if end == 0 {
            return None;
        }
        after[..end].parse::<i64>().ok()
    }

    for raw_line in trimmed.lines() {
        let line = raw_line.trim_end_matches('\r');
        if let Some(hdr) = line.strip_prefix("--- !u!") {
            if kind == DocKind::Transform {
                finish_transform(tr_owner, tr_father, &mut root_owner, &mut root_count);
            }
            kind = DocKind::Other;
            tr_owner = 0;
            tr_father = -1;
            if hdr.trim_end().ends_with("stripped") {
                continue;
            }
            let Some((cid_s, rest)) = hdr.split_once(' ') else {
                continue;
            };
            let Ok(class_id) = cid_s.parse::<i32>() else {
                continue;
            };
            let rest = rest.trim_start();
            let Some(fid_part) = rest.strip_prefix('&') else {
                continue;
            };
            let fid_end = fid_part
                .find(|c: char| !(c.is_ascii_digit() || c == '-'))
                .unwrap_or(fid_part.len());
            let Ok(file_id) = fid_part[..fid_end].parse::<i64>() else {
                continue;
            };
            kind = match class_id {
                1 => {
                    game_objects.insert(file_id, "");
                    DocKind::GameObject(file_id)
                }
                4 | 224 => DocKind::Transform,
                1001 => DocKind::PrefabInstance,
                _ => DocKind::Other,
            };
            continue;
        }
        match kind {
            DocKind::GameObject(fid) => {
                if let Some(val) = line.strip_prefix("  m_Name:") {
                    let v = val.trim();
                    if v.starts_with('"') || v.starts_with('\'') {
                        return None;
                    }
                    game_objects.insert(fid, v);
                }
            }
            DocKind::Transform => {
                if let Some(rest) = line.strip_prefix("  m_GameObject:") {
                    if let Some(id) = parse_inline_file_id(rest) {
                        tr_owner = id;
                    }
                } else if let Some(rest) = line.strip_prefix("  m_Father:") {
                    if let Some(id) = parse_inline_file_id(rest) {
                        tr_father = id;
                    }
                }
            }
            DocKind::PrefabInstance => {
                if let Some(rest) = line.strip_prefix("    m_TransformParent:")
                    && parse_inline_file_id(rest) == Some(0)
                {
                    return None;
                }
            }
            DocKind::Other => {}
        }
    }
    if kind == DocKind::Transform {
        finish_transform(tr_owner, tr_father, &mut root_owner, &mut root_count);
    }
    if root_count != 1 {
        return None;
    }
    let owner = root_owner?;
    let &name = game_objects.get(&owner)?;
    let stem = Path::new(unity_path)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("");
    let custom_name = (!name.is_empty() && name != stem).then(|| name.to_string());
    Some((owner, custom_name))
}

fn prefab_main_info(
    s: &RuntimeState,
    file: &Path,
    unity_path: &str,
) -> Option<(i64, Option<String>)> {
    let (mtime_ns, size, ino) = file_stamp(file)?;
    if mtime_ns != 0
        && let Some((cached_mtime, cached_size, cached_ino, info)) =
            s.prefab_main_infos.read_or_recover().get(file)
        && *cached_mtime == mtime_ns
        && *cached_size == size
        && *cached_ino == ino
    {
        return info.clone();
    }
    let info = (|| -> Option<(i64, Option<String>)> {
        let (file_size, head, n) = read_header_prefix(file).ok()?;
        if unbound_assets::serialized::looks_like_binary_header(&head[..n], file_size) {
            return None;
        }
        let text = std::fs::read_to_string(file).ok()?;
        scan_plain_prefab_root(&text, unity_path)
    })();
    if mtime_ns != 0 {
        s.prefab_main_infos
            .write_or_recover()
            .insert(file.to_path_buf(), (mtime_ns, size, ino, info.clone()));
    }
    info
}

/// How an asset loads (`asset-info`'s kind): "scripted" when a ScriptedImporter imports it
/// (with that importer), else [`listed_kind`] ("unknown": Unbound loads it as a DefaultAsset).
fn effective_kind(
    s: &RuntimeState,
    asset: &unbound_project::assetdb::Asset,
) -> (&'static str, Option<(String, i64)>) {
    let summary = (!asset.is_folder).then(|| meta_summary(s, &asset.file));
    effective_kind_with_summary(s, asset, summary.as_ref())
}

fn effective_kind_with_summary(
    s: &RuntimeState,
    asset: &unbound_project::assetdb::Asset,
    summary: Option<&unbound_assets::meta::MetaSummary>,
) -> (&'static str, Option<(String, i64)>) {
    let importer = summary.and_then(|summary| {
        effective_scripted_importer_with_summary(s, Some(&asset.path), &asset.file, summary)
    });
    match importer {
        Some(importer) => ("scripted", Some(importer)),
        None => {
            if !asset.is_folder && is_rejected_uitk(s, &asset.file) {
                ("unknown", None)
            } else {
                (listed_kind(asset), None)
            }
        }
    }
}

/// Whether a file of effective kind `kind` whose `.meta` names `importer` ([`asset_importer`]) is
/// the DefaultImporter's DefaultAsset: unknown to Unbound and imported by the DefaultImporter,
/// named or taking over from a ScriptedImporter that does not import the file
/// (tests/projects/resourcesnames b, c, i). A kind another importer imports that Unbound does
/// not load (a `.dds`, a `.avi`) is not one: it stays and loads as before.
fn loads_as_default_asset(kind: &str, importer: &str) -> bool {
    kind == "unknown" && matches!(importer, "DefaultImporter" | "ScriptedImporter")
}

/// The order `Resources` gives files in: by their names without extension, letter case aside,
/// then by extension (matches the Unity 6000.0.71f1 Editor, tests/projects/resourcesnames
/// order.loadAll and a.loadAll: `a, B, c, c/d, Enemy, Enemy (1)`; `a.png` before `a.txt`; files
/// of several Resources folders are not measured).
fn resources_order(path: &str) -> (String, String, &str) {
    let name_start = path.rfind('/').map_or(0, |i| i + 1);
    let (stem, extension) = match path[name_start..].rfind('.') {
        Some(dot) => path.split_at(name_start + dot),
        None => (path, ""),
    };
    (stem.to_lowercase(), extension.to_lowercase(), path)
}

/// The ScriptedImporter that imports `file`, as its script `(guid, file id)`: the extension
/// decides, not the `.meta` (matches the Unity 6000.0.71f1 Editor, tests/projects/importerpick):
/// the project's ScriptedImporter that declares the extension, whatever importer the `.meta` names;
/// for another extension the Editor's own scripted importer the `.meta` names (a SpeedTree 9 tree),
/// none for a project's ScriptedImporter the `.meta` names (the extension's native importer, or the
/// DefaultImporter, imports the file). Before the editor domain loaded, the `.meta` decides.
fn effective_scripted_importer(
    s: &RuntimeState,
    asset_path: Option<&str>,
    file: &Path,
) -> Option<(String, i64)> {
    let summary = meta_summary(s, file);
    effective_scripted_importer_with_summary(s, asset_path, file, &summary)
}

fn effective_scripted_importer_with_summary(
    s: &RuntimeState,
    asset_path: Option<&str>,
    file: &Path,
    summary: &unbound_assets::meta::MetaSummary,
) -> Option<(String, i64)> {
    let registry = s.scripted_extensions.read_or_recover();
    let named = summary.scripted_importer.clone();
    let override_hash = registry
        .as_ref()
        .filter(|r| !r.overrides.is_empty())
        .and_then(|_| summary.importer_override_hash.clone());
    let ext = file.extension().and_then(|e| e.to_str()).unwrap_or("");
    let overridden = named.is_some() && summary.has_importer_override;
    resolve_effective_scripted(
        registry.as_ref(),
        asset_path,
        ext,
        named,
        override_hash,
        overridden,
    )
}

/// Pure core of [`effective_scripted_importer`]: resolves an importer override hash, excludes
/// non-overridden files in special default-imported folders (`StreamingAssets`, `WebGLTemplates`,
/// `WebPlayerTemplates`), and otherwise delegates to [`effective_of`].
fn resolve_effective_scripted(
    registry: Option<&ScriptedExtensions>,
    asset_path: Option<&str>,
    ext: &str,
    named: Option<(String, i64)>,
    override_hash: Option<String>,
    overridden: bool,
) -> Option<(String, i64)> {
    if let Some(script) = registry.and_then(|r| override_of(r, override_hash, named.as_ref())) {
        return Some(script);
    }
    if !overridden
        && asset_path.is_some_and(unbound_project::assetdb::is_special_default_imported_folder)
    {
        return None;
    }
    effective_of(registry, named, ext, overridden)
}

/// The script of the loaded ScriptedImporter whose type hash an override names, if any: the one
/// the `.meta`'s section names when it stands for that class (a class of several files of its
/// name), else the class's own.
fn override_of(
    registry: &ScriptedExtensions,
    hash: Option<String>,
    named: Option<&(String, i64)>,
) -> Option<(String, i64)> {
    let (own, scripts) = registry.overrides.get(&hash?.to_ascii_lowercase())?;
    match named {
        Some((guid, file_id))
            if *file_id == own.1 && scripts.contains(&guid.to_ascii_lowercase()) =>
        {
            Some((guid.to_ascii_lowercase(), *file_id))
        }
        _ => Some(own.clone()),
    }
}

/// [`effective_scripted_importer`] of a file of extension `ext` whose `.meta` names the
/// ScriptedImporter `named` (and sets an importer override: `overridden`), the project's
/// ScriptedImporters `registry` (None: not yet known).
fn effective_of(
    registry: Option<&ScriptedExtensions>,
    named: Option<(String, i64)>,
    ext: &str,
    overridden: bool,
) -> Option<(String, i64)> {
    let named = named.map(|(guid, file_id)| (guid.to_ascii_lowercase(), file_id));
    let Some(registry) = registry else {
        return named;
    };
    // An importer override (`importerOverride:`, which SetImporterOverride writes) keeps the
    // importer the `.meta` names (matches the Unity 6000.0.71f1 Editor, tests/projects/importselfload).
    if overridden && named.is_some() {
        return named;
    }
    let ext = ext.to_ascii_lowercase();
    let builtin = |guid: &String| guid == unbound_assets::meta::BUILTIN_SCRIPT_GUID;
    // An extension two importers declare (the Editor's own SpeedTree 9 importer among them),
    // rejected for all (Unity's published ScriptedImporter.RegisterScriptedImporters): none of them
    // imports its files.
    if registry.rejected.contains(&ext) {
        return None;
    }
    // An extension only a plug-in's importer declares, which Unbound does not pick by: the
    // `.meta` decides, as before.
    if registry.keep_meta.contains(&ext) {
        return named;
    }
    if let Some(entry) = registry.defaults.get(&ext) {
        return Some(entry.clone());
    }
    // The Editor's own importer the `.meta` names (a SpeedTree 9 tree) is kept, and so is a project
    // script that is no ScriptedImporter Unbound loaded (missing, not compiled, no attribute): its
    // import then fails loudly. A loaded one does not import a file of an extension it does not
    // declare, nor of one a native importer has (the Manual's ScriptedImporters page: "Scripted
    // importers can't handle a file extension that Unity already natively handles").
    named.filter(|(guid, _)| builtin(guid) || !registry.loaded.contains(guid))
}

/// The project's ScriptedImporters by the extensions they declare (lowercase, no dot), by their
/// script `(guid, file id)`: those one importer alone declares (no native importer's); the
/// extensions a `.meta` still decides for (a plug-in's importer's); those two or more declare;
/// the scripts of the importers loaded.
#[derive(Default)]
struct ScriptedExtensions {
    defaults: HashMap<String, (String, i64)>,
    keep_meta: HashSet<String>,
    rejected: HashSet<String>,
    loaded: HashSet<String>,
    /// The loaded importers by their type hash (lowercase hex), which an importer override
    /// names: the class's script, and the GUIDs of every script file standing for the class.
    overrides: HashMap<String, ((String, i64), HashSet<String>)>,
}

/// The importer the Editor has natively for a path by its extension (the measured lists of
/// [`importer_of_path`] and new `.meta` files), as its class name; None for an extension neither
/// knows. The UI Toolkit files' ScriptedImporters answer `ScriptedImporter`.
fn native_importer(path: &str) -> Option<&'static str> {
    use unbound_assets::new_meta::NewImporter;
    if let Some(name) = importer_of_path(path) {
        return Some(name);
    }
    Some(
        match unbound_assets::new_meta::importer_for(Path::new(path), false)? {
            NewImporter::Folder | NewImporter::Default => "DefaultImporter",
            NewImporter::Script => "MonoImporter",
            NewImporter::Plugin => "PluginImporter",
            NewImporter::AssemblyDefinition => "AssemblyDefinitionImporter",
            NewImporter::TextScript => "TextScriptImporter",
            NewImporter::Shader => "ShaderImporter",
            NewImporter::ShaderInclude => "ShaderIncludeImporter",
            NewImporter::ComputeShader => "ComputeShaderImporter",
            NewImporter::NativeFormat { .. } => "NativeFormatImporter",
            NewImporter::Prefab => "PrefabImporter",
            NewImporter::Texture => "TextureImporter",
            NewImporter::IhvImage => "IHVImageFormatImporter",
            NewImporter::Model => "ModelImporter",
            NewImporter::Audio => "AudioImporter",
            NewImporter::Font => "TrueTypeFontImporter",
            NewImporter::SpriteAtlas => "SpriteAtlasImporter",
            NewImporter::VisualEffect => "VisualEffectImporter",
            NewImporter::SpeedTree7(_)
            | NewImporter::SpeedTree7Corrupt
            | NewImporter::SpeedTree8(_) => "SpeedTreeImporter",
            NewImporter::Scripted { .. } | NewImporter::ProjectScripted { .. } => {
                "ScriptedImporter"
            }
        },
    )
}

/// The extensions the Unity 6000.0 Manual lists as natively supported ("Supported asset type
/// reference", https://docs.unity3d.com/6000.0/Documentation/Manual/assets-supported-types.html)
/// beyond the ones Unbound's importer lists know: video, IHV image formats, the DCC model formats,
/// SketchUp, more native formats, text, shader, localization and plug-in
/// files. Left out: the Manual's `.svg` under the TextureImporter (in 6000.0 the Vector Graphics
/// package's ScriptedImporter declares and imports it, tests/projects/svgsprites), its `.sbsar`
/// SubstanceImporter (the 6000.0.71f1 installation's assemblies have no such class; Adobe's
/// Substance plug-in imports `.sbsar` with a ScriptedImporter) and the built-in scripted importers'
/// extensions (`.st9`: SpeedTree9Importer takes part in the extension check as a ScriptedImporter).
#[rustfmt::skip]
const DOCUMENTED_NATIVE_EXTENSIONS: &[&str] = &[
    "c4d", "jas", "lxo", "ma", "mb", "max", "skp", "asf", "avi", "dv", "m4v", "mov", "mp4",
    "mpg", "mpeg", "ogv", "vp8", "webm", "wmv", "pvr", "blendtree",
    "buildreport", "colors", "curves", "curvesnormalized", "gradients", "ht", "mesh",
    "particlecurves", "particlecurvessigned", "particledoublecurves", "particledoublecurvessigned",
    "state", "statemachine", "texture2d", "transition", "webcamtexture", "cg", "po", "boo", "js",
    "manifest", "rsp", "unity", "bc", "config", "prx", "rpl", "suprx", "winmd", "xib",
];

/// Whether Unity handles an extension natively: an importer of the Editor's own, which a project's
/// ScriptedImporter declaring it does not replace (the Manual's ScriptedImporters page, 6000.0:
/// "Scripted importers can't handle a file extension that Unity already natively handles"; such
/// an importer can add itself only through `overrideFileExtensions`).
fn has_native_importer(ext: &str) -> bool {
    let ext = ext.to_ascii_lowercase();
    DOCUMENTED_NATIVE_EXTENSIONS.contains(&ext.as_str())
        || native_importer(&format!("x.{ext}")).is_some_and(|name| name != "DefaultImporter")
}

/// The extensions the Editor's own ScriptedImporters declare that Unbound has no class for
/// (Unity's C# for 6000.0: SearchDatabaseImporter `.index`, its search index entries
/// `.~aindex00` to `.~aindex0F`, DeviceInfoImporter `.device`, GraphicsStateCollectionImporter
/// `.graphicsstate`): a new file of one gets no `.meta` (said), not the DefaultImporter's.
fn editor_scripted_extension(ext: &str) -> bool {
    matches!(ext, "index" | "device" | "graphicsstate")
        || ext
            .strip_prefix("~aindex0")
            .is_some_and(|digit| digit.len() == 1 && digit.chars().all(|c| c.is_ascii_hexdigit()))
}

/// The importer a new file of an extension no importer of the Editor's own claims gets, once the
/// project's ScriptedImporters are known (matches the Unity 6000.0.71f1 Editor,
/// tests/projects/importerpick `open/New.*` as the project opens, `session/*` by Refresh and
/// ImportAsset): the ScriptedImporter of the project's scripts that declares it, else the
/// DefaultImporter (an extension no importer declares). An extension that a plug-in's or the
/// Editor's own importer declares (also beside a project's: [`editor_scripted_extension`]), that
/// two importers declare, or a file without an extension: none, not measured.
fn project_new_importer(file: &Path) -> Option<unbound_assets::new_meta::NewImporter> {
    let ext = file.extension()?.to_str()?.to_ascii_lowercase();
    let registry = state().scripted_extensions.read_or_recover();
    new_importer_of(&ext, registry.as_ref()?)
}

/// [`project_new_importer`] of a lowercase extension under the project's `registry`.
fn new_importer_of(
    ext: &str,
    registry: &ScriptedExtensions,
) -> Option<unbound_assets::new_meta::NewImporter> {
    use unbound_assets::new_meta::NewImporter;
    if ext.is_empty()
        || editor_scripted_extension(ext)
        || registry.keep_meta.contains(ext)
        || registry.rejected.contains(ext)
    {
        return None;
    }
    if let Some((guid, file_id)) = registry.defaults.get(ext) {
        return Some(NewImporter::ProjectScripted {
            script: Guid::parse(guid)?,
            file_id: *file_id,
        });
    }
    (!has_native_importer(ext)).then_some(NewImporter::Default)
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum DropBuiltin {
    None,
    UiToolkit,
    All,
}

/// `meta` with the section of the importer that imports its file
/// ([`effective_scripted_importer`]): a ScriptedImporter's own section kept, another importer's
/// section replaced by that ScriptedImporter's with its defaults (its script alone); a project
/// ScriptedImporter's section left out where none imports the file (the extension's importer then
/// reads its defaults).
fn with_effective_importer(
    meta: &mut unbound_yaml::Value,
    effective: Option<(String, i64)>,
    drop_builtin: DropBuiltin,
) {
    let Some(map) = meta.as_map_mut() else { return };
    let named = map.get("ScriptedImporter").and_then(|section| {
        let script = section.get("script")?;
        Some((
            script.get("guid")?.as_str()?.to_ascii_lowercase(),
            script.get("fileID")?.as_str()?.parse::<i64>().ok()?,
        ))
    });
    match effective {
        Some((guid, file_id)) => {
            if named.as_ref() == Some(&(guid.to_ascii_lowercase(), file_id)) {
                return;
            }
            let importers: Vec<String> = map
                .iter()
                .filter(|(k, _)| k.ends_with("Importer"))
                .map(|(k, _)| k.to_string())
                .collect();
            for key in importers {
                map.remove(&key);
            }
            let kind = if guid.eq_ignore_ascii_case(unbound_assets::meta::BUILTIN_SCRIPT_GUID) {
                0
            } else {
                3
            };
            let section = format!(
                "ScriptedImporter:\n  script: {{fileID: {file_id}, guid: {guid}, type: {kind}}}\n"
            );
            if let Some(fresh) = unbound_yaml::parse_value(&section)
                .ok()
                .and_then(|v| v.get("ScriptedImporter").cloned())
            {
                map.insert("ScriptedImporter", fresh);
            }
        }
        None => {
            if named.is_some_and(|(guid, file_id)| {
                guid != unbound_assets::meta::BUILTIN_SCRIPT_GUID
                    || match drop_builtin {
                        DropBuiltin::None => false,
                        DropBuiltin::UiToolkit => matches!(file_id, 12385 | 12388 | 13804),
                        DropBuiltin::All => true,
                    }
            }) {
                map.remove("ScriptedImporter");
            }
        }
    }
}

/// Whether `ext` is a built-in UI Toolkit extension (`.uss`, `.tss`, `.uxml`) that was rejected
/// because a project `ScriptedImporter` also declared the same extension.
fn is_rejected_uitk_ext(registry: Option<&ScriptedExtensions>, ext: &str) -> bool {
    let ext = ext.to_ascii_lowercase();
    unbound_assets::new_meta::builtin_uitk_importer(&ext).is_some()
        && registry.is_some_and(|r| r.rejected.contains(&ext))
}

/// Whether `file` has a built-in UI Toolkit extension (`.uss`, `.tss`, `.uxml`) that was rejected
/// because a project `ScriptedImporter` also declared the same extension.
fn is_rejected_uitk(s: &RuntimeState, file: &Path) -> bool {
    let Some(ext) = file.extension().and_then(|e| e.to_str()) else {
        return false;
    };
    is_rejected_uitk_ext(s.scripted_extensions.read_or_recover().as_ref(), ext)
}

/// Built-in UI Toolkit ScriptedImporter script `(guid, file_id)` for `.uss`, `.tss`, `.uxml`
/// assets on measured release families (Unity 6000.0: `tests/projects/importerpick`,
/// `tests/projects/scenesave` `label-metas`, `tests/projects/uitkimporters`), unless the file
/// lives in a special default-imported folder (`StreamingAssets`, `WebGLTemplates`,
/// `WebPlayerTemplates`) or the extension was rejected by a duplicate declaration.
fn builtin_uitk_of(
    registry: Option<&ScriptedExtensions>,
    asset_path: &str,
    ext: &str,
    new_meta_measured: bool,
) -> Option<(String, i64)> {
    if !new_meta_measured
        || unbound_project::assetdb::is_special_default_imported_folder(asset_path)
    {
        return None;
    }
    let ext = ext.to_ascii_lowercase();
    let file_id = unbound_assets::new_meta::builtin_uitk_importer(&ext)?;
    if registry.is_some_and(|r| r.rejected.contains(&ext)) {
        return None;
    }
    Some((
        unbound_assets::meta::BUILTIN_SCRIPT_GUID.to_string(),
        file_id,
    ))
}

/// Applies the effective `ScriptedImporter` (project, built-in UI Toolkit, or none for special
/// default-imported folders and rejected collisions) to a loaded `.meta` map.
fn apply_effective_importer_meta(
    meta: &mut unbound_yaml::Value,
    asset_path: &str,
    ext: &str,
    named: Option<(String, i64)>,
    override_hash: Option<String>,
    overridden: bool,
    registry: Option<&ScriptedExtensions>,
    new_meta_measured: bool,
) {
    let effective = resolve_effective_scripted(
        registry,
        Some(asset_path),
        ext,
        named,
        override_hash,
        overridden,
    )
    .or_else(|| builtin_uitk_of(registry, asset_path, ext, new_meta_measured));
    let drop_builtin = if unbound_project::assetdb::is_special_default_imported_folder(asset_path) {
        DropBuiltin::All
    } else if is_rejected_uitk_ext(registry, ext) {
        DropBuiltin::UiToolkit
    } else {
        DropBuiltin::None
    };
    with_effective_importer(meta, effective, drop_builtin);
}

/// The project's ScriptedImporters by their extensions, from the editor domain
/// ([`effective_scripted_importer`]); answers the assets whose `.meta` names another
/// ScriptedImporter than their extension's, which the Editor writes again as the project opens
/// (tests/projects/importerpick open.*).
fn set_scripted_importers(request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Script {
        guid: String,
        #[serde(rename = "fileId")]
        file_id: i64,
    }
    #[derive(Deserialize)]
    struct Override {
        guid: String,
        #[serde(rename = "fileId")]
        file_id: i64,
        #[serde(default)]
        scripts: Vec<String>,
    }
    #[derive(Deserialize)]
    struct Request {
        extensions: HashMap<String, Script>,
        #[serde(default)]
        unsupported: Vec<String>,
        #[serde(default)]
        rejected: Vec<String>,
        #[serde(default)]
        loaded: Vec<String>,
        /// Type hash -> script of each loaded importer an override can name.
        #[serde(default)]
        overrides: HashMap<String, Override>,
    }
    let r: Request = serde_json::from_str(request)?;
    let (mut registry, native) = scripted_registry(
        r.extensions
            .into_iter()
            .map(|(ext, s)| (ext, (s.guid, s.file_id))),
        &r.unsupported,
        &r.rejected,
        &r.loaded,
    );
    registry.overrides = r
        .overrides
        .into_iter()
        .map(|(hash, o)| {
            let scripts = o.scripts.iter().map(|g| g.to_ascii_lowercase()).collect();
            (
                hash.to_ascii_lowercase(),
                ((o.guid.to_ascii_lowercase(), o.file_id), scripts),
            )
        })
        .collect();
    let s = state();
    let mut stale = Vec::new();
    {
        let db = s.db();
        for asset in db.iter() {
            if asset.is_folder
                || unbound_project::assetdb::is_special_default_imported_folder(&asset.path)
            {
                continue;
            }
            let Some(ext) = asset.file.extension().and_then(|e| e.to_str()) else {
                continue;
            };
            let ext = ext.to_ascii_lowercase();
            let declared = registry.defaults.get(&ext).cloned().or_else(|| {
                (s.new_meta_measured && !registry.rejected.contains(&ext))
                    .then(|| {
                        unbound_assets::new_meta::builtin_uitk_importer(&ext)
                            .map(|id| (unbound_assets::meta::BUILTIN_SCRIPT_GUID.to_string(), id))
                    })
                    .flatten()
            });
            let Some(declared) = declared else {
                continue;
            };
            let meta_path = format!("{}.meta", asset.file.display());
            if let Ok(meta_text) = std::fs::read_to_string(&meta_path) {
                let summary = unbound_assets::meta::parse_summary(&meta_text);
                if let Some((guid, file_id)) = summary.scripted_importer {
                    let named = (guid.to_ascii_lowercase(), file_id);
                    if registry.loaded.contains(&named.0)
                        && named != declared
                        && !summary.has_importer_override
                    {
                        stale.push(asset.path.clone());
                    }
                }
            }
        }
    }
    let first = s.scripted_extensions.read_or_recover().is_none();
    *s.scripted_extensions.write_or_recover() = Some(registry);
    s.scene_prefetch.lock_or_recover().clear(0);
    s.session_yaml_epoch.fetch_add(1, Ordering::AcqRel);
    // The files left without a .meta as the project opened, whose importer only the project's
    // scripts decide: imported now, as the Editor imports them when it opens the project.
    let found = if first { s.import_found() } else { Vec::new() };
    Ok(json!({ "stale": stale, "native": native, "found": found }).to_string())
}

/// The registry of [`set_scripted_importers`] from the extensions one project importer alone
/// declares, with its script; the extensions only a plug-in's (or the Editor's own) importer
/// declares; those two or more declare; the loaded importers' scripts. A native importer's
/// extension is the native importer's, whoever declares it: answered apart (sorted).
fn scripted_registry(
    extensions: impl IntoIterator<Item = (String, (String, i64))>,
    unsupported: &[String],
    rejected: &[String],
    loaded: &[String],
) -> (ScriptedExtensions, Vec<String>) {
    let key = |ext: &str| ext.trim_matches('.').to_ascii_lowercase();
    let mut registry = ScriptedExtensions {
        keep_meta: unsupported
            .iter()
            .map(|e| key(e))
            .filter(|e| !has_native_importer(e))
            .collect(),
        rejected: rejected.iter().map(|e| key(e)).collect(),
        loaded: loaded.iter().map(|g| g.to_ascii_lowercase()).collect(),
        ..Default::default()
    };
    let mut native = Vec::new();
    for (ext, (guid, file_id)) in extensions {
        let ext = key(&ext);
        if has_native_importer(&ext) {
            native.push(ext);
            continue;
        }
        registry
            .defaults
            .insert(ext, (guid.to_ascii_lowercase(), file_id));
    }
    native.sort();
    (registry, native)
}

/// An asset's importer settings: the importer section of its `.meta`, as one document whose type
/// name is the importer's (`ScriptedImporter`, `TextureImporter`, ...).
fn load_importer_settings(guid: &str) -> Result<Vec<u8>> {
    let s = state();
    let db = s.db();
    let asset = db
        .by_guid(Guid::parse(guid).context("bad guid")?)
        .with_context(|| format!("no asset {guid}"))?;
    // The Assets folder and package roots have no .meta: their importer has the default settings.
    let (mut meta, meta_text) = if asset.is_root() {
        (unbound_yaml::Value::Map(Default::default()), None)
    } else {
        let meta_path = format!("{}.meta", asset.file.display());
        let text = std::fs::read_to_string(&meta_path)?;
        let (value, recovered) = unbound_yaml::parse_meta_value_with_recovery(&text)?;
        if recovered {
            tracing::warn!(
                "The GUID inside '{meta_path}' cannot be extracted by the YAML Parser; recovered via string matching and default importer settings."
            );
        }
        (value, Some(text))
    };
    // A .meta holding its GUID alone: the oldest settings of the importers that read those there
    // (a texture's, a sound's), as their imports read them, before a tree's settings apply.
    if unbound_assets::new_meta::names_no_importer(&meta) {
        let name = asset_importer(asset);
        if let (Some(body), Some(map)) = (guid_only_body(s, asset, name), meta.as_map_mut()) {
            map.insert(name, body);
        }
    }
    if !asset.is_folder {
        let summary = meta_text
            .as_deref()
            .map(unbound_assets::meta::parse_summary)
            .unwrap_or_default();
        let registry = s.scripted_extensions.read_or_recover();
        let named = summary.scripted_importer;
        let override_hash = registry
            .as_ref()
            .filter(|r| !r.overrides.is_empty())
            .and_then(|_| summary.importer_override_hash);
        let ext = asset
            .file
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("");
        let overridden = named.is_some() && summary.has_importer_override;
        apply_effective_importer_meta(
            &mut meta,
            &asset.path,
            ext,
            named,
            override_hash,
            overridden,
            registry.as_ref(),
            s.new_meta_measured,
        );
    }
    // The maps of SpeedTree 9 trees: the settings the trees give them, which the Editor saves into
    // their .meta files (the texture import reads the same).
    let tree_textures = s.texture_importer.read_or_recover().tree_textures.clone();
    if let Some(applied) = tree_textures.apply(&asset.file, &meta) {
        meta = applied;
    }
    // A plug-in whose .meta has no platform settings gets the ones the Editor gives it.
    if let Some(defaults) = plugin_defaults(asset, &meta) {
        let body = unbound_project::plugin_defaults::with_defaults(&meta, &defaults);
        let doc = unbound_yaml::Document {
            class_id: 0,
            file_id: 0,
            stripped: false,
            type_name: "PluginImporter".into(),
            body,
        };
        return Ok(unbound_scene::encode_documents(&[doc]));
    }
    // A .meta that names no importer (hand-written ones, such as Firebase's manifests) gets the
    // one the Editor picks for the file's extension, with default settings.
    let (type_name, mut body) = meta
        .as_map()
        .and_then(|m| {
            m.iter()
                .find(|(k, _)| k.ends_with("Importer"))
                .map(|(k, v)| (k.to_string(), v.clone()))
        })
        .unwrap_or_else(|| {
            // A ScriptedImporter's name without its section: none imports the file
            // (`with_effective_importer`), the DefaultImporter does.
            let name = match asset_importer(asset) {
                "ScriptedImporter" => "DefaultImporter",
                name => name,
            };
            (
                name.to_string(),
                unbound_yaml::Value::Map(Default::default()),
            )
        });
    if type_name == "PluginImporter" {
        if !s.new_meta_measured {
            unbound_project::plugins::warn_unmeasured_defaults(&s.release);
        }
        unbound_project::plugin_defaults::read_settings(
            &mut body,
            &asset.path,
            unbound_project::plugins::is_managed_assembly(&asset.file),
            s.new_meta.platforms.iter().any(|p| p == "Android"),
        );
    }
    let doc = unbound_yaml::Document {
        class_id: 0,
        file_id: 0,
        stripped: false,
        type_name,
        body,
    };
    Ok(unbound_scene::encode_documents(&[doc]))
}

/// Conservative fast check for `textures-needing-sprite-id`: returns `true` ONLY when a texture
/// `.meta` is plainly valid YAML with a `TextureImporter:` section (no scripted importer,
/// importer override, conflict markers, document separators, tabs, duplicate keys, multiline
/// scalars, or malformed lines) and definitely does NOT match `SpriteImports.NeedsSpriteId`
/// (`textureType == 8 && spriteMode == 1 && empty spriteID`). Any missing, ambiguous,
/// overridden, or unusual `.meta` returns `false` so managed `SpriteImports.Imported` inspects
/// it via `load_importer_settings` with identical diagnostics.
fn texture_meta_definitely_no_sprite_id(meta: &str) -> bool {
    if meta.is_empty() || meta.contains('\t') || meta.contains("<<<<<<<") || meta.contains("---") {
        return false;
    }
    let mut saw_guid = false;
    let mut in_texture = false;
    let mut saw_texture = false;
    let mut in_sprite_sheet = false;
    let mut saw_sprite_sheet = false;
    let mut texture_type: Option<i64> = None;
    let mut sprite_mode: Option<i64> = None;
    let mut saw_sprite_id = false;
    let mut sprite_id_non_empty = false;

    for raw in meta.lines() {
        let line = raw
            .strip_prefix('\u{FEFF}')
            .unwrap_or(raw)
            .trim_end_matches('\r');
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let trimmed_start = line.trim_start_matches(' ');
        if trimmed_start.starts_with('#') {
            continue;
        }
        // Reject lines that aren't standard YAML mapping or sequence entries (catches multiline
        // scalars and malformed trailing lines so load_importer_settings emits its warning).
        let is_seq_item = trimmed_start == "-" || trimmed_start.starts_with("- ");
        let colon = line.find(':');
        if !is_seq_item && colon.is_none() {
            return false;
        }
        // Reject unclosed quotes and block-scalar indicators so multiline strings cannot spoof
        // or hide keys.
        let mut in_single = false;
        let mut in_double = false;
        let mut prev_backslash = false;
        for b in line.bytes() {
            if in_double {
                if prev_backslash {
                    prev_backslash = false;
                } else if b == b'\\' {
                    prev_backslash = true;
                } else if b == b'"' {
                    in_double = false;
                }
            } else if in_single {
                if b == b'\'' {
                    in_single = false;
                }
            } else if b == b'"' {
                in_double = true;
            } else if b == b'\'' {
                in_single = true;
            }
        }
        if in_single || in_double {
            return false;
        }
        if let Some(pos) = colon {
            let rhs = line[pos + 1..].trim();
            if matches!(rhs, "|" | ">" | "|-" | ">-" | "|+" | ">+") {
                return false;
            }
        }

        if !line.starts_with(' ') {
            in_sprite_sheet = false;
            let trimmed = line.trim_end();
            if trimmed == "TextureImporter:" {
                if saw_texture {
                    return false;
                }
                saw_texture = true;
                in_texture = true;
            } else {
                in_texture = false;
                if trimmed == "ScriptedImporter:"
                    || trimmed == "importerOverride:"
                    || trimmed.starts_with("TextureImporter:")
                {
                    return false;
                }
                if let Some(rest) = trimmed.strip_prefix("guid:")
                    && !rest.trim().is_empty()
                {
                    saw_guid = true;
                }
            }
            continue;
        }
        if !in_texture {
            continue;
        }
        if !line.starts_with("   ") {
            in_sprite_sheet = false;
            if let Some(v) = line.strip_prefix("  textureType:") {
                if texture_type.is_some() {
                    return false;
                }
                let Ok(n) = v.trim().parse::<i64>() else {
                    return false;
                };
                texture_type = Some(n);
            } else if let Some(v) = line.strip_prefix("  spriteMode:") {
                if sprite_mode.is_some() {
                    return false;
                }
                let Ok(n) = v.trim().parse::<i64>() else {
                    return false;
                };
                sprite_mode = Some(n);
            } else if line.trim_end() == "  spriteSheet:" {
                if saw_sprite_sheet {
                    return false;
                }
                saw_sprite_sheet = true;
                in_sprite_sheet = true;
            } else if line.starts_with("  spriteSheet:") {
                return false;
            }
        } else if in_sprite_sheet && let Some(v) = line.strip_prefix("    spriteID:") {
            if saw_sprite_id {
                return false;
            }
            saw_sprite_id = true;
            let val = v.trim();
            let unquoted = val
                .strip_prefix('\'')
                .and_then(|s| s.strip_suffix('\''))
                .or_else(|| val.strip_prefix('"').and_then(|s| s.strip_suffix('"')))
                .unwrap_or(val);
            if !unquoted.is_empty()
                && unquoted != "~"
                && !unquoted.eq_ignore_ascii_case("null")
                && unquoted
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
            {
                sprite_id_non_empty = true;
            }
        }
    }
    if !saw_guid || !saw_texture {
        return false;
    }
    match (texture_type, sprite_mode) {
        (Some(t), _) if t != 8 => true,
        (Some(8), Some(m)) if m != 1 => true,
        (Some(8), Some(1)) if sprite_id_non_empty => true,
        _ => false,
    }
}

/// Batch native filter for `SpriteImports.Imported`: scans `.meta` files in parallel and returns
/// only the input paths that may need a Single sprite ID (preserving input order).
fn textures_needing_sprite_id(request: &str) -> Result<String> {
    use rayon::prelude::*;

    #[derive(serde::Deserialize)]
    struct Request {
        paths: Vec<String>,
    }
    let Request { paths } = serde_json::from_str(request)?;
    if paths.is_empty() {
        return Ok(json!({ "paths": [] }).to_string());
    }
    let s = state();
    let db = s.db();
    let tree_textures = s.texture_importer.read_or_recover().tree_textures.clone();
    let check = |path: &String| -> bool {
        let Some(asset) = db.by_path(path) else {
            return true;
        };
        if asset.is_root() || !tree_textures.trees(&asset.file).is_empty() {
            return true;
        }
        let mut meta_path = asset.file.as_os_str().to_os_string();
        meta_path.push(".meta");
        match std::fs::read_to_string(meta_path) {
            Ok(text) => !texture_meta_definitely_no_sprite_id(&text),
            Err(_) => true,
        }
    };
    let candidates: Vec<String> = if paths.len() >= 32 {
        paths.par_iter().filter(|p| check(p)).cloned().collect()
    } else {
        paths.iter().filter(|p| check(p)).cloned().collect()
    };
    Ok(json!({ "paths": candidates }).to_string())
}

/// The settings the Editor gives a plug-in whose `.meta` has no platform settings (its GUID alone,
/// a section without them, another importer's section: Unity imports every plug-in with the
/// PluginImporter); None for another asset or a `.meta` that has them.
fn plugin_defaults(
    asset: &unbound_project::assetdb::Asset,
    meta: &unbound_yaml::Value,
) -> Option<unbound_project::plugin_defaults::Defaults> {
    if asset.is_root()
        || importer_of_path(&asset.path) != Some("PluginImporter")
        || unbound_project::plugin_defaults::has_platform_settings(meta)
    {
        return None;
    }
    let s = state();
    if !s.new_meta_measured {
        unbound_project::plugins::warn_unmeasured_defaults(&s.release);
    }
    let managed = unbound_project::plugins::is_managed_assembly(&asset.file);
    let android = s.new_meta.platforms.iter().any(|p| p == "Android");
    unbound_project::plugin_defaults::defaults(&asset.path, managed, android)
}

/// The `plugin-meta-section` answer (`{"section": ...}`) for the asset at the request's `path`: ""
/// for a `.meta` with platform settings, and in a release family whose files are not measured.
fn plugin_default_section(request: &str) -> Result<String> {
    #[derive(serde::Deserialize)]
    struct Request {
        path: String,
    }
    let Request { path } = serde_json::from_str(request)?;
    let none = || Ok(json!({ "section": "" }).to_string());
    let s = state();
    let db = s.db();
    // An asset the database does not list or a .meta that does not read: its labels are written
    // into it as it is.
    let Some(asset) = db.by_path(&path) else {
        return none();
    };
    let Some(meta) = std::fs::read_to_string(format!("{}.meta", asset.file.display()))
        .ok()
        .and_then(|text| unbound_yaml::parse_meta_value(&text).ok())
    else {
        return none();
    };
    let defaults = match plugin_defaults(asset, &meta) {
        Some(defaults) if s.new_meta_measured => defaults,
        _ => return none(),
    };
    if !unbound_project::plugin_defaults::section_holds_only_defaults(&meta, &defaults) {
        tracing::warn!(
            "Unbound: {path}.meta is written without the platform settings the Editor adds: its importer section holds settings Unbound does not write into the Editor's section"
        );
        return none();
    }
    if !s.new_meta.platforms.iter().any(|p| p == "Android")
        && unbound_project::plugin_defaults::kind(&path, false)
            == Some(unbound_project::plugin_defaults::Kind::SharedObject)
    {
        tracing::warn!(
            "Unbound: {path}.meta is written without the settings the Android module gives a shared object: what the Editor writes without the module installed is not known"
        );
    }
    Ok(json!({ "section": defaults.section() }).to_string())
}

/// A new `.meta`'s importer section: its text after the format version and GUID lines.
fn meta_section(
    importer: unbound_assets::new_meta::NewImporter,
    asset: &Path,
    context: &unbound_assets::new_meta::MetaContext,
) -> String {
    let text = unbound_assets::new_meta::text(importer, unbound_yaml::Guid(1), asset, context);
    text.splitn(3, '\n').nth(2).unwrap_or("").to_string()
}

/// The section a `.meta` holding its asset's GUID alone gets when the Editor writes it again: the
/// one a new asset of its kind gets, for the importers measured (matches the
/// Unity 6000.0.71f1 Editor, tests/projects/scenesave label-metas `labelled.*`, `cleared.*`). The
/// texture and audio importers write the values of their oldest version there instead, and the
/// other importers are not measured: "" for those.
fn label_meta_section(request: &str) -> Result<String> {
    #[derive(serde::Deserialize)]
    struct Request {
        path: String,
    }
    let Request { path } = serde_json::from_str(request)?;
    let s = state();
    let db = s.db();
    let section = db
        .by_path(&path)
        .filter(|asset| {
            s.new_meta_measured
                && (asset.is_folder
                    || (!is_rejected_uitk(s, &asset.file)
                        && !unbound_project::assetdb::is_special_default_imported_folder(
                            &asset.path,
                        )))
        })
        .and_then(|asset| {
            label_section_of(
                &asset.file,
                asset.is_folder,
                asset_importer(asset),
                &s.new_meta,
                || guid_only_cube(s, asset),
            )
        })
        .unwrap_or_default();
    Ok(json!({ "section": section }).to_string())
}

/// The section a GUID-only `.meta` of `file` (whose importer is `importer`) gets when it is
/// written again: the oldest settings of the importers that read those there, where the asset
/// reads them ([`guid_only_body_of`]: not a streaming asset, nor a texture whose cube map layout
/// is not measured), else a new asset's section where that is measured.
fn label_section_of(
    file: &Path,
    is_folder: bool,
    importer: &str,
    context: &unbound_assets::new_meta::MetaContext,
    cube: impl FnOnce() -> bool,
) -> Option<String> {
    let kind = label_meta_importer(file, is_folder)?;
    match unbound_assets::new_meta::guid_only_section(kind, context) {
        Some(section) => guid_only_body_of(file, importer, context, cube).map(|_| section),
        None => Some(meta_section(kind, file, context)),
    }
}

/// The oldest settings an importer reads from a `.meta` of `asset` that names none, where they
/// are measured ([`unbound_assets::new_meta::guid_only_section`]), as `name`'s section.
fn guid_only_body(
    s: &RuntimeState,
    asset: &unbound_project::assetdb::Asset,
    name: &str,
) -> Option<unbound_yaml::Value> {
    if !s.new_meta_measured || asset.is_folder {
        return None;
    }
    guid_only_body_of(&asset.file, name, &s.new_meta, || guid_only_cube(s, asset))
}

/// [`guid_only_body`] of `file`, `cube` telling whether a texture takes its oldest settings.
fn guid_only_body_of(
    file: &Path,
    name: &str,
    context: &unbound_assets::new_meta::MetaContext,
    cube: impl FnOnce() -> bool,
) -> Option<unbound_yaml::Value> {
    let kind = unbound_assets::new_meta::importer_for(file, false)?;
    let section = unbound_assets::new_meta::guid_only_section(kind, context)?;
    let body = unbound_yaml::parse_value(&section)
        .ok()?
        .get(name)
        .cloned()?;
    // A texture's only where its import takes them (the same rule, from the image's header).
    if kind == unbound_assets::new_meta::NewImporter::Texture && !cube() {
        return None;
    }
    Some(body)
}

/// [`unbound_assets::texture::guid_only_cube_measured`] of the image of a texture whose `.meta`
/// holds its GUID alone, decided once a session, with a warning where it keeps the new-asset
/// settings.
fn guid_only_cube(s: &RuntimeState, asset: &unbound_project::assetdb::Asset) -> bool {
    if let Some(&cube) = s.guid_only_cubes.lock_or_recover().get(&asset.guid) {
        return cube;
    }
    use std::io::Read;
    let mut header = Vec::new();
    let limit =
        unbound_assets::texture::guid_only_header_len(&asset.file).map_or(u64::MAX, |n| n as u64);
    let read =
        std::fs::File::open(&asset.file).and_then(|f| f.take(limit).read_to_end(&mut header));
    let size = read
        .ok()
        .and_then(|_| unbound_assets::texture::guid_only_image_size(&asset.file, &header));
    let cube = unbound_assets::texture::guid_only_cube_measured(&asset.file, &header);
    if !cube {
        tracing::warn!(
            "{}: its .meta holds its GUID alone, which the Editor imports as a cube map laid out automatically; that layout is not measured for {}: Unbound keeps the new-asset settings (a 2D texture)",
            asset.path,
            size.map_or(
                "an image whose size its header does not give".into(),
                |(w, h)| format!("a {w}x{h} image")
            )
        );
    }
    s.guid_only_cubes.lock_or_recover().insert(asset.guid, cube);
    cube
}

/// Decides, once a session, whether a texture whose `.meta` holds its GUID alone takes its oldest
/// settings ([`guid_only_cube`]): every path that loads a texture's import calls it, so a
/// texture that does not is reported even when its import is cached.
fn note_guid_only_texture(s: &RuntimeState, asset: &unbound_project::assetdb::Asset, meta: &Path) {
    if !s.new_meta_measured
        || s.guid_only_cubes
            .lock_or_recover()
            .contains_key(&asset.guid)
    {
        return;
    }
    let guid_only = std::fs::read_to_string(meta)
        .ok()
        .and_then(|text| unbound_yaml::parse_meta_value(&text).ok())
        .is_some_and(|value| unbound_assets::new_meta::names_no_importer(&value));
    if guid_only {
        guid_only_cube(s, asset);
    } else {
        s.guid_only_cubes.lock_or_recover().insert(asset.guid, true);
    }
}

fn extension_importer(request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Request {
        path: String,
    }
    let Request { path } = serde_json::from_str(request)?;
    let s = state();
    let db = s.db();
    let asset = db
        .by_path(&path)
        .with_context(|| format!("no asset {path}"))?;
    use unbound_assets::new_meta::NewImporter;
    let importer = native_importer(&asset.path);
    // The sections measured for a file whose `.meta` names a project's ScriptedImporter that does
    // not import it (tests/projects/importerpick labels.*): the TextScriptImporter's, and the
    // DefaultImporter's for an extension it imports (labels.Unclaimed.qux: one no importer has;
    // `.unity`, `.rsp`, `.pdb`, `.modulecompilationtrigger` and no extension taken alike,
    // unmeasured), the project's ScriptedImporters known.
    let known = s.scripted_extensions.read_or_recover().is_some();
    let kind = match unbound_assets::new_meta::importer_for(&asset.file, asset.is_folder) {
        Some(NewImporter::TextScript) => Some(NewImporter::TextScript),
        Some(NewImporter::Default) | None
            if importer.unwrap_or("DefaultImporter") == "DefaultImporter"
                && known
                && !asset.is_folder =>
        {
            Some(NewImporter::Default)
        }
        _ => None,
    };
    let section = kind
        .filter(|_| s.new_meta_measured)
        .map(|kind| meta_section(kind, &asset.file, &s.new_meta))
        .unwrap_or_default();
    Ok(
        json!({ "importer": importer.unwrap_or("DefaultImporter"), "section": section })
            .to_string(),
    )
}

/// The importer whose new-asset section a GUID-only `.meta` of `file` gets when it is written
/// again: the measured importers that write a new asset's section there (a style sheet measured
/// for UI Toolkit's ScriptedImporters).
fn label_meta_importer(
    file: &Path,
    is_folder: bool,
) -> Option<unbound_assets::new_meta::NewImporter> {
    use unbound_assets::new_meta::{NewImporter, importer_for};
    let is_asset = file
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("asset"));
    // A YAML asset found on disk names its main object 0 (label-metas `labelled.DataSaved.asset`).
    let importer = if !is_folder && is_asset {
        Some(NewImporter::NativeFormat { main: 0 })
    } else {
        importer_for(file, is_folder)
    };
    importer.filter(|kind| {
        matches!(
            kind,
            NewImporter::Folder
                | NewImporter::Default
                | NewImporter::TextScript
                | NewImporter::NativeFormat { .. }
                | NewImporter::Prefab
                | NewImporter::Shader
                | NewImporter::Scripted { .. }
                | NewImporter::Texture
                | NewImporter::Audio
        )
    })
}

/// The importer the Editor uses for a file or folder by its path and extension, what a .meta that
/// names none gets. Every plug-in kind and native-format kind of the list was measured
/// (Unity 6000.0.71f1, tests/projects/defaultasset `asset.plugin.*` and `native.*`) except the
/// native-format `.fontsettings`, `.guiskin`, `.preset`, `.brush`, `.signal` and `.playable`.
fn default_importer(path: &str) -> &'static str {
    importer_of_path(path).unwrap_or("DefaultImporter")
}

/// The importer the Editor picks for a path by its extension (and the special root folders); None
/// for an extension the list does not know.
fn importer_of_path(path: &str) -> Option<&'static str> {
    if unbound_project::assetdb::is_special_default_imported_folder(path) {
        return Some("DefaultImporter");
    }
    let name = path.rsplit('/').next().unwrap_or(path);
    if name == "package.json" {
        return Some("PackageManifestImporter");
    }
    Some(match path_extension(path).as_str() {
        "txt" | "html" | "htm" | "xml" | "json" | "csv" | "yaml" | "bytes" | "fnt" | "md" => {
            "TextScriptImporter"
        }
        "cs" => "MonoImporter",
        "asmdef" => "AssemblyDefinitionImporter",
        "asmref" => "AssemblyDefinitionReferenceImporter",
        "shader" => "ShaderImporter",
        "compute" => "ComputeShaderImporter",
        "vfx" | "vfxoperator" | "vfxblock" => "VisualEffectImporter",
        "raytrace" => "RayTracingShaderImporter",
        "png" | "jpg" | "jpeg" | "tga" | "psd" | "tif" | "tiff" | "gif" | "bmp" | "exr" | "hdr" => {
            "TextureImporter"
        }
        "dds" | "ktx" | "astc" => "IHVImageFormatImporter",
        "fbx" | "obj" | "dae" | "3ds" | "dxf" | "blend" => "ModelImporter",
        "st" | "spm" => "SpeedTreeImporter",
        "wav" | "mp3" | "ogg" | "aif" | "aiff" | "mod" | "it" | "s3m" | "xm" => "AudioImporter",
        // Native and managed libraries, platform sources and archives, and the folders that are
        // one plug-in each.
        plugin
            if unbound_assets::new_meta::PLUGIN_FILE_EXTENSIONS.contains(&plugin)
                || unbound_assets::new_meta::FOLDER_PLUGIN_EXTENSIONS.contains(&plugin) =>
        {
            "PluginImporter"
        }
        "ttf" | "otf" => "TrueTypeFontImporter",
        "spriteatlasv2" => "SpriteAtlasImporter",
        "prefab" => "PrefabImporter",
        "mat" | "asset" | "anim" | "controller" | "overridecontroller" | "physicmaterial"
        | "physicsmaterial2d" | "mask" | "fontsettings" | "guiskin" | "mixer" | "rendertexture"
        | "flare" | "spriteatlas" | "lighting" | "preset" | "brush" | "terrainlayer" | "signal"
        | "playable" | "shadervariants" | "giparams" | "cubemap" => "NativeFormatImporter",
        "" | "unity" | "rsp" | "modulecompilationtrigger" => "DefaultImporter",
        _ => return None,
    })
}

/// Builds a `CompileRequest` for `PlayerBuildInterface.CompilePlayerScripts`, compiling runtime
/// assemblies for the requested `BuildTarget`/`BuildTargetGroup` without `UNITY_EDITOR` (unless
/// `editorScripts` is requested) and with `DevelopmentBuild`/`Assertions`/`extraDefines` applied.
fn build_player_compile_request(s: &RuntimeState, request: &str) -> Result<String> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(default)]
        target: i32,
        #[serde(default)]
        group: i32,
        #[serde(default)]
        options: i32,
        #[serde(default)]
        extra_defines: Vec<String>,
        #[serde(default)]
        editor_scripts: bool,
    }
    let req: Request = serde_json::from_str(request)?;
    let target_name = match req.target {
        13 => "Android",
        9 => "iOS",
        20 => "WebGL",
        _ => match req.group {
            7 => "Android",
            4 => "iOS",
            13 => "WebGL",
            _ => "Standalone",
        },
    };
    let project = Project::open(&s.project_root)
        .with_context(|| format!("opening project at {}", s.project_root.display()))?;
    let plugins = crate::prepare_plugins(&project);
    let mode = if req.editor_scripts {
        unbound_compat::CompileMode::EditorPlayMode
    } else {
        unbound_compat::CompileMode::Player
    };
    let graph = project.script_graph_with_plugins(mode, target_name, &plugins)?;
    let development = (req.options & 1) != 0;
    let assertions = (req.options & 2) != 0;
    let opt = if development {
        unbound_project::CodeOptimization::Debug
    } else {
        unbound_project::CodeOptimization::Release
    };
    let mut compile_req = project.compile_request(&graph, mode, req.editor_scripts, opt);
    compile_req.path_map = crate::view::compile_path_map(&project);
    for asm in &mut compile_req.assemblies {
        // Editor-only IL post-processor assemblies compiled alongside player scripts require
        // their Editor defines intact and must not be stripped or receive player-only defines.
        if !req.editor_scripts && asm.editor_only {
            continue;
        }
        if !req.editor_scripts {
            asm.defines.retain(|d| !d.starts_with("UNITY_EDITOR"));
        }
        if development {
            for d in ["DEVELOPMENT_BUILD", "DEBUG"] {
                if !asm.defines.iter().any(|x| x == d) {
                    asm.defines.push(d.to_string());
                }
            }
        } else {
            asm.defines
                .retain(|d| d != "DEVELOPMENT_BUILD" && d != "DEBUG");
        }
        if assertions && !asm.defines.iter().any(|x| x == "UNITY_ASSERTIONS") {
            asm.defines.push("UNITY_ASSERTIONS".to_string());
        }
        for define in &req.extra_defines {
            let trimmed = define.trim();
            if !trimmed.is_empty() && !asm.defines.iter().any(|x| x == trimmed) {
                asm.defines.push(trimmed.to_string());
            }
        }
    }
    Ok(serde_json::to_string(&compile_req)?)
}

/// Whether a listed asset is a folder of the database: a folder that is not one plug-in.
fn is_plain_folder(asset: &unbound_project::assetdb::Asset) -> bool {
    asset.is_folder && !unbound_assets::new_meta::is_folder_plugin(&asset.file)
}

/// Whether the asset's `.meta` sets an importer override, of any importer it names: a project
/// script's, or a precompiled one's that Unbound does not run as a scripted import itself.
#[cfg(test)]
fn importer_override_set(asset: &unbound_project::assetdb::Asset) -> bool {
    !asset.is_folder && unbound_assets::meta::has_importer_override(&asset.file)
}

/// The importer of a listed asset: a plain folder's is the DefaultImporter; a file's is the one the
/// Editor picks by its extension, or for an extension the list does not know, the one its `.meta`
/// names (a native-format kind of a package, for one).

fn asset_importer(asset: &unbound_project::assetdb::Asset) -> &str {
    if is_plain_folder(asset) {
        return "DefaultImporter";
    }
    importer_of_path(&asset.path)
        .or(asset.importer.as_deref())
        .unwrap_or("DefaultImporter")
}

/// How a listed asset loads: a plain folder; a file of an extension the importer list does not
/// know by the importer its `.meta` names; else by its path (a folder plug-in as a plug-in).
fn listed_kind(asset: &unbound_project::assetdb::Asset) -> &'static str {
    if is_plain_folder(asset) {
        return "folder";
    }
    if importer_of_path(&asset.path).is_none() {
        match asset.importer.as_deref() {
            Some("NativeFormatImporter") => return "yaml",
            Some("PluginImporter") => return "plugin",
            _ => {}
        }
    }
    asset_kind(&asset.path)
}

/// Configures lazy shader declarations for `project` and build `target` on the runtime state.
/// Reads nothing from disk until a query asks for it.
pub fn configure_shader_declarations(project: &Project, target: &str) {
    let decls = Arc::new(crate::shader_declarations::ShaderDeclarations::for_project(
        project, target,
    ));
    state().set_shader_declarations(Some(decls));
}

/// Records the active `Shader.globalRenderPipeline` tag submitted on the render command stream so
/// host-side `shader-passes` queries match the renderer without blocking on the render thread.
pub(crate) fn set_render_pipeline(tag: &str) {
    if let Some(s) = STATE.get() {
        s.set_render_pipeline_tag(tag);
    }
}

fn dispatch_shader_passes(
    s: &RuntimeState,
    b: &dyn RenderBackend,
    request: &str,
) -> Result<String> {
    if !b.is_null()
        && let Some(decls) = s.shader_declarations()
    {
        let pipeline = s.render_pipeline_tag();
        Ok(decls.shader_passes(request, &pipeline))
    } else {
        b.shader_passes(request).map_err(|e| anyhow::anyhow!("{e}"))
    }
}

fn dispatch_compute_kernel_threads(
    s: &RuntimeState,
    b: &dyn RenderBackend,
    file: &str,
    kernel: &str,
    keywords: &[String],
) -> Result<String> {
    let threads = if !b.is_null()
        && let Some(decls) = s.shader_declarations()
        && let Some(res) = decls.compute_kernel_threads(file, kernel, keywords)
    {
        res.map_err(|e| anyhow::anyhow!("{e}"))?
    } else {
        b.kernel_threads(file, kernel, keywords)
            .map_err(|e| anyhow::anyhow!("{e}"))?
    };
    Ok(json!({ "x": threads[0], "y": threads[1], "z": threads[2] }).to_string())
}

/// Installs the renderer that executes the managed side's render protocol.
pub fn set_backend(backend: Arc<dyn RenderBackend>) {
    let s = state();
    *s.backend.write_or_recover() = backend;
    s.set_render_pipeline_tag("");
}

pub fn backend() -> Arc<dyn RenderBackend> {
    match STATE.get() {
        Some(s) => s.backend.read_or_recover().clone(),
        None => Arc::new(NullBackend),
    }
}

impl RuntimeState {
    fn set_shader_declarations(
        &self,
        decls: Option<Arc<crate::shader_declarations::ShaderDeclarations>>,
    ) {
        *self.shader_declarations.write_or_recover() = decls;
        self.set_render_pipeline_tag("");
    }

    fn shader_declarations(&self) -> Option<Arc<crate::shader_declarations::ShaderDeclarations>> {
        self.shader_declarations.read_or_recover().clone()
    }

    fn shader_declarations_req(
        &self,
    ) -> Result<Arc<crate::shader_declarations::ShaderDeclarations>> {
        self.shader_declarations()
            .ok_or_else(|| anyhow::anyhow!(crate::shader_declarations::UNAVAILABLE))
    }

    /// Drops project shader lookup, declaration, and renderer shader/material caches so newly
    /// imported, replaced, or deleted `.shader`/`.cginc`/`.hlsl`/`.compute` files take effect
    /// immediately in a running session.
    fn invalidate_shaders(&self) {
        *self.shaders.write_or_recover() = None;
        if let Some(decls) = self.shader_declarations() {
            decls.invalidate();
        }
        self.backend.read_or_recover().invalidate_shaders();
    }

    /// Computes a deterministic content fingerprint of all shader/include source files under
    /// `scan_roots` and whether any of them was modified since [`Self::startup_time`].
    fn compute_shader_sources_fingerprint(&self) -> ([u8; 32], bool) {
        let db = self.db();
        let mut files: Vec<(&str, &Path)> = db
            .iter()
            .filter(|a| {
                !a.is_folder
                    && is_shader_source_path(&a.path)
                    && self.scan_roots.iter().any(|root| a.file.starts_with(root))
            })
            .map(|a| (a.path.as_str(), a.file.as_path()))
            .collect();
        files.sort_unstable_by(|a, b| a.0.cmp(b.0));
        let mut hasher = blake3::Hasher::new();
        hasher.update(b"unbound-shader-sources-v1\0");
        let cutoff = self
            .startup_time
            .checked_sub(std::time::Duration::from_secs(1))
            .unwrap_or(std::time::UNIX_EPOCH);
        let mut modified_since_startup = false;
        for (path, file) in files {
            hasher.update(&(path.len() as u32).to_le_bytes());
            hasher.update(path.as_bytes());
            if let Ok(meta) = std::fs::metadata(file) {
                if meta.modified().is_ok_and(|t| t >= cutoff) {
                    modified_since_startup = true;
                }
                hasher.update(&meta.len().to_le_bytes());
            }
            if let Ok(bytes) = std::fs::read(file) {
                let digest = blake3::hash(&bytes);
                hasher.update(digest.as_bytes());
            }
        }
        (*hasher.finalize().as_bytes(), modified_since_startup)
    }

    /// Updates the stored shader source fingerprint after `refresh_assets()` and triggers
    /// [`Self::invalidate_shaders`] when an existing shader/include file changed in place without
    /// changing its `.meta`.
    fn sync_shader_sources_after_refresh(&self, already_invalidated: bool) {
        let (fp, modified_since_startup) = self.compute_shader_sources_fingerprint();
        let mut guard = self.shader_sources_fingerprint.write_or_recover();
        let changed = match *guard {
            Some(prev) => prev != fp,
            None => modified_since_startup,
        };
        *guard = Some(fp);
        drop(guard);
        if changed && !already_invalidated {
            self.invalidate_shaders();
        }
    }

    fn set_render_pipeline_tag(&self, tag: &str) {
        let mut guard = self.render_pipeline.write_or_recover();
        if guard.as_str() != tag {
            guard.clear();
            guard.push_str(tag);
        }
    }

    fn render_pipeline_tag(&self) -> String {
        self.render_pipeline.read_or_recover().clone()
    }
    /// The project shader declaring `Shader "name"`, found by scanning `.shader` files once.
    /// The source of the built-in shader with this declared name.
    fn builtin_shader_file(&self, name: &str) -> Option<PathBuf> {
        if let Some(map) = self.builtin_shaders.read_or_recover().as_ref() {
            return map.get(name).cloned();
        }
        let mut index = self.builtin_shaders.write_or_recover();
        let map = index.get_or_insert_with(|| {
            let mut map = HashMap::new();
            for root in &self.builtin_shader_roots {
                for entry in walkdir::WalkDir::new(root).into_iter().flatten() {
                    let path = entry.path();
                    if path.extension().is_none_or(|e| e != "shader") {
                        continue;
                    }
                    let Ok(text) = std::fs::read_to_string(path) else {
                        continue;
                    };
                    if let Some(declared) = declared_shader_name(&text) {
                        map.entry(declared.to_string())
                            .or_insert_with(|| path.to_path_buf());
                    }
                }
            }
            map
        });
        map.get(name).cloned()
    }

    /// The project shader `Shader.Find` answers for a name: of several files declaring it, the
    /// first by asset path (matches the Unity 6000.0.71f1 Editor, tests/projects/shadernames:
    /// `Assets/Shaders/A` of A, B, C and Z, whose GUIDs sort otherwise; Assets against Packages
    /// is not measured).
    fn shader_guid(&self, name: &str) -> Option<Guid> {
        if let Some(map) = self.shaders.read_or_recover().as_ref() {
            return map.get(name).copied();
        }
        let mut index = self.shaders.write_or_recover();
        if index.is_none() {
            let mut first: HashMap<String, (String, Guid)> = HashMap::new();
            for asset in self.db().iter() {
                if !asset.path.ends_with(".shader") {
                    continue;
                }
                let Ok(text) = std::fs::read_to_string(&asset.file) else {
                    continue;
                };
                if let Some(declared) = declared_shader_name(&text) {
                    match first.get(declared) {
                        Some((path, _)) if path.as_str() <= asset.path.as_str() => {}
                        _ => {
                            first.insert(declared.to_string(), (asset.path.clone(), asset.guid));
                        }
                    }
                }
            }
            *index = Some(
                first
                    .into_iter()
                    .map(|(name, (_, guid))| (name, guid))
                    .collect(),
            );
        }
        index.as_ref().and_then(|m| m.get(name).copied())
    }
}

/// Deterministic content fingerprint of all non-folder `(path, guid)` entries in `db`.
pub(crate) fn compute_db_fingerprint(db: &AssetDb) -> [u8; 32] {
    let mut entries: Vec<(&str, u128)> = db
        .iter()
        .filter(|a| !a.is_folder)
        .map(|a| (a.path.as_str(), a.guid.0))
        .collect();
    entries.sort_unstable_by(|a, b| a.0.cmp(b.0).then_with(|| a.1.cmp(&b.1)));
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"unbound-db-fp-v1\0");
    for (path, guid) in entries {
        hasher.update(&(path.len() as u32).to_le_bytes());
        hasher.update(path.as_bytes());
        hasher.update(&guid.to_le_bytes());
    }
    *hasher.finalize().as_bytes()
}

/// Whether an asset path names a shader or shader-include source whose addition, modification, or
/// removal invalidates live shader lookup, declaration, and renderer caches.
fn is_shader_source_path(path: &str) -> bool {
    matches!(
        path_extension(path).as_str(),
        "shader"
            | "cginc"
            | "hlsl"
            | "glslinc"
            | "compute"
            | "shadergraph"
            | "shadersubgraph"
            | "raytrace"
    )
}

/// The name a ShaderLab file declares: `Shader "Group/Name"` (case-insensitive, after any BOM,
/// comments, or leading include blocks).
fn declared_shader_name(text: &str) -> Option<&str> {
    unbound_shaders::shader_tags::declared_shader_name(text)
}

/// Whether the project renders in gamma color space (ProjectSettings' m_ActiveColorSpace 0, the
/// default when it is missing).
pub(crate) fn project_in_gamma_space(project: &Project) -> bool {
    let text = std::fs::read_to_string(project.root.join("ProjectSettings/ProjectSettings.asset"))
        .unwrap_or_default();
    let space = unbound_yaml::parse_documents(&text)
        .ok()
        .and_then(|docs| {
            docs.iter().find_map(|d| {
                d.body
                    .get("m_ActiveColorSpace")
                    .and_then(unbound_yaml::Value::as_i64)
            })
        })
        .unwrap_or(0);
    space == 0
}

/// Whether the GPU samples BC1-BC7 textures (set once the render device exists): imported
/// textures then upload their blocks, else what the blocks decode to.
static GPU_BC: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// The render device can sample BC-compressed textures (`UNBOUND_NO_TEXTURE_COMPRESSION` turns
/// that off): imports upload their blocks, and textures whose target format Unbound does not
/// produce are given BC7 blocks for the GPU.
pub fn set_gpu_bc7(supported: bool) {
    let compress = supported && std::env::var_os("UNBOUND_NO_TEXTURE_COMPRESSION").is_none();
    GPU_BC.store(compress, std::sync::atomic::Ordering::Relaxed);
}

/// Whether the active render device samples BC1-BC7 block-compressed textures.
pub fn gpu_bc7() -> bool {
    GPU_BC.load(std::sync::atomic::Ordering::Relaxed)
}

/// Bitmask flags for optional GPU shader-stage and rasterizer capabilities reported by the active
/// renderer (`NativeApi::gpu_shader_caps`).
pub const GPU_CAP_GEOMETRY: u32 = 1 << 0;
pub const GPU_CAP_TESSELLATION: u32 = 1 << 1;
pub const GPU_CAP_CONSERVATIVE_RASTER: u32 = 1 << 2;
/// Set once the renderer has published the live device's capabilities (unset in headless tests).
pub const GPU_CAP_READY: u32 = 1 << 31;

static GPU_SHADER_CAPS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

/// Publishes the live GPU's geometry shader, tessellation shader, conservative raster support,
/// effective simultaneous color render target count (`1..=8`, packed in bits `16..=19`), and
/// supported MSAA sample mask (`1 | 2 | 4 | 8`, packed in bits `20..=23`).
pub fn set_gpu_shader_caps(
    geometry: bool,
    tessellation: bool,
    conservative_raster: bool,
    max_color_targets: u32,
    msaa_sample_mask: u8,
) {
    let mut bits = GPU_CAP_READY;
    if geometry {
        bits |= GPU_CAP_GEOMETRY;
    }
    if tessellation {
        bits |= GPU_CAP_TESSELLATION;
    }
    if conservative_raster {
        bits |= GPU_CAP_CONSERVATIVE_RASTER;
    }
    bits |= (max_color_targets.clamp(1, 8) & 0xF) << 16;
    bits |= u32::from(msaa_sample_mask & 0xF) << 20;
    GPU_SHADER_CAPS.store(bits, std::sync::atomic::Ordering::Relaxed);
}

/// Live GPU shader/rasterizer capability flags (`0` before a renderer initializes).
pub fn gpu_shader_caps() -> u32 {
    GPU_SHADER_CAPS.load(std::sync::atomic::Ordering::Relaxed)
}

/// The texture importer for the active build target; BC7 for the GPU when it samples BC.
fn texture_importer(s: &RuntimeState) -> TextureImporter {
    TextureImporter {
        compress: GPU_BC.load(std::sync::atomic::Ordering::Relaxed),
        ..s.texture_importer.read_or_recover().clone()
    }
}

impl RuntimeState {
    pub(crate) fn current_texture_importer(&self) -> TextureImporter {
        texture_importer(self)
    }

    pub(crate) fn current_audio_importer(&self) -> AudioImporter {
        self.audio_importer.read_or_recover().clone()
    }
}

/// The active build target; `normal_maps_xyz` when its shaders read XYZ normal maps
/// (`UNITY_NO_DXT5nm`), else textures import normal maps DXT5nm-encoded; `lighting` how it
/// stores lightmaps and HDR cubemaps.
pub fn set_build_target(
    target: &str,
    normal_maps_xyz: bool,
    lighting: unbound_compat::LightingEncodings,
) {
    state().audio_importer.write_or_recover().build_target = target.to_string();
    let mut textures = state().texture_importer.write_or_recover();
    textures.build_target = target.to_string();
    textures.normal_maps_xyz = normal_maps_xyz;
    textures.lighting = lighting;
    drop(textures);
    state().texture_importer_rev.fetch_add(1, Ordering::AcqRel);
    state().texture_source_by_guid.write_or_recover().clear();
}

/// A downloaded audio file of the Unity `AudioType` `audio_type` decoded into a mixer clip handle
/// (`header_only`: the format and length a partial WAV announces, no clip made); None when the
/// type is one Unbound does not decode or, header only, the header is not all there.
pub fn decode_download(
    handle: u64,
    data: &[u8],
    audio_type: i32,
    header_only: bool,
) -> Result<Option<crate::audio::protocol::AudioClipInfo>> {
    use unbound_assets::audio_download::{Codec, Container, decode_at_rate, header};
    let Some(container) = Container::of_audio_type(audio_type) else {
        return Ok(None);
    };
    let info = |channels: u16, rate: u32, frames: u64| crate::audio::protocol::AudioClipInfo {
        frames: frames.min(i32::MAX as u64) as i32,
        channels: channels as i32,
        frequency: rate as i32,
        ..Default::default()
    };
    if header_only {
        return Ok(
            header(data, container).map(|(channels, rate, frames)| info(channels, rate, frames))
        );
    }
    let output_rate = state().audio.configuration().sample_rate;
    let decoded = decode_at_rate(data, container, output_rate)?;
    let frames = decoded.samples.len() / decoded.channels.max(1) as usize;
    let is_tracker = decoded.codec == Codec::Tracker;
    let result = crate::audio::protocol::AudioClipInfo {
        // Unity's AudioCompressionFormat of the file's coding.
        compression_format: match decoded.codec {
            Codec::Pcm | Codec::Tracker => 0,
            Codec::Vorbis => 1,
            Codec::ImaAdpcm => 2,
            Codec::Mpeg => 3,
        },
        is_tracker: is_tracker as i32,
        ..info(decoded.channels, decoded.rate, frames as u64)
    };
    state().audio.add_clip(
        handle,
        crate::audio::Clip::new(decoded.channels as usize, decoded.rate, decoded.samples),
    );
    Ok(Some(result))
}

/// The end of a bundle clip's key when the clip is ambisonic (`AudioClip.AmbisonicKeySuffix`).
const BUNDLE_AMBISONIC_SUFFIX: &str = "#ambisonic";

/// A bundle clip's key without its ambisonic mark, and whether it had one.
fn split_bundle_audio_key(key: &str) -> (&str, bool) {
    match key.strip_suffix(BUNDLE_AMBISONIC_SUFFIX) {
        Some(key) => (key, true),
        None => (key, false),
    }
}

/// Imports an asset audio clip's metadata into a mixer clip handle without eagerly retaining
/// decoded PCM in RAM. PCM samples are hydrated on demand via [`load_audio_clip_data`] when the
/// clip is explicitly loaded, played, or accessed through `GetData`/`SetData`, and freed again by
/// [`unload_audio_clip_data`].
pub fn import_audio(handle: u64, guid: &str) -> Result<crate::audio::protocol::AudioClipInfo> {
    use unbound_assets::audio::LoadType;
    let s = state();
    if guid.starts_with("bundle:") {
        // A player clip of an AssetBundle: its properties are the managed side's to read; the
        // managed key ends in BUNDLE_AMBISONIC_SUFFIX when the clip is ambisonic.
        // Keep AssetBundle clips resident (with lossless i16 compaction) so calling
        // AssetBundle.Unload(false) after loading the clip never breaks later playback or GetData.
        let (key, ambisonic) = split_bundle_audio_key(guid);
        let decoded = crate::bundles::audio(key)?;
        let frames = decoded.samples.len() / decoded.channels.max(1);
        let info = crate::audio::protocol::AudioClipInfo {
            frames: frames as i32,
            channels: decoded.channels as i32,
            frequency: decoded.rate as i32,
            ambisonic: ambisonic as i32,
            ..Default::default()
        };
        let pcm = crate::audio::mixer::prepare_clip_pcm(decoded.samples);
        let mut clip = crate::audio::Clip::unloaded(decoded.channels, decoded.rate, frames);
        clip.ambisonic = ambisonic;
        s.audio.add_clip_pcm(handle, clip, pcm);
        return Ok(info);
    }
    let parsed_guid = Guid::parse(guid).context("bad guid")?;
    let db = s.db();
    let asset = db.by_guid(parsed_guid).context("no such asset")?;
    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
    let importer = s.audio_importer.read_or_recover().clone();
    let entry_key = s.imports.entry_key(&importer, &asset.file, &meta)?;
    let cached = s.audio_meta.lock_or_recover().get(&entry_key);
    let info = match cached {
        Some(info) => info,
        None => {
            let imported = s.imports.get_or_import(&importer, &asset.file, &meta)?;
            let settings = &imported.settings;
            let info = crate::audio::protocol::AudioClipInfo {
                frames: imported.frames() as i32,
                channels: imported.channels as i32,
                frequency: imported.sample_rate as i32,
                load_type: match settings.sample.load_type {
                    LoadType::DecompressOnLoad => 0,
                    LoadType::CompressedInMemory => 1,
                    LoadType::Streaming => 2,
                },
                preload: settings.sample.preload_audio_data as i32,
                load_in_background: settings.load_in_background as i32,
                ambisonic: settings.ambisonic as i32,
                compression_format: settings.sample.compression_format,
                is_tracker: imported.is_tracker as i32,
            };
            drop(imported);
            s.audio_meta.lock_or_recover().insert(entry_key, info);
            info
        }
    };
    let mut clip = crate::audio::Clip::unloaded(
        info.channels.max(1) as usize,
        info.frequency.max(1) as u32,
        info.frames.max(0) as usize,
    );
    clip.ambisonic = info.ambisonic != 0;
    clip.disallows_negative_pitch = info.load_type != 0 && info.compression_format != 0;
    s.audio.add_backed_clip(handle, clip, guid.to_string());
    s.loaded_audio_guids.lock_or_recover().insert(parsed_guid);
    Ok(info)
}

/// Hydrates the decoded PCM samples of a backed clip on demand, doing disk/cache decoding,
/// lossless 16-bit compaction, and any buffer deallocation outside the mixer lock so the audio
/// render thread is never stalled.
pub fn load_audio_clip_data(handle: u64) -> Result<bool> {
    let s = state();
    let backing = s.audio.clip_backing_if_unloaded(handle);
    let Some(backing) = backing else {
        return Ok(true);
    };
    let parsed_guid = Guid::parse(&backing).context("bad guid")?;
    let db = s.db();
    let asset = db.by_guid(parsed_guid).context("no such asset")?;
    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
    let importer = s.audio_importer.read_or_recover().clone();
    let pcm = if let Ok(entry_key) = s.imports.entry_key(&importer, &asset.file, &meta)
        && let Some(prefetched) = s
            .scene_prefetch
            .lock_or_recover()
            .take_audio_pcm(&entry_key)
    {
        prefetched
    } else {
        let imported = s.imports.get_or_import(&importer, &asset.file, &meta)?;
        let samples = match Arc::try_unwrap(imported) {
            Ok(owned) => owned.samples,
            Err(shared) => shared.samples.clone(),
        };
        crate::audio::mixer::prepare_clip_pcm(samples)
    };
    let (installed, displaced) = s.audio.set_clip_pcm(handle, pcm);
    drop(displaced);
    Ok(installed)
}

/// Releases decoded PCM samples of an unused backed clip, dropping the freed buffer outside the
/// mixer lock.
pub fn unload_audio_clip_data(handle: u64) -> bool {
    let (unloaded, freed) = state().audio.unload_clip_samples(handle);
    drop(freed);
    unloaded
}

/// The GPU texels of an imported RGBA8 texture that keeps one channel
/// ([`ImportedTexture::gpu_channel`](unbound_assets::texture::ImportedTexture::gpu_channel)):
/// alpha alone (the renderer's Alpha8, sampled (0, 0, 0, a)), opaque RGB as (r, g, b, 1), red
/// and red-green ones in one and two channels ([`texture_format::R8_UNORM`],
/// [`texture_format::RG8_UNORM`]: (r, 0, 0, 1), (r, g, 0, 1)) where they report R8 or RG16 and
/// are not `srgb_sampled` (sRGB in a linear project; in a gamma project they are R8_UNorm and
/// R8G8_UNorm), as the managed side uploads such textures (copies between them need one
/// storage). Others keep four channels, as R8_SRGB and R8G8_SRGB sample: (r, 0, 0, 1) and
/// (r, g, 1, 1) (the Unity 6000.0.71f1 Editor, tests/projects/texturecompression channels.*);
/// the device has no one- or two-channel sRGB formats. Other textures keep `format` and their
/// data.
fn single_channel_texels(
    channel: Option<unbound_assets::texture::GpuChannel>,
    reported: Option<i32>,
    format: i32,
    srgb_sampled: bool,
    mut data: Vec<u8>,
) -> (i32, Vec<u8>) {
    use unbound_assets::texture::GpuChannel;
    use unbound_assets::texture::unity_format::{R8, RG16};
    let keep = |data: &[u8], channels: usize| -> Vec<u8> {
        data.chunks_exact(4)
            .flat_map(|p| p[..channels].iter().copied())
            .collect()
    };
    match channel {
        Some(GpuChannel::Alpha) => (
            texture_format::ALPHA8,
            data.chunks_exact(4).map(|p| p[3]).collect(),
        ),
        Some(GpuChannel::Red) if !srgb_sampled && reported == Some(R8) => {
            (texture_format::R8_UNORM, keep(&data, 1))
        }
        Some(GpuChannel::RedGreen) if !srgb_sampled && reported == Some(RG16) => {
            (texture_format::RG8_UNORM, keep(&data, 2))
        }
        Some(GpuChannel::Red) => {
            for p in data.chunks_exact_mut(4) {
                p[1] = 0;
                p[2] = 0;
                p[3] = 255;
            }
            (format, data)
        }
        Some(GpuChannel::RedGreen) => {
            for p in data.chunks_exact_mut(4) {
                p[2] = if srgb_sampled { 255 } else { 0 };
                p[3] = 255;
            }
            (format, data)
        }
        Some(GpuChannel::Opaque) => {
            for p in data.chunks_exact_mut(4) {
                p[3] = 255;
            }
            (format, data)
        }
        None => (format, data),
    }
}

/// Mip levels' blocks one after another.
fn concat<B: AsRef<[u8]>>(levels: &[B]) -> Vec<u8> {
    let mut data = Vec::with_capacity(levels.iter().map(|b| b.as_ref().len()).sum());
    for level in levels {
        data.extend_from_slice(level.as_ref());
    }
    data
}

fn decode_eac_norm_rgba_f32(
    format: unbound_assets::texture::BlockFormat,
    blocks: &[u8],
    width: u32,
    height: u32,
    measured: bool,
) -> Vec<u8> {
    let packed =
        unbound_assets::texture::etc::decode_eac_gpu(format, blocks, width, height, measured);
    let channels = if format == unbound_assets::texture::BlockFormat::EacR {
        1
    } else {
        2
    };
    let mut rgba = Vec::with_capacity(width.max(1) as usize * height.max(1) as usize * 16);
    for pixel in packed.chunks_exact(channels * 2) {
        let red = f32::from(u16::from_le_bytes([pixel[0], pixel[1]])) / 65535.0;
        let green = if channels == 2 {
            f32::from(u16::from_le_bytes([pixel[2], pixel[3]])) / 65535.0
        } else {
            0.0
        };
        rgba.extend(
            [red, green, 0.0, 1.0]
                .into_iter()
                .flat_map(f32::to_le_bytes),
        );
    }
    rgba
}

/// The renderer's code for an import's block format.
fn block_code(format: unbound_assets::texture::BlockFormat, srgb: bool) -> i32 {
    use unbound_assets::texture::BlockFormat as B;
    let colour = |color: i32, data: i32| if srgb { color } else { data };
    match format {
        B::Bc1 => colour(texture_format::BC1_COLOR, texture_format::BC1_DATA),
        B::Bc3 => colour(texture_format::BC3_COLOR, texture_format::BC3_DATA),
        B::Bc7 => colour(texture_format::BC7_COLOR, texture_format::BC7_DATA),
        B::Bc4 => texture_format::BC4,
        B::Bc5 => texture_format::BC5,
        B::Bc6h => texture_format::BC6H,
        b if b.is_astc() => {
            let unity = b.unity_format();
            if b.is_astc_hdr() {
                texture_format::ASTC_HDR_FIRST + unity - 66
            } else {
                colour(
                    texture_format::ASTC_COLOR_FIRST,
                    texture_format::ASTC_DATA_FIRST,
                ) + unity
                    - 48
            }
        }
        B::Etc1 | B::Etc2Rgb => colour(texture_format::ETC_RGB_COLOR, texture_format::ETC_RGB_DATA),
        B::Etc2Rgba8 => colour(
            texture_format::ETC_RGBA_COLOR,
            texture_format::ETC_RGBA_DATA,
        ),
        _ => unreachable!("EAC and ETC2_RGBA1 blocks upload as decoded pixels"),
    }
}

/// Imports an asset texture (through the import cache) into a renderer handle.
/// Imports an asset texture, or a sprite atlas page (`atlas:<guid>:<page>`), into a renderer
/// handle.
pub fn import_texture(handle: u64, guid: &str) -> Result<ImportedTextureInfo> {
    let s = state();
    if let Some(page) = guid.strip_prefix(crate::sprite_atlases::PAGE_KEY_PREFIX) {
        let blob = resolve_atlas_page_blob(s, page)?;
        let texture = match s.scene_prefetch.lock_or_recover().take_atlas_page(&blob) {
            Some(prefetched) => prefetched,
            None => crate::sprite_atlases::load_page(&s.imports, &blob)?,
        };
        let info = upload_imported(s, handle, texture, None, 0)?;
        s.loaded_atlas_blobs.write_or_recover().insert(blob);
        return Ok(info);
    }
    if guid.starts_with(GENERATED_KEY_PREFIX) {
        let texture = s.generated.read_or_recover().get(guid).cloned();
        let texture = texture.context("the generated texture was destroyed")?;
        let sprites = s
            .textures
            .read_or_recover()
            .get(&texture_guid(guid)?)
            .map_or(0, |t| t.sprites.len());
        return upload_imported(s, handle, (*texture).clone(), None, sprites);
    }
    // A (re)import replaces the texels a trace may have kept.
    {
        let mut recent = s.traced_texels.lock_or_recover();
        if recent
            .as_ref()
            .is_some_and(|(key, _)| key.eq_ignore_ascii_case(guid))
        {
            *recent = None;
        }
    }
    let guid = Guid::parse(guid).context("bad guid")?;
    let db = s.db();
    let asset = db.by_guid(guid).context("no such asset")?;
    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
    note_guid_only_texture(s, asset, &meta);
    let importer = texture_importer(s);
    let entry_key = s.imports.entry_key(&importer, &asset.file, &meta).ok();
    let mut texture = if let Some(ref key) = entry_key
        && let Some(prefetched) = s.scene_prefetch.lock_or_recover().take_texture(key)
    {
        prefetched
    } else {
        let texture = s
            .imports
            .get_or_import_shallow(&importer, &asset.file, &meta)?;
        // The import is ours alone (the cache is on disk): take its data instead of copying it.
        Arc::try_unwrap(texture).unwrap_or_else(|shared| (*shared).clone())
    };
    let source_header = unbound_assets::texture::TextureSourceHeader::from_texture(&texture);
    if let Some(key) = entry_key {
        s.texture_sources
            .write_or_recover()
            .insert(key, source_header);
    }
    if let Some((f_stamp, m_stamp)) = file_stamp(&asset.file)
        .filter(|st| st.0 != 0)
        .zip(file_stamp(&meta).filter(|st| st.0 != 0))
    {
        s.texture_source_by_guid.write_or_recover().insert(
            guid,
            TextureSourceStampEntry {
                file_stamp: f_stamp,
                meta_stamp: m_stamp,
                importer_rev: s.texture_importer_rev.load(Ordering::Acquire),
                compress: GPU_BC.load(Ordering::Relaxed),
                header: source_header,
            },
        );
    }
    let sprite_count = texture.sprites.len();
    s.textures.write_or_recover().insert(
        guid,
        TextureSprites {
            name: texture.name.clone(),
            sprites: std::mem::take(&mut texture.sprites),
            polygon: texture.settings.sprite.mode == unbound_assets::sprite::SpriteMode::Polygon,
        },
    );
    upload_imported(s, handle, texture, Some((&asset.file, &meta)), sprite_count)
}

/// Imports a script's texels (rows bottom-up: RGBA8, or linear RGBA float colour with
/// `linearColor`) with a `.meta`-shaped settings document under a new `generated:` key and uploads
/// them to `handle` (TextureGenerator.GenerateTexture).
pub fn generate_texture(handle: u64, request: &str, texels: &[u8]) -> Result<ImportedTextureInfo> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        key: String,
        name: String,
        width: u32,
        height: u32,
        meta: String,
        #[serde(default)]
        linear_color: bool,
    }
    let s = state();
    let r: Request = serde_json::from_str(request)?;
    let guid = texture_guid(&r.key)?;
    anyhow::ensure!(
        r.key.starts_with(GENERATED_KEY_PREFIX),
        "not a generated texture key: {}",
        r.key
    );
    let meta = unbound_yaml::parse_value(&r.meta).context("the generation settings")?;
    let importer = texture_importer(s);
    let settings = importer.settings(&meta);
    let polygon = settings.sprite.mode == unbound_assets::sprite::SpriteMode::Polygon;
    let texels = if r.linear_color {
        anyhow::ensure!(
            texels.len() % 16 == 0,
            "{} bytes of float colour",
            texels.len()
        );
        unbound_assets::texture::GeneratedTexels::LinearColor(
            texels
                .as_chunks::<16>()
                .0
                .iter()
                .map(|c| {
                    std::array::from_fn(|i| {
                        f32::from_le_bytes(c[i * 4..i * 4 + 4].try_into().unwrap())
                    })
                })
                .collect(),
        )
    } else {
        unbound_assets::texture::GeneratedTexels::Rgba8(texels.to_vec())
    };
    let mut texture = unbound_assets::texture::import_generated(
        &r.name, r.width, r.height, texels, &meta, settings,
    )?;
    importer.store(&mut texture)?;
    let sprites = std::mem::take(&mut texture.sprites);
    let sprite_count = sprites.len();
    s.textures.write_or_recover().insert(
        guid,
        TextureSprites {
            name: texture.name.clone(),
            sprites,
            polygon,
        },
    );
    s.generated
        .write_or_recover()
        .insert(r.key, Arc::new(texture.clone()));
    upload_imported(s, handle, texture, None, sprite_count)
}

/// Forgets a generated texture's texels and sprites (its texture was destroyed).
pub fn release_generated_texture(key: &str) {
    let s = state();
    if s.generated.write_or_recover().remove(key).is_some()
        && let Ok(guid) = texture_guid(key)
    {
        s.textures.write_or_recover().remove(&guid);
    }
    // Nor does the last traced texture keep them.
    let mut recent = s.traced_texels.lock_or_recover();
    if recent.as_ref().is_some_and(|(traced, _)| traced == key) {
        *recent = None;
    }
}

/// Where a request's texels come from: an imported texture (its GUID), or the caller's RGBA8
/// texels (base64, rows bottom-up) of a `width` x `height` texture, all of them or only those of
/// `window` (`[x, y, width, height]`).
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TexelSource {
    guid: Option<String>,
    rgba: Option<String>,
    width: Option<u32>,
    height: Option<u32>,
    window: Option<[u32; 4]>,
}

enum Texels {
    Imported(Arc<unbound_assets::texture::ImportedTexture>),
    Given {
        width: u32,
        height: u32,
        window: [u32; 4],
        rgba: Vec<u8>,
    },
}

impl Texels {
    fn texture(&self) -> unbound_assets::sprite_mesh::Texture<'_> {
        use unbound_assets::sprite_mesh::Texture;
        match self {
            Texels::Imported(texture) => match texture.mips.first() {
                // A floating-point texture has no 8-bit alpha to trace.
                Some(mip) => Texture::whole(
                    mip.width as i32,
                    mip.height as i32,
                    (texture.format == unbound_assets::texture::TextureFormat::Rgba8)
                        .then_some(&mip.data[..]),
                ),
                None => Texture::whole(0, 0, None),
            },
            Texels::Given {
                width,
                height,
                window,
                rgba,
            } => Texture {
                window: window.map(|v| v as i32),
                ..Texture::whole(*width as i32, *height as i32, Some(rgba))
            },
        }
    }
}

fn texel_source(s: &RuntimeState, source: &TexelSource) -> Result<Arc<Texels>> {
    if let Some(guid) = &source.guid {
        let guid = guid.to_ascii_lowercase();
        let mut recent = s.traced_texels.lock_or_recover();
        if let Some((key, texels)) = recent.as_ref()
            && *key == guid
        {
            return Ok(texels.clone());
        }
        let texels = Arc::new(Texels::Imported(imported_texture(s, &guid)?));
        *recent = Some((guid, texels.clone()));
        return Ok(texels);
    }
    let (Some(rgba), Some(width), Some(height)) = (&source.rgba, source.width, source.height)
    else {
        bail!("no texels: a texture GUID or RGBA texels with their size are needed");
    };
    let window = source.window.unwrap_or([0, 0, width, height]);
    let [x, y, w, h] = window;
    anyhow::ensure!(
        x.checked_add(w).is_some_and(|r| r <= width)
            && y.checked_add(h).is_some_and(|t| t <= height),
        "the texel window {window:?} is outside the {width}x{height} texture"
    );
    let rgba = crate::fonts::decode_base64(rgba).context("texels are not base64")?;
    anyhow::ensure!(
        rgba.len() == w as usize * h as usize * 4,
        "the texels do not fill a {w}x{h} window"
    );
    Ok(Arc::new(Texels::Given {
        width,
        height,
        window,
        rgba,
    }))
}

/// An imported texture by its asset GUID, or a sprite atlas page by its key.
fn imported_texture(
    s: &RuntimeState,
    key: &str,
) -> Result<Arc<unbound_assets::texture::ImportedTexture>> {
    imported_texture_with_mips(s, key, true)
}

/// Like [`imported_texture`], keeping offloaded CPU `mips` dehydrated when GPU blocks are present.
fn imported_texture_shallow(
    s: &RuntimeState,
    key: &str,
) -> Result<Arc<unbound_assets::texture::ImportedTexture>> {
    imported_texture_with_mips(s, key, false)
}

fn imported_texture_with_mips(
    s: &RuntimeState,
    key: &str,
    hydrate_mips: bool,
) -> Result<Arc<unbound_assets::texture::ImportedTexture>> {
    if let Some(page) = key.strip_prefix(crate::sprite_atlases::PAGE_KEY_PREFIX) {
        let blob = resolve_atlas_page_blob(s, page)?;
        return Ok(Arc::new(crate::sprite_atlases::load_page(
            &s.imports, &blob,
        )?));
    }
    if key.starts_with(GENERATED_KEY_PREFIX) {
        let texture = s.generated.read_or_recover().get(key).cloned();
        return texture.context("the generated texture was destroyed");
    }
    let guid = Guid::parse(key).context("bad guid")?;
    let db = s.db();
    let asset = db.by_guid(guid).context("no such asset")?;
    let meta = PathBuf::from(format!("{}.meta", asset.file.display()));
    note_guid_only_texture(s, asset, &meta);
    let importer = texture_importer(s);
    if hydrate_mips {
        s.imports.get_or_import(&importer, &asset.file, &meta)
    } else {
        s.imports
            .get_or_import_shallow(&importer, &asset.file, &meta)
    }
}

/// Compact source/import metadata for `texture-source` without loading or decompressing texture
/// payloads when a cached `UAI2` header or in-memory entry is available.
fn texture_source_header(
    s: &RuntimeState,
    key: &str,
) -> Result<unbound_assets::texture::TextureSourceHeader> {
    use unbound_assets::{Importer, texture::TextureSourceHeader};
    if key.starts_with(crate::sprite_atlases::PAGE_KEY_PREFIX)
        || key.starts_with(GENERATED_KEY_PREFIX)
    {
        let texture = imported_texture_shallow(s, key)?;
        return Ok(TextureSourceHeader::from_texture(&texture));
    }
    let guid = Guid::parse(key).context("bad guid")?;
    let db = s.db();
    let asset = db.by_guid(guid).context("no such asset")?;
    let mut meta_os = asset.file.as_os_str().to_owned();
    meta_os.push(".meta");
    let meta = PathBuf::from(meta_os);
    note_guid_only_texture(s, asset, &meta);
    let importer_rev = s.texture_importer_rev.load(Ordering::Acquire);
    let compress = GPU_BC.load(Ordering::Relaxed);
    let stamps = file_stamp(&asset.file)
        .filter(|st| st.0 != 0)
        .zip(file_stamp(&meta).filter(|st| st.0 != 0));
    if let Some((f_stamp, m_stamp)) = stamps
        && let Some(entry) = s.texture_source_by_guid.read_or_recover().get(&guid)
        && entry.file_stamp == f_stamp
        && entry.meta_stamp == m_stamp
        && entry.importer_rev == importer_rev
        && entry.compress == compress
    {
        return Ok(entry.header);
    }
    let importer = texture_importer(s);
    let cache_key = s.imports.entry_key(&importer, &asset.file, &meta)?;
    let header = if let Some(header) = s.texture_sources.read_or_recover().get(&cache_key).copied()
    {
        header
    } else {
        let header = match s
            .imports
            .read_header::<TextureSourceHeader>(TextureImporter::KIND, &cache_key)
        {
            Some(header) => header,
            None => {
                let texture = s
                    .imports
                    .get_or_import_shallow(&importer, &asset.file, &meta)?;
                TextureSourceHeader::from_texture(&texture)
            }
        };
        s.texture_sources
            .write_or_recover()
            .insert(cache_key, header);
        header
    };
    if let Some((f_stamp, m_stamp)) = stamps {
        s.texture_source_by_guid.write_or_recover().insert(
            guid,
            TextureSourceStampEntry {
                file_stamp: f_stamp,
                meta_stamp: m_stamp,
                importer_rev,
                compress,
                header,
            },
        );
    }
    Ok(header)
}

/// Runs `f` on the lightweight Play-mode sprite atlas index, building it on first use from YAML
/// and `.meta` definitions without decoding images or compressing atlas pages.
fn with_atlas_index<R>(
    s: &RuntimeState,
    f: impl FnOnce(&crate::sprite_atlases::AtlasIndex) -> R,
) -> R {
    {
        let guard = s.atlas_index.read_or_recover();
        if let Some(index) = guard.as_ref() {
            return f(index);
        }
    }
    let built = crate::sprite_atlases::build_index(
        s.play_mode_atlases
            .as_ref()
            .map(|a| a.paths.as_slice())
            .unwrap_or_default(),
        &s.db(),
    );
    let mut guard = s.atlas_index.write_or_recover();
    let index = guard.get_or_insert(built);
    f(index)
}

/// Ensures the requested Play-mode atlases (plus any variant masters) are packed and merged into
/// `s.atlases`, skipping atlases that are already packed.
fn ensure_play_mode_atlases(s: &RuntimeState, guids: &[Guid]) {
    ensure_play_mode_atlases_inner(s, guids, true);
}

fn ensure_play_mode_atlases_inner(s: &RuntimeState, guids: &[Guid], blocking: bool) {
    if guids.is_empty() {
        return;
    }
    // Fast read-only check before acquiring the pack lock.
    {
        let guard = s.atlases.read_or_recover();
        if let Some(set) = guard.as_ref() {
            if set.cancelled.is_some() {
                return;
            }
            let needs_any = with_atlas_index(s, |idx| {
                !idx.expand_paths(guids.iter().copied(), |g| set.is_resolved(g))
                    .is_empty()
            });
            if !needs_any {
                return;
            }
        }
    }
    let _pack_guard = if blocking {
        s.atlas_pack_lock.lock_or_recover()
    } else {
        match s.atlas_pack_lock.try_lock() {
            Ok(g) => g,
            Err(std::sync::TryLockError::Poisoned(p)) => p.into_inner(),
            Err(std::sync::TryLockError::WouldBlock) => return,
        }
    };
    let missing_paths = {
        let guard = s.atlases.read_or_recover();
        if let Some(set) = guard.as_ref()
            && set.cancelled.is_some()
        {
            return;
        }
        with_atlas_index(s, |idx| {
            idx.expand_paths(guids.iter().copied(), |g| {
                guard.as_ref().is_some_and(|set| set.is_resolved(g))
            })
        })
    };
    if missing_paths.is_empty() {
        return;
    }
    let packed =
        crate::sprite_atlases::pack_all(&missing_paths, &s.db(), &texture_importer(s), &s.imports);
    let mut guard = s.atlases.write_or_recover();
    guard
        .get_or_insert_with(crate::sprite_atlases::AtlasSet::default)
        .merge_play_mode(packed);
}

/// Resolves an atlas page key (`<atlas guid>:<page>[?<property>]`) to its cached page blob key,
/// lazily packing only the referenced atlas if it has not been packed yet.
fn resolve_atlas_page_blob(s: &RuntimeState, page: &str) -> Result<String> {
    if let Some((guid_str, _)) = page.split_once(':')
        && let Some(guid) = Guid::parse(guid_str)
    {
        ensure_play_mode_atlases(s, &[guid]);
    }
    let guard = s.atlases.read_or_recover();
    let set = guard.as_ref().context("no packed sprite atlases")?;
    crate::sprite_atlases::page_blob(set, page)
}

/// Uploads an imported texture (`source`: its file and `.meta`, for an asset) to a handle.
fn upload_imported(
    s: &RuntimeState,
    handle: u64,
    mut texture: unbound_assets::texture::ImportedTexture,
    source: Option<(&std::path::Path, &std::path::Path)>,
    sprite_count: usize,
) -> Result<ImportedTextureInfo> {
    let importer = texture_importer(s);
    if let Some(why) = &texture.approximation {
        static WARNED: std::sync::Mutex<std::collections::BTreeSet<String>> =
            std::sync::Mutex::new(std::collections::BTreeSet::new());
        if WARNED.lock_or_recover().insert(why.clone()) {
            let first =
                source.map_or_else(|| texture.name.clone(), |(f, _)| f.display().to_string());
            tracing::warn!("Unbound: {why} (first: {first})");
        }
    }
    let texture_format = texture.reported_format().unwrap_or(0);
    let format = match texture.format {
        unbound_assets::texture::TextureFormat::Rgba8 => {
            let linear = !texture.srgb
                || texture
                    .deferred_block_format
                    .is_some_and(unbound_assets::texture::BlockFormat::is_eac);
            i32::from(linear)
        }
        unbound_assets::texture::TextureFormat::Rgba32F => {
            // The importer retains float32 working pixels for both HDR storage formats.
            // Honour the target's explicit RGBAFloat override instead of narrowing it to Half.
            let meta = source.context("a floating-point atlas page")?.1;
            let document = unbound_yaml::parse_meta_value(&std::fs::read_to_string(meta)?)?;
            let settings = unbound_assets::meta::importer(&document, "TextureImporter");
            match unbound_assets::texture::platform_format(settings, &importer.build_target) {
                Some(20) => 9, // TextureImporterFormat.RGBAFloat -> TexturePacket RGBAFloat.
                _ => 2,
            }
        }
    };
    let mip_count = texture.mip_count();
    let dimension = texture.dimension();
    // The import's blocks, else BC7 blocks made for the GPU when it samples them, else the
    // pixels.
    let gpu_bc = GPU_BC.load(std::sync::atomic::Ordering::Relaxed);
    // Keep compressed blocks until the renderer chooses a device representation. ETC can
    // carry its cached BC7 fallback too, preserving imports that precede device initialization.
    let gpu_channel = texture.gpu_channel();
    let eac_blocks = texture.blocks.take_if(|b| b.format.is_eac());
    let blocks = texture.blocks.take().filter(|b| {
        b.format.is_bc()
            || b.format.is_astc()
            || (b.format.is_etc()
                && !b.format.is_eac()
                && b.format != unbound_assets::texture::BlockFormat::Etc2Rgba1)
    });
    let (gpu_format, data) = if let Some(eac) = eac_blocks {
        texture.ensure_mips(&s.imports)?;
        let measured = importer.project.encoders.measured_runtime_encoder;
        let mut data = Vec::new();
        for (mip, blocks) in texture.mips.iter().zip(&eac.mips) {
            data.extend_from_slice(&decode_eac_norm_rgba_f32(
                eac.format, blocks, mip.width, mip.height, measured,
            ));
        }
        let code = if eac.format == unbound_assets::texture::BlockFormat::EacR {
            texture_format::R16_UNORM
        } else {
            texture_format::RG16_UNORM
        };
        (code, data)
    } else {
        match (blocks, texture.bc7.take()) {
            (Some(blocks), fallback) => {
                let mut code = block_code(blocks.format, texture.srgb);
                let mut data = concat(&blocks.mips);
                if blocks.format.is_etc()
                    && let Some(fallback) = fallback
                {
                    code += texture_format::ETC_BC7_OFFSET;
                    data.reserve(fallback.iter().map(|m| m.len()).sum());
                    for mip in fallback {
                        data.extend_from_slice(&mip);
                    }
                }
                (code, data)
            }
            (None, Some(blocks)) if gpu_bc => (format + texture_format::BC7_COLOR, concat(&blocks)),
            _ => {
                texture.ensure_mips(&s.imports)?;
                if dimension == 4 {
                    // The import cache keeps bottom-up rows for CPU reads. Cube sampling addresses
                    // each GPU face top-down, so reverse each face's mip rows only for this upload
                    // (a compressed cubemap's blocks are top-down already).
                    for mip in &mut texture.mips {
                        let row = mip.data.len() / mip.height.max(1) as usize;
                        unbound_assets::texture::flip_rows(&mut mip.data, row);
                    }
                }
                // Mip 0 keeps its buffer; the smaller levels are appended to it.
                let total: usize = texture.mips.iter().map(|m| m.data.len()).sum();
                let mut mips = std::mem::take(&mut texture.mips).into_iter();
                let mut data = mips.next().map(|m| m.data).unwrap_or_default();
                data.reserve_exact(total - data.len());
                for mip in mips {
                    data.extend_from_slice(&mip.data);
                }
                let srgb_sampled = format == texture_format::SRGB_RGBA8 && !importer.gamma;
                single_channel_texels(
                    gpu_channel,
                    Some(texture_format),
                    format,
                    srgb_sampled,
                    data,
                )
            }
        }
    };
    let wrap = |w: unbound_assets::texture::WrapMode| w as i32;
    let filter = texture.filter as i32;
    s.backend.read_or_recover().upload_texture(
        handle,
        owned::Texture {
            width: texture.width as i32,
            height: texture.height as i32,
            format: gpu_format,
            mip_count: mip_count as i32,
            data,
            filter_mode: filter,
            wrap_u: wrap(texture.wrap_u),
            wrap_v: wrap(texture.wrap_v),
            wrap_w: wrap(texture.wrap_w),
            aniso_level: texture.aniso,
            render_target: false,
            random_write: false,
            auto_generate_mips: false,
            defer_mips: false,
            retain_resolve: false,
            bind_ms: false,
            depth_compare: None,
            samples: 1,
            depth_bits: 0,
            layers: texture.layers as i32,
            dimension,
            logical: None,
            screen_order: false,
            blue_first: false,
            packed: 0,
        },
    );
    set_texture_mip_bias(handle, texture.mip_bias);
    Ok(ImportedTextureInfo {
        width: texture.width as i32,
        height: texture.height as i32,
        mip_count: mip_count as i32,
        srgb: texture.srgb as i32,
        filter_mode: filter,
        wrap_u: wrap(texture.wrap_u),
        wrap_v: wrap(texture.wrap_v),
        aniso_level: texture.aniso,
        readable: texture.is_readable as i32,
        sprite_count: sprite_count as i32,
        format,
        dimension,
        wrap_w: wrap(texture.wrap_w),
        texture_format,
        usage_mode: texture.usage_mode,
        ignore_mipmap_limit: texture.settings.ignore_mipmap_limit as i32,
    })
}

fn format_bundle_open_result(opened: Result<String>, report_crc: bool) -> Result<String> {
    match opened {
        Err(error) if report_crc => {
            match error.downcast_ref::<unbound_assets::bundle::CrcMismatch>() {
                Some(m) => Ok(serde_json::json!({
                    "crcMismatch": { "expected": m.expected, "actual": m.actual }
                })
                .to_string()),
                None => Err(error),
            }
        }
        other => other,
    }
}

fn decode_bundle_base64(text: &str) -> Result<Vec<u8>> {
    use base64::Engine as _;
    if text.bytes().any(|b| b == b'\n' || b == b'\r') {
        let cleaned: Vec<u8> = text.bytes().filter(|&b| b != b'\n' && b != b'\r').collect();
        base64::engine::general_purpose::STANDARD
            .decode(&cleaned)
            .context("bundle data is not base64")
    } else {
        base64::engine::general_purpose::STANDARD
            .decode(text)
            .context("bundle data is not base64")
    }
}

enum MainTypePeek {
    Fallback,
    Default,
    Texture2D,
    Cubemap,
    Texture2DArray,
    Texture3D,
    Object {
        class_id: i32,
        file_id: i64,
        script_guid: Option<String>,
        script_file_id: i64,
    },
}

fn peek_main_type_for_asset(kind: &str, asset: &unbound_project::assetdb::Asset) -> MainTypePeek {
    match kind {
        "texture" => {
            if asset_importer(asset) == "IHVImageFormatImporter" {
                match unbound_assets::texture::ihv::peek_shape(&asset.file) {
                    Some(unbound_assets::texture::TextureShape::Cube) => MainTypePeek::Cubemap,
                    Some(unbound_assets::texture::TextureShape::Texture2D) => {
                        MainTypePeek::Texture2D
                    }
                    _ => MainTypePeek::Default,
                }
            } else if !unbound_assets::texture::has_valid_image_header(&asset.file) {
                MainTypePeek::Default
            } else {
                match unbound_assets::meta::peek_texture_meta_shape(&asset.file) {
                    Some(unbound_assets::texture::TextureShape::Texture2D) => {
                        MainTypePeek::Texture2D
                    }
                    Some(unbound_assets::texture::TextureShape::Cube) => MainTypePeek::Cubemap,
                    Some(unbound_assets::texture::TextureShape::Texture2DArray) => {
                        MainTypePeek::Texture2DArray
                    }
                    Some(unbound_assets::texture::TextureShape::Texture3D) => {
                        MainTypePeek::Texture3D
                    }
                    None => MainTypePeek::Fallback,
                }
            }
        }
        "yaml" => match unbound_assets::meta::peek_main_object(&asset.file) {
            unbound_assets::meta::MainObjectPeek::Found(h) => MainTypePeek::Object {
                class_id: h.class_id,
                file_id: h.file_id,
                script_guid: h.script_guid,
                script_file_id: h.script_file_id,
            },
            unbound_assets::meta::MainObjectPeek::EmptyOrInvalid => MainTypePeek::Default,
            unbound_assets::meta::MainObjectPeek::Unsupported => MainTypePeek::Fallback,
        },
        _ => MainTypePeek::Fallback,
    }
}

/// Binary `asset-main-types-batch` (`Native.CallBinary`): parallel header-only inspection of
/// unloaded assets in `AssetDb`.
/// - `mode == 0`: peeks main types for all `"texture"` and `"yaml"` assets (zero asset loads).
/// - `mode == 1`: peeks `(script_guid, file_id)` for all `.asset` files (for `FindAssets("t:...")`).
fn asset_main_types_batch_binary(request: &str, _blob: &[u8]) -> Result<Vec<u8>> {
    #[derive(serde::Deserialize, Default)]
    struct Request {
        #[serde(default)]
        mode: u8,
    }
    let r: Request = if request.is_empty() || request == "{}" {
        Request::default()
    } else {
        serde_json::from_str(request)?
    };
    let s = state();
    let db = s.db();
    if r.mode == 1 {
        let targets: Vec<(Guid, PathBuf)> = db
            .iter()
            .filter(|a| {
                !a.is_folder
                    && a.file
                        .extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
            })
            .map(|a| (a.guid, a.file.clone()))
            .collect();
        return Ok(encode_asset_scripts_batch(&targets));
    }
    let targets: Vec<(&'static str, unbound_project::assetdb::Asset)> = db
        .iter()
        .filter_map(|a| {
            if a.is_folder {
                return None;
            }
            let (kind, _) = effective_kind(s, a);
            matches!(kind, "texture" | "yaml").then(|| (kind, a.clone()))
        })
        .collect();
    Ok(encode_main_types_batch(&targets))
}

fn encode_main_types_batch(targets: &[(&'static str, unbound_project::assetdb::Asset)]) -> Vec<u8> {
    use rayon::prelude::*;

    let results: Vec<(Guid, MainTypePeek)> = if targets.len() >= 16 {
        targets
            .par_iter()
            .map(|(kind, asset)| (asset.guid, peek_main_type_for_asset(kind, asset)))
            .collect()
    } else {
        targets
            .iter()
            .map(|(kind, asset)| (asset.guid, peek_main_type_for_asset(kind, asset)))
            .collect()
    };

    let mut out = Vec::with_capacity(4 + results.len() * 40);
    out.extend_from_slice(&(results.len() as u32).to_le_bytes());
    for (guid, peek) in results {
        let guid_hex = guid.to_string();
        out.extend_from_slice(guid_hex.as_bytes());
        match peek {
            MainTypePeek::Fallback => out.push(0),
            MainTypePeek::Default => out.push(1),
            MainTypePeek::Texture2D => out.push(2),
            MainTypePeek::Cubemap => out.push(3),
            MainTypePeek::Texture2DArray => out.push(4),
            MainTypePeek::Texture3D => out.push(5),
            MainTypePeek::Object {
                class_id,
                script_guid,
                script_file_id,
                ..
            } => {
                out.push(6);
                out.extend_from_slice(&class_id.to_le_bytes());
                let sg = script_guid.as_deref().unwrap_or("");
                let sg_bytes = sg.as_bytes();
                let sg_len = sg_bytes.len().min(255);
                out.push(sg_len as u8);
                out.extend_from_slice(&sg_bytes[..sg_len]);
                out.extend_from_slice(&script_file_id.to_le_bytes());
            }
        }
    }
    out
}

fn encode_asset_scripts_batch(targets: &[(Guid, PathBuf)]) -> Vec<u8> {
    use rayon::prelude::*;

    let results: Vec<(Guid, String, i64)> = if targets.len() >= 16 {
        targets
            .par_iter()
            .map(|(guid, file)| {
                let (script, file_id) = read_asset_script_ref(file).unwrap_or_default();
                (*guid, script, file_id)
            })
            .collect()
    } else {
        targets
            .iter()
            .map(|(guid, file)| {
                let (script, file_id) = read_asset_script_ref(file).unwrap_or_default();
                (*guid, script, file_id)
            })
            .collect()
    };

    let mut out = Vec::with_capacity(4 + results.len() * 48);
    out.extend_from_slice(&(results.len() as u32).to_le_bytes());
    for (guid, script, file_id) in results {
        let guid_hex = guid.to_string();
        out.extend_from_slice(guid_hex.as_bytes());
        out.push(7);
        let sg_bytes = script.as_bytes();
        let sg_len = sg_bytes.len().min(255);
        out.push(sg_len as u8);
        out.extend_from_slice(&sg_bytes[..sg_len]);
        out.extend_from_slice(&file_id.to_le_bytes());
    }
    out
}

/// Binary `project-imports-stat` (`Native.CallBinary`): parallel file `stat` + SIMD BLAKE3
/// content hashing for `UnityEditor.ProjectImports`, avoiding managed `FileInfo`/`SHA256` overhead
/// and warming [`unbound_assets::AssetCache`] with the freshly computed BLAKE3 stamps.
///
/// Request blob layout (little-endian):
/// - `count: u32`
/// - Repeated `count` times: `path_len: u32`, `path_utf8: [u8; path_len]`,
///   `has_known_blake3: u8`, `known_size: i64`, `known_ticks: i64`
///
/// Response blob layout (little-endian, fixed 49 bytes per entry):
/// - `status: u8` (`0`=Missing, `1`=Folder, `2`=Unchanged, `3`=Blake3, `4`=Unreadable)
/// - `size: i64`, `ticks: i64`, `hash: [u8; 32]`
fn project_imports_stat_binary(blob: &[u8]) -> Result<Vec<u8>> {
    let cache = STATE.get().map(|s| &s.imports);
    project_imports_stat_binary_with_cache(blob, cache)
}

fn system_time_to_dotnet_ticks(time: std::time::SystemTime) -> (i64, u128) {
    const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;
    const TICKS_PER_SEC: i64 = 10_000_000;
    match time.duration_since(std::time::UNIX_EPOCH) {
        Ok(d) => {
            let ticks = UNIX_EPOCH_TICKS
                .saturating_add((d.as_secs() as i64).saturating_mul(TICKS_PER_SEC))
                .saturating_add((d.subsec_nanos() / 100) as i64);
            (ticks, d.as_nanos())
        }
        Err(err) => {
            let d = err.duration();
            let sub_ticks = (d.subsec_nanos() as i64 + 99) / 100;
            let ticks = UNIX_EPOCH_TICKS
                .saturating_sub((d.as_secs() as i64).saturating_mul(TICKS_PER_SEC))
                .saturating_sub(sub_ticks);
            (ticks, 0)
        }
    }
}

fn hash_file_blake3(path: &std::path::Path, size: u64) -> std::io::Result<([u8; 32], u64)> {
    const SMALL_READ_LIMIT: u64 = 256 * 1024;
    if size <= SMALL_READ_LIMIT {
        let bytes = std::fs::read(path)?;
        return Ok((*blake3::hash(&bytes).as_bytes(), bytes.len() as u64));
    }
    let mut file = std::fs::File::open(path)?;
    let mut hasher = blake3::Hasher::new();
    let mut buf = [0u8; 64 * 1024];
    let mut total_read = 0u64;
    loop {
        let n = match std::io::Read::read(&mut file, &mut buf) {
            Ok(0) => break,
            Ok(n) => n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e),
        };
        total_read += n as u64;
        hasher.update(&buf[..n]);
    }
    Ok((*hasher.finalize().as_bytes(), total_read))
}

fn project_imports_stat_binary_with_cache(
    blob: &[u8],
    cache: Option<&unbound_assets::AssetCache>,
) -> Result<Vec<u8>> {
    use rayon::prelude::*;

    const RESP_ENTRY_BYTES: usize = 1 + 8 + 8 + 32;
    const STATUS_MISSING: u8 = 0;
    const STATUS_FOLDER: u8 = 1;
    const STATUS_UNCHANGED: u8 = 2;
    const STATUS_BLAKE3: u8 = 3;
    const STATUS_UNREADABLE: u8 = 4;

    if blob.len() < 4 {
        anyhow::bail!("project-imports-stat blob truncated (missing count)");
    }
    let count = u32::from_le_bytes(blob[0..4].try_into().unwrap()) as usize;
    if count > (blob.len() - 4) / 21 {
        anyhow::bail!("project-imports-stat blob truncated (count exceeds payload)");
    }
    let mut pos = 4usize;
    struct Item<'a> {
        path: &'a str,
        has_known: bool,
        known_size: i64,
        known_ticks: i64,
    }
    let mut items = Vec::with_capacity(count);
    for _ in 0..count {
        if blob.len().saturating_sub(pos) < 4 {
            anyhow::bail!("project-imports-stat blob truncated (path_len)");
        }
        let path_len = u32::from_le_bytes(blob[pos..pos + 4].try_into().unwrap()) as usize;
        pos += 4;
        if blob.len().saturating_sub(pos) < path_len.saturating_add(17) {
            anyhow::bail!("project-imports-stat blob truncated (entry body)");
        }
        let path = std::str::from_utf8(&blob[pos..pos + path_len])
            .context("project-imports-stat path is not UTF-8")?;
        pos += path_len;
        let has_known = blob[pos] != 0;
        pos += 1;
        let known_size = i64::from_le_bytes(blob[pos..pos + 8].try_into().unwrap());
        pos += 8;
        let known_ticks = i64::from_le_bytes(blob[pos..pos + 8].try_into().unwrap());
        pos += 8;
        items.push(Item {
            path,
            has_known,
            known_size,
            known_ticks,
        });
    }

    let stat_one = |item: &Item<'_>| -> (
        u8,
        i64,
        i64,
        [u8; 32],
        Option<(String, u128, u64, [u8; 32])>,
    ) {
        if item.path.is_empty() {
            return (STATUS_MISSING, -1, 0, [0u8; 32], None);
        }
        let path = std::path::Path::new(item.path);
        let meta = match std::fs::metadata(path) {
            Ok(m) => m,
            Err(_) => return (STATUS_MISSING, -1, 0, [0u8; 32], None),
        };
        if meta.is_dir() {
            return (STATUS_FOLDER, 0, 0, [0u8; 32], None);
        }
        let size_u64 = meta.len();
        let size = size_u64 as i64;
        let (ticks, mtime_ns) = meta
            .modified()
            .map(system_time_to_dotnet_ticks)
            .unwrap_or((0, 0));
        if item.has_known && item.known_size == size && item.known_ticks == ticks {
            return (STATUS_UNCHANGED, size, ticks, [0u8; 32], None);
        }
        if let Some(c) = cache
            && let Some(hash) = c.cached_hash(path, mtime_ns, size_u64)
        {
            return (STATUS_BLAKE3, size, ticks, hash, None);
        }
        match hash_file_blake3(path, size_u64) {
            Ok((hash, read_len)) => {
                let record = (cache.is_some() && mtime_ns != 0 && read_len == size_u64)
                    .then(|| (item.path.to_string(), mtime_ns, size_u64, hash));
                (STATUS_BLAKE3, size, ticks, hash, record)
            }
            Err(_) => (STATUS_UNREADABLE, size, ticks, [0u8; 32], None),
        }
    };

    let results: Vec<_> = if items.len() >= 32 {
        items.par_iter().map(stat_one).collect()
    } else {
        items.iter().map(stat_one).collect()
    };

    let mut out = Vec::with_capacity(results.len() * RESP_ENTRY_BYTES);
    let mut to_record = Vec::new();
    for (status, size, ticks, hash, record) in results {
        out.push(status);
        out.extend_from_slice(&size.to_le_bytes());
        out.extend_from_slice(&ticks.to_le_bytes());
        out.extend_from_slice(&hash);
        if let Some(r) = record {
            to_record.push(r);
        }
    }
    if let Some(c) = cache
        && !to_record.is_empty()
    {
        c.record_hashes(to_record);
    }
    Ok(out)
}

/// Binary `bundle-open` (`Native.CallBinary`): raw archive bytes arrive directly in `blob`,
/// avoiding Base64 encoding/decoding and giant JSON payloads on `LoadFromMemory`/`LoadFromStream`.
fn open_bundle_binary(request: &str, blob: &[u8]) -> Result<String> {
    #[derive(serde::Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(default)]
        crc: u32,
        #[serde(default)]
        report_crc: bool,
    }
    let r: Request = serde_json::from_str(request)?;
    let opened = crate::bundles::open(blob, r.crc);
    format_bundle_open_result(opened, r.report_crc)
}

/// `bundle-open`: an AssetBundle from a file (at `offset`) or from base64 `data`; a nonzero `crc`
/// is checked against its uncompressed content before it is registered (0, or none, skips it).
/// With `reportCrc` a mismatch answers `{"crcMismatch": {"expected", "actual"}}` instead of failing.
fn open_bundle(request: &str) -> Result<String> {
    #[derive(serde::Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(default)]
        path: Option<String>,
        #[serde(default)]
        offset: u64,
        #[serde(default)]
        data: Option<String>,
        #[serde(default)]
        crc: u32,
        #[serde(default)]
        report_crc: bool,
    }
    let r: Request = serde_json::from_str(request)?;
    let opened = match (r.path, r.data) {
        (Some(path), _) => crate::bundles::open_file(&path, r.offset, r.crc),
        (None, Some(data)) => {
            let bytes = decode_bundle_base64(&data)?;
            crate::bundles::open_owned(bytes, r.crc)
        }
        _ => anyhow::bail!("bundle-open needs a path or data"),
    };
    format_bundle_open_result(opened, r.report_crc)
}

/// `bundle-cache-form`: writes the archive at `source` to `dest` in the form the AssetBundle cache
/// keeps it (LZ4 when `compress`, else uncompressed;
/// [`unbound_assets::bundle_cache::cache_form`]) and answers the room it needs (`required`) and
/// whether it was rewritten.
fn bundle_cache_form(request: &str) -> Result<String> {
    #[derive(serde::Deserialize)]
    struct Request {
        source: String,
        dest: String,
        compress: bool,
    }
    let r: Request = serde_json::from_str(request)?;
    let data =
        std::fs::read(&r.source).with_context(|| format!("reading the download {}", r.source))?;
    let form = unbound_assets::bundle_cache::cache_form(&data, r.compress)?;
    std::fs::write(&r.dest, &form.data).with_context(|| format!("writing {}", r.dest))?;
    Ok(
        serde_json::json!({ "required": form.required_space, "rewritten": form.rewritten })
            .to_string(),
    )
}

/// A .meta tree as the managed side sends it (maps as objects, sequences as arrays, scalars as
/// text).
fn json_to_yaml(value: &serde_json::Value) -> unbound_yaml::Value {
    use serde_json::Value as Json;
    use unbound_yaml::Value;
    match value {
        Json::Null => Value::Null,
        Json::String(text) => Value::Scalar(text.clone()),
        Json::Bool(b) => Value::Scalar(if *b { "1" } else { "0" }.to_string()),
        Json::Number(n) => Value::Scalar(n.to_string()),
        Json::Array(items) => Value::Seq(items.iter().map(json_to_yaml).collect()),
        Json::Object(map) => Value::Map(
            map.iter()
                .map(|(k, v)| (k.clone(), json_to_yaml(v)))
                .collect::<Vec<_>>()
                .into(),
        ),
    }
}

#[cfg(test)]
mod tests {
    /// A bundle clip's key carries whether it is ambisonic (AudioClip's m_Ambisonic) to the
    /// mixer; the bundle reader gets the key without the mark.
    #[test]
    fn bundle_audio_keys_carry_the_ambisonic_flag() {
        let plain = "bundle:7/CAB-x.resource:128:4096:0";
        assert_eq!(super::split_bundle_audio_key(plain), (plain, false));
        assert_eq!(
            super::split_bundle_audio_key(&format!("{plain}{}", super::BUNDLE_AMBISONIC_SUFFIX)),
            (plain, true)
        );
    }

    /// An importer override is set for a precompiled importer too (tests/projects/importselfload:
    /// the Editor imports with the override its `.meta` sets).
    #[test]
    fn an_override_of_a_precompiled_importer_is_set() {
        let dir = std::env::temp_dir().join(format!("unbound-dll-override-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("Art.png");
        std::fs::write(
            dir.join("Art.png.meta"),
            "fileFormatVersion: 2\nguid: 1\nimporterOverride:\n  nativeImporterType: 2089858483\nScriptedImporter:\n  script: {fileID: -1234567, guid: 0123456789abcdef0123456789abcdef, type: 3}\n",
        )
        .unwrap();
        let asset = unbound_project::assetdb::Asset {
            guid: Guid::parse("00000000000000000000000000000001").unwrap(),
            path: "Assets/Art.png".into(),
            file: file.clone(),
            is_folder: false,
            labels: vec![],
            importer: Some("ScriptedImporter".into()),
            bundle: Default::default(),
            execution_order: 0,
            info: Default::default(),
        };
        // Unbound does not run a precompiled importer as a scripted import of its own, yet the
        // override is set.
        assert!(unbound_assets::meta::scripted_importer_of(&file).is_none());
        assert!(super::importer_override_set(&asset));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// A GUID-only `.meta` written again gets the section the Editor writes (the reference's
    /// `labelled.*` files after their GUID and labels); the texture, audio and unknown kinds none.
    #[test]
    fn guid_only_metas_get_the_editors_section_where_measured() {
        let snapshots = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join(
            "../../tests/projects/scenesave/Reference/unity-6000.0.71f1/label-metas/snapshots",
        );
        let context = unbound_assets::new_meta::MetaContext::default();
        for name in [
            "Notes.txt",
            "Data.json",
            "MatEdit.mat",
            "Thing.prefab",
            "Level.unity",
            "Folder",
            "Unlit.shader",
            "Style.uss",
            "Bouncy.physicMaterial",
            "Move.anim",
            "Basic.controller",
            "DataSaved.asset",
        ] {
            let file = std::path::Path::new("Assets/Labels").join(name);
            let kind = super::label_meta_importer(&file, name == "Folder")
                .unwrap_or_else(|| panic!("{name}"));
            let written =
                std::fs::read_to_string(snapshots.join(format!("labelled.{name}.meta"))).unwrap();
            let expected: String = written
                .lines()
                .skip(2)
                .filter(|line| *line != "labels:" && !line.starts_with("- "))
                .map(|line| format!("{line}\n"))
                .collect();
            assert_eq!(
                super::meta_section(kind, &file, &context),
                expected,
                "{name}"
            );
        }
        // A texture and a sound write their oldest settings (new_meta's
        // guid_only_sections_match_the_editor compares them with these snapshots).
        use unbound_assets::new_meta::NewImporter;
        for (name, kind) in [
            ("Tex.png", NewImporter::Texture),
            ("Beep.wav", NewImporter::Audio),
        ] {
            assert_eq!(
                super::label_meta_importer(std::path::Path::new(name), false),
                Some(kind),
                "{name}"
            );
        }
        for name in ["Other.xyz", "Model.fbx"] {
            assert!(
                super::label_meta_importer(std::path::Path::new(name), false).is_none(),
                "{name}"
            );
        }
    }

    /// A GUID-only texture's importer settings and written section are the oldest (a cube map's)
    /// only where its import takes them: a 16x16 image, not a 153x100 one (whose cube map layout is
    /// not measured), nor a streaming asset (DefaultImporter).
    #[test]
    fn guid_only_texture_sections_follow_the_import() {
        let dir = std::env::temp_dir().join(format!("unbound-guid-only-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let context = unbound_assets::new_meta::MetaContext {
            platforms: vec![],
            mode_2d: false,
        };
        let png = |name: &str, width, height| {
            let file = dir.join(name);
            let rgba = [1u8, 2, 3, 255].repeat((width * height) as usize);
            std::fs::write(
                &file,
                unbound_assets::png_writer::write(width, height, &rgba),
            )
            .unwrap();
            let bytes = std::fs::read(&file).unwrap();
            let cube = unbound_assets::texture::guid_only_cube_measured(&file, &bytes);
            (file, cube)
        };
        let (square, square_cube) = png("Square.png", 16, 16);
        let body =
            super::guid_only_body_of(&square, "TextureImporter", &context, || square_cube).unwrap();
        assert_eq!(body.get("textureShape").and_then(|v| v.as_str()), Some("2"));
        let section =
            super::label_section_of(&square, false, "TextureImporter", &context, || square_cube)
                .unwrap();
        assert!(
            section.starts_with("TextureImporter:\n") && section.contains("\n  textureShape: 2\n")
        );
        let (between, between_cube) = png("Between.png", 153, 100);
        assert!(
            super::guid_only_body_of(&between, "TextureImporter", &context, || between_cube)
                .is_none()
        );
        assert_eq!(
            super::label_section_of(&between, false, "TextureImporter", &context, || {
                between_cube
            }),
            None
        );
        assert!(
            super::guid_only_body_of(&square, "DefaultImporter", &context, || square_cube)
                .is_none()
        );
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// The extension picks a file's ScriptedImporter, whatever its `.meta` names
    /// (tests/projects/importerpick): the extension's, an override for it the `.meta` names, the
    /// Editor's own the `.meta` names, none for a project's of another extension; before the
    /// project's importers are known, the `.meta`'s.
    #[test]
    fn the_extension_picks_the_scripted_importer() {
        let foo = ("aaaa".to_string(), 11500000);
        let bar = ("bbbb".to_string(), 11500000);
        let tree = (unbound_assets::meta::BUILTIN_SCRIPT_GUID.to_string(), 12405);
        let gone = ("cccc".to_string(), 11500000);
        let registry = super::ScriptedExtensions {
            defaults: [
                ("foo".to_string(), foo.clone()),
                ("bar".to_string(), bar.clone()),
            ]
            .into(),
            keep_meta: ["dllext".to_string()].into(),
            rejected: ["both".to_string()].into(),
            loaded: ["aaaa".to_string(), "bbbb".to_string()].into(),
            ..Default::default()
        };
        let pick = |named: Option<&(String, i64)>, ext, overridden| {
            super::effective_of(Some(&registry), named.cloned(), ext, overridden)
        };
        assert_eq!(pick(Some(&bar), "foo", false), Some(foo.clone()));
        assert_eq!(pick(None, "FOO", false), Some(foo.clone()));
        assert_eq!(pick(Some(&foo), "qux", false), None);
        assert_eq!(pick(Some(&foo), "txt", false), None);
        // An extension two importers declare: its files get the native importer or the
        // DefaultImporter (Unity's RegisterScriptedImporters rejects both), whichever script the
        // `.meta` names, loaded or not; an override still keeps it.
        assert_eq!(pick(Some(&foo), "both", false), None);
        assert_eq!(pick(Some(&gone), "both", false), None);
        assert_eq!(pick(Some(&tree), "both", false), None);
        assert_eq!(pick(Some(&foo), "both", true), Some(foo.clone()));
        // A native extension a loaded importer declares is in no list: the native importer.
        assert_eq!(pick(Some(&foo), "json", false), None);
        // A plug-in's importer's (or a native) extension: the `.meta` decides.
        assert_eq!(pick(Some(&foo), "dllext", false), Some(foo.clone()));
        assert_eq!(pick(None, "dllext", false), None);
        // A project script that is no loaded ScriptedImporter keeps the `.meta`'s importer.
        assert_eq!(pick(Some(&gone), "qux", false), Some(gone.clone()));
        assert_eq!(pick(Some(&gone), "foo", false), Some(foo.clone()));
        // An importer override keeps the named importer (importselfload).
        assert_eq!(pick(Some(&bar), "foo", true), Some(bar.clone()));
        assert_eq!(pick(Some(&foo), "qux", true), Some(foo.clone()));
        assert_eq!(pick(Some(&tree), "st9", false), Some(tree.clone()));
        assert_eq!(
            super::effective_of(None, Some(foo.clone()), "qux", false),
            Some(foo.clone())
        );
    }

    /// An override's type hash names a loaded importer (any case); an unknown hash or none names
    /// none (the `.meta`'s sections then decide).
    #[test]
    fn an_override_hash_names_a_loaded_importer() {
        let registry = super::ScriptedExtensions {
            overrides: [(
                "104ddd7902d5b6bcff8d6316c3d1f5bc".to_string(),
                (
                    ("aaaa".to_string(), 11500000),
                    ["aaaa".to_string(), "cccc".to_string()].into(),
                ),
            )]
            .into(),
            ..Default::default()
        };
        let over = Some(("aaaa".to_string(), 11500000));
        let hash = || Some("104DDD7902D5B6BCFF8D6316C3D1F5BC".to_string());
        assert_eq!(super::override_of(&registry, hash(), None), over);
        // The `.meta` names another script file of the class: kept; one of another class: the
        // class's own.
        let other_file = ("CCCC".to_string(), 11500000);
        assert_eq!(
            super::override_of(&registry, hash(), Some(&other_file)),
            Some(("cccc".to_string(), 11500000))
        );
        let other_class = ("dddd".to_string(), 11500000);
        assert_eq!(
            super::override_of(&registry, hash(), Some(&other_class)),
            over
        );
        assert_eq!(
            super::override_of(
                &registry,
                Some("7f3acfa06d31e57fb7a5b8b20dd8aa20".to_string()),
                None
            ),
            None
        );
        assert_eq!(super::override_of(&registry, None, Some(&other_file)), None);
    }

    /// The registry the editor domain's ScriptedImporters give: a native importer's extension is
    /// the native importer's whoever declares it (answered apart, in no list, so a loaded importer
    /// the `.meta` names does not import it), a plug-in importer's extension leaves the `.meta` to
    /// decide unless it is native, a rejected one is no importer's.
    #[test]
    fn a_native_extension_stays_the_native_importers() {
        let foo = ("AAAA".to_string(), 11500000);
        let (registry, native) = super::scripted_registry(
            [
                ("json".to_string(), foo.clone()),
                (".Foo".to_string(), foo.clone()),
                ("dds".to_string(), foo.clone()),
            ],
            &["json".to_string(), "dllext".to_string()],
            &["both".to_string()],
            &["AAAA".to_string()],
        );
        assert_eq!(native, ["dds", "json"]);
        assert_eq!(registry.keep_meta, ["dllext".to_string()].into());
        assert_eq!(
            registry.defaults,
            [("foo".to_string(), ("aaaa".to_string(), 11500000))].into()
        );
        let pick = |ext, overridden| {
            super::effective_of(Some(&registry), Some(foo.clone()), ext, overridden)
        };
        assert_eq!(pick("json", false), None);
        assert_eq!(pick("dds", false), None);
        assert_eq!(pick("json", true), Some(("aaaa".to_string(), 11500000)));
        assert_eq!(pick("both", false), None);
        assert_eq!(pick("foo", false), Some(("aaaa".to_string(), 11500000)));
    }

    /// A new file's importer once the project's ScriptedImporters are known (tests/projects/
    /// importerpick open/New.*): the declaring project importer, the DefaultImporter for an
    /// extension nobody declares; none for a plug-in's, a rejected, an Editor's own importer's
    /// extension (also beside a project's) and a file without an extension.
    #[test]
    fn a_new_file_takes_its_extensions_importer_once_the_projects_are_known() {
        use unbound_assets::new_meta::NewImporter;
        let foo = ("fe7149dab52c402586c2710ef982d2dd".to_string(), 11500000);
        let (registry, _) = super::scripted_registry(
            [
                ("foo".to_string(), foo.clone()),
                ("index".to_string(), foo.clone()),
            ],
            &["dllext".to_string()],
            &["both".to_string()],
            &[foo.0.clone()],
        );
        let of = |ext| super::new_importer_of(ext, &registry);
        assert_eq!(
            of("foo"),
            Some(NewImporter::ProjectScripted {
                script: unbound_yaml::Guid::parse(&foo.0).unwrap(),
                file_id: 11500000
            })
        );
        assert_eq!(of("qux"), Some(NewImporter::Default));
        for none in [
            "dllext",
            "both",
            "index",
            "device",
            "graphicsstate",
            "~aindex0a",
            "",
            "spm",
            "mp4",
        ] {
            assert_eq!(of(none), None, "{none}");
        }
        // Only the search index entries' own sixteen extensions are the Editor's.
        assert_eq!(of("~aindex10"), Some(NewImporter::Default));
    }

    /// The importer an extension has natively is named from one table: the measured importers of
    /// existing assets, else of new `.meta` files.
    #[test]
    fn the_native_importer_is_named_from_one_table() {
        assert_eq!(
            super::native_importer("Assets/a.png"),
            Some("TextureImporter")
        );
        assert_eq!(
            super::native_importer("Assets/a.hlsl"),
            Some("ShaderIncludeImporter")
        );
        assert_eq!(
            super::native_importer("Assets/a.flac"),
            Some("AudioImporter")
        );
        assert_eq!(
            super::native_importer("Assets/a.uss"),
            Some("ScriptedImporter")
        );
        assert_eq!(
            super::native_importer("Assets/a.unity"),
            Some("DefaultImporter")
        );
        assert_eq!(super::native_importer("Assets/a.qux"), None);
        assert!(super::has_native_importer("txt") && super::has_native_importer("cginc"));
        // The Manual's supported types beyond Unbound's lists; not `.svg` (a package's importer).
        for ext in ["dds", "MP4", "max", "skp", "unity", "rsp"] {
            assert!(super::has_native_importer(ext), "{ext}");
        }
        for ext in [
            "foo",
            "svg",
            "sbsar",
            "st9",
            "psb",
            "shadergraph",
            "inputactions",
            "modulecompilationtrigger",
        ] {
            assert!(!super::has_native_importer(ext), "{ext}");
        }
        assert_eq!(
            unbound_assets::new_meta::builtin_uitk_importer("uss"),
            Some(12385)
        );
        assert_eq!(
            unbound_assets::new_meta::builtin_uitk_importer("TSS"),
            Some(12388)
        );
        assert_eq!(
            unbound_assets::new_meta::builtin_uitk_importer("uxml"),
            Some(13804)
        );
        assert_eq!(unbound_assets::new_meta::builtin_uitk_importer("txt"), None);

        let mut guid_only = unbound_yaml::parse_value("fileFormatVersion: 2\nguid: 1\n").unwrap();
        super::with_effective_importer(
            &mut guid_only,
            Some((unbound_assets::meta::BUILTIN_SCRIPT_GUID.into(), 12385)),
            super::DropBuiltin::None,
        );
        let uss_script = guid_only
            .get("ScriptedImporter")
            .unwrap()
            .get("script")
            .unwrap();
        assert_eq!(uss_script.get("fileID").unwrap().as_str(), Some("12385"));
        assert_eq!(uss_script.get("type").unwrap().as_str(), Some("0"));

        // Rejected built-in UI Toolkit extension drops its ScriptedImporter section when effective is None.
        let mut rejected_uss = guid_only.clone();
        super::with_effective_importer(&mut rejected_uss, None, super::DropBuiltin::UiToolkit);
        assert!(rejected_uss.get("ScriptedImporter").is_none());

        // Non-rejected built-in ScriptedImporter (e.g. SpeedTree9Importer 12405) is preserved under UiToolkit drop.
        let mut st9 = unbound_yaml::parse_value(
            "fileFormatVersion: 2\nguid: 1\nScriptedImporter:\n  script: {fileID: 12405, guid: 0000000000000000e000000000000000, type: 0}\n",
        )
        .unwrap();
        super::with_effective_importer(&mut st9, None, super::DropBuiltin::UiToolkit);
        assert!(st9.get("ScriptedImporter").is_some());

        // Path-aware helper used by load_importer_settings:
        let (registry, _) = super::scripted_registry(
            vec![("foo".into(), ("aaaa".into(), 11500000))],
            &[],
            &[],
            &["aaaa".into()],
        );
        let (rejected_registry, _) = super::scripted_registry(
            vec![("foo".into(), ("aaaa".into(), 11500000))],
            &[],
            &["uss".into()],
            &["aaaa".into()],
        );

        // (a) Stale StyleSheetImporter .meta under Assets/StreamingAssets/Moved.uss is dropped
        //     even when .uss is NOT rejected.
        let mut moved_uss = guid_only.clone();
        super::apply_effective_importer_meta(
            &mut moved_uss,
            "Assets/StreamingAssets/Moved.uss",
            "uss",
            None,
            None,
            false,
            Some(&registry),
            true,
        );
        assert!(moved_uss.get("ScriptedImporter").is_none());

        // (b) Stale SpeedTree9Importer .meta under Assets/StreamingAssets/Tree.st9 is dropped.
        let mut moved_st9 = st9.clone();
        super::apply_effective_importer_meta(
            &mut moved_st9,
            "Assets/StreamingAssets/Tree.st9",
            "st9",
            Some((unbound_assets::meta::BUILTIN_SCRIPT_GUID.into(), 12405)),
            None,
            false,
            Some(&registry),
            true,
        );
        assert!(moved_st9.get("ScriptedImporter").is_none());

        // (c) DefaultImporter .meta with userData/assetBundleName under Assets/StreamingAssets/Data.foo
        //     is preserved even when a project ScriptedImporter declares .foo.
        let mut streaming_foo = unbound_yaml::parse_value(
            "fileFormatVersion: 2\nguid: 1\nDefaultImporter:\n  userData: keep-me\n  assetBundleName: streaming-pack\n",
        )
        .unwrap();
        super::apply_effective_importer_meta(
            &mut streaming_foo,
            "Assets/StreamingAssets/Data.foo",
            "foo",
            None,
            None,
            false,
            Some(&registry),
            true,
        );
        assert!(streaming_foo.get("ScriptedImporter").is_none());
        let default_section = streaming_foo.get("DefaultImporter").unwrap();
        assert_eq!(
            default_section.get("userData").and_then(|v| v.as_str()),
            Some("keep-me")
        );
        assert_eq!(
            default_section
                .get("assetBundleName")
                .and_then(|v| v.as_str()),
            Some("streaming-pack")
        );

        // (d) Control: nested Assets/Data/StreamingAssets/Data.foo is NOT special -> gets FooImporter.
        let mut nested_foo = streaming_foo.clone();
        super::apply_effective_importer_meta(
            &mut nested_foo,
            "Assets/Data/StreamingAssets/Data.foo",
            "foo",
            None,
            None,
            false,
            Some(&registry),
            true,
        );
        assert!(nested_foo.get("DefaultImporter").is_none());
        assert_eq!(
            nested_foo
                .get("ScriptedImporter")
                .and_then(|s| s.get("script"))
                .and_then(|s| s.get("guid"))
                .and_then(|g| g.as_str()),
            Some("aaaa")
        );

        // (e) Rejected built-in .uss outside special folders drops its stale StyleSheetImporter section.
        let mut rejected_normal_uss = guid_only.clone();
        super::apply_effective_importer_meta(
            &mut rejected_normal_uss,
            "Assets/Data/Style.uss",
            "uss",
            None,
            None,
            false,
            Some(&rejected_registry),
            true,
        );
        assert!(rejected_normal_uss.get("ScriptedImporter").is_none());
    }

    /// The importer settings read for a file are its importer's: a section naming another
    /// ScriptedImporter replaced by the right one's at its defaults (its script alone), the
    /// file's own kept, a project ScriptedImporter's left out where none imports the file.
    #[test]
    fn the_settings_read_are_the_effective_importers() {
        let meta = |text: &str| unbound_yaml::parse_value(text).unwrap();
        let other = "fileFormatVersion: 2\nguid: 1\nScriptedImporter:\n  script: {fileID: 11500000, guid: bbbb, type: 3}\n  setting: 7\n";
        let mut read = meta(other);
        super::with_effective_importer(
            &mut read,
            Some(("aaaa".into(), 11500000)),
            super::DropBuiltin::None,
        );
        let section = read.get("ScriptedImporter").unwrap();
        assert_eq!(
            section
                .get("script")
                .and_then(|s| s.get("guid"))
                .and_then(|g| g.as_str()),
            Some("aaaa")
        );
        assert!(section.get("setting").is_none());
        let mut own = meta(other);
        super::with_effective_importer(
            &mut own,
            Some(("BBBB".into(), 11500000)),
            super::DropBuiltin::None,
        );
        assert_eq!(
            own.get("ScriptedImporter")
                .and_then(|s| s.get("setting"))
                .and_then(|v| v.as_str()),
            Some("7")
        );
        let mut native = meta("fileFormatVersion: 2\nguid: 1\nDefaultImporter:\n  userData: \n");
        super::with_effective_importer(
            &mut native,
            Some(("aaaa".into(), 11500000)),
            super::DropBuiltin::None,
        );
        assert!(
            native.get("DefaultImporter").is_none() && native.get("ScriptedImporter").is_some()
        );
        let mut none = meta(other);
        super::with_effective_importer(&mut none, None, super::DropBuiltin::None);
        assert!(none.get("ScriptedImporter").is_none());
        let builtin = "fileFormatVersion: 2\nguid: 1\nScriptedImporter:\n  script: {fileID: 12405, guid: 0000000000000000e000000000000000, type: 0}\n";
        let mut tree = meta(builtin);
        super::with_effective_importer(&mut tree, None, super::DropBuiltin::None);
        assert!(tree.get("ScriptedImporter").is_some());
    }

    #[test]
    fn etc_block_codes_keep_colour_and_data_distinct() {
        use unbound_assets::texture::BlockFormat as B;
        for format in [B::Etc1, B::Etc2Rgb, B::Etc2Rgba8] {
            let colour = if format == B::Etc2Rgba8 {
                super::texture_format::ETC_RGBA_COLOR
            } else {
                super::texture_format::ETC_RGB_COLOR
            };
            assert_eq!(super::block_code(format, true), colour);
            assert_eq!(super::block_code(format, false), colour + 1);
        }
        assert_eq!(
            super::block_code(B::Bc1, true),
            super::texture_format::BC1_COLOR
        );
    }

    #[test]
    fn decode_eac_norm_rgba_f32_expands_channels_to_unorm16_floats() {
        use unbound_assets::texture::BlockFormat as B;
        let red = [128u8, 13, 255, 255, 255, 255, 255, 255];
        let green = [64u8, 48, 0, 0, 0, 0, 0, 0];
        let pair: Vec<u8> = red.into_iter().chain(green).collect();
        let r_bytes = super::decode_eac_norm_rgba_f32(B::EacR, &red, 4, 4, true);
        assert_eq!(r_bytes.len(), 4 * 4 * 16);
        let px = |buf: &[u8], i: usize| -> [f32; 4] {
            std::array::from_fn(|c| {
                f32::from_le_bytes(buf[i * 16 + c * 4..i * 16 + c * 4 + 4].try_into().unwrap())
            })
        };
        assert_eq!(px(&r_bytes, 0), [33200.0 / 65535.0, 0.0, 0.0, 1.0]);
        let rg_bytes = super::decode_eac_norm_rgba_f32(B::EacRg, &pair, 4, 4, true);
        assert_eq!(
            px(&rg_bytes, 0),
            [33200.0 / 65535.0, 14215.0 / 65535.0, 0.0, 1.0]
        );
        let unmeasured = super::decode_eac_norm_rgba_f32(B::EacR, &red, 4, 4, false);
        let raw_unmeasured =
            unbound_assets::texture::etc::decode_eac_gpu(B::EacR, &red, 4, 4, false);
        let expected_u =
            f32::from(u16::from_le_bytes([raw_unmeasured[0], raw_unmeasured[1]])) / 65535.0;
        assert_eq!(px(&unmeasured, 0), [expected_u, 0.0, 0.0, 1.0]);
    }

    use super::*;

    /// Alpha channel imports go up alpha-only, red and red-green ones in one and two channels
    /// unless sampled through an sRGB view, where they keep four; other textures are untouched.
    #[test]
    fn one_channel_imports_sample_their_channel() {
        use texture_format::{ALPHA8, LINEAR_RGBA8, R8_UNORM, RG8_UNORM, SRGB_RGBA8};
        use unbound_assets::texture::GpuChannel;
        use unbound_assets::texture::unity_format::{R8, RG16, RGB24};
        let texels = vec![10, 20, 30, 40, 50, 60, 70, 80];
        let up = |channel, reported, format, srgb| {
            single_channel_texels(channel, reported, format, srgb, texels.clone())
        };
        let (red, red_green) = (Some(GpuChannel::Red), Some(GpuChannel::RedGreen));
        assert_eq!(
            up(Some(GpuChannel::Alpha), None, LINEAR_RGBA8, false),
            (ALPHA8, vec![40, 80])
        );
        assert_eq!(
            up(red, Some(R8), LINEAR_RGBA8, false),
            (R8_UNORM, vec![10, 50])
        );
        // An sRGB texture in a gamma project samples its bytes as they are.
        assert_eq!(
            up(red, Some(R8), SRGB_RGBA8, false),
            (R8_UNORM, vec![10, 50])
        );
        assert_eq!(
            up(red, Some(R8), SRGB_RGBA8, true),
            (SRGB_RGBA8, vec![10, 0, 0, 255, 50, 0, 0, 255])
        );
        // Red kept by a texture reporting another format (scripts upload it as that) stays RGBA.
        assert_eq!(
            up(red, None, LINEAR_RGBA8, false),
            (LINEAR_RGBA8, vec![10, 0, 0, 255, 50, 0, 0, 255])
        );
        assert_eq!(
            up(red_green, Some(RG16), LINEAR_RGBA8, false),
            (RG8_UNORM, vec![10, 20, 50, 60])
        );
        assert_eq!(
            up(red_green, Some(RG16), SRGB_RGBA8, true),
            (SRGB_RGBA8, vec![10, 20, 255, 255, 50, 60, 255, 255])
        );
        assert_eq!(
            up(Some(GpuChannel::Opaque), Some(RGB24), SRGB_RGBA8, true),
            (SRGB_RGBA8, vec![10, 20, 30, 255, 50, 60, 70, 255])
        );
        assert_eq!(
            up(None, None, SRGB_RGBA8, true),
            (SRGB_RGBA8, texels.clone())
        );
    }

    #[test]
    fn shader_names_are_read_after_a_byte_order_mark() {
        assert_eq!(
            declared_shader_name("\u{feff}Shader \"Gadsme/VisibilityShader\"\n{"),
            Some("Gadsme/VisibilityShader")
        );
        assert_eq!(
            declared_shader_name("// comment\n  Shader \"A/B\" {"),
            Some("A/B")
        );
        assert_eq!(
            declared_shader_name("/* block */ shader \"Lower/Case\" {"),
            Some("Lower/Case")
        );
        assert_eq!(
            declared_shader_name("\u{feff}SHADER \"Upper/Case\" {"),
            Some("Upper/Case")
        );
        assert_eq!(declared_shader_name("ShaderFoo \"NotAShader\" {}"), None);
        assert_eq!(declared_shader_name("Pass {}"), None);
    }

    #[test]
    fn bare_metas_get_the_importer_of_their_extension() {
        assert_eq!(
            default_importer("Assets/Firebase/Editor/X_manifest.txt"),
            "TextScriptImporter"
        );
        assert_eq!(
            default_importer("Packages/com.x/package.json"),
            "PackageManifestImporter"
        );
        assert_eq!(
            default_importer("Packages/com.x/README.md"),
            "TextScriptImporter"
        );
        assert_eq!(default_importer("Assets/Art/Hero.PNG"), "TextureImporter");
        assert_eq!(default_importer("Assets/Folder"), "DefaultImporter");
        assert_eq!(
            default_importer("Assets/StreamingAssets/note.txt"),
            "DefaultImporter"
        );
        assert_eq!(
            default_importer("Assets/StreamingAssets/SubDir/img.png"),
            "DefaultImporter"
        );
        assert_eq!(
            default_importer("Assets/WebGLTemplates/Custom/index.html"),
            "DefaultImporter"
        );
        assert_eq!(
            default_importer("Assets/WebPlayerTemplates/Legacy/readme.txt"),
            "DefaultImporter"
        );
        assert_eq!(
            default_importer("Assets/Data/StreamingAssets/nested_not_root.txt"),
            "TextScriptImporter"
        );
    }

    #[test]
    fn speedtree7_and_8_trees_load_through_the_speedtree_importer() {
        assert_eq!(asset_kind("Assets/Trees/Oak.st"), "speedtree");
        assert_eq!(asset_kind("Assets/Trees/Oak.ST"), "speedtree");
        assert_eq!(asset_kind("Assets/Trees/Oak.spm"), "speedtree");
        assert_eq!(asset_kind("Assets/Trees/Oak.SPM"), "speedtree");
        assert_eq!(
            importer_of_path("Assets/Trees/Oak.st"),
            Some("SpeedTreeImporter")
        );
        assert_eq!(
            importer_of_path("Assets/Trees/Oak.spm"),
            Some("SpeedTreeImporter")
        );
        // SpeedTree 9 trees stay ScriptedImporter assets.
        assert_eq!(asset_kind("Assets/Trees/Oak.st9"), "unknown");
    }

    #[test]
    fn asset_kind_respects_special_default_folders_and_extensionless_files() {
        assert_eq!(asset_kind("Assets/Data/Blob.xyz"), "unknown");
        assert_eq!(asset_kind("Assets/Data/csc.rsp"), "unknown");
        assert_eq!(asset_kind("Assets/Data/NoExtension"), "unknown");
        assert_eq!(asset_kind("Assets/Data/txt"), "unknown");
        assert_eq!(asset_kind("Assets/Folder.WithDot/NoExtension"), "unknown");
        assert_eq!(asset_kind("Assets/StreamingAssets/note.txt"), "unknown");
        assert_eq!(asset_kind("Assets/StreamingAssets/img.png"), "unknown");
        assert_eq!(
            asset_kind("Assets/StreamingAssets/SubDir/nested.txt"),
            "unknown"
        );
        assert_eq!(
            asset_kind("Assets/WebGLTemplates/Custom/index.html"),
            "unknown"
        );
        assert_eq!(
            asset_kind("Assets/WebPlayerTemplates/Legacy/readme.txt"),
            "unknown"
        );
        assert_eq!(
            asset_kind("Assets/Data/StreamingAssets/nested_not_root.txt"),
            "text"
        );
        assert_eq!(asset_kind("Assets/Data/Plain.txt"), "text");
        assert_eq!(asset_kind("Assets/Sprites/Single.png"), "texture");
        assert_eq!(asset_kind("Assets/Scenes/Probe.unity"), "scene");
        assert_eq!(asset_kind("Assets/Data/ProbeSame.dll"), "plugin");
        // The special roots match in any case.
        assert_eq!(
            asset_kind("Assets/webplayertemplates/Legacy/readme.txt"),
            "unknown"
        );
        assert_eq!(asset_kind("Assets/streamingassets/raw.so"), "unknown");
    }

    #[test]
    fn a_meta_names_the_importer_only_of_an_extension_the_list_does_not_know() {
        let asset = |path: &str, importer: Option<&str>| unbound_project::assetdb::Asset {
            guid: Guid(1),
            path: path.to_string(),
            file: PathBuf::from(path),
            is_folder: false,
            labels: Vec::new(),
            importer: importer.map(str::to_string),
            bundle: Default::default(),
            execution_order: 0,
            info: Default::default(),
        };
        // A native-format kind the list does not know (a package's preset library).
        let colors = asset(
            "Assets/Editor/Swatches.colors",
            Some("NativeFormatImporter"),
        );
        assert_eq!(asset_importer(&colors), "NativeFormatImporter");
        assert_eq!(listed_kind(&colors), "yaml");
        // A .meta from before the extension got its own importer does not change it.
        let prefab = asset("Assets/Old.prefab", Some("NativeFormatImporter"));
        assert_eq!(asset_importer(&prefab), "PrefabImporter");
        assert_eq!(listed_kind(&prefab), "prefab");
        let dll = asset("Assets/Plugins/Lib.dll", Some("DefaultImporter"));
        assert_eq!(asset_importer(&dll), "PluginImporter");
        assert_eq!(listed_kind(&dll), "plugin");
        // Without a .meta importer: the extension list, else the DefaultImporter.
        assert_eq!(
            asset_importer(&asset("Assets/A.anim", None)),
            "NativeFormatImporter"
        );
        assert_eq!(
            asset_importer(&asset("Assets/A.xyz", None)),
            "DefaultImporter"
        );
        assert_eq!(listed_kind(&asset("Assets/A.xyz", None)), "unknown");
        assert_eq!(
            listed_kind(&asset("Assets/UI/A.uxml", Some("ScriptedImporter"))),
            "uxml"
        );
    }

    #[test]
    fn kinds_follow_the_importer_of_the_extension() {
        // Every plug-in kind loads as a plug-in, every native-format kind as YAML.
        for path in [
            "Assets/P/libnative.so",
            "Assets/P/libmac.dylib",
            "Assets/P/library.aar",
            "Assets/P/bridge.jslib",
            "Assets/P/Source.cpp",
            "Assets/P/Header.h",
            "Assets/P/Native.kt",
            "Assets/P/Native.swift",
            "Assets/P/native.DLL",
        ] {
            assert_eq!(default_importer(path), "PluginImporter", "{path}");
            assert_eq!(asset_kind(path), "plugin", "{path}");
        }
        for path in [
            "Assets/N/Mixer.mixer",
            "Assets/N/Sky.cubemap",
            "Assets/N/Glow.flare",
            "Assets/N/Settings.lighting",
            "Assets/N/Atlas.spriteatlas",
            "Assets/N/Target.renderTexture",
            "Assets/N/Data.asset",
        ] {
            assert_eq!(default_importer(path), "NativeFormatImporter", "{path}");
            assert_eq!(asset_kind(path), "yaml", "{path}");
        }
        // A prefab and a V2 atlas have importers of their own; the atlas still loads as YAML.
        assert_eq!(default_importer("Assets/N/Thing.prefab"), "PrefabImporter");
        assert_eq!(asset_kind("Assets/N/Thing.prefab"), "prefab");
        assert_eq!(
            default_importer("Assets/N/A.spriteatlasv2"),
            "SpriteAtlasImporter"
        );
        assert_eq!(asset_kind("Assets/N/A.spriteatlasv2"), "yaml");
        // Kinds the importer table does not list keep their own loaders.
        assert_eq!(asset_kind("Assets/S/Lib.hlsl"), "shader");
        assert_eq!(asset_kind("Assets/U/Doc.uxml"), "uxml");
        assert_eq!(asset_kind("Assets/F/Font.ttc"), "font");
        assert_eq!(asset_kind("Assets/Scenes/Main.unity"), "scene");
    }

    #[test]
    fn resources_keys_strip_folders_and_extensions() {
        assert_eq!(resources_keys("Assets/Resources/UI/Icon.png"), ["ui/icon"]);
        assert_eq!(
            resources_keys("Assets/A/Resources/B/Resources/c.prefab"),
            ["b/resources/c", "c"]
        );
        assert!(resources_keys("Assets/Textures/a.png").is_empty());
    }

    /// The DefaultImporter's DefaultAssets, named or taking over from a ScriptedImporter that
    /// does not import the file, are left out of Resources; the kinds Unbound loads, and unknown
    /// kinds of other importers, stay (tests/projects/resourcesnames b, c, h, i).
    #[test]
    fn only_the_default_importers_default_assets_are_left_out() {
        assert!(loads_as_default_asset("unknown", "DefaultImporter"));
        assert!(loads_as_default_asset("unknown", "ScriptedImporter"));
        assert!(!loads_as_default_asset("scripted", "DefaultImporter"));
        assert!(!loads_as_default_asset("text", "TextScriptImporter"));
        assert!(!loads_as_default_asset("scene", "DefaultImporter"));
        assert!(!loads_as_default_asset("video", "DefaultImporter"));
        assert!(!loads_as_default_asset("unknown", "IHVImageFormatImporter"));
        assert!(!loads_as_default_asset("unknown", "VideoClipImporter"));
    }

    /// Resources' order: names without extension, letter case aside, then extensions
    /// (tests/projects/resourcesnames order.loadAll, a.loadAll).
    #[test]
    fn resources_order_is_by_name_then_extension() {
        let mut paths = vec![
            "Assets/Resources/order/Enemy (1).txt",
            "Assets/Resources/order/c/d.txt",
            "Assets/Resources/order/B.txt",
            "Assets/Resources/order/Enemy.txt",
            "Assets/Resources/order/c.txt",
            "Assets/Resources/order/a.txt",
            "Assets/Resources/pair/a.txt",
            "Assets/Resources/pair/a.png",
        ];
        paths.sort_by(|a, b| resources_order(a).cmp(&resources_order(b)));
        assert_eq!(
            paths,
            [
                "Assets/Resources/order/a.txt",
                "Assets/Resources/order/B.txt",
                "Assets/Resources/order/c.txt",
                "Assets/Resources/order/c/d.txt",
                "Assets/Resources/order/Enemy.txt",
                "Assets/Resources/order/Enemy (1).txt",
                "Assets/Resources/pair/a.png",
                "Assets/Resources/pair/a.txt",
            ]
        );
    }

    /// One triangle, as the importer gets it from a file.
    const TRIANGLE_OBJ: &str = "o Tri\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n";

    fn imported_triangle(meta: &str) -> unbound_assets::ImportedModel {
        let meta = if meta.is_empty() {
            unbound_yaml::Value::Null
        } else {
            unbound_yaml::parse_value(meta).unwrap()
        };
        let source = std::path::Path::new("Tri.obj");
        let mtl = unbound_assets::ModelImporter::default().mtl;
        unbound_assets::model::import_model(source, TRIANGLE_OBJ.as_bytes(), &meta, mtl).unwrap()
    }

    /// The Read/Write Enabled setting where the committed 6000.0.71f1 probe metas write it (under
    /// `animations:`) and under `meshes:` for older/synthetic metas. A versioned meta omitting
    /// `isReadable` defaults to off, while an empty or unversioned meta without `serializedVersion`
    /// defaults to on (matches Unity 6000.0.71f1, `tests/projects/metayamlresilience`).
    #[test]
    fn model_mesh_answers_carry_the_read_write_setting() {
        let on = "ModelImporter:\n  serializedVersion: 22200\n  animations:\n    isReadable: 1\n  meshes:\n    globalScale: 1\n";
        let off = "ModelImporter:\n  serializedVersion: 22200\n  animations:\n    isReadable: 0\n  meshes:\n    globalScale: 1\n";
        let meshes_on = "ModelImporter:\n  meshes:\n    globalScale: 1\n    isReadable: 1\n";
        let unset = "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    globalScale: 1\n";
        let cases = [
            (on, true),
            (off, false),
            (meshes_on, true),
            (unset, false),
            ("", true),
        ];
        for (meta, readable) in cases {
            let model = imported_triangle(meta);
            assert_eq!(model.settings.is_readable, readable, "{meta:?}");
            let answer = model_mesh_json(&model, 0).unwrap();
            assert_eq!(answer["readable"], json!(readable), "{meta:?}");
        }
    }

    /// The flag is the only addition: the geometry is the same bytes whatever the setting.
    #[test]
    fn model_mesh_answers_keep_the_geometry_unchanged() {
        let on = imported_triangle("ModelImporter:\n  animations:\n    isReadable: 1\n");
        let off = imported_triangle("ModelImporter:\n  animations:\n    isReadable: 0\n");
        let mut with_flag = model_mesh_json(&off, 0).unwrap();
        let flag = with_flag.as_object_mut().unwrap().remove("readable");
        assert_eq!(flag, Some(json!(false)));
        assert_eq!(with_flag, crate::models::mesh_json(&off.meshes[0]));
        let mut readable = model_mesh_json(&on, 0).unwrap();
        readable.as_object_mut().unwrap().remove("readable");
        assert_eq!(readable, with_flag);
        assert!(model_mesh_json(&off, 1).is_err());
    }

    /// The Editor's LZ4 manifest bundle of `tests/projects/assetbundles` and its `.manifest` CRC.
    fn editor_bundle() -> (Vec<u8>, u32) {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lz4/lz4");
        let manifest = std::fs::read_to_string(path.with_extension("manifest")).unwrap();
        let crc = manifest
            .lines()
            .find_map(|l| l.strip_prefix("CRC: "))
            .expect("a CRC line")
            .trim()
            .parse()
            .unwrap();
        (std::fs::read(path).unwrap(), crc)
    }

    fn base64(data: &[u8]) -> String {
        const ALPHABET: &[u8; 64] =
            b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        let mut out = String::new();
        for chunk in data.chunks(3) {
            let byte = |i: usize| u32::from(chunk.get(i).copied().unwrap_or(0));
            let n = (byte(0) << 16) | (byte(1) << 8) | byte(2);
            for i in 0..4 {
                if i <= chunk.len() {
                    out.push(ALPHABET[((n >> (18 - 6 * i)) & 63) as usize] as char);
                } else {
                    out.push('=');
                }
            }
        }
        out
    }

    /// Opened: the bundle closes again.
    fn close_opened(response: Result<String>) {
        let response = response.unwrap_or_else(|e| panic!("{e:#}"));
        let info: serde_json::Value = serde_json::from_str(&response).unwrap();
        crate::bundles::close(info["id"].as_u64().expect("an id"));
    }

    fn crc_mismatch(response: Result<String>) {
        let error = format!("{:#}", response.expect_err("a CRC mismatch"));
        assert!(error.contains("CRC mismatch"), "{error}");
    }

    /// The requests of LoadFromFile (with an offset) and LoadFromMemory / LoadFromStream (their
    /// bytes): a missing or zero `crc` loads without a check, the right one loads, another fails.
    #[test]
    fn bundle_open_checks_a_nonzero_crc_on_the_file_and_memory_routes() {
        let (data, crc) = editor_bundle();
        let file = std::env::temp_dir().join(format!("unbound-bundle-crc-{}", std::process::id()));
        let mut prefixed = vec![0xa5u8; 37];
        prefixed.extend(&data);
        std::fs::write(&file, &prefixed).unwrap();
        let path = file.to_str().unwrap().to_string();
        let memory = base64(&data);

        close_opened(open_bundle(
            &json!({ "path": path, "offset": 37 }).to_string(),
        ));
        close_opened(open_bundle(&json!({ "data": memory }).to_string()));
        for good in [0, crc] {
            close_opened(open_bundle(
                &json!({ "path": path, "offset": 37, "crc": good }).to_string(),
            ));
            close_opened(open_bundle(
                &json!({ "data": memory, "crc": good }).to_string(),
            ));
        }
        for wrong in [crc ^ 1, u32::MAX] {
            crc_mismatch(open_bundle(
                &json!({ "path": path, "offset": 37, "crc": wrong }).to_string(),
            ));
            crc_mismatch(open_bundle(
                &json!({ "data": memory, "crc": wrong }).to_string(),
            ));
        }
        // The archive starts at the offset; truncated bytes fail with or without a check.
        assert!(
            open_bundle(&json!({ "path": path, "offset": 0, "crc": crc }).to_string()).is_err()
        );
        let truncated = base64(&data[..data.len() - 1]);
        assert!(open_bundle(&json!({ "data": truncated, "crc": crc }).to_string()).is_err());
        assert!(open_bundle(&json!({ "data": truncated }).to_string()).is_err());
        std::fs::remove_file(&file).ok();
    }

    #[test]
    fn unavailable_builtin_shader_sources_are_reported_with_their_cause() {
        let roots = vec![PathBuf::from("/cache/DefaultResources")];
        let generated = PathBuf::from("/cache/generated-shaders");
        let expected = vec![PathBuf::from("/cache/DefaultResources"), generated.clone()];
        assert_eq!(
            builtin_shader_roots(Ok(roots.clone()), || Ok(generated.clone())),
            expected
        );
        assert_eq!(
            builtin_shader_roots(Ok(roots.clone()), || Err(anyhow::anyhow!("no generated"))),
            roots
        );
        let offline =
            anyhow::anyhow!("UNBOUND_OFFLINE forbids downloading; set UNBOUND_BUILTIN_SHADERS")
                .context("finding built-in shaders");
        let message = builtin_shaders_unavailable(&offline);
        assert!(message.contains("built-in shader sources are not available"));
        assert!(message.contains("finding built-in shaders: UNBOUND_OFFLINE forbids downloading"));
        assert!(message.contains("UNBOUND_BUILTIN_SHADERS"));
        assert!(builtin_shader_roots(Err(offline), || Ok(generated)).is_empty());
    }

    fn test_runtime_state(root: &Path, read_only: bool) -> RuntimeState {
        let assets = root.join("Assets");
        let db = Arc::new(AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".to_string(),
        }]));
        let resources = resources_of(&db);
        RuntimeState {
            project_root: root.to_path_buf(),
            unity_data: root.to_path_buf(),
            asset_roots: vec![(assets.clone(), "Assets".to_string())],
            scan_roots: vec![assets.clone()],
            editable_roots: if read_only { Vec::new() } else { vec![assets] },
            read_only,
            new_meta_measured: true,
            guid_only_cubes: Default::default(),
            scripted_extensions: RwLock::new(None),
            release: "6000.0.71f1".to_string(),
            startup_new_metas: Default::default(),
            font_colr_native_hinting: true,
            new_meta: unbound_assets::new_meta::MetaContext::default(),
            db: RwLock::new(db),
            db_fingerprint: RwLock::new(None),
            session_nonce: next_session_nonce(),
            session_yaml_epoch: AtomicU64::new(0),
            loader: DocumentLoader::new(Box::new(|_| None)),
            resources: RwLock::new(resources),
            texture_mip_biases: Default::default(),
            backend: RwLock::new(Arc::new(NullBackend)),
            imports: AssetCache::for_project(root),
            texture_importer: RwLock::new(TextureImporter::default()),
            model_importer: unbound_assets::ModelImporter::default(),
            textures: RwLock::new(HashMap::new()),
            texture_sources: RwLock::new(HashMap::new()),
            texture_source_by_guid: RwLock::new(HashMap::new()),
            texture_importer_rev: AtomicU64::new(0),
            meta_summaries: RwLock::new(HashMap::new()),
            yaml_main_ids: RwLock::new(HashMap::new()),
            prefab_main_infos: RwLock::new(HashMap::new()),
            generated: RwLock::new(HashMap::new()),
            shaders: RwLock::new(None),
            startup_time: std::time::SystemTime::now(),
            shader_sources_fingerprint: RwLock::new(None),
            builtin_shader_roots: Vec::new(),
            builtin_shaders: RwLock::new(None),
            audio_importer: RwLock::new(AudioImporter::default()),
            audio_meta: Mutex::new(AudioMetaCache::load(
                &unbound_project::unbound_dir(root).join("Imports"),
            )),
            loaded_audio_guids: Mutex::new(HashSet::new()),
            scene_prefetch: Mutex::new(crate::scene_prefetch::ScenePrefetchCache::default()),
            yaml_guid_cache: crate::scene_prefetch::YamlGuidCache::default(),
            loaded_atlas_blobs: RwLock::new(HashSet::new()),
            models: Mutex::new(ModelCache::new(MODEL_CACHE_MAX_BYTES)),
            models_non_empty: AtomicBool::new(false),
            audio: crate::audio::Engine::new(crate::audio::ProjectAudioSettings::default(), true),
            play_mode_atlases: None,
            atlas_index: RwLock::new(None),
            atlas_pack_lock: Mutex::new(()),
            atlases: RwLock::new(None),
            traced_texels: std::sync::Mutex::new(None),
            shader_declarations: RwLock::new(None),
            render_pipeline: RwLock::new(String::new()),
        }
    }

    #[test]
    fn read_only_refresh_skips_new_meta_rescans_edits_and_preserves_guid_owner() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-readonly-refresh-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let orig_guid = "11111111111111111111111111111111";
        let orig_meta =
            format!("fileFormatVersion: 2\nguid: {orig_guid}\nTextScriptImporter:\n  userData: \n");
        std::fs::write(assets.join("Orig.txt"), "hello").unwrap();
        std::fs::write(assets.join("Orig.txt.meta"), &orig_meta).unwrap();

        let state = test_runtime_state(&dir, true);
        let parsed_orig = Guid::parse(orig_guid).unwrap();
        assert_eq!(
            state.db().by_guid(parsed_orig).map(|a| a.path.as_str()),
            Some("Assets/Orig.txt")
        );

        // 1. Untracked new file gets no .meta under read_only.
        std::fs::write(assets.join("Untracked.txt"), "new").unwrap();
        // 2. Edited .meta on an existing asset is still rescanned read-only.
        let edited_meta = format!(
            "fileFormatVersion: 2\nguid: {orig_guid}\nlabels:\n- Tagged\nTextScriptImporter:\n  userData: \n"
        );
        std::fs::write(assets.join("Orig.txt.meta"), &edited_meta).unwrap();
        // 3. Duplicate-GUID copy must neither rewrite Copy.txt.meta nor evict Orig.txt from db.
        std::fs::write(assets.join("Copy.txt"), "copy").unwrap();
        std::fs::write(assets.join("Copy.txt.meta"), &orig_meta).unwrap();

        let results = state.refresh_assets();
        assert!(
            !assets.join("Untracked.txt.meta").exists(),
            "read-only refresh must not write a new .meta for Untracked.txt"
        );
        assert_eq!(
            std::fs::read_to_string(assets.join("Copy.txt.meta")).unwrap(),
            orig_meta,
            "read-only refresh must not rewrite duplicate-GUID Copy.txt.meta"
        );
        let db = state.db();
        let owner = db
            .by_guid(parsed_orig)
            .expect("original GUID owner must stay in db");
        assert_eq!(owner.path, "Assets/Orig.txt");
        assert!(
            owner.labels.iter().any(|l| l == "Tagged"),
            "edited .meta labels must be rescanned under read-only"
        );
        assert!(
            db.by_path("Assets/Copy.txt").is_none(),
            "duplicate-GUID copy must not replace or enter db under read-only"
        );
        assert!(
            results.iter().any(|r| {
                r.get("path").and_then(|v| v.as_str()) == Some("Assets/Copy.txt")
                    && r.get("error").is_some()
            }),
            "duplicate-GUID copy under read-only must report an error: {results:?}"
        );

        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn import_and_refresh_mark_new_meta_only_when_created() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-new-meta-flag-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let existing_guid = "22222222222222222222222222222222";
        let existing_meta = format!(
            "fileFormatVersion: 2\nguid: {existing_guid}\nTextScriptImporter:\n  userData: \n"
        );
        std::fs::write(assets.join("Existing.txt"), "hello").unwrap();
        std::fs::write(assets.join("Existing.txt.meta"), &existing_meta).unwrap();

        let state = test_runtime_state(&dir, false);

        // 1. Direct import_paths: new file without .meta gets newMeta=true; existing file does not.
        std::fs::write(assets.join("DirectFresh.txt"), "fresh").unwrap();
        let direct = state.import_paths(&[
            ImportPath {
                path: "Assets/DirectFresh.txt".to_string(),
                main: None,
                baked: false,
            },
            ImportPath {
                path: "Assets/Existing.txt".to_string(),
                main: None,
                baked: false,
            },
        ]);
        assert_eq!(
            direct[0].get("newMeta").and_then(|v| v.as_bool()),
            Some(true)
        );
        assert_eq!(direct[1].get("newMeta"), None);

        // 2. Re-importing DirectFresh.txt now that its .meta exists must NOT set newMeta.
        let reimport = state.import_paths(&[ImportPath {
            path: "Assets/DirectFresh.txt".to_string(),
            main: None,
            baked: false,
        }]);
        assert_eq!(reimport[0].get("newMeta"), None);

        // 3. refresh_assets: brand-new file gets newMeta=true, while externally edited existing .meta does not.
        std::fs::write(assets.join("RefreshFresh.txt"), "refreshed").unwrap();
        let edited_meta = format!(
            "fileFormatVersion: 2\nguid: {existing_guid}\nlabels:\n- Edited\nTextScriptImporter:\n  userData: \n"
        );
        std::fs::write(assets.join("Existing.txt.meta"), &edited_meta).unwrap();
        let refreshed = state.refresh_assets();
        let fresh_entry = refreshed
            .iter()
            .find(|r| r.get("path").and_then(|v| v.as_str()) == Some("Assets/RefreshFresh.txt"))
            .expect("RefreshFresh.txt must appear in refresh results");
        assert_eq!(
            fresh_entry.get("newMeta").and_then(|v| v.as_bool()),
            Some(true),
            "newly created .meta via refresh must carry newMeta=true: {fresh_entry:?}"
        );
        let edited_entry = refreshed
            .iter()
            .find(|r| r.get("path").and_then(|v| v.as_str()) == Some("Assets/Existing.txt"))
            .expect("edited Existing.txt must appear in refresh results");
        assert_eq!(
            edited_entry.get("newMeta"),
            None,
            "existing asset with edited .meta must not carry newMeta: {edited_entry:?}"
        );

        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn shader_passes_and_compute_kernel_threads_preserve_null_backend_and_reset_pipeline() {
        struct MockRenderer;
        impl RenderBackend for MockRenderer {
            fn upload_mesh(&self, _: u64, _: owned::Mesh) {}
            fn release_mesh(&self, _: u64) {}
            fn upload_texture(&self, _: u64, _: owned::Texture) {}
            fn release_texture(&self, _: u64) {}
            fn update_material(&self, _: u64, _: owned::Material) {}
            fn release_material(&self, _: u64) {}
            fn submit_commands(&self, _: crate::render_commands::CommandBatch) {}
            fn shader_passes(&self, shader: &str) -> std::result::Result<String, String> {
                Ok(format!("{{\"from\":\"backend\",\"shader\":\"{shader}\"}}"))
            }
            fn kernel_threads(
                &self,
                _file: &str,
                _kernel: &str,
                _keywords: &[String],
            ) -> std::result::Result<[u32; 3], String> {
                Ok([1, 1, 1])
            }
        }

        let dir = std::env::temp_dir().join(format!(
            "unbound-shader-dispatch-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        let cg_includes = dir.join("CGIncludes");
        std::fs::create_dir_all(&assets).unwrap();
        std::fs::create_dir_all(&cg_includes).unwrap();
        std::fs::write(cg_includes.join("UnityCG.cginc"), "").unwrap();
        std::fs::write(
            assets.join("Dispatch.shader"),
            r#"Shader "Tests/Dispatch" {
                SubShader {
                    Tags { "RenderPipeline" = "UniversalPipeline" }
                    Pass { Name "URPPass" Tags { "LightMode" = "UniversalForward" } }
                }
                SubShader {
                    Pass { Name "BuiltinPass" Tags { "LightMode" = "ForwardBase" } }
                }
            }"#,
        )
        .unwrap();
        let compute_path = assets.join("Dispatch.compute");
        std::fs::write(
            &compute_path,
            "#pragma kernel CSMain\n[numthreads(8, 4, 2)]\nvoid CSMain(uint3 id : SV_DispatchThreadID) {}\n",
        )
        .unwrap();

        let state = test_runtime_state(&dir, true);
        // Without shader declarations configured, declaration requests fail with UNAVAILABLE.
        let err = state.shader_declarations_req().err().unwrap();
        assert!(format!("{err:#}").contains(crate::shader_declarations::UNAVAILABLE));

        let decls = Arc::new(crate::shader_declarations::ShaderDeclarations::new(
            crate::shader_declarations::Inputs {
                project_roots: vec![assets.clone()],
                settings: unbound_shaders::Settings {
                    includes: unbound_shaders::Includes {
                        project: dir.clone(),
                        ..Default::default()
                    },
                    unity_version: 6000071,
                    ..Default::default()
                },
                install_cg_includes: dir.join("CGIncludes"),
                unity_data: dir.join("UnityData"),
                cache_root: dir.join("cache"),
                declarations_cache_dir: None,
                rules: Some(unbound_compat::ShaderKeywordRules::Unity6000_0),
                release: "6000.0.71f1".into(),
                builtin_sources: Arc::new(|| anyhow::bail!("offline")),
            },
        ));
        assert!(decls.shader_request("{}").is_err());

        state.set_shader_declarations(Some(decls.clone()));
        state.set_render_pipeline_tag("UniversalPipeline");

        // Headless (`NullBackend`) must still return "no renderer" even when declarations are installed.
        let null = NullBackend;
        assert!(
            dispatch_shader_passes(&state, &null, "Tests/Dispatch")
                .unwrap_err()
                .to_string()
                .contains("no renderer")
        );
        assert!(
            dispatch_compute_kernel_threads(
                &state,
                &null,
                compute_path.to_str().unwrap(),
                "CSMain",
                &[]
            )
            .unwrap_err()
            .to_string()
            .contains("no renderer")
        );

        // Non-null renderer routes through ShaderDeclarations with tracked pipeline tag.
        let renderer = MockRenderer;
        let urp: serde_json::Value = serde_json::from_str(
            &dispatch_shader_passes(&state, &renderer, "Tests/Dispatch").unwrap(),
        )
        .unwrap();
        assert_eq!(urp["passes"][0]["name"], "URPPass");
        assert_eq!(
            dispatch_compute_kernel_threads(
                &state,
                &renderer,
                compute_path.to_str().unwrap(),
                "CSMain",
                &[]
            )
            .unwrap(),
            r#"{"x":8,"y":4,"z":2}"#
        );

        // Removing declarations falls back to backend.
        state.set_shader_declarations(None);
        assert_eq!(
            dispatch_shader_passes(&state, &renderer, "Tests/Dispatch").unwrap(),
            r#"{"from":"backend","shader":"Tests/Dispatch"}"#
        );
        assert_eq!(
            dispatch_compute_kernel_threads(
                &state,
                &renderer,
                compute_path.to_str().unwrap(),
                "CSMain",
                &[]
            )
            .unwrap(),
            r#"{"x":1,"y":1,"z":1}"#
        );

        // Resetting pipeline clears previous tag so built-in SubShader is selected.
        state.set_shader_declarations(Some(decls));
        state.set_render_pipeline_tag("HDRenderPipeline");
        state.set_render_pipeline_tag("");
        let builtin: serde_json::Value = serde_json::from_str(
            &dispatch_shader_passes(&state, &renderer, "Tests/Dispatch").unwrap(),
        )
        .unwrap();
        assert_eq!(builtin["passes"][0]["name"], "BuiltinPass");

        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn refresh_assets_hot_reloads_added_and_modified_shaders_and_invalidates_backend() {
        use std::sync::atomic::{AtomicUsize, Ordering};

        struct CountingBackend(Arc<AtomicUsize>);
        impl RenderBackend for CountingBackend {
            fn upload_mesh(&self, _: u64, _: owned::Mesh) {}
            fn release_mesh(&self, _: u64) {}
            fn upload_texture(&self, _: u64, _: owned::Texture) {}
            fn release_texture(&self, _: u64) {}
            fn update_material(&self, _: u64, _: owned::Material) {}
            fn release_material(&self, _: u64) {}
            fn submit_commands(&self, _: crate::render_commands::CommandBatch) {}
            fn invalidate_shaders(&self) {
                self.0.fetch_add(1, Ordering::SeqCst);
            }
        }

        let dir = std::env::temp_dir().join(format!(
            "unbound-shader-hot-reload-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let state = test_runtime_state(&dir, false);
        let invalidations = Arc::new(AtomicUsize::new(0));
        *state.backend.write_or_recover() = Arc::new(CountingBackend(invalidations.clone()));

        let decls = Arc::new(crate::shader_declarations::ShaderDeclarations::new(
            crate::shader_declarations::Inputs {
                project_roots: vec![assets.clone()],
                settings: unbound_shaders::Settings {
                    includes: unbound_shaders::Includes {
                        project: dir.clone(),
                        ..Default::default()
                    },
                    unity_version: 6000071,
                    ..Default::default()
                },
                install_cg_includes: dir.join("CGIncludes"),
                unity_data: dir.join("UnityData"),
                cache_root: dir.join("cache"),
                declarations_cache_dir: None,
                rules: Some(unbound_compat::ShaderKeywordRules::Unity6000_0),
                release: "6000.0.71f1".into(),
                builtin_sources: Arc::new(|| anyhow::bail!("offline")),
            },
        ));
        state.set_shader_declarations(Some(decls.clone()));

        // Prime caches before any shader exists.
        assert_eq!(state.shader_guid("Tests/HotReload"), None);
        let initial_decl: serde_json::Value = serde_json::from_str(
            &decls
                .shader_request(r#"{"name":"Tests/HotReload"}"#)
                .unwrap(),
        )
        .unwrap();
        assert_eq!(initial_decl["found"], false);

        // Control: adding an unrelated non-shader asset does NOT invalidate shader caches.
        std::fs::write(assets.join("Note.txt"), "hello").unwrap();
        let _ = state.refresh_assets();
        assert_eq!(invalidations.load(Ordering::SeqCst), 0);

        // 1. Adding a new .shader file + .meta and calling refresh_assets() makes it immediately
        //    resolvable via shader_guid and ShaderDeclarations and invalidates the RenderBackend.
        let shader_file = assets.join("Hot.shader");
        let shader_guid = Guid::parse("aaaa1111bbbb2222cccc3333dddd4444").unwrap();
        std::fs::write(
            &shader_file,
            r#"Shader "Tests/HotReload" { SubShader { Pass { Name "PASS_V1" } } }"#,
        )
        .unwrap();
        std::fs::write(
            assets.join("Hot.shader.meta"),
            format!("fileFormatVersion: 2\nguid: {shader_guid}\nShaderImporter:\n  externalObjects: {{}}\n"),
        )
        .unwrap();
        let _ = state.refresh_assets();
        assert_eq!(invalidations.load(Ordering::SeqCst), 1);
        assert_eq!(state.shader_guid("Tests/HotReload"), Some(shader_guid));
        let v1_decl: serde_json::Value = serde_json::from_str(
            &decls
                .shader_request(r#"{"name":"Tests/HotReload"}"#)
                .unwrap(),
        )
        .unwrap();
        assert_eq!(v1_decl["found"], true);
        assert_eq!(v1_decl["subshaders"][0]["passes"][0]["name"], "PASS_V1");

        // 2. Modifying the .shader file in place WITHOUT touching its .meta still invalidates on
        //    refresh_assets() and exposes the updated shader name and passes.
        std::fs::write(
            &shader_file,
            r#"Shader "Tests/HotReloadV2" { SubShader { Pass { Name "PASS_V2" } } }"#,
        )
        .unwrap();
        let _ = state.refresh_assets();
        assert_eq!(invalidations.load(Ordering::SeqCst), 2);
        assert_eq!(state.shader_guid("Tests/HotReload"), None);
        assert_eq!(state.shader_guid("Tests/HotReloadV2"), Some(shader_guid));
        let v2_decl: serde_json::Value = serde_json::from_str(
            &decls
                .shader_request(r#"{"name":"Tests/HotReloadV2"}"#)
                .unwrap(),
        )
        .unwrap();
        assert_eq!(v2_decl["found"], true);
        assert_eq!(v2_decl["subshaders"][0]["passes"][0]["name"], "PASS_V2");

        // Control: steady-state refresh with no changes does NOT spuriously invalidate shaders.
        let _ = state.refresh_assets();
        assert_eq!(invalidations.load(Ordering::SeqCst), 2);

        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn meta_summary_and_yaml_main_id_cache_invalidate_and_skip_binary_assets() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-meta-summary-cache-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let mat = assets.join("Test.mat");
        let mat_meta = assets.join("Test.mat.meta");
        std::fs::write(
            &mat,
            "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: Test\n",
        )
        .unwrap();
        std::fs::write(
            &mat_meta,
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nNativeFormatImporter:\n  mainObjectFileID: 2100000\n",
        )
        .unwrap();

        // Real minimal Unity binary SerializedFile (v22 header with one object):
        let bin = assets.join("Terrain.asset");
        let make_bin = |name: &str| {
            use unbound_assets::serialized_writer::{
                File, FileObject, RawNode, RawType, write, write_value,
            };
            use unbound_yaml::{Map, Value};
            let strings =
                b"TextAsset\0Base\0string\0m_Name\0Array\0int\0size\0char\0data\0".to_vec();
            let ty = RawType {
                class_id: 49,
                stripped: 0,
                script_index: -1,
                script_hash: None,
                hash: [0; 16],
                strings,
                dependencies: Vec::new(),
                nodes: vec![
                    RawNode {
                        version: 1,
                        level: 0,
                        type_flags: 0,
                        type_offset: 0,
                        name_offset: 10,
                        byte_size: -1,
                        index: 0,
                        meta_flag: 0,
                        ref_hash: 0,
                    },
                    RawNode {
                        version: 1,
                        level: 1,
                        type_flags: 0,
                        type_offset: 15,
                        name_offset: 22,
                        byte_size: -1,
                        index: 1,
                        meta_flag: 0,
                        ref_hash: 0,
                    },
                    RawNode {
                        version: 1,
                        level: 2,
                        type_flags: 1,
                        type_offset: 29,
                        name_offset: 29,
                        byte_size: -1,
                        index: 2,
                        meta_flag: 0x4000,
                        ref_hash: 0,
                    },
                    RawNode {
                        version: 1,
                        level: 3,
                        type_flags: 0,
                        type_offset: 35,
                        name_offset: 39,
                        byte_size: 4,
                        index: 3,
                        meta_flag: 0,
                        ref_hash: 0,
                    },
                    RawNode {
                        version: 1,
                        level: 3,
                        type_flags: 0,
                        type_offset: 44,
                        name_offset: 49,
                        byte_size: 1,
                        index: 4,
                        meta_flag: 0,
                        ref_hash: 0,
                    },
                ],
            };
            let mut m = Map::default();
            m.0.push(("m_Name".into(), Value::Scalar(name.into())));
            let data = write_value(&ty, &Value::Map(m)).unwrap();
            write(&File {
                unity_version: "6000.0.71f1".into(),
                platform: 24,
                types: vec![ty],
                objects: vec![FileObject {
                    path_id: 11400000,
                    type_index: 0,
                    data,
                }],
                data_order: vec![0],
                externals: Vec::new(),
            })
        };
        let bin_bytes_v1 = make_bin("Alpha");
        std::fs::write(&bin, &bin_bytes_v1).unwrap();
        std::fs::write(
            assets.join("Terrain.asset.meta"),
            "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nNativeFormatImporter:\n  mainObjectFileID: 0\n",
        )
        .unwrap();

        let state = test_runtime_state(&dir, false);
        assert_eq!(
            super::meta_summary(&state, &mat).main_object_file_id,
            Some(2100000)
        );
        assert_eq!(super::yaml_fallback_main_file_id(&state, &mat), 2100000);
        assert_eq!(super::yaml_fallback_main_file_id(&state, &bin), 0);

        // Editing .meta invalidates cached summary after size change / update_db.
        std::fs::write(
            &mat_meta,
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nNativeFormatImporter:\n  mainObjectFileID: 11400000\n",
        )
        .unwrap();
        assert_eq!(
            super::meta_summary(&state, &mat).main_object_file_id,
            Some(11400000)
        );

        // Same-size update cleared by update_db.
        std::fs::write(
            &mat_meta,
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nNativeFormatImporter:\n  mainObjectFileID: 11400001\n",
        )
        .unwrap();
        state.update_db(false, |_| {});
        assert_eq!(
            super::meta_summary(&state, &mat).main_object_file_id,
            Some(11400001)
        );

        assert!(super::is_binary_asset_file(&bin).unwrap());
        assert!(!super::is_binary_asset_file(&mat).unwrap());

        // Binary asset YBinary encoding caches cleanly and invalidates on file change.
        let expected_v1 = unbound_scene::encode_documents(
            &unbound_assets::serialized::documents(&bin_bytes_v1).unwrap(),
        );
        let (first, outcome1) = state
            .imports
            .get_or_import_traced(&super::BinaryAssetDocsImporter, &bin, Path::new(""))
            .unwrap();
        assert_eq!(outcome1, unbound_assets::Outcome::Imported);
        assert_eq!(first.0, expected_v1);
        let (second, outcome2) = state
            .imports
            .get_or_import_traced(&super::BinaryAssetDocsImporter, &bin, Path::new(""))
            .unwrap();
        assert_eq!(outcome2, unbound_assets::Outcome::Hit);
        assert_eq!(second.0, expected_v1);

        let bin_bytes_v2 = make_bin("BetaLonger");
        std::fs::write(&bin, &bin_bytes_v2).unwrap();
        let expected_v2 = unbound_scene::encode_documents(
            &unbound_assets::serialized::documents(&bin_bytes_v2).unwrap(),
        );
        let third = super::load_binary_asset_documents(&state.imports, &bin).unwrap();
        assert_eq!(third, expected_v2);
        assert_ne!(third, expected_v1);

        // A valid SerializedFile whose object payload is truncated surfaces its real binary error
        // (not NotBinarySerializedFile), while a header-only false positive returns
        // NotBinarySerializedFile so load_documents can fall back to the YAML loader.
        let mut corrupt_obj = make_bin("Corrupt");
        // Truncate the last byte of object data while keeping the header/object table valid:
        // build a valid SerializedFile with a 1-byte truncated object payload.
        let truncated_payload_bin = {
            use unbound_assets::serialized_writer::{File, FileObject, RawNode, RawType, write};
            let strings =
                b"TextAsset\0Base\0string\0m_Name\0Array\0int\0size\0char\0data\0".to_vec();
            let ty = RawType {
                class_id: 49,
                stripped: 0,
                script_index: -1,
                script_hash: None,
                hash: [0; 16],
                strings,
                dependencies: Vec::new(),
                nodes: vec![
                    RawNode {
                        version: 1,
                        level: 0,
                        type_flags: 0,
                        type_offset: 0,
                        name_offset: 10,
                        byte_size: -1,
                        index: 0,
                        meta_flag: 0,
                        ref_hash: 0,
                    },
                    RawNode {
                        version: 1,
                        level: 1,
                        type_flags: 0,
                        type_offset: 15,
                        name_offset: 22,
                        byte_size: -1,
                        index: 1,
                        meta_flag: 0x4000,
                        ref_hash: 0,
                    },
                ],
            };
            write(&File {
                unity_version: "6000.0.71f1".into(),
                platform: 24,
                types: vec![ty],
                objects: vec![FileObject {
                    path_id: 11400000,
                    type_index: 0,
                    data: vec![0xFF, 0x00, 0x00, 0x00],
                }],
                data_order: vec![0],
                externals: Vec::new(),
            })
        };
        let corrupt_path = assets.join("Corrupt.asset");
        std::fs::write(&corrupt_path, &truncated_payload_bin).unwrap();
        let corrupt_err = super::load_binary_asset_documents(&state.imports, &corrupt_path)
            .expect_err("truncated object payload must error");
        assert!(
            !corrupt_err.is::<super::NotBinarySerializedFile>(),
            "genuine binary deserialization error must propagate: {corrupt_err:#}"
        );

        // False positive header (valid v22 size/version/offset prefix, garbage after byte 48):
        // returns NotBinarySerializedFile so load_documents falls back cleanly.
        corrupt_obj.truncate(64);
        let false_pos_len = corrupt_obj.len() as u64;
        corrupt_obj[24..32].copy_from_slice(&false_pos_len.to_be_bytes());
        corrupt_obj[32..40].copy_from_slice(&64u64.to_be_bytes());
        corrupt_obj[48..64].fill(0xAA);
        let false_pos_path = assets.join("FalsePos.asset");
        std::fs::write(&false_pos_path, &corrupt_obj).unwrap();
        assert!(super::is_binary_asset_file(&false_pos_path).unwrap());
        let false_pos_err = super::load_binary_asset_documents(&state.imports, &false_pos_path)
            .expect_err("header-only false positive must return NotBinarySerializedFile");
        assert!(
            false_pos_err.is::<super::NotBinarySerializedFile>(),
            "expected NotBinarySerializedFile, got: {false_pos_err:#}"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    fn dummy_model(
        name: &str,
        mesh_count: usize,
        verts_per_mesh: usize,
    ) -> Arc<unbound_assets::ImportedModel> {
        let meshes = (0..mesh_count)
            .map(|i| unbound_assets::model::ModelMesh {
                name: format!("{name}_{i}"),
                file_id: unbound_assets::model::FileId {
                    id: 43_000_000 + i as i64,
                    source: unbound_assets::meta::FileIdSource::Fixed,
                },
                positions: vec![[1.0, 2.0, 3.0]; verts_per_mesh],
                normals: Vec::new(),
                tangents: Vec::new(),
                uvs: Vec::new(),
                colors: Vec::new(),
                submeshes: vec![vec![0, 1, 2]],
                bone_weights: Vec::new(),
                bind_poses: Vec::new(),
                bounds_min: [0.0; 3],
                bounds_max: [1.0; 3],
                blend_shapes: Vec::new(),
            })
            .collect();
        Arc::new(unbound_assets::ImportedModel {
            name: name.to_string(),
            nodes: Vec::new(),
            file_order: Vec::new(),
            meshes,
            materials: Vec::new(),
            clips: Vec::new(),
            animator: None,
            avatar: None,
            human_description: None,
            lod_group: None,
            scale: 1.0,
            settings: unbound_assets::model::ModelSettings::read(&unbound_yaml::Value::Null),
            warnings: Vec::new(),
            user_properties: Vec::new(),
            animated_user_properties: Vec::new(),
            takes: Vec::new(),
            root_node_name: None,
            file_id_table: Default::default(),
            read_error: None,
        })
    }

    #[test]
    fn model_cache_evicts_lru_over_budget_and_after_mesh_uploads() {
        let g1 = Guid::parse("10000000000000000000000000000001").unwrap();
        let g2 = Guid::parse("10000000000000000000000000000002").unwrap();
        let g3 = Guid::parse("10000000000000000000000000000003").unwrap();
        let m1 = dummy_model("m1", 2, 1000);
        let m2 = dummy_model("m2", 1, 1000);
        let m3 = dummy_model("m3", 1, 1000);
        let m1_size = super::estimate_model_bytes(&m1);
        let one_size = super::estimate_model_bytes(&m2);
        assert!(
            one_size >= 12_000,
            "estimated bytes should include vertex storage"
        );

        // Budget fits m1 + one single-mesh model, but not all three.
        let budget = m1_size + one_size + 1024;
        let mut cache = super::ModelCache::new(budget);
        cache.insert(g1, m1.clone());
        cache.insert(g2, m2.clone());
        // Touch g1 so g2 becomes LRU.
        assert!(cache.get(g1).is_some());
        cache.insert(g3, m3.clone());
        assert!(cache.get(g2).is_none(), "LRU entry g2 must be evicted");
        assert!(cache.get(g1).is_some(), "MRU entry g1 must remain");
        assert!(cache.get(g3).is_some(), "newly inserted g3 must remain");
        assert!(cache.stats().1 <= budget);

        // Out-of-bounds mesh indices must not trigger premature eviction.
        assert!(!cache.mark_mesh_uploaded(g1, 99));
        assert!(cache.get(g1).is_some());

        // Uploading mesh 0 of 2 keeps g1; uploading mesh 1 evicts g1 immediately.
        assert!(!cache.mark_mesh_uploaded(g1, 0));
        assert!(cache.get(g1).is_some());
        assert!(cache.mark_mesh_uploaded(g1, 1));
        assert!(
            cache.get(g1).is_none(),
            "model must evict once all meshes upload"
        );

        // Warning deduplication survives eviction and clears only on explicit invalidation.
        assert!(cache.mark_warned(g3));
        assert!(!cache.mark_warned(g3));
        cache.invalidate(g3);
        assert!(cache.get(g3).is_none());
        assert!(cache.mark_warned(g3));
        assert!(cache.is_empty());

        // Idle sweep evicts remaining models after idle threshold.
        cache.insert(g2, m2);
        assert_eq!(cache.stats().0, 1);
        assert_eq!(cache.trim_if_idle(std::time::Duration::from_secs(60)), 0);
        assert!(cache.trim_if_idle(std::time::Duration::ZERO) > 0);
        assert!(cache.is_empty());
        assert_eq!(cache.stats(), (0, 0));
    }

    #[test]
    fn audio_meta_cache_round_trips_and_invalidates_bad_version() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-audio-meta-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let info = crate::audio::protocol::AudioClipInfo {
            frames: 48_000,
            channels: 2,
            frequency: 48_000,
            load_type: 1,
            preload: 0,
            load_in_background: 1,
            ambisonic: 0,
            compression_format: 1,
            is_tracker: 0,
        };
        {
            let mut cache = super::AudioMetaCache::load(&dir);
            assert!(cache.get("k1").is_none());
            cache.insert("k1".to_string(), info);
            cache.save().unwrap();
        }
        {
            let cache = super::AudioMetaCache::load(&dir);
            assert_eq!(cache.get("k1"), Some(info));
            assert!(cache.get("missing").is_none());
        }
        // Corrupt file gracefully falls back to empty cache.
        std::fs::write(dir.join(super::AUDIO_META_CACHE_FILE), b"not-postcard").unwrap();
        let fallback = super::AudioMetaCache::load(&dir);
        assert!(fallback.get("k1").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn yaml_docs_cache_hits_and_invalidates_on_scene_prefab_and_postprocessors() {
        let _pp_guard = crate::imported_prefabs::lock_postprocessing_for_tests();
        let dir = std::env::temp_dir().join(format!(
            "unbound-yaml-docs-cache-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let prefab_guid_str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let prefab_guid = Guid::parse(prefab_guid_str).unwrap();
        let prefab_path = assets.join("Prop.prefab");
        let scene_path = assets.join("Main.unity");

        let write_prefab = |label: &str| {
            std::fs::write(
                &prefab_path,
                format!(
                    "%YAML 1.1\n--- !u!1 &100\nGameObject:\n  m_Component:\n  - component: {{fileID: 101}}\n  m_Name: Prop\n  m_TagString: {label}\n--- !u!4 &101\nTransform:\n  m_GameObject: {{fileID: 100}}\n  m_Children: []\n  m_Father: {{fileID: 0}}\n"
                ),
            )
            .unwrap();
        };
        write_prefab("OriginalProp");
        std::fs::write(
            assets.join("Prop.prefab.meta"),
            format!("fileFormatVersion: 2\nguid: {prefab_guid_str}\n"),
        )
        .unwrap();
        std::fs::write(
            &scene_path,
            format!(
                "%YAML 1.1\n--- !u!1001 &50\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 0}}\n    m_Modifications: []\n  m_SourcePrefab: {{fileID: 100100000, guid: {prefab_guid_str}, type: 3}}\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Main.unity.meta"),
            "fileFormatVersion: 2\nguid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\n",
        )
        .unwrap();

        let mut state = test_runtime_state(&dir, false);
        let prefab_for_loc = prefab_path.clone();
        state.loader = DocumentLoader::new(Box::new(move |g| {
            if g == prefab_guid {
                Some(prefab_for_loc.clone())
            } else {
                None
            }
        }));

        // Model-only postprocessors must NOT block plain .prefab YAML docs caching.
        crate::imported_prefabs::set_postprocessing(true, false);
        let first = super::load_yaml_documents_cached(&state, &scene_path).unwrap();
        assert!(first.starts_with(unbound_scene::BINARY_MAGIC));
        assert!(
            first
                .windows(b"OriginalProp".len())
                .any(|w| w == b"OriginalProp"),
            "flattened scene should include prefab content"
        );
        // Second call serves from on-disk yaml-docs cache even after clearing in-memory PrefabCache.
        state.loader.invalidate(None);
        let cached = super::load_yaml_documents_cached(&state, &scene_path).unwrap();
        assert_eq!(cached, first);
        assert!(!state.loader.is_prefab_cached(prefab_guid));

        // Modifying the transitive prefab invalidates the cached scene entry (different length -> new stamp).
        write_prefab("UpdatedPropWithLongerName");
        state.loader.invalidate(None);
        let updated = super::load_yaml_documents_cached(&state, &scene_path).unwrap();
        assert_ne!(updated, first);
        assert!(
            updated
                .windows(b"UpdatedPropWithLongerName".len())
                .any(|w| w == b"UpdatedPropWithLongerName")
        );

        // Enabling prefab postprocessors bypasses the plain-prefab cache and re-expands.
        crate::imported_prefabs::set_postprocessing(false, true);
        state.loader.invalidate(None);
        let _ = super::load_yaml_documents_cached(&state, &scene_path).unwrap();
        assert!(state.loader.is_prefab_cached(prefab_guid));

        crate::imported_prefabs::set_postprocessing(false, false);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn mutex_and_rwlock_recover_after_poison() {
        let m = Arc::new(Mutex::new(10u32));
        let m_clone = Arc::clone(&m);
        let _ = std::thread::spawn(move || {
            let mut guard = m_clone.lock_or_recover();
            *guard = 42;
            panic!("poison mutex");
        })
        .join();
        assert!(m.is_poisoned());
        assert_eq!(*m.lock_or_recover(), 42);
        *m.lock_or_recover() = 99;
        assert_eq!(*m.lock_or_recover(), 99);

        let rw = Arc::new(RwLock::new(String::from("before")));
        let rw_clone = Arc::clone(&rw);
        let _ = std::thread::spawn(move || {
            let mut guard = rw_clone.write_or_recover();
            *guard = String::from("poisoned");
            panic!("poison rwlock");
        })
        .join();
        assert!(rw.is_poisoned());
        assert_eq!(&*rw.read_or_recover(), "poisoned");
        *rw.write_or_recover() = String::from("recovered");
        assert_eq!(&*rw.read_or_recover(), "recovered");
    }

    #[test]
    fn yaml_docs_cache_key_invalidates_on_version_and_source_identity() {
        let scene = Path::new("Assets/Main.unity");
        let prefab_a = Path::new("Assets/Hero.prefab");
        let prefab_b = Path::new("Assets/Enemy.prefab");
        let hash_a = *blake3::hash(b"yaml-a").as_bytes();
        let hash_b = *blake3::hash(b"yaml-b").as_bytes();

        let base = super::yaml_docs_cache_key(scene, &hash_a);
        assert_eq!(
            base,
            super::yaml_docs_cache_key_with_version_and_identity(
                scene,
                &hash_a,
                super::YAML_DOCS_FORMAT_VERSION,
                unbound_source_identity::YAML_SCENE,
            )
        );
        assert_ne!(
            base,
            super::yaml_docs_cache_key_with_version_and_identity(
                scene,
                &hash_a,
                super::YAML_DOCS_FORMAT_VERSION + 1,
                unbound_source_identity::YAML_SCENE,
            )
        );
        assert_ne!(
            base,
            super::yaml_docs_cache_key_with_version_and_identity(
                scene,
                &hash_a,
                super::YAML_DOCS_FORMAT_VERSION,
                "different-yaml-scene-identity",
            )
        );
        assert_ne!(base, super::yaml_docs_cache_key(scene, &hash_b));
        assert_ne!(
            super::yaml_docs_cache_key(prefab_a, &hash_a),
            super::yaml_docs_cache_key(prefab_b, &hash_a)
        );
    }

    #[test]
    fn yaml_docs_session_cache_validates_nonce_postprocess_key_and_db_fingerprint() {
        let _pp_guard = crate::imported_prefabs::lock_postprocessing_for_tests();
        let dir = std::env::temp_dir().join(format!(
            "unbound-yaml-session-cache-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();
        let scene_file = assets.join("Test.unity");
        std::fs::write(&scene_file, "%YAML 1.1\n").unwrap();

        #[cfg(unix)]
        {
            let link_dir = dir.join("ViewAssets");
            std::os::unix::fs::symlink(&assets, &link_dir).unwrap();
            let linked_scene = link_dir.join("Test.unity");
            assert_eq!(
                super::yaml_docs_session_cache_key(&scene_file),
                super::yaml_docs_session_cache_key(&linked_scene)
            );
        }

        let state = test_runtime_state(&dir, false);
        let fp_before = state.db_fingerprint();
        let root_hash = *blake3::hash(b"scene-v1").as_bytes();
        let valid_meta = super::CachedYamlMeta {
            root_hash,
            deps: Vec::new(),
            model_options_key: None,
            db_fingerprint: Some(fp_before),
            session_nonce: Some(state.session_nonce),
            session_epoch: Some(state.session_yaml_epoch.load(Ordering::Acquire)),
            postprocess_key: Some(crate::imported_prefabs::postprocessing_key()),
        };
        assert!(super::cached_yaml_meta_valid(
            &state,
            &valid_meta,
            &root_hash
        ));

        let wrong_nonce = super::CachedYamlMeta {
            session_nonce: Some(state.session_nonce.wrapping_add(1)),
            ..valid_meta.clone()
        };
        assert!(!super::cached_yaml_meta_valid(
            &state,
            &wrong_nonce,
            &root_hash
        ));

        let wrong_pp = super::CachedYamlMeta {
            postprocess_key: Some("stale:pp:hash".to_string()),
            ..valid_meta.clone()
        };
        assert!(!super::cached_yaml_meta_valid(
            &state, &wrong_pp, &root_hash
        ));

        // Bumping session_yaml_epoch invalidates session-scoped metadata.
        state.session_yaml_epoch.fetch_add(1, Ordering::AcqRel);
        assert!(!super::cached_yaml_meta_valid(
            &state,
            &valid_meta,
            &root_hash
        ));
        let refreshed_epoch = super::CachedYamlMeta {
            session_epoch: Some(state.session_yaml_epoch.load(Ordering::Acquire)),
            ..valid_meta.clone()
        };
        assert!(super::cached_yaml_meta_valid(
            &state,
            &refreshed_epoch,
            &root_hash
        ));

        // Mutating AssetDb invalidates the cached db_fingerprint.
        let added_mat = assets.join("New.mat");
        std::fs::write(&added_mat, "%YAML 1.1\n").unwrap();
        state.update_db(false, |db| {
            db.insert(unbound_project::assetdb::Asset {
                guid: Guid(0x1234_5678),
                path: "Assets/New.mat".into(),
                file: added_mat.clone(),
                is_folder: false,
                labels: Vec::new(),
                importer: None,
                bundle: Default::default(),
                execution_order: 0,
                info: Default::default(),
            });
        });
        assert_ne!(fp_before, state.db_fingerprint());
        assert!(!super::cached_yaml_meta_valid(
            &state,
            &refreshed_epoch,
            &root_hash
        ));

        // Model dep with .obj/.mtl, .mask, and set_settings override invalidation.
        let obj_file = assets.join("Crate.obj");
        let mtl_file = assets.join("Crate.mtl");
        let obj_meta = assets.join("Crate.obj.meta");
        let mask_file = assets.join("Upper.mask");
        std::fs::write(&mtl_file, "newmtl Mat\nKd 1 0 0\n").unwrap();
        std::fs::write(
            &obj_file,
            "mtllib Crate.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl Mat\nf 1 2 3\n",
        )
        .unwrap();
        std::fs::write(
            &obj_meta,
            "fileFormatVersion: 2\nguid: 0000000000000000000000000000aaaa\n",
        )
        .unwrap();
        std::fs::write(&mask_file, "%YAML 1.1\n--- !u!319 &31900000\nAvatarMask:\n").unwrap();
        let obj_guid = Guid(0xaaaa);
        let mask_guid = Guid(0xbbbb);
        state.update_db(false, |db| {
            db.insert(unbound_project::assetdb::Asset {
                guid: obj_guid,
                path: "Assets/Crate.obj".into(),
                file: obj_file.clone(),
                is_folder: false,
                labels: Vec::new(),
                importer: None,
                bundle: Default::default(),
                execution_order: 0,
                info: Default::default(),
            });
            db.insert(unbound_project::assetdb::Asset {
                guid: mask_guid,
                path: "Assets/Upper.mask".into(),
                file: mask_file.clone(),
                is_folder: false,
                labels: Vec::new(),
                importer: None,
                bundle: Default::default(),
                execution_order: 0,
                info: Default::default(),
            });
        });
        let entry_key = state
            .imports
            .entry_key(&state.model_importer, &obj_file, &obj_meta)
            .unwrap();
        let mask_hash = state.imports.content_hash_of(&mask_file).ok();
        let model_meta = super::CachedYamlMeta {
            root_hash,
            deps: vec![super::CachedYamlDep::Model {
                guid: obj_guid.0,
                path: obj_file.clone(),
                entry_key: entry_key.clone(),
                mask_deps: vec![super::CachedMaskDep {
                    guid: mask_guid.0,
                    path: Some(mask_file.clone()),
                    hash: mask_hash,
                }],
            }],
            model_options_key: None,
            db_fingerprint: Some(state.db_fingerprint()),
            session_nonce: None,
            session_epoch: None,
            postprocess_key: None,
        };
        assert!(super::cached_yaml_meta_valid(
            &state,
            &model_meta,
            &root_hash
        ));

        // Editing the .mtl dependency invalidates CachedYamlDep::Model.
        std::fs::write(&mtl_file, "newmtl Mat\nKd 0 1 0\n# changed\n").unwrap();
        assert!(!super::cached_yaml_meta_valid(
            &state,
            &model_meta,
            &root_hash
        ));
        let refreshed_entry_key = state
            .imports
            .entry_key(&state.model_importer, &obj_file, &obj_meta)
            .unwrap();
        assert_ne!(entry_key, refreshed_entry_key);

        // Editing a referenced AvatarMask file invalidates mask_deps.
        let model_meta_after_mtl = super::CachedYamlMeta {
            deps: vec![super::CachedYamlDep::Model {
                guid: obj_guid.0,
                path: obj_file.clone(),
                entry_key: refreshed_entry_key,
                mask_deps: vec![super::CachedMaskDep {
                    guid: mask_guid.0,
                    path: Some(mask_file.clone()),
                    hash: mask_hash,
                }],
            }],
            ..model_meta.clone()
        };
        assert!(super::cached_yaml_meta_valid(
            &state,
            &model_meta_after_mtl,
            &root_hash
        ));
        std::fs::write(
            &mask_file,
            "%YAML 1.1\n--- !u!319 &31900000\nAvatarMask:\n  m_Name: Changed\n",
        )
        .unwrap();
        assert!(!super::cached_yaml_meta_valid(
            &state,
            &model_meta_after_mtl,
            &root_hash
        ));

        // Installing an in-memory set_settings override invalidates persistent Model cache
        // and routes build_cacheable_yaml_deps to session-scoped storage.
        let updated_mask_hash = state.imports.content_hash_of(&mask_file).ok();
        let model_meta_clean = super::CachedYamlMeta {
            deps: vec![super::CachedYamlDep::Model {
                guid: obj_guid.0,
                path: obj_file.clone(),
                entry_key: state
                    .imports
                    .entry_key(&state.model_importer, &obj_file, &obj_meta)
                    .unwrap(),
                mask_deps: vec![super::CachedMaskDep {
                    guid: mask_guid.0,
                    path: Some(mask_file.clone()),
                    hash: updated_mask_hash,
                }],
            }],
            ..model_meta_after_mtl
        };
        assert!(super::cached_yaml_meta_valid(
            &state,
            &model_meta_clean,
            &root_hash
        ));
        state
            .imports
            .set_settings(&obj_meta, unbound_yaml::Value::Map(Default::default()))
            .unwrap();
        assert!(!super::cached_yaml_meta_valid(
            &state,
            &model_meta_clean,
            &root_hash
        ));
        let (override_deps, _, needs_session) =
            super::build_cacheable_yaml_deps(&state, &[obj_guid]).unwrap();
        assert!(needs_session);
        assert!(matches!(
            override_deps.as_slice(),
            [super::CachedYamlDep::SessionFile { .. }]
        ));
        state.imports.clear_settings(&obj_meta);
        assert!(super::cached_yaml_meta_valid(
            &state,
            &model_meta_clean,
            &root_hash
        ));

        // yaml-docs-stamp and yaml-docs-stamp-valid round-trip and invalidate on scene disk edit.
        let scene_root_hash = state.imports.content_hash_of(&scene_file).unwrap();
        let scene_key = super::yaml_docs_cache_key(&scene_file, &scene_root_hash);
        super::write_cached_yaml_docs(
            &state,
            &scene_file,
            &scene_key,
            scene_root_hash,
            &[],
            unbound_scene::BINARY_MAGIC,
        );
        let stamp_reply: serde_json::Value = serde_json::from_str(
            &super::yaml_docs_stamp(
                &state,
                &json!({ "path": scene_file.to_string_lossy() }).to_string(),
            )
            .unwrap(),
        )
        .unwrap();
        let token = stamp_reply["token"].as_str().unwrap().to_string();
        let valid_reply: serde_json::Value = serde_json::from_str(
            &super::yaml_docs_stamp_valid(
                &state,
                &json!({ "path": scene_file.to_string_lossy(), "token": token }).to_string(),
            )
            .unwrap(),
        )
        .unwrap();
        assert_eq!(valid_reply["valid"], json!(true));
        std::fs::write(&scene_file, "%YAML 1.1\n# modified scene\n").unwrap();
        let invalid_reply: serde_json::Value = serde_json::from_str(
            &super::yaml_docs_stamp_valid(
                &state,
                &json!({ "path": scene_file.to_string_lossy(), "token": token }).to_string(),
            )
            .unwrap(),
        )
        .unwrap();
        assert_eq!(invalid_reply["valid"], json!(false));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn read_asset_script_ref_streams_yaml_and_rejects_binary() {
        let dir =
            std::env::temp_dir().join(format!("unbound-read-asset-script-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let yaml = dir.join("scriptable.asset");
        let mut content = String::from(
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Test\n  m_Script: {fileID: 11500000, guid: a1b2c3d4e5f60718293a4b5c6d7e8f90, type: 3}\n",
        );
        // Trailing invalid bytes after m_Script are never reached by the streaming scan.
        content.push_str(&"x".repeat(64 * 1024));
        std::fs::write(&yaml, content.as_bytes()).unwrap();
        assert_eq!(
            super::read_asset_script_ref(&yaml),
            Some(("a1b2c3d4e5f60718293a4b5c6d7e8f90".into(), 11500000))
        );

        // Precompiled plugin DLL positive and negative MD4 fileIDs.
        let plugin_pos = dir.join("plugin_pos.asset");
        std::fs::write(
            &plugin_pos,
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {fileID: 19283746, guid: 1234567890abcdef1234567890abcdef, type: 3}\n",
        )
        .unwrap();
        assert_eq!(
            super::read_asset_script_ref(&plugin_pos),
            Some(("1234567890abcdef1234567890abcdef".into(), 19283746))
        );

        let plugin_neg = dir.join("plugin_neg.asset");
        std::fs::write(
            &plugin_neg,
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {fileID: -987654321,\n    guid: 1234567890abcdef1234567890abcdef, type: 3}\n",
        )
        .unwrap();
        assert_eq!(
            super::read_asset_script_ref(&plugin_neg),
            Some(("1234567890abcdef1234567890abcdef".into(), -987654321))
        );

        let block = dir.join("plugin_block.asset");
        std::fs::write(
            &block,
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: # block comment\n    fileID: -1902389345 # md4\n    guid: 'fedcba9876543210fedcba9876543210' # dll\n  m_Name: Block\n",
        )
        .unwrap();
        assert_eq!(
            super::read_asset_script_ref(&block),
            Some(("fedcba9876543210fedcba9876543210".into(), -1902389345))
        );

        // Quoted flow GUID, nested m_Script ignored, and stripped/non-MonoBehaviour docs skipped.
        let nested_multi = dir.join("nested_multi.asset");
        std::fs::write(
            &nested_multi,
            "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: SubMat\n--- !u!114 &99 stripped\nMonoBehaviour:\n  m_Script: {fileID: 11500000, guid: 11111111111111111111111111111111, type: 3}\n--- !u!114 &11400000\nMonoBehaviour:\n  nested:\n    m_Script: {fileID: 11500000, guid: ffffffffffffffffffffffffffffffff, type: 3}\n  m_Script: {fileID: 19283746, guid: \"1234567890abcdef1234567890abcdef\", type: 3} # inline\n  m_Name: nested_multi\n",
        )
        .unwrap();
        assert_eq!(
            super::read_asset_script_ref(&nested_multi),
            Some(("1234567890abcdef1234567890abcdef".into(), 19283746))
        );

        let no_guid = dir.join("no_guid.asset");
        std::fs::write(
            &no_guid,
            "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {fileID: 0}\n",
        )
        .unwrap();
        assert_eq!(super::read_asset_script_ref(&no_guid), None);

        // Binary asset without newlines must bail out on the initial buffer check.
        let binary_no_nl = dir.join("binary.asset");
        let mut bin = vec![0x00u8; 32 * 1024];
        bin[0..4].copy_from_slice(b"BIN\0");
        std::fs::write(&binary_no_nl, &bin).unwrap();
        assert_eq!(super::read_asset_script_ref(&binary_no_nl), None);

        // Invalid UTF-8 binary file without NUL bytes also returns None.
        let bad_utf8 = dir.join("bad_utf8.asset");
        std::fs::write(&bad_utf8, [0xFFu8, 0xFE, 0xFD, b'\n']).unwrap();
        assert_eq!(super::read_asset_script_ref(&bad_utf8), None);

        assert_eq!(
            super::read_asset_script_ref(&dir.join("missing.asset")),
            None
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn small_prefab_variant_is_cached_and_models_prefetch_to_disk() {
        let _pp_guard = crate::imported_prefabs::lock_postprocessing_for_tests();
        let dir =
            std::env::temp_dir().join(format!("unbound-prefab-model-cache-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let base_guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let variant_guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        let obj_a_guid = "cccccccccccccccccccccccccccccccc";
        let obj_b_guid = "dddddddddddddddddddddddddddddddd";
        let root_guid = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";

        let base_file = assets.join("Base.prefab");
        std::fs::write(
            &base_file,
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: BaseObj\n  m_Component:\n  - component: {fileID: 200}\n--- !u!4 &200\nTransform:\n  m_GameObject: {fileID: 100}\n",
        )
        .unwrap();
        std::fs::write(
            assets.join("Base.prefab.meta"),
            format!("fileFormatVersion: 2\nguid: {base_guid}\n"),
        )
        .unwrap();

        let variant_file = assets.join("Variant.prefab");
        std::fs::write(
            &variant_file,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1001 &100100000\nPrefabInstance:\n  m_Modification:\n    m_Modifications:\n    - target: {{fileID: 100, guid: {base_guid}, type: 3}}\n      propertyPath: m_Name\n      value: VariantObj\n      objectReference: {{fileID: 0}}\n  m_SourcePrefab: {{fileID: 100100000, guid: {base_guid}, type: 3}}\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Variant.prefab.meta"),
            format!("fileFormatVersion: 2\nguid: {variant_guid}\n"),
        )
        .unwrap();

        let small_anim = assets.join("Tiny.anim");
        std::fs::write(
            &small_anim,
            "%YAML 1.1\n--- !u!74 &7400000\nAnimationClip:\n  m_Name: Tiny\n",
        )
        .unwrap();
        assert!(!super::may_cache_yaml_file(&small_anim));
        assert!(super::may_cache_yaml_file(&variant_file));

        let obj_src = "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n";
        let obj_a = assets.join("MeshA.obj");
        let obj_b = assets.join("MeshB.obj");
        std::fs::write(&obj_a, obj_src).unwrap();
        std::fs::write(&obj_b, obj_src).unwrap();
        std::fs::write(
            assets.join("MeshA.obj.meta"),
            format!("fileFormatVersion: 2\nguid: {obj_a_guid}\nModelImporter:\n  globalScale: 1\n"),
        )
        .unwrap();
        std::fs::write(
            assets.join("MeshB.obj.meta"),
            format!("fileFormatVersion: 2\nguid: {obj_b_guid}\nModelImporter:\n  globalScale: 1\n"),
        )
        .unwrap();

        let root_asset = assets.join("Catalog.asset");
        std::fs::write(
            &root_asset,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Catalog\n  a: {{fileID: 400000, guid: {obj_a_guid}, type: 3}}\n  b: {{fileID: 400000, guid: {obj_b_guid}, type: 3}}\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Catalog.asset.meta"),
            format!("fileFormatVersion: 2\nguid: {root_guid}\n"),
        )
        .unwrap();

        let db = Arc::new(AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]));
        let db_for_locator = db.clone();
        let locator: Locator =
            Box::new(move |guid| db_for_locator.by_guid(guid).map(|a| a.file.clone()));
        let state = RuntimeState {
            project_root: dir.clone(),
            unity_data: dir.clone(),
            asset_roots: vec![(assets.clone(), "Assets".into())],
            scan_roots: vec![assets.clone()],
            editable_roots: vec![assets.clone()],
            read_only: false,
            new_meta_measured: false,
            guid_only_cubes: Default::default(),
            scripted_extensions: RwLock::new(None),
            release: "6000.0.71f1".into(),
            startup_new_metas: Mutex::new(Vec::new()),
            font_colr_native_hinting: false,
            new_meta: unbound_assets::new_meta::MetaContext::default(),
            db: RwLock::new(db),
            db_fingerprint: RwLock::new(None),
            session_nonce: super::next_session_nonce(),
            session_yaml_epoch: AtomicU64::new(0),
            loader: DocumentLoader::new(locator),
            resources: RwLock::new(HashMap::new()),
            texture_mip_biases: Default::default(),
            backend: RwLock::new(Arc::new(NullBackend)),
            imports: AssetCache::new(dir.join("Imports")),
            texture_importer: RwLock::new(TextureImporter::default()),
            model_importer: unbound_assets::ModelImporter::default(),
            textures: RwLock::new(HashMap::new()),
            texture_sources: RwLock::new(HashMap::new()),
            texture_source_by_guid: RwLock::new(HashMap::new()),
            texture_importer_rev: AtomicU64::new(0),
            meta_summaries: RwLock::new(HashMap::new()),
            yaml_main_ids: RwLock::new(HashMap::new()),
            prefab_main_infos: RwLock::new(HashMap::new()),
            generated: RwLock::new(HashMap::new()),
            shaders: RwLock::new(None),
            startup_time: std::time::SystemTime::now(),
            shader_sources_fingerprint: RwLock::new(None),
            builtin_shader_roots: Vec::new(),
            builtin_shaders: RwLock::new(None),
            audio_importer: RwLock::new(AudioImporter::default()),
            audio_meta: Mutex::new(AudioMetaCache::load(&dir.join("Imports"))),
            loaded_audio_guids: Mutex::new(HashSet::new()),
            scene_prefetch: Mutex::new(crate::scene_prefetch::ScenePrefetchCache::default()),
            yaml_guid_cache: crate::scene_prefetch::YamlGuidCache::default(),
            loaded_atlas_blobs: RwLock::new(HashSet::new()),
            models: Mutex::new(ModelCache::new(MODEL_CACHE_MAX_BYTES)),
            models_non_empty: AtomicBool::new(false),
            audio: crate::audio::Engine::new(crate::audio::ProjectAudioSettings::default(), false),
            play_mode_atlases: None,
            atlas_index: RwLock::new(None),
            atlas_pack_lock: Mutex::new(()),
            atlases: RwLock::new(None),
            traced_texels: Mutex::new(None),
            shader_declarations: RwLock::new(None),
            render_pipeline: RwLock::new(String::new()),
        };

        // Small prefab variant (<16 KiB) with a base prefab dependency must be cached on disk.
        let bytes = super::load_yaml_documents_cached(&state, &variant_file).unwrap();
        assert!(bytes.starts_with(unbound_scene::BINARY_MAGIC));
        let root_hash = state.imports.content_hash_of(&variant_file).unwrap();
        assert!(
            super::read_valid_cached_yaml_meta(&state, &variant_file, &root_hash).is_some(),
            "small prefab variant with dependencies should be cached in yaml-docs"
        );
        // Modifying the base prefab must invalidate the cached variant entry.
        std::fs::write(
            &base_file,
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: UpdatedBase\n  m_Component:\n  - component: {fileID: 200}\n--- !u!4 &200\nTransform:\n  m_GameObject: {fileID: 100}\n",
        )
        .unwrap();
        assert!(
            super::read_valid_cached_yaml_meta(&state, &variant_file, &root_hash).is_none(),
            "editing base prefab must invalidate cached variant"
        );

        // Prefetching a root asset referencing >=2 models warms both models into the disk cache.
        let key_a = state
            .imports
            .entry_key(
                &state.model_importer,
                &obj_a,
                &assets.join("MeshA.obj.meta"),
            )
            .unwrap();
        let key_b = state
            .imports
            .entry_key(
                &state.model_importer,
                &obj_b,
                &assets.join("MeshB.obj.meta"),
            )
            .unwrap();
        let model_kind = <unbound_assets::ModelImporter as unbound_assets::Importer>::KIND;
        assert!(!state.imports.has_blob(model_kind, &key_a));
        assert!(!state.imports.has_blob(model_kind, &key_b));
        let generation = super::prefetch_assets_by_guids(&state, &[root_guid.to_string()]).unwrap();
        assert!(generation > 0);
        assert!(state.imports.has_blob(model_kind, &key_a));
        assert!(state.imports.has_blob(model_kind, &key_b));
        assert!(state.yaml_guid_cache.len() >= 1);

        // Once both models are in the session cache, prefetch skips work cleanly and returns 0.
        {
            let m_a = state
                .imports
                .get_or_import(
                    &state.model_importer,
                    &obj_a,
                    &assets.join("MeshA.obj.meta"),
                )
                .unwrap();
            let m_b = state
                .imports
                .get_or_import(
                    &state.model_importer,
                    &obj_b,
                    &assets.join("MeshB.obj.meta"),
                )
                .unwrap();
            let mut models = state.models.lock_or_recover();
            models.insert(Guid::parse(obj_a_guid).unwrap(), m_a);
            models.insert(Guid::parse(obj_b_guid).unwrap(), m_b);
        }
        assert_eq!(
            super::prefetch_assets_by_guids(&state, &[root_guid.to_string()]).unwrap(),
            0
        );

        // Non-blocking atlas packing returns immediately when atlas_pack_lock is already held
        // (regression guard preventing prefetch pool threads from stalling or deadlocking).
        {
            let _held = state.atlas_pack_lock.lock_or_recover();
            super::ensure_play_mode_atlases_inner(
                &state,
                &[Guid::parse(root_guid).unwrap()],
                false,
            );
        }

        // Prefetched YAML documents with un-preprocessed .prefab deps defer off-main loads and
        // notify OnPreprocessAsset on main-thread consumption.
        {
            use std::sync::atomic::AtomicUsize;
            static PREPROCESS_CALLS: AtomicUsize = AtomicUsize::new(0);
            extern "C" fn stub_preprocess(
                _key: *const u8,
                _len: i32,
                _sink: *mut std::ffi::c_void,
            ) -> i32 {
                PREPROCESS_CALLS.fetch_add(1, Ordering::SeqCst);
                0
            }
            PREPROCESS_CALLS.store(0, Ordering::SeqCst);
            crate::imported_prefabs::set_source(Some(stub_preprocess));
            crate::imported_prefabs::set_postprocessing_full(false, false, true, None);
            let base_guid_parsed = Guid::parse(base_guid).unwrap();
            let base_hash = state.imports.content_hash_of(&base_file).unwrap();
            let base_meta_hash = state
                .imports
                .effective_meta_hash(&assets.join("Base.prefab.meta"));
            let variant_hash = state.imports.content_hash_of(&variant_file).unwrap();
            let (gen_id, _) = state
                .scene_prefetch
                .lock_or_recover()
                .begin_generation_with_token();
            let dep = crate::scene_prefetch::PrefetchedDocDep::File {
                guid: base_guid_parsed,
                path: base_file.clone(),
                hash: base_hash,
                meta_hash: base_meta_hash,
                was_scripted: false,
            };
            state.scene_prefetch.lock_or_recover().insert_documents(
                gen_id,
                variant_file.clone(),
                variant_hash,
                crate::scene_prefetch::PrefetchedDocs {
                    bytes: unbound_scene::BINARY_MAGIC.to_vec(),
                    deps: vec![dep.clone()],
                },
            );
            // Off-main must not return the prefetched bytes before OnPreprocessAsset runs.
            assert!(
                super::load_yaml_documents_cached_inner(&state, &variant_file, true)
                    .unwrap()
                    .is_none()
            );
            assert_eq!(PREPROCESS_CALLS.load(Ordering::SeqCst), 0);

            // Re-insert into prefetch cache and consume on main thread: OnPreprocessAsset fires once.
            state.scene_prefetch.lock_or_recover().insert_documents(
                gen_id,
                variant_file.clone(),
                variant_hash,
                crate::scene_prefetch::PrefetchedDocs {
                    bytes: unbound_scene::BINARY_MAGIC.to_vec(),
                    deps: vec![dep],
                },
            );
            let got = super::load_yaml_documents_cached_inner(&state, &variant_file, false)
                .unwrap()
                .expect("main thread consumes prefetched YAML");
            assert_eq!(got, unbound_scene::BINARY_MAGIC);
            assert_eq!(PREPROCESS_CALLS.load(Ordering::SeqCst), 1);
            assert!(crate::imported_prefabs::is_prefab_preprocessed(
                base_guid_parsed
            ));

            state
                .scene_prefetch
                .lock_or_recover()
                .finish_generation(gen_id);
            crate::imported_prefabs::set_source(None);
            crate::imported_prefabs::set_postprocessing(false, false);
        }

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn bundle_open_binary_checks_crc_and_reports_mismatch() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lz4/things");
        let manifest = std::fs::read_to_string(path.with_extension("manifest")).unwrap();
        let crc: u32 = manifest
            .lines()
            .find_map(|l| l.strip_prefix("CRC: "))
            .expect("a CRC line")
            .trim()
            .parse()
            .unwrap();
        let bytes = std::fs::read(&path).unwrap();

        // Matching CRC opens cleanly via binary dispatch.
        let (reply, out_blob) =
            super::dispatch_binary("bundle-open", &format!("{{\"crc\":{crc}}}"), &bytes).unwrap();
        assert!(out_blob.is_empty());
        let info: serde_json::Value = serde_json::from_str(&reply).unwrap();
        let id = info["id"].as_u64().expect("bundle id");
        assert!(!info["files"].as_array().unwrap().is_empty());
        crate::bundles::close(id);

        // Zero CRC skips check and opens cleanly.
        let (reply0, _) = super::dispatch_binary("bundle-open", "{\"crc\":0}", &bytes).unwrap();
        let id0 = serde_json::from_str::<serde_json::Value>(&reply0).unwrap()["id"]
            .as_u64()
            .unwrap();
        crate::bundles::close(id0);

        // Wrong CRC without reportCrc fails with CRC mismatch error.
        let err =
            super::dispatch_binary("bundle-open", &format!("{{\"crc\":{}}}", crc ^ 1), &bytes)
                .unwrap_err();
        assert!(format!("{err:#}").contains("CRC mismatch"));

        // Wrong CRC with reportCrc returns JSON crcMismatch without registering.
        let (mm_reply, _) = super::dispatch_binary(
            "bundle-open",
            &format!("{{\"crc\":{},\"reportCrc\":true}}", crc ^ 1),
            &bytes,
        )
        .unwrap();
        let mm: serde_json::Value = serde_json::from_str(&mm_reply).unwrap();
        assert_eq!(
            mm["crcMismatch"]["expected"].as_u64(),
            Some(u64::from(crc ^ 1))
        );
        assert_eq!(mm["crcMismatch"]["actual"].as_u64(), Some(u64::from(crc)));
    }

    #[test]
    fn asset_info_and_texture_source_fast_paths_hit_and_invalidate_cleanly() {
        let dir =
            std::env::temp_dir().join(format!("unbound-o084-state-cache-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let mat = assets.join("Test \"Quoted\".mat");
        let mat_meta = assets.join("Test \"Quoted\".mat.meta");
        std::fs::write(
            &mat,
            "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: M\n",
        )
        .unwrap();
        let g_mat = "11111111111111111111111111111112";
        std::fs::write(
            &mat_meta,
            format!("fileFormatVersion: 2\nguid: {g_mat}\nNativeFormatImporter:\n  mainObjectFileID: 2100000\n"),
        )
        .unwrap();

        // Build a tiny 4x4 uncompressed TGA texture.
        let write_tga = |path: &Path, w: u16, h: u16, alpha: u8| {
            let mut bytes = Vec::with_capacity(18 + w as usize * h as usize * 4);
            bytes.extend_from_slice(&[
                0,
                0,
                2,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                (w & 0xff) as u8,
                (w >> 8) as u8,
                (h & 0xff) as u8,
                (h >> 8) as u8,
                32,
                8,
            ]);
            for _ in 0..(w as usize * h as usize) {
                bytes.extend_from_slice(&[0, 128, 255, alpha]);
            }
            std::fs::write(path, bytes).unwrap();
        };
        let tex = assets.join("Icon.tga");
        let tex_meta = assets.join("Icon.tga.meta");
        let g_tex = "22222222222222222222222222222223";
        write_tga(&tex, 4, 8, 255);
        std::fs::write(
            &tex_meta,
            format!("fileFormatVersion: 2\nguid: {g_tex}\nTextureImporter:\n  maxTextureSize: 2048\n  nPOTScale: 0\n  textureCompression: 0\n"),
        )
        .unwrap();

        let state = test_runtime_state(&dir, false);

        // 1. asset-info by GUID & escaped path via Cow<'_, str>.
        let info_by_guid: serde_json::Value = serde_json::from_str(
            &super::asset_info_json(&state, &format!("{{\"guid\":\"{g_mat}\"}}")).unwrap(),
        )
        .unwrap();
        assert_eq!(info_by_guid["guid"].as_str(), Some(g_mat));
        assert_eq!(info_by_guid["kind"].as_str(), Some("yaml"));
        assert_eq!(info_by_guid["mainFileId"].as_i64(), Some(2100000));

        let escaped_req = serde_json::json!({ "path": "Assets/Test \"Quoted\".mat" }).to_string();
        let info_by_path: serde_json::Value =
            serde_json::from_str(&super::asset_info_json(&state, &escaped_req).unwrap()).unwrap();
        assert_eq!(info_by_path["guid"].as_str(), Some(g_mat));

        let err = super::asset_info_json(&state, "{\"guid\":\"99999999999999999999999999999999\"}")
            .unwrap_err();
        assert!(format!("{err:#}").contains("no asset"));

        // 2. texture-source populates stamped per-GUID fast cache and serves warm hits.
        let tex_req = format!("{{\"guid\":\"{g_tex}\"}}");
        let src1: serde_json::Value =
            serde_json::from_str(&super::texture_source_json(&state, &tex_req).unwrap()).unwrap();
        assert_eq!(src1["width"].as_u64(), Some(4));
        assert_eq!(src1["height"].as_u64(), Some(8));
        assert_eq!(src1["alpha"].as_bool(), Some(false));
        assert!(
            state
                .texture_source_by_guid
                .read_or_recover()
                .contains_key(&Guid::parse(g_tex).unwrap())
        );

        let src1_warm: serde_json::Value =
            serde_json::from_str(&super::texture_source_json(&state, &tex_req).unwrap()).unwrap();
        assert_eq!(src1, src1_warm);

        // 3. Control: editing source texture size/alpha invalidates stamped cache automatically.
        write_tga(&tex, 16, 12, 128);
        let src2: serde_json::Value =
            serde_json::from_str(&super::texture_source_json(&state, &tex_req).unwrap()).unwrap();
        assert_eq!(src2["width"].as_u64(), Some(16));
        assert_eq!(src2["height"].as_u64(), Some(12));
        assert_eq!(src2["alpha"].as_bool(), Some(true));

        // 4. Control: in-memory import-settings / clear-import-settings overrides invalidate
        // texture_source_by_guid even when the .meta file on disk is untouched.
        let override_req = format!(
            "{{\"guid\":\"{g_tex}\",\"importer\":\"TextureImporter\",\"settings\":{{\"maxTextureSize\":8,\"nPOTScale\":0,\"textureCompression\":0}}}}"
        );
        let _ = super::set_import_settings(&state, &override_req).unwrap();
        assert!(
            !state
                .texture_source_by_guid
                .read_or_recover()
                .contains_key(&Guid::parse(g_tex).unwrap())
        );
        let src_override: serde_json::Value =
            serde_json::from_str(&super::texture_source_json(&state, &tex_req).unwrap()).unwrap();
        assert_eq!(src_override["width"].as_u64(), Some(16));
        assert_eq!(src_override["height"].as_u64(), Some(12));
        assert_eq!(src_override["importedWidth"].as_u64(), Some(8));
        assert_eq!(src_override["importedHeight"].as_u64(), Some(6));

        let _ = super::clear_import_settings(&state, &tex_req).unwrap();
        let src_cleared: serde_json::Value =
            serde_json::from_str(&super::texture_source_json(&state, &tex_req).unwrap()).unwrap();
        assert_eq!(src_cleared["importedWidth"].as_u64(), Some(16));
        assert_eq!(src_cleared["importedHeight"].as_u64(), Some(12));

        // 5. Control: update_db clears texture_source_by_guid and bumping texture_importer_rev
        // invalidates cached entries.
        assert!(!state.texture_source_by_guid.read_or_recover().is_empty());
        state.update_db(false, |_| {});
        assert!(state.texture_source_by_guid.read_or_recover().is_empty());

        let _ = super::texture_source_json(&state, &tex_req).unwrap();
        assert!(!state.texture_source_by_guid.read_or_recover().is_empty());
        state.texture_importer_rev.fetch_add(1, Ordering::AcqRel);
        let src3: serde_json::Value =
            serde_json::from_str(&super::texture_source_json(&state, &tex_req).unwrap()).unwrap();
        assert_eq!(src3["width"].as_u64(), Some(16));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn texture_meta_definitely_no_sprite_id_skips_safe_cases_and_keeps_candidates() {
        let default_tex = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 0\n  spriteMode: 1\n  spriteSheet:\n    spriteID: \n";
        assert!(super::texture_meta_definitely_no_sprite_id(default_tex));

        let multi_sprite = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 2\n  spriteSheet:\n    spriteID: \n";
        assert!(super::texture_meta_definitely_no_sprite_id(multi_sprite));

        let single_with_id = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spriteSheet:\n    spriteID: 5e97eb03825dee720800000000000000\n";
        assert!(super::texture_meta_definitely_no_sprite_id(single_with_id));

        let single_empty_id = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spriteSheet:\n    spriteID: \n";
        assert!(!super::texture_meta_definitely_no_sprite_id(
            single_empty_id
        ));

        let single_quoted_empty = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spriteSheet:\n    spriteID: \"\"\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(
            single_quoted_empty
        ));

        let single_null_id = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spriteSheet:\n    spriteID: null\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(single_null_id));

        let single_no_sheet = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(
            single_no_sheet
        ));

        let with_override = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 0\nimporterOverride:\n  nativeImporterType: 2089858483\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(with_override));

        let with_conflict = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n<<<<<<< HEAD\nTextureImporter:\n  textureType: 0\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(with_conflict));

        let missing_guid = "fileFormatVersion: 2\nTextureImporter:\n  textureType: 0\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(missing_guid));

        let dup_sprite_id = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  spriteSheet:\n    spriteID: 5e97eb03825dee720800000000000000\n    spriteID: \n";
        assert!(!super::texture_meta_definitely_no_sprite_id(dup_sprite_id));

        let dup_texture_type = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 0\n  textureType: 8\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(
            dup_texture_type
        ));

        let multiline_quote = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  userData: \"line1\n  textureType: 0\"\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(
            multiline_quote
        ));

        let trailing_malformed = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  textureType: 0\nmalformed_no_colon\n";
        assert!(!super::texture_meta_definitely_no_sprite_id(
            trailing_malformed
        ));
    }

    #[test]
    fn is_absolute_filesystem_path_recognizes_posix_and_windows_paths() {
        // Positive cases: POSIX, Windows drive backslash/forward-slash, UNC, and verbatim paths.
        assert!(super::is_absolute_filesystem_path("/tmp/a.unity"));
        assert!(super::is_absolute_filesystem_path(
            r"C:\pdata\ProjectView\Assets\Scenes\Main.unity"
        ));
        assert!(super::is_absolute_filesystem_path("D:/proj/a.asset"));
        assert!(super::is_absolute_filesystem_path(
            r"z:\ProjectSettings\DynamicsManager.asset"
        ));
        assert!(super::is_absolute_filesystem_path(
            r"\\server\share\a.unity"
        ));
        assert!(super::is_absolute_filesystem_path(r"\\?\C:\a.unity"));

        // Negative controls: Unity project-relative paths, prefixed keys, GUIDs, drive-relative.
        assert!(!super::is_absolute_filesystem_path(
            "Assets/Scenes/Main.unity"
        ));
        assert!(!super::is_absolute_filesystem_path(
            r"Assets\Scenes\Main.unity"
        ));
        assert!(!super::is_absolute_filesystem_path(
            "ProjectSettings/DynamicsManager.asset"
        ));
        assert!(!super::is_absolute_filesystem_path("meta:abc"));
        assert!(!super::is_absolute_filesystem_path(
            "0123456789abcdef0123456789abcdef"
        ));
        assert!(!super::is_absolute_filesystem_path(r"C:relative\a.unity"));
        assert!(!super::is_absolute_filesystem_path("C:"));
        assert!(!super::is_absolute_filesystem_path(r"\\"));
        assert!(!super::is_absolute_filesystem_path(""));
    }

    #[test]
    fn resolve_document_key_accepts_windows_absolute_and_backslash_relative_paths() {
        let mut db = AssetDb::default();
        let guid = Guid(0x1111_2222_3333_4444_5555_6666_7777_8888);
        db.insert(unbound_project::assetdb::Asset {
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

        let win_abs = r"C:\pdata\ProjectView\ProjectSettings\DynamicsManager.asset";
        let (path, found_guid) = super::resolve_document_key(&db, win_abs).unwrap();
        assert_eq!(path, PathBuf::from(win_abs));
        assert_eq!(found_guid, None);

        let (rel_path, rel_guid) =
            super::resolve_document_key(&db, r"Assets\Scenes\Main.unity").unwrap();
        assert_eq!(rel_path, PathBuf::from("/proj/Assets/Scenes/Main.unity"));
        assert_eq!(rel_guid, Some(guid));

        let (guid_path, guid_val) = super::resolve_document_key(&db, &guid.to_string()).unwrap();
        assert_eq!(guid_path, PathBuf::from("/proj/Assets/Scenes/Main.unity"));
        assert_eq!(guid_val, Some(guid));
    }

    #[test]
    fn project_imports_stat_binary_hashes_caches_and_shortcuts_unchanged() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-project-imports-stat-{}",
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let sub = dir.join("Sub");
        std::fs::create_dir_all(&sub).unwrap();
        let small = dir.join("small.txt");
        let large = dir.join("large.bin");
        let missing = dir.join("missing.txt");
        std::fs::write(&small, b"hello blake3").unwrap();
        let large_bytes = vec![0x5Au8; 300 * 1024];
        std::fs::write(&large, &large_bytes).unwrap();
        let cache = unbound_assets::AssetCache::new(dir.join("Cache"));

        let encode = |entries: &[(&str, bool, i64, i64)]| -> Vec<u8> {
            let mut buf = Vec::new();
            buf.extend_from_slice(&(entries.len() as u32).to_le_bytes());
            for &(p, has, sz, ticks) in entries {
                buf.extend_from_slice(&(p.len() as u32).to_le_bytes());
                buf.extend_from_slice(p.as_bytes());
                buf.push(u8::from(has));
                buf.extend_from_slice(&sz.to_le_bytes());
                buf.extend_from_slice(&ticks.to_le_bytes());
            }
            buf
        };

        let small_s = small.to_string_lossy().into_owned();
        let large_s = large.to_string_lossy().into_owned();
        let sub_s = sub.to_string_lossy().into_owned();
        let missing_s = missing.to_string_lossy().into_owned();
        let req = encode(&[
            (&small_s, false, -1, 0),
            (&large_s, false, -1, 0),
            (&sub_s, false, -1, 0),
            (&missing_s, false, -1, 0),
            ("", false, -1, 0),
        ]);
        let resp = super::project_imports_stat_binary_with_cache(&req, Some(&cache)).unwrap();
        assert_eq!(resp.len(), 5 * 49);

        let parse = |idx: usize| -> (u8, i64, i64, [u8; 32]) {
            let s = &resp[idx * 49..(idx + 1) * 49];
            (
                s[0],
                i64::from_le_bytes(s[1..9].try_into().unwrap()),
                i64::from_le_bytes(s[9..17].try_into().unwrap()),
                s[17..49].try_into().unwrap(),
            )
        };
        let (st0, sz0, t0, h0) = parse(0);
        assert_eq!(st0, 3);
        assert_eq!(sz0, 12);
        assert_eq!(h0, *blake3::hash(b"hello blake3").as_bytes());
        let (st1, sz1, _t1, h1) = parse(1);
        assert_eq!(st1, 3);
        assert_eq!(sz1, large_bytes.len() as i64);
        assert_eq!(h1, *blake3::hash(&large_bytes).as_bytes());
        assert_eq!(parse(2).0, 1); // Folder
        assert_eq!(parse(3).0, 0); // Missing
        assert_eq!(parse(4).0, 0); // Empty path

        // Cache was warmed with the BLAKE3 hash of `small`.
        let small_meta = std::fs::metadata(&small).unwrap();
        let mtime_ns = small_meta
            .modified()
            .unwrap()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        assert_eq!(cache.cached_hash(&small, mtime_ns, 12), Some(h0));

        // Second call with matching (size, ticks) returns Unchanged (2).
        let req2 = encode(&[(&small_s, true, sz0, t0)]);
        let resp2 = super::project_imports_stat_binary_with_cache(&req2, Some(&cache)).unwrap();
        assert_eq!(resp2[0], 2);

        // Modified content produces a new BLAKE3 hash even if known flag is set.
        std::fs::write(&small, b"changed content!").unwrap();
        let req3 = encode(&[(&small_s, true, sz0, t0)]);
        let resp3 = super::project_imports_stat_binary_with_cache(&req3, Some(&cache)).unwrap();
        assert_eq!(resp3[0], 3);
        assert_eq!(
            &resp3[17..49],
            blake3::hash(b"changed content!").as_bytes().as_slice()
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn asset_main_types_batch_encodes_textures_yaml_and_scripts() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-asset-main-type-{}",
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let mat_file = dir.join("Hero.mat");
        std::fs::write(
            &mat_file,
            "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: Hero\n",
        )
        .unwrap();
        let so_file = dir.join("Cfg.asset");
        let script_guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        std::fs::write(
            &so_file,
            format!("%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {{fileID: 11500000, guid: {script_guid}, type: 3}}\n"),
        )
        .unwrap();
        let empty_file = dir.join("Empty.asset");
        std::fs::write(&empty_file, "").unwrap();

        let g_mat = Guid(0x1111_1111_1111_1111_1111_1111_1111_1111);
        let g_so = Guid(0x2222_2222_2222_2222_2222_2222_2222_2222);
        let g_empty = Guid(0x3333_3333_3333_3333_3333_3333_3333_3333);

        let make_asset = |guid: Guid, path: &str, file: PathBuf| unbound_project::assetdb::Asset {
            guid,
            path: path.into(),
            file,
            is_folder: false,
            labels: Vec::new(),
            importer: None,
            bundle: Default::default(),
            execution_order: 0,
            info: Default::default(),
        };

        let targets = vec![
            (
                "yaml",
                make_asset(g_mat, "Assets/Hero.mat", mat_file.clone()),
            ),
            (
                "yaml",
                make_asset(g_so, "Assets/Cfg.asset", so_file.clone()),
            ),
            (
                "yaml",
                make_asset(g_empty, "Assets/Empty.asset", empty_file.clone()),
            ),
        ];
        let blob = super::encode_main_types_batch(&targets);
        assert_eq!(u32::from_le_bytes(blob[0..4].try_into().unwrap()), 3);
        let mut pos = 4usize;

        // Entry 0: Material (class 21)
        assert_eq!(&blob[pos..pos + 32], g_mat.to_string().as_bytes());
        pos += 32;
        assert_eq!(blob[pos], 6);
        pos += 1;
        assert_eq!(
            i32::from_le_bytes(blob[pos..pos + 4].try_into().unwrap()),
            21
        );
        pos += 4;
        assert_eq!(blob[pos], 0);
        pos += 1 + 8;

        // Entry 1: ScriptableObject (class 114 + script guid + fileID 11500000)
        assert_eq!(&blob[pos..pos + 32], g_so.to_string().as_bytes());
        pos += 32;
        assert_eq!(blob[pos], 6);
        pos += 1;
        assert_eq!(
            i32::from_le_bytes(blob[pos..pos + 4].try_into().unwrap()),
            114
        );
        pos += 4;
        let sg_len = blob[pos] as usize;
        pos += 1;
        assert_eq!(&blob[pos..pos + sg_len], script_guid.as_bytes());
        pos += sg_len;
        assert_eq!(
            i64::from_le_bytes(blob[pos..pos + 8].try_into().unwrap()),
            11500000
        );
        pos += 8;

        // Entry 2: Empty YAML -> Default (tag 1)
        assert_eq!(&blob[pos..pos + 32], g_empty.to_string().as_bytes());
        pos += 32;
        assert_eq!(blob[pos], 1);
        pos += 1;
        assert_eq!(pos, blob.len());

        // Mode 1: script-only batch
        let sblob = super::encode_asset_scripts_batch(&[(g_so, so_file)]);
        assert_eq!(u32::from_le_bytes(sblob[0..4].try_into().unwrap()), 1);
        assert_eq!(&sblob[4..36], g_so.to_string().as_bytes());
        assert_eq!(sblob[36], 7);
        assert_eq!(sblob[37], 32);
        assert_eq!(&sblob[38..70], script_guid.as_bytes());
        assert_eq!(
            i64::from_le_bytes(sblob[70..78].try_into().unwrap()),
            11500000
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn scan_plain_prefab_root_identifies_root_and_rejects_variants() {
        let plain = concat!(
            "%YAML 1.1\n",
            "--- !u!1 &10\n",
            "GameObject:\n",
            "  m_Name: Child\n",
            "--- !u!1 &20\n",
            "GameObject:\n",
            "  m_Name: EnemyBoss\n",
            "--- !u!4 &11\n",
            "Transform:\n",
            "  m_GameObject: {fileID: 10}\n",
            "  m_Father: {fileID: 21}\n",
            "--- !u!4 &21\n",
            "Transform:\n",
            "  m_GameObject: {fileID: 20}\n",
            "  m_Father: {fileID: 0}\n",
        );
        assert_eq!(
            super::scan_plain_prefab_root(plain, "Assets/Prefabs/Boss_v2.prefab"),
            Some((20, Some("EnemyBoss".to_string())))
        );
        assert_eq!(
            super::scan_plain_prefab_root(plain, "Assets/Prefabs/EnemyBoss.prefab"),
            Some((20, None))
        );

        // Nested child PrefabInstance (non-zero m_TransformParent) is still a plain prefab.
        let with_nested = format!(
            "{plain}--- !u!1001 &30\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 21}}\n"
        );
        assert_eq!(
            super::scan_plain_prefab_root(&with_nested, "Assets/Prefabs/EnemyBoss.prefab"),
            Some((20, None))
        );

        // Prefab Variant (m_TransformParent: {fileID: 0}) must return None to fall back to eager load.
        let variant = format!(
            "{plain}--- !u!1001 &40\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 0}}\n"
        );
        assert_eq!(
            super::scan_plain_prefab_root(&variant, "Assets/Prefabs/EnemyVariant.prefab"),
            None
        );
    }
}
