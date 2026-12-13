//! Parallel upfront pre-warming of `<unbound_dir>/Imports` before entering interactive Edit Mode
//! or Play Mode.
//!
//! Mirrors the Unity Editor's parallel Asset Import phase with structured progress reporting,
//! bounded memory usage, atomic cache writes, cancellation, and per-asset error resilience:
//!
//! - **Phase 1 — Indexing:** scans the project's [`AssetDb`] (unless supplied) and warms the
//!   persistent script-class index (`script-classes-v1.bin`).
//! - **Phase 2 — Textures & Sprite Atlases:** pre-imports uncached textures (respecting each
//!   asset's `.meta` importer settings, target platform, color space, and BC7 capability) and
//!   Play-mode sprite atlases, immediately dropping decoded buffers after writing disk cache
//!   entries.
//! - **Phase 3 — Models & Audio Clips:** pre-imports uncached models (`.fbx`, `.obj`, `.dae`,
//!   `.blend`) and audio clips (`.wav`, `.ogg`, `.mp3`, `.aiff`, `.flac`, trackers) plus the
//!   persistent `AudioMetaCache` (`audio-meta-v1.json`).
//! - **Phase 4 — Scenes & Prefabs:** pre-parses and flattens uncached `.unity` scenes (Build
//!   Settings and priority scenes first), `.prefab` assets, and large/binary `.asset` files into
//!   the persistent `yaml-docs` / `binary-docs` caches.
//!
//! When the project's cache is already warm, every phase performs O(1) `(mtime, size)` key lookup
//! and file-existence / fast-header checks with zero redundant re-imports.
use crate::{
    config::{CachedScriptClass, ScriptClassCache, script_file_stamp},
    state::{
        AudioMetaCache, BinaryAssetDocsImporter, ModelCache, NotBinarySerializedFile, RawBytes,
        YAML_DOCS_CACHE_KIND, YAML_DOCS_MIN_CACHE_BYTES, asset_kind, audio_clip_info_from_imported,
        build_standalone_yaml_meta, cached_yaml_meta_valid_standalone, compute_db_fingerprint,
        is_binary_asset_file, project_in_gamma_space, yaml_docs_cache_key,
    },
};
use anyhow::{Context, Result};
use rayon::prelude::*;
use serde::Serialize;
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, AtomicU8, AtomicU64, AtomicUsize, Ordering},
    },
    time::Instant,
};
use unbound_assets::{
    AssetCache, AudioImporter, Importer, ModelImporter, TextureImporter, cache::Outcome,
};
use unbound_project::{AssetDb, Project};
use unbound_scene::DocumentLoader;
use unbound_yaml::Guid;

/// Default upper bound on pre-warm worker threads so high-core hosts saturate I/O and CPU without
/// multiplying peak decode memory.
const DEFAULT_MAX_PREWARM_THREADS: usize = 12;

/// Source-file size threshold above which LDR textures move to the bounded medium-heavy lane.
const MEDIUM_TEXTURE_BYTES: u64 = 4 << 20;

/// Source-file size threshold above which LDR textures move to the strictly bounded ultra-heavy lane
/// (e.g. 64–133 MiB uncompressed 4K TGA/TIFF sources).
const ULTRA_HEAVY_TEXTURE_BYTES: u64 = 32 << 20;

/// Source-file size threshold above which HDR (`.exr`/`.hdr`) textures move to the ultra-heavy lane
/// (16 bytes/pixel float decode + 6-face cubemap buffers).
const ULTRA_HEAVY_HDR_TEXTURE_BYTES: u64 = 16 << 20;

/// Maximum concurrent medium-heavy texture decodes/compressions.
const MAX_MEDIUM_TEXTURES: usize = 4;

/// Maximum concurrent ultra-heavy texture decodes/compressions.
const MAX_ULTRA_HEAVY_TEXTURES: usize = 2;

/// Source-file size threshold above which model imports acquire a bounded heavy-asset permit.
const HEAVY_MODEL_BYTES: u64 = 8 << 20;

/// Maximum concurrent heavy model parses.
const MAX_HEAVY_MODELS: usize = 2;

/// Maximum in-memory model LRU budget held temporarily during Phase 4 YAML flattening (dropped as
/// soon as Phase 4 ends).
const PHASE4_MODEL_LRU_BYTES: usize = 32 << 20;

/// Maximum number of per-asset error samples retained in [`PrewarmReport::sample_errors`].
const MAX_SAMPLE_ERRORS: usize = 32;

/// High-level phase of an upfront pre-warm run.
#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize)]
pub enum PrewarmPhase {
    Idle = 0,
    Indexing = 1,
    TexturesAndAtlases = 2,
    ModelsAndAudio = 3,
    ScenesAndPrefabs = 4,
    Done = 5,
    Cancelled = 6,
}

impl PrewarmPhase {
    pub fn from_u8(raw: u8) -> Self {
        match raw {
            1 => Self::Indexing,
            2 => Self::TexturesAndAtlases,
            3 => Self::ModelsAndAudio,
            4 => Self::ScenesAndPrefabs,
            5 => Self::Done,
            6 => Self::Cancelled,
            _ => Self::Idle,
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::Idle => "Idle",
            Self::Indexing => "Indexing assets & scripts",
            Self::TexturesAndAtlases => "Importing textures & sprite atlases",
            Self::ModelsAndAudio => "Importing models & audio clips",
            Self::ScenesAndPrefabs => "Caching scenes & prefabs",
            Self::Done => "Done",
            Self::Cancelled => "Cancelled",
        }
    }
}

/// Read-only point-in-time snapshot of [`PrewarmProgress`] for CLI or Editor UI rendering.
#[derive(Debug, Clone, Serialize)]
pub struct PrewarmSnapshot {
    pub phase: PrewarmPhase,
    pub completed: usize,
    pub total: usize,
    pub skipped_cached: usize,
    pub imported: usize,
    pub deferred: usize,
    pub failed: usize,
    pub current_asset: String,
    pub cancelled: bool,
    pub paused: bool,
    pub bytes_cached: u64,
    pub elapsed_ms: u64,
}

/// Shared atomic progress state for [`PrewarmEngine`], suitable for lock-free UI polling (such as
/// an Editor modal progress bar) and terminal progress printers.
pub struct PrewarmProgress {
    pub phase: AtomicU8,
    pub completed: AtomicUsize,
    pub total: AtomicUsize,
    pub skipped_cached: AtomicUsize,
    pub imported: AtomicUsize,
    pub deferred: AtomicUsize,
    pub failed: AtomicUsize,
    pub current_asset: Mutex<String>,
    pub cancelled: AtomicBool,
    pub paused: AtomicBool,
    pub bytes_cached: AtomicU64,
    pub elapsed_ms: AtomicU64,
    started_at: Instant,
    paused_ms: AtomicU64,
    pause_state: Mutex<Option<Instant>>,
    pause_cv: Condvar,
}

/// Shared handle to a [`PrewarmProgress`] instance.
pub type PrewarmProgressHandle = Arc<PrewarmProgress>;

impl Default for PrewarmProgress {
    fn default() -> Self {
        Self {
            phase: AtomicU8::new(PrewarmPhase::Idle as u8),
            completed: AtomicUsize::new(0),
            total: AtomicUsize::new(0),
            skipped_cached: AtomicUsize::new(0),
            imported: AtomicUsize::new(0),
            deferred: AtomicUsize::new(0),
            failed: AtomicUsize::new(0),
            current_asset: Mutex::new(String::new()),
            cancelled: AtomicBool::new(false),
            paused: AtomicBool::new(false),
            bytes_cached: AtomicU64::new(0),
            elapsed_ms: AtomicU64::new(0),
            started_at: Instant::now(),
            paused_ms: AtomicU64::new(0),
            pause_state: Mutex::new(None),
            pause_cv: Condvar::new(),
        }
    }
}

impl PrewarmProgress {
    /// Creates a new shared progress handle initialized to [`PrewarmPhase::Idle`].
    pub fn new() -> PrewarmProgressHandle {
        Arc::new(Self::default())
    }

    /// Requests prompt cooperative cancellation of the pre-warm run, waking any paused workers.
    pub fn cancel(&self) {
        let mut paused_since = self.pause_state.lock().unwrap_or_else(|p| p.into_inner());
        self.cancelled.store(true, Ordering::Release);
        if let Some(since) = paused_since.take() {
            let delta = since.elapsed().as_millis().min(u64::MAX as u128) as u64;
            self.paused_ms.fetch_add(delta, Ordering::AcqRel);
        }
        self.pause_cv.notify_all();
    }

    /// Returns whether cancellation has been requested.
    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
    }

    /// Pauses or resumes background pre-warm workers between work items (for example while
    /// entering or running Play Mode so background imports never contend with live Play frames).
    pub fn set_paused(&self, paused: bool) {
        if self.paused.load(Ordering::Acquire) == paused {
            return;
        }
        let mut paused_since = self.pause_state.lock().unwrap_or_else(|p| p.into_inner());
        let prev = self.paused.swap(paused, Ordering::AcqRel);
        if paused && !prev {
            *paused_since = Some(Instant::now());
        } else if !paused && prev {
            if let Some(since) = paused_since.take() {
                let delta = since.elapsed().as_millis().min(u64::MAX as u128) as u64;
                self.paused_ms.fetch_add(delta, Ordering::AcqRel);
            }
            self.pause_cv.notify_all();
        }
    }

    /// Returns whether background pre-warm is currently paused.
    pub fn is_paused(&self) -> bool {
        self.paused.load(Ordering::Acquire)
    }

    /// Cooperatively parks the calling worker thread while paused, returning `true` when work
    /// should continue and `false` if cancellation was requested before or during the pause.
    #[inline]
    pub fn wait_if_paused(&self) -> bool {
        if self.is_cancelled() {
            return false;
        }
        if !self.paused.load(Ordering::Acquire) {
            return true;
        }
        let mut guard = self.pause_state.lock().unwrap_or_else(|p| p.into_inner());
        while self.paused.load(Ordering::Acquire) && !self.is_cancelled() {
            guard = self.pause_cv.wait(guard).unwrap_or_else(|p| p.into_inner());
        }
        !self.is_cancelled()
    }

    /// Current phase.
    pub fn phase(&self) -> PrewarmPhase {
        PrewarmPhase::from_u8(self.phase.load(Ordering::Acquire))
    }

    fn active_elapsed_ms(&self) -> u64 {
        let wall = self.started_at.elapsed().as_millis().min(u64::MAX as u128) as u64;
        let mut paused = self.paused_ms.load(Ordering::Acquire);
        if self.paused.load(Ordering::Acquire)
            && let Ok(guard) = self.pause_state.try_lock()
            && let Some(since) = *guard
        {
            paused =
                paused.saturating_add(since.elapsed().as_millis().min(u64::MAX as u128) as u64);
        }
        wall.saturating_sub(paused)
    }

    /// Elapsed active milliseconds since this progress handle was created (excluding paused
    /// intervals, or the frozen total once done).
    pub fn elapsed_ms(&self) -> u64 {
        let phase = self.phase();
        if matches!(phase, PrewarmPhase::Done | PrewarmPhase::Cancelled) {
            self.elapsed_ms.load(Ordering::Acquire)
        } else {
            let ms = self.active_elapsed_ms();
            self.elapsed_ms.store(ms, Ordering::Relaxed);
            ms
        }
    }

    /// Captures a consistent snapshot of progress counters and current asset label.
    pub fn snapshot(&self) -> PrewarmSnapshot {
        let current_asset = self
            .current_asset
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .clone();
        PrewarmSnapshot {
            phase: self.phase(),
            completed: self.completed.load(Ordering::Acquire),
            total: self.total.load(Ordering::Acquire),
            skipped_cached: self.skipped_cached.load(Ordering::Acquire),
            imported: self.imported.load(Ordering::Acquire),
            deferred: self.deferred.load(Ordering::Acquire),
            failed: self.failed.load(Ordering::Acquire),
            current_asset,
            cancelled: self.is_cancelled(),
            paused: self.is_paused(),
            bytes_cached: self.bytes_cached.load(Ordering::Acquire),
            elapsed_ms: self.elapsed_ms(),
        }
    }

    fn set_phase(&self, phase: PrewarmPhase) {
        let ms = self.active_elapsed_ms();
        self.elapsed_ms.store(ms, Ordering::Release);
        self.phase.store(phase as u8, Ordering::Release);
    }

    fn try_set_current_asset(&self, asset: &str) {
        if let Ok(mut guard) = self.current_asset.try_lock() {
            guard.clear();
            guard.push_str(asset);
        }
    }

    fn set_current_asset_blocking(&self, asset: &str) {
        let mut guard = self.current_asset.lock().unwrap_or_else(|p| p.into_inner());
        guard.clear();
        guard.push_str(asset);
    }
}

static ACTIVE_PROGRESS: Mutex<Vec<PrewarmProgressHandle>> = Mutex::new(Vec::new());

/// Returns the currently active upfront [`PrewarmProgressHandle`], if a pre-warm pass is running.
///
/// Editor UI code can poll this handle directly without any JSON serialization.
pub fn active_progress() -> Option<PrewarmProgressHandle> {
    ACTIVE_PROGRESS
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .last()
        .cloned()
}

struct ActiveProgressGuard {
    handle: PrewarmProgressHandle,
}

impl ActiveProgressGuard {
    fn install(handle: PrewarmProgressHandle) -> Self {
        ACTIVE_PROGRESS
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .push(handle.clone());
        Self { handle }
    }
}

impl Drop for ActiveProgressGuard {
    fn drop(&mut self) {
        ACTIVE_PROGRESS
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .retain(|cur| !Arc::ptr_eq(cur, &self.handle));
    }
}

/// Configuration for [`PrewarmEngine`].
#[derive(Clone)]
pub struct PrewarmOptions {
    /// Active Unity build target group (`Standalone`, `Android`, `iOS`, `WebGL`).
    pub target: String,
    /// Whether the target GPU samples BC1-BC7 compressed textures (matches `state::gpu_bc7()`).
    pub gpu_bc: bool,
    /// Graphics device used to evaluate target shader defines (e.g. `UNITY_NO_DXT5nm`).
    pub graphics_device: unbound_compat::GraphicsDevice,
    /// Optional worker thread cap (defaults to `available_parallelism().clamp(2, 8)`).
    pub max_threads: Option<usize>,
    /// Whether to pack Play-mode sprite atlases during Phase 2 (default: `true`).
    pub pack_sprite_atlases: bool,
    /// Optional scene paths (`Assets/...`) to prioritize at the front of Phase 4.
    pub priority_scenes: Vec<String>,
    /// Optional pre-scanned [`AssetDb`] to avoid a redundant filesystem walk.
    pub existing_db: Option<Arc<AssetDb>>,
}

impl PrewarmOptions {
    /// Creates options for `target`, defaulting `gpu_bc` from `UNBOUND_NO_TEXTURE_COMPRESSION`
    /// and `graphics_device` from the currently selected runtime graphics device.
    pub fn for_target(target: impl Into<String>) -> Self {
        Self {
            target: target.into(),
            gpu_bc: std::env::var_os("UNBOUND_NO_TEXTURE_COMPRESSION").is_none(),
            graphics_device: crate::graphics_device::get(),
            max_threads: None,
            pack_sprite_atlases: true,
            priority_scenes: Vec::new(),
            existing_db: None,
        }
    }
}

/// Per-category counters recorded in [`PrewarmReport`].
#[derive(Debug, Clone, Default, Serialize)]
pub struct PrewarmPhaseStats {
    pub total: usize,
    pub skipped_cached: usize,
    pub imported: usize,
    pub deferred: usize,
    pub failed: usize,
    pub bytes_cached: u64,
    pub elapsed_ms: u64,
}

/// Summary report returned by [`PrewarmEngine::run`].
#[derive(Debug, Clone, Default, Serialize)]
pub struct PrewarmReport {
    pub cancelled: bool,
    pub total_assets: usize,
    pub skipped_cached: usize,
    pub imported: usize,
    pub deferred: usize,
    pub failed: usize,
    pub bytes_cached: u64,
    pub elapsed_ms: u64,
    pub indexing: PrewarmPhaseStats,
    pub textures: PrewarmPhaseStats,
    pub sprite_atlases: PrewarmPhaseStats,
    pub models: PrewarmPhaseStats,
    pub audio: PrewarmPhaseStats,
    pub yaml_docs: PrewarmPhaseStats,
    pub sample_errors: Vec<String>,
}

/// Runs `f` over `items` with at most `max_workers` OS threads via `std::thread::scope` (outside
/// any Rayon pool).
///
/// Bounding heavy asset decodes and sprite atlas packs with plain OS worker threads instead of a
/// blocking semaphore inside a Rayon `par_iter` avoids re-entrant Rayon work-stealing deadlocks
/// when an importer internally fans out onto Rayon, while still strictly capping concurrent heavy
/// working sets in RAM.
fn run_bounded_parallel<T: Sync>(
    items: &[T],
    max_workers: usize,
    progress: &PrewarmProgress,
    f: impl Fn(&T) + Sync,
) {
    if items.is_empty() {
        return;
    }
    let workers = max_workers.max(1).min(items.len());
    if workers == 1 {
        for item in items {
            if !progress.wait_if_paused() {
                return;
            }
            f(item);
        }
        return;
    }
    let next = AtomicUsize::new(0);
    std::thread::scope(|scope| {
        for _ in 0..workers {
            scope.spawn(|| {
                loop {
                    if !progress.wait_if_paused() {
                        break;
                    }
                    let idx = next.fetch_add(1, Ordering::Relaxed);
                    let Some(item) = items.get(idx) else {
                        break;
                    };
                    f(item);
                }
            });
        }
    });
}

struct PhaseCounters {
    skipped_cached: AtomicUsize,
    imported: AtomicUsize,
    deferred: AtomicUsize,
    failed: AtomicUsize,
    bytes_cached: AtomicU64,
}

impl Default for PhaseCounters {
    fn default() -> Self {
        Self {
            skipped_cached: AtomicUsize::new(0),
            imported: AtomicUsize::new(0),
            deferred: AtomicUsize::new(0),
            failed: AtomicUsize::new(0),
            bytes_cached: AtomicU64::new(0),
        }
    }
}

impl PhaseCounters {
    fn finish(&self, total: usize, started: Instant) -> PrewarmPhaseStats {
        PrewarmPhaseStats {
            total,
            skipped_cached: self.skipped_cached.load(Ordering::Acquire),
            imported: self.imported.load(Ordering::Acquire),
            deferred: self.deferred.load(Ordering::Acquire),
            failed: self.failed.load(Ordering::Acquire),
            bytes_cached: self.bytes_cached.load(Ordering::Acquire),
            elapsed_ms: started.elapsed().as_millis().min(u64::MAX as u128) as u64,
        }
    }
}

type ProgressCallback = Arc<dyn Fn(&PrewarmProgress) + Send + Sync>;

/// Parallel upfront cache pre-warmer for a Unity [`Project`].
pub struct PrewarmEngine<'a> {
    project: &'a Project,
    options: PrewarmOptions,
    progress: PrewarmProgressHandle,
    on_progress: Option<ProgressCallback>,
}

impl<'a> PrewarmEngine<'a> {
    /// Creates a new pre-warm engine for `project` and `options`.
    pub fn new(project: &'a Project, options: PrewarmOptions) -> Self {
        Self {
            project,
            options,
            progress: PrewarmProgress::new(),
            on_progress: None,
        }
    }

    /// Attaches an externally owned [`PrewarmProgressHandle`] (e.g. shared with an Editor modal or
    /// cancellation button).
    pub fn with_progress(mut self, progress: PrewarmProgressHandle) -> Self {
        self.progress = progress;
        self
    }

    /// Attaches an optional progress callback invoked on phase changes, newly imported assets,
    /// periodic skip checkpoints, and completion.
    pub fn with_callback(
        mut self,
        callback: impl Fn(&PrewarmProgress) + Send + Sync + 'static,
    ) -> Self {
        self.on_progress = Some(Arc::new(callback));
        self
    }

    /// Returns the shared progress handle for this run.
    pub fn progress(&self) -> PrewarmProgressHandle {
        self.progress.clone()
    }

    fn notify(&self) {
        if let Some(cb) = &self.on_progress {
            cb(&self.progress);
        }
    }

    fn record_hit(&self, phase: &PhaseCounters, asset_path: &str) {
        phase.skipped_cached.fetch_add(1, Ordering::Relaxed);
        self.progress.skipped_cached.fetch_add(1, Ordering::Relaxed);
        let done = self.progress.completed.fetch_add(1, Ordering::AcqRel) + 1;
        if done % 64 == 0 {
            self.progress.try_set_current_asset(asset_path);
            self.notify();
        }
    }

    fn record_imported(&self, phase: &PhaseCounters, asset_path: &str, bytes: u64) {
        phase.imported.fetch_add(1, Ordering::Relaxed);
        phase.bytes_cached.fetch_add(bytes, Ordering::Relaxed);
        self.progress.imported.fetch_add(1, Ordering::Relaxed);
        self.progress
            .bytes_cached
            .fetch_add(bytes, Ordering::Relaxed);
        self.progress.completed.fetch_add(1, Ordering::AcqRel);
        self.progress.try_set_current_asset(asset_path);
        self.notify();
    }

    fn record_failed(
        &self,
        phase: &PhaseCounters,
        sample_errors: &Mutex<Vec<String>>,
        asset_path: &str,
        err: &anyhow::Error,
    ) {
        phase.failed.fetch_add(1, Ordering::Relaxed);
        self.progress.failed.fetch_add(1, Ordering::Relaxed);
        self.progress.completed.fetch_add(1, Ordering::AcqRel);
        self.progress.try_set_current_asset(asset_path);
        let mut errors = sample_errors.lock().unwrap_or_else(|p| p.into_inner());
        if errors.len() < MAX_SAMPLE_ERRORS {
            errors.push(format!("{asset_path}: {err:#}"));
        }
        drop(errors);
        self.notify();
    }

    fn record_deferred_skip(&self, phase: &PhaseCounters, asset_path: &str) {
        phase.deferred.fetch_add(1, Ordering::Relaxed);
        self.progress.deferred.fetch_add(1, Ordering::Relaxed);
        self.progress.completed.fetch_add(1, Ordering::AcqRel);
        self.progress.try_set_current_asset(asset_path);
    }

    /// Executes all four pre-warm phases into `unbound_project::unbound_dir(&project.root)`.
    pub fn run(&self) -> Result<PrewarmReport> {
        let _active_guard = ActiveProgressGuard::install(self.progress.clone());
        let overall_start = Instant::now();
        let imports_dir = unbound_project::unbound_dir(&self.project.root).join("Imports");
        let imports = AssetCache::for_project(&self.project.root);
        let sample_errors: Mutex<Vec<String>> = Mutex::new(Vec::new());

        let threads = self.options.max_threads.unwrap_or_else(|| {
            std::thread::available_parallelism()
                .map_or(4, |n| n.get().clamp(2, DEFAULT_MAX_PREWARM_THREADS))
        });
        let pool = rayon::ThreadPoolBuilder::new()
            .num_threads(threads.max(1))
            .thread_name(|i| format!("unbound-prewarm-{i}"))
            .build()
            .context("creating prewarm rayon thread pool")?;

        // -------------------------------------------------------------------------
        // Phase 1: AssetDatabase & Script-Class Index
        // -------------------------------------------------------------------------
        self.progress.set_phase(PrewarmPhase::Indexing);
        self.progress
            .set_current_asset_blocking("Scanning project assets...");
        self.notify();

        let phase1_start = Instant::now();
        let db: Arc<AssetDb> = match &self.options.existing_db {
            Some(existing) => existing.clone(),
            None => Arc::new(self.project.asset_db()),
        };

        if !self.progress.wait_if_paused() {
            return Ok(self.finalize_cancelled(
                overall_start,
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                &sample_errors,
            ));
        }

        // Partition assets into worklists in a single pass over `AssetDb`.
        let mut script_assets: Vec<(String, PathBuf)> = Vec::new();
        let mut texture_assets: Vec<(String, PathBuf, PathBuf)> = Vec::new();
        let mut model_assets: Vec<(String, PathBuf, PathBuf)> = Vec::new();
        let mut audio_assets: Vec<(String, PathBuf, PathBuf)> = Vec::new();
        let mut scene_assets: Vec<(String, PathBuf)> = Vec::new();
        let mut prefab_assets: Vec<(String, PathBuf)> = Vec::new();
        let mut large_asset_files: Vec<(String, PathBuf)> = Vec::new();

        for asset in db.iter() {
            if asset.is_folder
                || unbound_project::assetdb::is_special_default_imported_folder(&asset.path)
            {
                continue;
            }
            if !asset.file.is_file() {
                continue;
            }
            if asset.importer.as_deref() == Some("ScriptedImporter") {
                continue;
            }
            let kind = asset_kind(&asset.path);
            match kind {
                "script" => {
                    script_assets.push((asset.path.clone(), asset.file.clone()));
                }
                "texture" => {
                    let meta = meta_path_for(&asset.file);
                    texture_assets.push((asset.path.clone(), asset.file.clone(), meta));
                }
                "model" => {
                    let is_supported =
                        asset
                            .file
                            .extension()
                            .and_then(|e| e.to_str())
                            .is_some_and(|e| {
                                unbound_assets::model::EXTENSIONS
                                    .contains(&e.to_ascii_lowercase().as_str())
                            });
                    if is_supported {
                        let meta = meta_path_for(&asset.file);
                        model_assets.push((asset.path.clone(), asset.file.clone(), meta));
                    }
                }
                "audio" => {
                    let meta = meta_path_for(&asset.file);
                    audio_assets.push((asset.path.clone(), asset.file.clone(), meta));
                }
                "scene" => {
                    scene_assets.push((asset.path.clone(), asset.file.clone()));
                }
                "prefab" => {
                    prefab_assets.push((asset.path.clone(), asset.file.clone()));
                }
                "yaml" => {
                    if asset
                        .file
                        .extension()
                        .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
                        && std::fs::metadata(&asset.file)
                            .is_ok_and(|m| m.len() >= YAML_DOCS_MIN_CACHE_BYTES)
                    {
                        large_asset_files.push((asset.path.clone(), asset.file.clone()));
                    }
                }
                _ => {}
            }
        }

        // Order Phase 4 scenes: priority_scenes first, then BuildSettings scenes, then others.
        let mut priority_order: HashMap<String, usize> = HashMap::new();
        for scene in &self.options.priority_scenes {
            let len = priority_order.len();
            priority_order
                .entry(scene.to_ascii_lowercase())
                .or_insert(len);
        }
        for scene in &self.project.settings.build_scenes {
            let len = priority_order.len();
            priority_order
                .entry(scene.path.to_ascii_lowercase())
                .or_insert(len);
        }
        scene_assets.sort_by(|a, b| {
            let pa = priority_order
                .get(&a.0.to_ascii_lowercase())
                .copied()
                .unwrap_or(usize::MAX);
            let pb = priority_order
                .get(&b.0.to_ascii_lowercase())
                .copied()
                .unwrap_or(usize::MAX);
            pa.cmp(&pb).then_with(|| a.0.cmp(&b.0))
        });

        // Discover Play-mode sprite atlases (ordering masters before variants).
        let (master_atlases, variant_atlases): (Vec<String>, Vec<String>) =
            if self.options.pack_sprite_atlases {
                if let Some(atlases) = self.project.settings.play_mode_atlases(
                    db.iter()
                        .filter(|asset| !asset.is_folder)
                        .map(|asset| asset.path.as_str()),
                ) {
                    pool.install(|| {
                        crate::sprite_atlases::partition_masters_and_variants(&atlases.paths, &db)
                    })
                } else {
                    (Vec::new(), Vec::new())
                }
            } else {
                (Vec::new(), Vec::new())
            };

        let mut priority_yaml: Vec<(String, PathBuf)> = Vec::new();
        let mut other_yaml: Vec<(String, PathBuf)> =
            Vec::with_capacity(scene_assets.len() + prefab_assets.len() + large_asset_files.len());
        let mut seen_yaml_paths: HashSet<PathBuf> = HashSet::new();
        for item in scene_assets {
            if seen_yaml_paths.insert(item.1.clone()) {
                if priority_order.contains_key(&item.0.to_ascii_lowercase()) {
                    priority_yaml.push(item);
                } else {
                    other_yaml.push(item);
                }
            }
        }
        for item in prefab_assets
            .into_iter()
            .chain(large_asset_files.into_iter())
        {
            if seen_yaml_paths.insert(item.1.clone()) {
                other_yaml.push(item);
            }
        }
        drop(seen_yaml_paths);

        let atlas_total = master_atlases.len() + variant_atlases.len();
        let yaml_total = priority_yaml.len() + other_yaml.len();
        let grand_total = script_assets.len()
            + texture_assets.len()
            + atlas_total
            + model_assets.len()
            + audio_assets.len()
            + yaml_total;
        self.progress.total.store(grand_total, Ordering::Release);
        self.notify();

        // Warm ScriptClassCache in parallel.
        let indexing_counters = PhaseCounters::default();
        let mut class_cache = ScriptClassCache::load(&imports_dir);
        let script_updates: Vec<Option<(String, CachedScriptClass)>> = pool.install(|| {
            script_assets
                .par_iter()
                .map(|(asset_path, file)| {
                    if !self.progress.wait_if_paused() {
                        return None;
                    }
                    let key = file.to_string_lossy();
                    let stamp = script_file_stamp(file);
                    if let Some(stamp) = stamp
                        && class_cache.lookup(key.as_ref(), stamp).is_some()
                    {
                        self.record_hit(&indexing_counters, asset_path);
                        return None;
                    }
                    let stem = file
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or_default();
                    let parsed = std::fs::read_to_string(file)
                        .ok()
                        .and_then(|text| unbound_project::script_class::script_class(&text, stem));
                    let update = stamp.map(|(mtime_ns, len, ino)| {
                        (
                            key.into_owned(),
                            CachedScriptClass {
                                mtime_ns,
                                len,
                                ino,
                                class: parsed,
                            },
                        )
                    });
                    self.record_imported(&indexing_counters, asset_path, 0);
                    update
                })
                .collect()
        });
        for (key, cached) in script_updates.into_iter().flatten() {
            class_cache.insert(key, cached);
        }
        if let Err(err) = class_cache.save() {
            tracing::warn!("cannot save script class cache after prewarm: {err:#}");
        }
        let indexing_stats = indexing_counters.finish(script_assets.len(), phase1_start);
        drop(script_assets);

        if !self.progress.wait_if_paused() {
            return Ok(self.finalize_cancelled(
                overall_start,
                indexing_stats,
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                &sample_errors,
            ));
        }

        // -------------------------------------------------------------------------
        // Phase 2: Textures & Sprite Atlases
        // -------------------------------------------------------------------------
        self.progress.set_phase(PrewarmPhase::TexturesAndAtlases);
        self.notify();

        let tex_start = Instant::now();
        let tex_counters = PhaseCounters::default();
        let tree_textures = Arc::new(unbound_assets::speedtree9_textures::TreeTextures::read(
            db.iter()
                .filter(|asset| !asset.is_folder)
                .map(|asset| (asset.path.as_str(), asset.file.as_path())),
        ));
        let normal_maps_xyz = self
            .project
            .settings
            .shader_defines(&self.options.target, self.options.graphics_device)
            .contains(&"UNITY_NO_DXT5nm");
        let tex_importer = TextureImporter {
            build_target: self.options.target.clone(),
            compress: self.options.gpu_bc,
            gamma: project_in_gamma_space(self.project),
            normal_maps_xyz,
            lighting: self
                .project
                .settings
                .lighting_encodings(&self.options.target),
            project: unbound_assets::texture::ProjectCompression::read(&self.project.root),
            tree_textures,
            oldest_settings_measured: unbound_compat::MeasuredFamily::of(self.project.version)
                .is_some(),
            ..TextureImporter::default()
        };

        let process_texture = |(asset_path, file, meta, _): &(String, PathBuf, PathBuf, u64)| {
            if !self.progress.wait_if_paused() {
                return;
            }
            match imports.prewarm_traced(&tex_importer, file, meta, false) {
                Ok((tex, _, Outcome::Hit)) => {
                    drop(tex);
                    self.record_hit(&tex_counters, asset_path);
                }
                Ok((tex, key, Outcome::Imported)) => {
                    let mut bytes = imports.blob_size(TextureImporter::KIND, &key).unwrap_or(0);
                    if let Some(mips_key) = tex.as_ref().and_then(|t| t.mips_blob.as_deref()) {
                        bytes = bytes.saturating_add(
                            imports.blob_size("texture-mips", mips_key).unwrap_or(0),
                        );
                    }
                    drop(tex);
                    self.record_imported(&tex_counters, asset_path, bytes);
                }
                Err(err) => {
                    self.record_failed(&tex_counters, &sample_errors, asset_path, &err);
                }
            }
        };

        let tex_total = texture_assets.len();
        let mut normal_textures: Vec<(String, PathBuf, PathBuf, u64)> = Vec::new();
        let mut medium_textures: Vec<(String, PathBuf, PathBuf, u64)> = Vec::new();
        let mut ultra_heavy_textures: Vec<(String, PathBuf, PathBuf, u64)> = Vec::new();
        for (asset_path, file, meta) in texture_assets {
            let size = std::fs::metadata(&file).map_or(0, |m| m.len());
            let is_hdr = file
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("exr") || e.eq_ignore_ascii_case("hdr"));
            if size >= ULTRA_HEAVY_TEXTURE_BYTES
                || (is_hdr && size >= ULTRA_HEAVY_HDR_TEXTURE_BYTES)
            {
                ultra_heavy_textures.push((asset_path, file, meta, size));
            } else if size >= MEDIUM_TEXTURE_BYTES || is_hdr {
                medium_textures.push((asset_path, file, meta, size));
            } else {
                normal_textures.push((asset_path, file, meta, size));
            }
        }
        // Longest-Processing-Time (LPT) order inside every lane avoids late single-asset stragglers.
        normal_textures.sort_unstable_by(|a, b| b.3.cmp(&a.3));
        medium_textures.sort_unstable_by(|a, b| b.3.cmp(&a.3));
        ultra_heavy_textures.sort_unstable_by(|a, b| b.3.cmp(&a.3));

        pool.install(|| {
            normal_textures.par_iter().for_each(&process_texture);
        });
        if imports.dirty_updates() > 0 {
            let _ = imports.save();
        }
        if self.progress.wait_if_paused() {
            let medium_workers = MAX_MEDIUM_TEXTURES.min(threads.max(1));
            run_bounded_parallel(
                &medium_textures,
                medium_workers,
                &self.progress,
                process_texture,
            );
            if imports.dirty_updates() > 0 {
                let _ = imports.save();
            }
        }
        if self.progress.wait_if_paused() {
            let heavy_workers = MAX_ULTRA_HEAVY_TEXTURES.min(threads.max(1));
            run_bounded_parallel(
                &ultra_heavy_textures,
                heavy_workers,
                &self.progress,
                process_texture,
            );
        }
        let textures_stats = tex_counters.finish(tex_total, tex_start);
        drop(normal_textures);
        drop(medium_textures);
        drop(ultra_heavy_textures);
        if let Err(err) = imports.save() {
            tracing::warn!("cannot save import cache index after textures: {err:#}");
        }

        if !self.progress.wait_if_paused() {
            return Ok(self.finalize_cancelled(
                overall_start,
                indexing_stats,
                textures_stats,
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                &sample_errors,
            ));
        }

        // Sprite atlases (masters first, then variants, bounded concurrency = 2).
        let atlas_start = Instant::now();
        let atlas_counters = PhaseCounters::default();
        if atlas_total > 0 {
            let atlas_workers = crate::sprite_atlases::MAX_PACK_CONCURRENCY.min(threads.max(1));
            let run_atlas_batch = |paths: &[String]| {
                run_bounded_parallel(paths, atlas_workers, &self.progress, |atlas_path| {
                    match crate::sprite_atlases::prewarm_one(
                        atlas_path,
                        &db,
                        &tex_importer,
                        &imports,
                    ) {
                        Ok((Outcome::Hit, _)) => {
                            self.record_hit(&atlas_counters, atlas_path);
                        }
                        Ok((Outcome::Imported, bytes)) => {
                            self.record_imported(&atlas_counters, atlas_path, bytes);
                        }
                        Err(err) => {
                            self.record_failed(&atlas_counters, &sample_errors, atlas_path, &err);
                        }
                    }
                });
            };
            let mut master_atlases = master_atlases;
            let mut variant_atlases = variant_atlases;
            let sort_lpt = |paths: &mut [String]| {
                paths.sort_by_cached_key(|p| {
                    std::cmp::Reverse(
                        db.by_path(p)
                            .and_then(|asset| std::fs::metadata(&asset.file).ok())
                            .map_or(0, |m| m.len()),
                    )
                });
            };
            sort_lpt(&mut master_atlases);
            sort_lpt(&mut variant_atlases);
            run_atlas_batch(&master_atlases);
            if self.progress.wait_if_paused() {
                run_atlas_batch(&variant_atlases);
            }
            if let Err(err) = imports.save() {
                tracing::warn!("cannot save import cache index after sprite atlases: {err:#}");
            }
        }
        let sprite_atlases_stats = atlas_counters.finish(atlas_total, atlas_start);

        if !self.progress.wait_if_paused() {
            return Ok(self.finalize_cancelled(
                overall_start,
                indexing_stats,
                textures_stats,
                sprite_atlases_stats,
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                &sample_errors,
            ));
        }

        // -------------------------------------------------------------------------
        // Phase 3: Models & Audio Clips
        // -------------------------------------------------------------------------
        self.progress.set_phase(PrewarmPhase::ModelsAndAudio);
        self.notify();

        let model_start = Instant::now();
        let model_counters = PhaseCounters::default();
        let model_importer = ModelImporter::for_release(&self.project.version)
            .with_installation(&self.project.install.data);
        let process_model = |(asset_path, file, meta): &(String, PathBuf, PathBuf)| {
            if !self.progress.wait_if_paused() {
                return;
            }
            match imports.prewarm_traced(&model_importer, file, meta, true) {
                Ok((model, _, Outcome::Hit)) => {
                    drop(model);
                    self.record_hit(&model_counters, asset_path);
                }
                Ok((model, key, Outcome::Imported)) => {
                    drop(model);
                    let bytes = imports.blob_size(ModelImporter::KIND, &key).unwrap_or(0);
                    self.record_imported(&model_counters, asset_path, bytes);
                }
                Err(err) => {
                    self.record_failed(&model_counters, &sample_errors, asset_path, &err);
                }
            }
        };

        let model_total = model_assets.len();
        let (heavy_models, normal_models): (Vec<_>, Vec<_>) =
            model_assets.into_iter().partition(|(_, file, _)| {
                std::fs::metadata(file).is_ok_and(|m| m.len() >= HEAVY_MODEL_BYTES)
            });
        pool.install(|| {
            normal_models.par_iter().for_each(&process_model);
        });
        if self.progress.wait_if_paused() {
            let heavy_workers = MAX_HEAVY_MODELS.min(threads.max(1));
            run_bounded_parallel(&heavy_models, heavy_workers, &self.progress, process_model);
        }
        let models_stats = model_counters.finish(model_total, model_start);
        drop(normal_models);
        drop(heavy_models);

        if !self.progress.wait_if_paused() {
            let _ = imports.save();
            return Ok(self.finalize_cancelled(
                overall_start,
                indexing_stats,
                textures_stats,
                sprite_atlases_stats,
                models_stats,
                PrewarmPhaseStats::default(),
                PrewarmPhaseStats::default(),
                &sample_errors,
            ));
        }

        // Audio clips + persistent AudioMetaCache.
        let audio_start = Instant::now();
        let audio_counters = PhaseCounters::default();
        let audio_output_rate = crate::audio::Engine::new_with_output_rules(
            crate::audio::ProjectAudioSettings::read(&self.project.root),
            false,
            unbound_compat::AudioOutputRules::for_version(self.project.version),
        )
        .configuration()
        .sample_rate;
        let audio_importer = AudioImporter {
            build_target: self.options.target.clone(),
            guid_only_section: unbound_compat::MeasuredFamily::of(self.project.version).is_some(),
            output_sample_rate: audio_output_rate,
        };
        let audio_meta = Mutex::new(AudioMetaCache::load(&imports_dir));
        pool.install(|| {
            audio_assets
                .par_iter()
                .for_each(|(asset_path, file, meta)| {
                    if !self.progress.wait_if_paused() {
                        return;
                    }
                    let key = match imports.entry_key(&audio_importer, file, meta) {
                        Ok(k) => k,
                        Err(err) => {
                            self.record_failed(&audio_counters, &sample_errors, asset_path, &err);
                            return;
                        }
                    };
                    let blob_exists = imports.has_blob(AudioImporter::KIND, &key);
                    let meta_exists = audio_meta
                        .lock()
                        .unwrap_or_else(|p| p.into_inner())
                        .contains(&key);
                    if blob_exists && meta_exists {
                        self.record_hit(&audio_counters, asset_path);
                        return;
                    }
                    match imports.get_or_import_traced(&audio_importer, file, meta) {
                        Ok((imported, outcome)) => {
                            let info = audio_clip_info_from_imported(&imported);
                            drop(imported);
                            audio_meta
                                .lock()
                                .unwrap_or_else(|p| p.into_inner())
                                .insert(key.clone(), info);
                            match outcome {
                                Outcome::Hit if blob_exists => {
                                    self.record_hit(&audio_counters, asset_path);
                                }
                                Outcome::Hit | Outcome::Imported => {
                                    let bytes =
                                        imports.blob_size(AudioImporter::KIND, &key).unwrap_or(0);
                                    self.record_imported(&audio_counters, asset_path, bytes);
                                }
                            }
                        }
                        Err(err) => {
                            self.record_failed(&audio_counters, &sample_errors, asset_path, &err);
                        }
                    }
                });
        });
        if let Err(err) = audio_meta.lock().unwrap_or_else(|p| p.into_inner()).save() {
            tracing::warn!("cannot save audio metadata cache after prewarm: {err:#}");
        }
        let audio_stats = audio_counters.finish(audio_assets.len(), audio_start);
        drop(audio_assets);
        if let Err(err) = imports.save() {
            tracing::warn!("cannot save import cache index after models & audio: {err:#}");
        }

        if !self.progress.wait_if_paused() {
            return Ok(self.finalize_cancelled(
                overall_start,
                indexing_stats,
                textures_stats,
                sprite_atlases_stats,
                models_stats,
                audio_stats,
                PrewarmPhaseStats::default(),
                &sample_errors,
            ));
        }

        // -------------------------------------------------------------------------
        // Phase 4: Scenes, Prefabs & Large/Binary Assets (`yaml-docs` / `binary-docs`)
        // -------------------------------------------------------------------------
        self.progress.set_phase(PrewarmPhase::ScenesAndPrefabs);
        self.notify();

        let yaml_start = Instant::now();
        let yaml_counters = PhaseCounters::default();
        let db_fp = compute_db_fingerprint(&db);
        let imports_arc = Arc::new(imports);
        let model_importer_arc = Arc::new(model_importer);
        let phase4_models = Arc::new(Mutex::new(ModelCache::new(PHASE4_MODEL_LRU_BYTES)));

        let loader = {
            let db_loc = db.clone();
            let db_syn = db.clone();
            let imports_syn = imports_arc.clone();
            let model_imp_syn = model_importer_arc.clone();
            let lru_syn = phase4_models.clone();
            DocumentLoader::new(Box::new(move |guid: Guid| {
                db_loc.by_guid(guid).map(|a| a.file.clone())
            }))
            .with_synthesizer(Box::new(move |guid: Guid, file: &Path| {
                let is_model = file.extension().and_then(|e| e.to_str()).is_some_and(|e| {
                    unbound_assets::model::EXTENSIONS.contains(&e.to_ascii_lowercase().as_str())
                });
                if is_model {
                    let asset_path = db_syn.by_guid(guid).map_or("", |a| a.path.as_str());
                    let model = {
                        let cached = lru_syn.lock().unwrap_or_else(|p| p.into_inner()).get(guid);
                        match cached {
                            Some(m) => Ok(m),
                            None => {
                                let meta = meta_path_for(file);
                                imports_syn
                                    .get_or_import(&*model_imp_syn, file, &meta)
                                    .inspect(|m| {
                                        lru_syn
                                            .lock()
                                            .unwrap_or_else(|p| p.into_inner())
                                            .insert(guid, m.clone());
                                    })
                            }
                        }
                    };
                    return Some(model.map(|m| {
                        crate::models::documents_for_runtime(guid, asset_path, &m, &db_syn)
                    }));
                }
                let is_asset = file
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("asset"));
                if !is_asset {
                    return unbound_assets::model::unsupported_format(file)
                        .map(|reason| Err(anyhow::anyhow!("{reason}")));
                }
                let data = std::fs::read(file).ok()?;
                unbound_assets::serialized::is_binary(&data)
                    .then(|| unbound_assets::serialized::documents(&data))
            }))
        };

        let actual_yaml_total = priority_yaml.len() + other_yaml.len();

        let can_expand = |guid: Guid, file: &Path| -> bool {
            if file
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("st") || e.eq_ignore_ascii_case("spm"))
            {
                return false;
            }
            if db
                .by_guid(guid)
                .is_some_and(|a| a.importer.as_deref() == Some("ScriptedImporter"))
            {
                return false;
            }
            if unbound_assets::model::unsupported_format(file).is_some() {
                return false;
            }
            true
        };

        let process_yaml = |(asset_path, file): &(String, PathBuf)| {
            if !self.progress.wait_if_paused() {
                return;
            }
            // Binary `.asset` files (NavMeshData, TerrainData, LightingData, ...) cache into
            // `binary-docs` rather than `yaml-docs`. A false positive on the 64-byte header probe
            // (`NotBinarySerializedFile`) falls through to the YAML loader, matching runtime.
            if file
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("asset"))
                && is_binary_asset_file(file).unwrap_or(false)
            {
                let key = match imports_arc.entry_key(&BinaryAssetDocsImporter, file, Path::new(""))
                {
                    Ok(k) => k,
                    Err(err) => {
                        self.record_failed(&yaml_counters, &sample_errors, asset_path, &err);
                        return;
                    }
                };
                if imports_arc.has_blob(BinaryAssetDocsImporter::KIND, &key) {
                    self.record_hit(&yaml_counters, asset_path);
                    return;
                }
                match imports_arc.get_or_import_traced(
                    &BinaryAssetDocsImporter,
                    file,
                    Path::new(""),
                ) {
                    Ok((raw, Outcome::Hit)) => {
                        drop(raw);
                        self.record_hit(&yaml_counters, asset_path);
                        return;
                    }
                    Ok((raw, Outcome::Imported)) => {
                        drop(raw);
                        let bytes = imports_arc
                            .blob_size(BinaryAssetDocsImporter::KIND, &key)
                            .unwrap_or(0);
                        self.record_imported(&yaml_counters, asset_path, bytes);
                        return;
                    }
                    Err(err) if err.is::<NotBinarySerializedFile>() => {}
                    Err(err) => {
                        self.record_failed(&yaml_counters, &sample_errors, asset_path, &err);
                        return;
                    }
                }
            }

            let root_hash = match imports_arc.content_hash_of(file) {
                Ok(h) => h,
                Err(err) => {
                    self.record_failed(&yaml_counters, &sample_errors, asset_path, &err);
                    return;
                }
            };
            let cache_key = yaml_docs_cache_key(file, &root_hash);
            if let Some(meta) = imports_arc
                .read_header::<crate::state::CachedYamlMeta>(YAML_DOCS_CACHE_KIND, &cache_key)
                && cached_yaml_meta_valid_standalone(
                    &imports_arc,
                    &db,
                    &model_importer_arc,
                    &db_fp,
                    &meta,
                    &root_hash,
                )
            {
                self.record_hit(&yaml_counters, asset_path);
                return;
            }

            match loader.try_load_with_deps_off_main(file, &can_expand) {
                Ok(Some((docs, deps))) => {
                    if self.progress.is_cancelled() {
                        return;
                    }
                    if docs.is_empty() {
                        self.record_deferred_skip(&yaml_counters, asset_path);
                        return;
                    }
                    let encoded = unbound_scene::encode_documents(&docs);
                    drop(docs);
                    let meta = build_standalone_yaml_meta(
                        &imports_arc,
                        &db,
                        &model_importer_arc,
                        db_fp,
                        root_hash,
                        &deps,
                        |g| loader.is_prefab_missing(g),
                        |guid, model_file, meta_path| {
                            let cached = phase4_models
                                .lock()
                                .unwrap_or_else(|p| p.into_inner())
                                .get(guid);
                            cached.or_else(|| {
                                imports_arc
                                    .get_or_import(&*model_importer_arc, model_file, meta_path)
                                    .ok()
                            })
                        },
                    );
                    if let Some(meta) = meta {
                        let payload = RawBytes(encoded);
                        match imports_arc.put_keyed_blob_with_header(
                            YAML_DOCS_CACHE_KIND,
                            &cache_key,
                            &meta,
                            &payload,
                        ) {
                            Ok(()) => {
                                drop(payload);
                                let bytes = imports_arc
                                    .blob_size(YAML_DOCS_CACHE_KIND, &cache_key)
                                    .unwrap_or(0);
                                self.record_imported(&yaml_counters, asset_path, bytes);
                            }
                            Err(err) => {
                                self.record_failed(
                                    &yaml_counters,
                                    &sample_errors,
                                    asset_path,
                                    &err,
                                );
                            }
                        }
                    } else {
                        self.record_deferred_skip(&yaml_counters, asset_path);
                    }
                }
                Ok(None) => {
                    // References a ScriptedImporter or SpeedTree asset; leave for main thread.
                    self.record_deferred_skip(&yaml_counters, asset_path);
                }
                Err(err) => {
                    self.record_failed(&yaml_counters, &sample_errors, asset_path, &err);
                }
            }
        };

        pool.install(|| {
            // Drain priority / BuildSettings scenes first so early cancellation still caches
            // startup scenes before background prefabs and secondary assets.
            priority_yaml.par_iter().for_each(&process_yaml);
            if imports_arc.dirty_updates() > 0 {
                let _ = imports_arc.save();
            }
            if self.progress.wait_if_paused() {
                other_yaml.par_iter().for_each(&process_yaml);
            }
        });

        drop(phase4_models);
        drop(loader);
        if let Err(err) = imports_arc.save() {
            tracing::warn!("cannot save import cache index after yaml docs: {err:#}");
        }
        let yaml_stats = yaml_counters.finish(actual_yaml_total, yaml_start);

        if self.progress.is_cancelled() {
            return Ok(self.finalize_cancelled(
                overall_start,
                indexing_stats,
                textures_stats,
                sprite_atlases_stats,
                models_stats,
                audio_stats,
                yaml_stats,
                &sample_errors,
            ));
        }

        let _ = overall_start;
        self.progress.set_current_asset_blocking("");
        self.progress.set_phase(PrewarmPhase::Done);
        self.notify();

        let elapsed_ms = self.progress.elapsed_ms();

        Ok(PrewarmReport {
            cancelled: false,
            total_assets: self.progress.total.load(Ordering::Acquire),
            skipped_cached: self.progress.skipped_cached.load(Ordering::Acquire),
            imported: self.progress.imported.load(Ordering::Acquire),
            deferred: self.progress.deferred.load(Ordering::Acquire),
            failed: self.progress.failed.load(Ordering::Acquire),
            bytes_cached: self.progress.bytes_cached.load(Ordering::Acquire),
            elapsed_ms,
            indexing: indexing_stats,
            textures: textures_stats,
            sprite_atlases: sprite_atlases_stats,
            models: models_stats,
            audio: audio_stats,
            yaml_docs: yaml_stats,
            sample_errors: std::mem::take(
                &mut *sample_errors.lock().unwrap_or_else(|p| p.into_inner()),
            ),
        })
    }

    #[allow(clippy::too_many_arguments)]
    fn finalize_cancelled(
        &self,
        _overall_start: Instant,
        indexing: PrewarmPhaseStats,
        textures: PrewarmPhaseStats,
        sprite_atlases: PrewarmPhaseStats,
        models: PrewarmPhaseStats,
        audio: PrewarmPhaseStats,
        yaml_docs: PrewarmPhaseStats,
        sample_errors: &Mutex<Vec<String>>,
    ) -> PrewarmReport {
        self.progress.set_phase(PrewarmPhase::Cancelled);
        let elapsed_ms = self.progress.elapsed_ms();
        self.notify();
        PrewarmReport {
            cancelled: true,
            total_assets: self.progress.total.load(Ordering::Acquire),
            skipped_cached: self.progress.skipped_cached.load(Ordering::Acquire),
            imported: self.progress.imported.load(Ordering::Acquire),
            deferred: self.progress.deferred.load(Ordering::Acquire),
            failed: self.progress.failed.load(Ordering::Acquire),
            bytes_cached: self.progress.bytes_cached.load(Ordering::Acquire),
            elapsed_ms,
            indexing,
            textures,
            sprite_atlases,
            models,
            audio,
            yaml_docs,
            sample_errors: std::mem::take(
                &mut *sample_errors.lock().unwrap_or_else(|p| p.into_inner()),
            ),
        }
    }
}

/// Convenience entry point for pre-warming a [`Project`] with default progress tracking.
pub fn prewarm_project(
    project: &Project,
    options: PrewarmOptions,
    on_progress: Option<ProgressCallback>,
) -> Result<PrewarmReport> {
    let mut engine = PrewarmEngine::new(project, options);
    if let Some(cb) = on_progress {
        engine.on_progress = Some(cb);
    }
    engine.run()
}

fn meta_path_for(file: &Path) -> PathBuf {
    let mut os = file.as_os_str().to_os_string();
    os.push(".meta");
    PathBuf::from(os)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn unique_temp_dir(label: &str) -> PathBuf {
        static SEQ: AtomicU64 = AtomicU64::new(0);
        let dir = std::env::temp_dir().join(format!(
            "unbound-prewarm-test-{label}-{}-{}",
            std::process::id(),
            SEQ.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Minimal valid uncompressed 4x4 32-bit BGRA TGA image.
    fn tiny_tga(r: u8, g: u8, b: u8, a: u8) -> Vec<u8> {
        let mut out = vec![0u8; 18 + 4 * 4 * 4];
        out[2] = 2; // uncompressed true-color
        out[12] = 4; // width low byte
        out[14] = 4; // height low byte
        out[16] = 32; // bits per pixel
        for px in out[18..].chunks_exact_mut(4) {
            px[0] = b;
            px[1] = g;
            px[2] = r;
            px[3] = a;
        }
        out
    }

    /// Minimal valid 16-bit mono 44.1kHz PCM WAV clip.
    fn tiny_wav(samples: &[i16]) -> Vec<u8> {
        let data_bytes = (samples.len() * 2) as u32;
        let riff_size = 36 + data_bytes;
        let mut out = Vec::with_capacity((44 + data_bytes) as usize);
        out.extend_from_slice(b"RIFF");
        out.extend_from_slice(&riff_size.to_le_bytes());
        out.extend_from_slice(b"WAVE");
        out.extend_from_slice(b"fmt ");
        out.extend_from_slice(&16u32.to_le_bytes()); // PCM fmt chunk size
        out.extend_from_slice(&1u16.to_le_bytes()); // PCM format
        out.extend_from_slice(&1u16.to_le_bytes()); // mono
        out.extend_from_slice(&44100u32.to_le_bytes()); // sample rate
        out.extend_from_slice(&(44100u32 * 2).to_le_bytes()); // byte rate
        out.extend_from_slice(&2u16.to_le_bytes()); // block align
        out.extend_from_slice(&16u16.to_le_bytes()); // bits per sample
        out.extend_from_slice(b"data");
        out.extend_from_slice(&data_bytes.to_le_bytes());
        for &s in samples {
            out.extend_from_slice(&s.to_le_bytes());
        }
        out
    }

    fn write_sample_project(root: &Path) {
        fs::create_dir_all(root.join("Assets/Scenes")).unwrap();
        fs::create_dir_all(root.join("Assets/Prefabs")).unwrap();
        fs::create_dir_all(root.join("Assets/Textures")).unwrap();
        fs::create_dir_all(root.join("Assets/Models")).unwrap();
        fs::create_dir_all(root.join("Assets/Audio")).unwrap();
        fs::create_dir_all(root.join("Packages")).unwrap();
        fs::create_dir_all(root.join("ProjectSettings")).unwrap();

        fs::write(
            root.join("Packages/manifest.json"),
            "{\"dependencies\":{}}\n",
        )
        .unwrap();
        fs::write(
            root.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();

        // Texture (.tga) + .meta
        fs::write(
            root.join("Assets/Textures/Albedo.tga"),
            tiny_tga(200, 100, 50, 255),
        )
        .unwrap();
        fs::write(
            root.join("Assets/Textures/Albedo.tga.meta"),
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 1\n  isReadable: 0\n",
        )
        .unwrap();

        // Model (.obj) + .meta
        fs::write(
            root.join("Assets/Models/Tri.obj"),
            "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n",
        )
        .unwrap();
        fs::write(
            root.join("Assets/Models/Tri.obj.meta"),
            "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\nModelImporter:\n  serializedVersion: 22200\n  meshes:\n    globalScale: 1\n",
        )
        .unwrap();

        // Audio (.wav) + .meta
        fs::write(
            root.join("Assets/Audio/Beep.wav"),
            tiny_wav(&[0, 1000, -1000, 2000, -2000, 0, 500, -500]),
        )
        .unwrap();
        fs::write(
            root.join("Assets/Audio/Beep.wav.meta"),
            "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nAudioImporter:\n  serializedVersion: 8\n  defaultSettings:\n    loadType: 0\n    compressionFormat: 0\n    preloadAudioData: 1\n",
        )
        .unwrap();

        // Prefab (.prefab) + .meta
        fs::write(
            root.join("Assets/Prefabs/Prop.prefab"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: PropRoot\n  m_Component:\n  - component: {fileID: 200}\n--- !u!4 &200\nTransform:\n  m_GameObject: {fileID: 100}\n",
        )
        .unwrap();
        fs::write(
            root.join("Assets/Prefabs/Prop.prefab.meta"),
            "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\nPrefabImporter:\n  serializedVersion: 2\n",
        )
        .unwrap();

        // Scene (.unity) referencing the Prefab + .meta
        fs::write(
            root.join("Assets/Scenes/Main.unity"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &10\nGameObject:\n  m_Name: MainCamera\n  m_Component:\n  - component: {fileID: 20}\n--- !u!4 &20\nTransform:\n  m_GameObject: {fileID: 10}\n--- !u!1001 &30\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {fileID: 0}\n    m_Modifications: []\n    m_RemovedComponents: []\n    m_RemovedGameObjects: []\n    m_AddedGameObjects: []\n    m_AddedComponents: []\n  m_SourcePrefab: {fileID: 100100000, guid: 44444444444444444444444444444444, type: 3}\n",
        )
        .unwrap();
        fs::write(
            root.join("Assets/Scenes/Main.unity.meta"),
            "fileFormatVersion: 2\nguid: 55555555555555555555555555555555\nDefaultImporter:\n  serializedVersion: 2\n",
        )
        .unwrap();
    }

    #[test]
    fn cold_prewarm_populates_all_caches_and_warm_prewarm_is_zero_reimports() {
        let dir = unique_temp_dir("cold-and-warm");
        write_sample_project(&dir);
        let project = Project::open(&dir).unwrap();

        let observed_completed = Arc::new(Mutex::new(Vec::<usize>::new()));
        let observed_clone = observed_completed.clone();
        let saw_active = Arc::new(AtomicBool::new(false));
        let saw_active_clone = saw_active.clone();

        let options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };
        let engine = PrewarmEngine::new(&project, options.clone()).with_callback(move |p| {
            let done = p.completed.load(Ordering::Acquire);
            observed_clone.lock().unwrap().push(done);
            if active_progress().is_some() {
                saw_active_clone.store(true, Ordering::Relaxed);
            }
        });
        let progress = engine.progress();
        let cold = engine.run().unwrap();

        // Active progress guard must be installed during run and uninstalled afterward.
        assert!(saw_active.load(Ordering::Relaxed));
        assert!(
            !active_progress().is_some_and(|cur| Arc::ptr_eq(&cur, &progress)),
            "completed run's progress handle must not remain installed as active_progress"
        );

        assert!(!cold.cancelled);
        assert_eq!(cold.failed, 0, "errors: {:?}", cold.sample_errors);
        assert_eq!(cold.textures.total, 1);
        assert_eq!(cold.textures.imported, 1);
        assert_eq!(cold.models.total, 1);
        assert_eq!(cold.models.imported, 1);
        assert_eq!(cold.audio.total, 1);
        assert_eq!(cold.audio.imported, 1);
        assert_eq!(cold.yaml_docs.total, 2); // Main.unity + Prop.prefab
        assert_eq!(cold.yaml_docs.imported, 2);
        assert_eq!(cold.total_assets, 5);
        assert_eq!(cold.imported, 5);
        assert_eq!(cold.skipped_cached, 0);
        assert!(cold.bytes_cached > 0);

        let snap = progress.snapshot();
        assert_eq!(snap.phase, PrewarmPhase::Done);
        assert_eq!(snap.completed, snap.total);
        assert_eq!(snap.completed, 5);

        // Progress callbacks observed strictly non-decreasing completion counts.
        let history = observed_completed.lock().unwrap();
        assert!(!history.is_empty());
        for pair in history.windows(2) {
            assert!(
                pair[1] >= pair[0],
                "completed went backwards: {} -> {}",
                pair[0],
                pair[1]
            );
        }

        // Verify audio-meta cache file was written under unbound_dir/Imports.
        let imports_dir = unbound_project::unbound_dir(&project.root).join("Imports");
        let audio_meta = AudioMetaCache::load(&imports_dir);
        let imports = AssetCache::for_project(&project.root);
        let audio_importer = AudioImporter {
            build_target: "Standalone".into(),
            guid_only_section: true,
            output_sample_rate: 48_000,
        };
        let audio_key = imports
            .entry_key(
                &audio_importer,
                &dir.join("Assets/Audio/Beep.wav"),
                &dir.join("Assets/Audio/Beep.wav.meta"),
            )
            .unwrap();
        assert!(
            audio_meta.get(&audio_key).is_some(),
            "warm AudioMetaCache should contain Beep.wav entry"
        );

        // Second (warm) pre-warm must hit 100% cache with zero re-imports.
        let warm = PrewarmEngine::new(&project, options).run().unwrap();
        assert!(!warm.cancelled);
        assert_eq!(warm.failed, 0);
        assert_eq!(warm.total_assets, 5);
        assert_eq!(warm.imported, 0);
        assert_eq!(warm.skipped_cached, warm.total_assets);
        assert_eq!(warm.textures.skipped_cached, 1);
        assert_eq!(warm.models.skipped_cached, 1);
        assert_eq!(warm.audio.skipped_cached, 1);
        assert_eq!(warm.yaml_docs.skipped_cached, 2);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn cancellation_stops_promptly_without_corrupting_cache() {
        let dir = unique_temp_dir("cancel");
        write_sample_project(&dir);
        // Add extra textures so cancellation triggers mid-run.
        for i in 0..8 {
            let name = format!("Tex{i:02}.tga");
            fs::write(
                dir.join("Assets/Textures").join(&name),
                tiny_tga(i * 20, 80, 120, 255),
            )
            .unwrap();
            fs::write(
                dir.join("Assets/Textures").join(format!("{name}.meta")),
                format!(
                    "fileFormatVersion: 2\nguid: a00000000000000000000000000000{i:02}\nTextureImporter:\n  serializedVersion: 13\n"
                ),
            )
            .unwrap();
        }
        let project = Project::open(&dir).unwrap();
        let options = PrewarmOptions {
            max_threads: Some(1),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };

        let progress = PrewarmProgress::new();
        let cancel_handle = progress.clone();
        let cancelled_report = PrewarmEngine::new(&project, options.clone())
            .with_progress(progress.clone())
            .with_callback(move |p| {
                if p.completed.load(Ordering::Acquire) >= 2 {
                    cancel_handle.cancel();
                }
            })
            .run()
            .unwrap();

        assert!(cancelled_report.cancelled);
        assert_eq!(progress.phase(), PrewarmPhase::Cancelled);
        assert!(
            cancelled_report.imported < cancelled_report.total_assets,
            "cancellation should stop before importing all {} assets (imported {})",
            cancelled_report.total_assets,
            cancelled_report.imported
        );
        assert_eq!(cancelled_report.failed, 0);

        // No leftover `.tmp` files anywhere under Imports.
        let imports_dir = unbound_project::unbound_dir(&project.root).join("Imports");
        if imports_dir.exists() {
            for entry in walkdir::WalkDir::new(&imports_dir).into_iter().flatten() {
                let name = entry.file_name().to_string_lossy();
                assert!(
                    !name.contains(".tmp"),
                    "atomic cache writes must not leave temp file: {name}"
                );
            }
        }

        // Resuming after cancellation finishes cleanly and reuses already-cached entries.
        let resumed = PrewarmEngine::new(&project, options.clone()).run().unwrap();
        assert!(!resumed.cancelled);
        assert_eq!(resumed.failed, 0);
        assert!(
            resumed.skipped_cached >= 1,
            "already-written entries from cancelled run should be reused cleanly"
        );
        assert_eq!(
            resumed.skipped_cached + resumed.imported,
            resumed.total_assets
        );

        // A third run is 100% cached.
        let final_warm = PrewarmEngine::new(&project, options).run().unwrap();
        assert_eq!(final_warm.imported, 0);
        assert_eq!(final_warm.skipped_cached, final_warm.total_assets);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn corrupt_single_asset_does_not_abort_remaining_valid_assets() {
        let dir = unique_temp_dir("corrupt");
        write_sample_project(&dir);
        // Add a genuinely corrupt PNG alongside all valid assets.
        fs::write(
            dir.join("Assets/Textures/Corrupt.png"),
            b"NOT_A_VALID_PNG_IMAGE_DATA",
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Textures/Corrupt.png.meta"),
            "fileFormatVersion: 2\nguid: 99999999999999999999999999999999\nTextureImporter:\n  serializedVersion: 13\n",
        )
        .unwrap();

        let project = Project::open(&dir).unwrap();
        let options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };
        let report = PrewarmEngine::new(&project, options).run().unwrap();

        assert!(!report.cancelled);
        assert_eq!(report.total_assets, 6);
        assert_eq!(report.failed, 1);
        assert_eq!(report.imported, 5);
        assert_eq!(report.textures.failed, 1);
        assert_eq!(report.textures.imported, 1);
        assert_eq!(report.models.imported, 1);
        assert_eq!(report.audio.imported, 1);
        assert_eq!(report.yaml_docs.imported, 2);
        assert_eq!(report.sample_errors.len(), 1);
        assert!(report.sample_errors[0].contains("Corrupt.png"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn modifying_single_asset_or_meta_invalidates_only_affected_entries() {
        let dir = unique_temp_dir("invalidation");
        write_sample_project(&dir);
        let project = Project::open(&dir).unwrap();
        let options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };

        let cold = PrewarmEngine::new(&project, options.clone()).run().unwrap();
        assert_eq!(cold.imported, 5);
        assert_eq!(cold.failed, 0);

        // 1. Modify only the texture `.meta` (changing isReadable + length so mtime/size changes).
        fs::write(
            dir.join("Assets/Textures/Albedo.tga.meta"),
            "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 0\n  isReadable: 1\n  userData: changed\n",
        )
        .unwrap();
        let after_meta_edit = PrewarmEngine::new(&project, options.clone()).run().unwrap();
        assert_eq!(after_meta_edit.failed, 0);
        assert_eq!(after_meta_edit.textures.imported, 1);
        assert_eq!(after_meta_edit.models.skipped_cached, 1);
        assert_eq!(after_meta_edit.audio.skipped_cached, 1);
        assert_eq!(after_meta_edit.yaml_docs.skipped_cached, 2);
        assert_eq!(after_meta_edit.imported, 1);
        assert_eq!(after_meta_edit.skipped_cached, 4);

        // 2. Modify only the Prefab content -> invalidates the Prefab AND the Scene that embeds it,
        //    leaving Texture, Model, and Audio cached!
        fs::write(
            dir.join("Assets/Prefabs/Prop.prefab"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: PropRootRenamedLonger\n  m_Component:\n  - component: {fileID: 200}\n--- !u!4 &200\nTransform:\n  m_GameObject: {fileID: 100}\n",
        )
        .unwrap();
        let after_prefab_edit = PrewarmEngine::new(&project, options).run().unwrap();
        assert_eq!(after_prefab_edit.failed, 0);
        assert_eq!(after_prefab_edit.textures.skipped_cached, 1);
        assert_eq!(after_prefab_edit.models.skipped_cached, 1);
        assert_eq!(after_prefab_edit.audio.skipped_cached, 1);
        assert_eq!(after_prefab_edit.yaml_docs.imported, 2); // Prop.prefab + Main.unity
        assert_eq!(after_prefab_edit.imported, 2);
        assert_eq!(after_prefab_edit.skipped_cached, 3);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn read_only_project_never_writes_authored_dirs_and_persists_script_class_cache() {
        let dir = unique_temp_dir("readonly-scripts");
        write_sample_project(&dir);
        fs::create_dir_all(dir.join("Assets/Scripts")).unwrap();
        let script_path = dir.join("Assets/Scripts/Player.cs");
        fs::write(
            &script_path,
            "namespace Demo { public class Player : UnityEngine.MonoBehaviour {} }\n",
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Scripts/Player.cs.meta"),
            "fileFormatVersion: 2\nguid: 66666666666666666666666666666666\nMonoImporter:\n  serializedVersion: 2\n",
        )
        .unwrap();

        // Snapshot ProjectSettings/ files before opening read-only (no InputManager.asset exists).
        assert!(!dir.join("ProjectSettings/InputManager.asset").exists());
        let project = Project::open_with_options(
            &dir,
            &unbound_project::OpenOptions {
                read_only: true,
                ..Default::default()
            },
        )
        .unwrap();
        assert!(
            !dir.join("ProjectSettings/InputManager.asset").exists(),
            "read-only open must never create ProjectSettings/InputManager.asset"
        );

        let options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };
        let report = PrewarmEngine::new(&project, options).run().unwrap();
        assert_eq!(report.failed, 0);
        assert_eq!(report.indexing.total, 1);
        assert_eq!(report.indexing.imported, 1);
        assert_eq!(
            report.skipped_cached + report.imported + report.deferred + report.failed,
            report.total_assets
        );

        // Even with read_only: true, script-classes-v1.bin must be persisted under unbound_dir/Imports,
        // while ProjectSettings/ remains completely untouched.
        let imports_dir = unbound_project::unbound_dir(&project.root).join("Imports");
        assert!(imports_dir.join("script-classes-v1.bin").is_file());
        assert!(!dir.join("ProjectSettings/InputManager.asset").exists());
        assert!(!dir.join("Packages/packages-lock.json").exists());

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn missing_parent_prefab_variant_is_deferred_not_poisoned_in_yaml_docs() {
        let dir = unique_temp_dir("missing-parent-variant");
        write_sample_project(&dir);

        // Variant A references a missing parent prefab B.
        let variant_guid = "77777777777777777777777777777777";
        let parent_guid = "88888888888888888888888888888888";
        fs::write(
            dir.join("Assets/Prefabs/VariantA.prefab"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1001 &100100000\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 0}}\n    m_Modifications: []\n    m_RemovedComponents: []\n    m_RemovedGameObjects: []\n    m_AddedGameObjects: []\n    m_AddedComponents: []\n  m_SourcePrefab: {{fileID: 100100000, guid: {parent_guid}, type: 3}}\n"
            ),
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Prefabs/VariantA.prefab.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {variant_guid}\nPrefabImporter:\n  serializedVersion: 2\n"
            ),
        )
        .unwrap();
        let scene_path = dir.join("Assets/Scenes/BrokenVariantScene.unity");
        fs::write(
            &scene_path,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &10\nGameObject:\n  m_Name: Root\n  m_Component:\n  - component: {{fileID: 20}}\n--- !u!4 &20\nTransform:\n  m_GameObject: {{fileID: 10}}\n--- !u!1001 &30\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 0}}\n    m_Modifications: []\n    m_RemovedComponents: []\n    m_RemovedGameObjects: []\n    m_AddedGameObjects: []\n    m_AddedComponents: []\n  m_SourcePrefab: {{fileID: 100100000, guid: {variant_guid}, type: 3}}\n"
            ),
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Scenes/BrokenVariantScene.unity.meta"),
            "fileFormatVersion: 2\nguid: 77777777777777777777777777777778\nDefaultImporter:\n  serializedVersion: 2\n",
        )
        .unwrap();

        let project = Project::open_with_options(
            &dir,
            &unbound_project::OpenOptions {
                read_only: true,
                ..Default::default()
            },
        )
        .unwrap();
        let options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };

        let first = PrewarmEngine::new(&project, options.clone()).run().unwrap();
        assert_eq!(
            first.skipped_cached + first.imported + first.deferred + first.failed,
            first.total_assets
        );
        // BrokenVariantScene must NOT be poisoned into yaml-docs while parent B is missing!
        let imports = AssetCache::for_project(&project.root);
        let root_hash = imports.content_hash_of(&scene_path).unwrap();
        let scene_key = yaml_docs_cache_key(&scene_path, &root_hash);
        assert!(
            !imports.has_blob(YAML_DOCS_CACHE_KIND, &scene_key),
            "scene referencing a variant with missing parent must not be cached in yaml-docs"
        );

        // Restore missing parent prefab B; next prewarm must now cache BrokenVariantScene cleanly.
        fs::write(
            dir.join("Assets/Prefabs/ParentB.prefab"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: ParentBRoot\n  m_Component:\n  - component: {fileID: 200}\n--- !u!4 &200\nTransform:\n  m_GameObject: {fileID: 100}\n",
        )
        .unwrap();
        fs::write(
            dir.join("Assets/Prefabs/ParentB.prefab.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {parent_guid}\nPrefabImporter:\n  serializedVersion: 2\n"
            ),
        )
        .unwrap();
        let second = PrewarmEngine::new(&project, options).run().unwrap();
        assert_eq!(second.failed, 0, "errors: {:?}", second.sample_errors);
        assert!(
            imports.has_blob(YAML_DOCS_CACHE_KIND, &scene_key),
            "once missing parent prefab B exists, BrokenVariantScene should be cached in yaml-docs"
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn active_progress_guard_handles_out_of_order_concurrent_drops() {
        let a = PrewarmProgress::new();
        let b = PrewarmProgress::new();
        let guard_a = ActiveProgressGuard::install(a.clone());
        let guard_b = ActiveProgressGuard::install(b.clone());
        // Drop A first while B is still active: B must stay active, A must never be restored.
        drop(guard_a);
        assert!(
            active_progress().is_some_and(|cur| Arc::ptr_eq(&cur, &b)),
            "dropping older guard A must keep newer guard B active"
        );
        drop(guard_b);
        assert!(
            !active_progress().is_some_and(|cur| Arc::ptr_eq(&cur, &a) || Arc::ptr_eq(&cur, &b)),
            "neither dropped guard A nor B may remain installed in ACTIVE_PROGRESS"
        );
    }

    #[test]
    fn prewarm_pauses_and_resumes_cleanly_without_losing_work() {
        let dir = unique_temp_dir("pause-resume");
        write_sample_project(&dir);
        for i in 0..8 {
            let name = format!("Tex{i}.tga");
            fs::write(
                dir.join("Assets/Textures").join(&name),
                tiny_tga(i as u8 * 20, 100, 50, 255),
            )
            .unwrap();
            fs::write(
                dir.join("Assets/Textures").join(format!("{name}.meta")),
                format!(
                    "fileFormatVersion: 2\nguid: 9999999999999999999999999999000{i}\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 1\n  isReadable: 0\n"
                ),
            )
            .unwrap();
        }
        let project = Project::open_with_options(
            &dir,
            &unbound_project::OpenOptions {
                read_only: true,
                ..Default::default()
            },
        )
        .unwrap();
        let progress = PrewarmProgress::new();
        progress.set_paused(true);
        assert!(progress.is_paused());
        assert!(progress.snapshot().paused);

        let options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };
        let thread_progress = progress.clone();
        let project_clone = project.clone();
        let handle = std::thread::spawn(move || {
            PrewarmEngine::new(&project_clone, options)
                .with_progress(thread_progress)
                .run()
        });

        // While paused, no asset items should complete.
        std::thread::sleep(std::time::Duration::from_millis(120));
        assert_eq!(
            progress.completed.load(Ordering::Acquire),
            0,
            "paused prewarm must not import items while paused"
        );

        // Resuming allows prewarm to finish all assets cleanly.
        progress.set_paused(false);
        assert!(!progress.is_paused());
        let report = handle.join().unwrap().unwrap();
        assert!(!report.cancelled);
        assert_eq!(report.failed, 0, "errors: {:?}", report.sample_errors);
        assert!(
            report.imported >= 9,
            "expected all sample + extra assets imported"
        );
        assert_eq!(
            report.skipped_cached + report.imported + report.deferred + report.failed,
            report.total_assets
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn prewarm_cancel_wakes_paused_workers_and_persists_partial_progress() {
        let dir = unique_temp_dir("cancel-while-paused");
        write_sample_project(&dir);
        for i in 0..10 {
            let name = format!("Tex{i:02}.tga");
            fs::write(
                dir.join("Assets/Textures").join(&name),
                tiny_tga(i as u8 * 15, 60, 120, 255),
            )
            .unwrap();
            fs::write(
                dir.join("Assets/Textures").join(format!("{name}.meta")),
                format!(
                    "fileFormatVersion: 2\nguid: 888888888888888888888888888800{i:02}\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    enableMipMap: 1\n  isReadable: 0\n"
                ),
            )
            .unwrap();
        }
        let project = Project::open_with_options(
            &dir,
            &unbound_project::OpenOptions {
                read_only: true,
                ..Default::default()
            },
        )
        .unwrap();

        let progress = PrewarmProgress::new();
        let paused_once = Arc::new(AtomicBool::new(false));
        let paused_signal = paused_once.clone();
        let options = PrewarmOptions {
            max_threads: Some(1),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };
        let thread_progress = progress.clone();
        let project_clone = project.clone();
        let handle = std::thread::spawn(move || {
            PrewarmEngine::new(&project_clone, options)
                .with_progress(thread_progress)
                .with_callback(move |p| {
                    if p.imported.load(Ordering::Acquire) >= 2
                        && !paused_signal.swap(true, Ordering::AcqRel)
                    {
                        p.set_paused(true);
                    }
                })
                .run()
        });

        let deadline = Instant::now() + std::time::Duration::from_secs(10);
        while !paused_once.load(Ordering::Acquire) {
            assert!(
                Instant::now() < deadline,
                "timed out waiting for pause trigger"
            );
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        std::thread::sleep(std::time::Duration::from_millis(80));
        let frozen_completed = progress.completed.load(Ordering::Acquire);
        std::thread::sleep(std::time::Duration::from_millis(80));
        assert_eq!(
            progress.completed.load(Ordering::Acquire),
            frozen_completed,
            "completed count must remain frozen while paused"
        );

        // Cancelling while paused must wake parked workers immediately and persist partial cache.
        progress.cancel();
        let partial = handle.join().unwrap().unwrap();
        assert!(partial.cancelled);
        assert!(
            partial.imported >= 2,
            "expected partial imports before cancel"
        );

        // Subsequent warm prewarm must reuse the already-imported partial progress from disk.
        let warm_options = PrewarmOptions {
            max_threads: Some(2),
            gpu_bc: false,
            ..PrewarmOptions::for_target("Standalone")
        };
        let resumed = PrewarmEngine::new(&project, warm_options).run().unwrap();
        assert!(!resumed.cancelled);
        assert_eq!(resumed.failed, 0, "errors: {:?}", resumed.sample_errors);
        assert!(
            resumed.skipped_cached >= partial.imported,
            "warm prewarm should hit cache for all {} partially imported assets (got {} cached)",
            partial.imported,
            resumed.skipped_cached
        );

        let _ = fs::remove_dir_all(&dir);
    }
}
