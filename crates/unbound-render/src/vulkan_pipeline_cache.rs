//! Persistent Vulkan `VkPipelineCache` storage and adapter/driver cache-key isolation.
//!
//! Stores one `wgpu::PipelineCache` binary blob per
//! `(format_version, vendor, device, driver, driver_info, wgpu_version, arch)` under
//! `unbound_project::cache_root()/pipeline-cache/` (`$XDG_CACHE_HOME/unbound/pipeline-cache/`),
//! so driver upgrades or different GPUs never share incompatible compiled pipelines.
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use super::device::block_on;

/// Bump whenever the cache file layout, keying policy, or shader codegen contract changes.
pub const FORMAT_VERSION: u32 = 4;

/// Subdirectory under the global Unbound cache root holding persistent Vulkan pipeline caches.
const CACHE_SUBDIR: &str = "pipeline-cache";

/// Compile-time `wgpu` version tag folded into the on-disk cache key.
const WGPU_CACHE_VERSION: &str = "wgpu-30";

/// Upper bound on a single persisted Vulkan pipeline cache blob (256 MiB).
pub const MAX_CACHE_BYTES: usize = 256 * 1024 * 1024;

/// Minimum length of `wgpu-core`'s serialized `PipelineCacheHeader` (`WGPUPLCH` + metadata).
const WGPU_CACHE_HEADER_BYTES: usize = 64;

/// Magic prefix written by `wgpu-core` at the start of `PipelineCache::get_data()`.
const WGPU_CACHE_MAGIC: &[u8; 8] = b"WGPUPLCH";

/// Flush in the background after this many newly created pipelines since the last flush.
const PERIODIC_FLUSH_PIPELINES: u64 = 32;

/// Flush in the background when at least one new pipeline was created and this interval elapsed.
const PERIODIC_FLUSH_INTERVAL: Duration = Duration::from_secs(15);

/// Monotonic sequence for collision-free atomic temp file names.
static TMP_FILE_SEQ: AtomicU64 = AtomicU64::new(0);

/// Complete compatibility key isolating one Vulkan pipeline cache file on disk.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CacheKey {
    pub format_version: u32,
    pub vendor: u32,
    pub device: u32,
    pub driver: String,
    pub driver_info: String,
    pub wgpu_version: &'static str,
    pub arch: &'static str,
}

impl CacheKey {
    /// Builds a cache key from `wgpu`'s active adapter metadata.
    pub fn from_adapter_info(info: &wgpu::AdapterInfo) -> Self {
        Self {
            format_version: FORMAT_VERSION,
            vendor: info.vendor,
            device: info.device,
            driver: info.driver.clone(),
            driver_info: info.driver_info.clone(),
            wgpu_version: WGPU_CACHE_VERSION,
            arch: std::env::consts::ARCH,
        }
    }
}

/// Snapshot of persistent Vulkan pipeline cache activity for diagnostics and tests.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PipelineCacheStats {
    pub loaded_from_disk: bool,
    pub loaded_bytes: usize,
    pub pipelines_created: u64,
    pub persisted_bytes: usize,
    pub flushes: u64,
}

/// Whether the persistent Vulkan pipeline cache is enabled for this process.
/// Defaults to enabled; set `UNBOUND_VULKAN_PIPELINE_CACHE=0` or `false` to disable.
pub fn is_enabled() -> bool {
    match std::env::var("UNBOUND_VULKAN_PIPELINE_CACHE") {
        Ok(val) => {
            let trimmed = val.trim();
            !(trimmed == "0" || trimmed.eq_ignore_ascii_case("false"))
        }
        Err(_) => true,
    }
}

fn sanitize_segment(input: &str, max_len: usize) -> String {
    let mut out = String::with_capacity(input.len().min(max_len));
    let mut prev_dash = false;
    for ch in input.chars() {
        if ch.is_ascii_alphanumeric() {
            out.push(ch.to_ascii_lowercase());
            prev_dash = false;
        } else if !prev_dash && !out.is_empty() {
            out.push('-');
            prev_dash = true;
        }
        if out.len() >= max_len {
            break;
        }
    }
    while out.ends_with('-') {
        out.pop();
    }
    if out.is_empty() {
        out.push_str("unknown");
    }
    out
}

/// Deterministic 128-bit dual-lane FNV-1a / FNV-1 digest over length-prefixed slices.
fn dual_fnv128(feed_fn: impl FnOnce(&mut dyn FnMut(&[u8]))) -> u128 {
    const OFFSET_A: u64 = 0xcbf2_9ce4_8422_2325;
    const PRIME_A: u64 = 0x0000_0100_0000_01b3;
    const OFFSET_B: u64 = 0x8422_2325_cbf2_9ce4;
    const PRIME_B: u64 = 0x0000_0100_0000_0163;

    let mut a = OFFSET_A;
    let mut b = OFFSET_B;
    let mut feed = |bytes: &[u8]| {
        let len = (bytes.len() as u64).to_le_bytes();
        for &byte in len.iter().chain(bytes.iter()) {
            a ^= u64::from(byte);
            a = a.wrapping_mul(PRIME_A);
            b = b.wrapping_mul(PRIME_B);
            b ^= u64::from(byte);
        }
    };
    feed_fn(&mut feed);
    (u128::from(a) << 64) | u128::from(b)
}

fn key_digest_hex(key: &CacheKey) -> String {
    let digest = dual_fnv128(|feed| {
        feed(&key.format_version.to_le_bytes());
        feed(&key.vendor.to_le_bytes());
        feed(&key.device.to_le_bytes());
        feed(key.driver.as_bytes());
        feed(key.driver_info.as_bytes());
        feed(key.wgpu_version.as_bytes());
        feed(key.arch.as_bytes());
    });
    format!("{digest:032x}")
}

fn bytes_digest(bytes: &[u8]) -> u128 {
    dual_fnv128(|feed| feed(bytes))
}

/// Computes the isolated on-disk Vulkan pipeline cache file path under `cache_root` for `key`.
pub fn cache_file_for(cache_root: &Path, key: &CacheKey) -> PathBuf {
    let driver = sanitize_segment(&key.driver, 20);
    let digest = key_digest_hex(key);
    cache_root.join(CACHE_SUBDIR).join(format!(
        "vk-v{}-{:04x}-{:04x}-{}-{}.bin",
        key.format_version, key.vendor, key.device, driver, digest
    ))
}

/// Fast structural pre-check before handing bytes to `wgpu::Device::create_pipeline_cache`:
/// verifies the `WGPUPLCH` magic prefix, size bounds, and exact payload length in the header.
fn looks_like_wgpu_cache(bytes: &[u8]) -> bool {
    if bytes.len() < WGPU_CACHE_HEADER_BYTES || bytes.len() > MAX_CACHE_BYTES {
        return false;
    }
    if &bytes[..WGPU_CACHE_MAGIC.len()] != WGPU_CACHE_MAGIC {
        return false;
    }
    let Ok(len_bytes) = bytes[48..56].try_into() else {
        return false;
    };
    let declared_payload = u64::from_be_bytes(len_bytes);
    declared_payload == (bytes.len() - WGPU_CACHE_HEADER_BYTES) as u64
}

struct PersistState {
    last_persisted: Option<(usize, u128)>,
    last_flush_at: Instant,
    persisted_bytes: usize,
}

/// Persistent Vulkan `wgpu::PipelineCache` wrapper with atomic disk persistence and zero hot-path
/// I/O.
pub struct VulkanPipelineCache {
    cache: wgpu::PipelineCache,
    path: PathBuf,
    loaded_from_disk: bool,
    loaded_bytes: usize,
    pipelines_created_total: AtomicU64,
    pipelines_created_since_flush: AtomicU64,
    flushes: AtomicU64,
    bg_flush_in_flight: AtomicBool,
    summary_logged: AtomicBool,
    persist_state: Mutex<PersistState>,
}

impl VulkanPipelineCache {
    /// Opens or initializes the persistent Vulkan pipeline cache for `device` under the global
    /// Unbound cache root, returning `None` on non-Vulkan backends, when `PIPELINE_CACHE` is
    /// unavailable, or when disabled via `UNBOUND_VULKAN_PIPELINE_CACHE=0`.
    pub fn open(device: &wgpu::Device, adapter_info: &wgpu::AdapterInfo) -> Option<Arc<Self>> {
        if adapter_info.backend != wgpu::Backend::Vulkan {
            return None;
        }
        if !device.features().contains(wgpu::Features::PIPELINE_CACHE) {
            tracing::debug!("Vulkan pipeline cache unavailable: device lacks PIPELINE_CACHE");
            return None;
        }
        if !is_enabled() {
            tracing::debug!("Vulkan pipeline cache disabled by UNBOUND_VULKAN_PIPELINE_CACHE");
            return None;
        }
        let key = CacheKey::from_adapter_info(adapter_info);
        #[cfg(feature = "desktop")]
        let path = cache_file_for(&unbound_project::cache_root(), &key);
        #[cfg(not(feature = "desktop"))]
        {
            let _ = key;
            return None;
        }
        #[cfg(feature = "desktop")]
        {
            let cache = Self::open_at(device, adapter_info, path);
            tracing::info!(
                "Vulkan pipeline cache {} at {} (loaded_bytes={}, vendor=0x{:04x}, device=0x{:04x}, driver={})",
                if cache.loaded_from_disk {
                    "loaded"
                } else {
                    "initialized"
                },
                cache.path.display(),
                cache.loaded_bytes,
                key.vendor,
                key.device,
                key.driver,
            );
            Some(cache)
        }
    }

    /// Opens or initializes a Vulkan pipeline cache at an explicit file `path`.
    pub(crate) fn open_at(
        device: &wgpu::Device,
        _adapter_info: &wgpu::AdapterInfo,
        path: PathBuf,
    ) -> Arc<Self> {
        let initial_bytes = match std::fs::metadata(&path) {
            Ok(meta) if meta.len() == 0 || meta.len() > MAX_CACHE_BYTES as u64 => {
                tracing::warn!(
                    "removing out-of-bounds Vulkan pipeline cache at {} ({} bytes)",
                    path.display(),
                    meta.len()
                );
                let _ = std::fs::remove_file(&path);
                None
            }
            Ok(_) => match std::fs::read(&path) {
                Ok(bytes) if looks_like_wgpu_cache(&bytes) => Some(bytes),
                Ok(bytes) => {
                    tracing::warn!(
                        "removing invalid Vulkan pipeline cache at {} ({} bytes)",
                        path.display(),
                        bytes.len()
                    );
                    let _ = std::fs::remove_file(&path);
                    None
                }
                Err(err) => {
                    tracing::warn!(
                        "failed to read Vulkan pipeline cache at {}: {err}",
                        path.display()
                    );
                    None
                }
            },
            Err(_) => None,
        };

        let (cache, loaded_from_disk, loaded_bytes, last_persisted) =
            if let Some(bytes) = initial_bytes {
                // Guard against avoidable wgpu validation errors (such as a foreign adapter's
                // cache placed at this path) so startup never panics on bad cache files.
                let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
                // SAFETY: `bytes` came from `wgpu::PipelineCache::get_data` and passed magic/size
                // validation; `fallback: true` lets wgpu discard corrupted/outdated payloads.
                let candidate = unsafe {
                    device.create_pipeline_cache(&wgpu::PipelineCacheDescriptor {
                        label: Some("unbound vulkan pipeline cache"),
                        data: Some(&bytes),
                        fallback: true,
                    })
                };
                if let Some(err) = block_on(scope.pop()) {
                    tracing::warn!(
                        "discarding incompatible Vulkan pipeline cache at {}: {err}",
                        path.display()
                    );
                    let _ = std::fs::remove_file(&path);
                    let fresh = unsafe {
                        device.create_pipeline_cache(&wgpu::PipelineCacheDescriptor {
                            label: Some("unbound vulkan pipeline cache"),
                            data: None,
                            fallback: true,
                        })
                    };
                    (fresh, false, 0, None)
                } else {
                    let len = bytes.len();
                    let sig = (len, bytes_digest(&bytes));
                    (candidate, true, len, Some(sig))
                }
            } else {
                // SAFETY: Creating an empty pipeline cache with `data: None` is always valid.
                let fresh = unsafe {
                    device.create_pipeline_cache(&wgpu::PipelineCacheDescriptor {
                        label: Some("unbound vulkan pipeline cache"),
                        data: None,
                        fallback: true,
                    })
                };
                (fresh, false, 0, None)
            };

        Arc::new(Self {
            cache,
            path,
            loaded_from_disk,
            loaded_bytes,
            pipelines_created_total: AtomicU64::new(0),
            pipelines_created_since_flush: AtomicU64::new(0),
            flushes: AtomicU64::new(0),
            bg_flush_in_flight: AtomicBool::new(false),
            summary_logged: AtomicBool::new(false),
            persist_state: Mutex::new(PersistState {
                last_persisted,
                last_flush_at: Instant::now(),
                persisted_bytes: loaded_bytes,
            }),
        })
    }

    /// Returns the underlying `wgpu::PipelineCache` and records that a pipeline is being compiled
    /// against it. Single relaxed atomic increment; zero I/O or locking.
    #[inline]
    pub fn wgpu_cache_for_create(&self) -> &wgpu::PipelineCache {
        self.pipelines_created_total.fetch_add(1, Ordering::Relaxed);
        self.pipelines_created_since_flush
            .fetch_add(1, Ordering::Relaxed);
        &self.cache
    }

    /// Returns the on-disk path managed by this cache.
    pub fn path(&self) -> &Path {
        &self.path
    }

    /// Snapshot of cache statistics.
    pub fn stats(&self) -> PipelineCacheStats {
        let persisted_bytes = self
            .persist_state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .persisted_bytes;
        PipelineCacheStats {
            loaded_from_disk: self.loaded_from_disk,
            loaded_bytes: self.loaded_bytes,
            pipelines_created: self.pipelines_created_total.load(Ordering::Relaxed),
            persisted_bytes,
            flushes: self.flushes.load(Ordering::Relaxed),
        }
    }

    /// Non-blocking end-of-frame hook that triggers an off-thread atomic flush only when new
    /// pipelines have been compiled and either the pipeline threshold or time interval has been
    /// reached. Steady-state frames pay one relaxed atomic load.
    pub fn maybe_periodic_flush(self: &Arc<Self>) {
        let dirty = self.pipelines_created_since_flush.load(Ordering::Relaxed);
        if dirty == 0 || self.bg_flush_in_flight.load(Ordering::Relaxed) {
            return;
        }
        let due = {
            let Ok(state) = self.persist_state.try_lock() else {
                return;
            };
            dirty >= PERIODIC_FLUSH_PIPELINES
                || state.last_flush_at.elapsed() >= PERIODIC_FLUSH_INTERVAL
        };
        if !due {
            return;
        }
        if self
            .bg_flush_in_flight
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Relaxed)
            .is_err()
        {
            return;
        }
        let cache = Arc::clone(self);
        if let Err(err) = std::thread::Builder::new()
            .name("unbound-vk-pcache".into())
            .spawn(move || {
                struct ResetFlag(Arc<VulkanPipelineCache>);
                impl Drop for ResetFlag {
                    fn drop(&mut self) {
                        self.0.bg_flush_in_flight.store(false, Ordering::Release);
                    }
                }
                let _guard = ResetFlag(Arc::clone(&cache));
                cache.flush();
            })
        {
            self.bg_flush_in_flight.store(false, Ordering::Release);
            tracing::warn!("failed to spawn Vulkan pipeline cache flush thread: {err}");
        }
    }

    /// Synchronously persists the pipeline cache atomically if any new pipelines were created and
    /// the serialized cache bytes differ from the last persisted snapshot. Returns `true` if a
    /// file write occurred.
    pub fn flush(&self) -> bool {
        self.flush_inner(false)
    }

    /// Synchronously persists the pipeline cache atomically, re-checking `get_data()` whenever at
    /// least one pipeline was created in this process even if an earlier background flush raced
    /// ahead of an in-progress pipeline compile.
    pub fn flush_shutdown(&self) -> bool {
        self.flush_inner(true)
    }

    fn flush_inner(&self, force_recheck: bool) -> bool {
        let mut state = self.persist_state.lock().unwrap_or_else(|e| e.into_inner());
        let dirty = self.pipelines_created_since_flush.swap(0, Ordering::AcqRel);
        if dirty == 0
            && (!force_recheck || self.pipelines_created_total.load(Ordering::Acquire) == 0)
        {
            return false;
        }
        let Some(bytes) = self.cache.get_data() else {
            state.last_flush_at = Instant::now();
            return false;
        };
        if bytes.is_empty() {
            state.last_flush_at = Instant::now();
            return false;
        }
        if bytes.len() > MAX_CACHE_BYTES {
            tracing::warn!(
                "skipping Vulkan pipeline cache write ({} bytes exceeds {} byte limit)",
                bytes.len(),
                MAX_CACHE_BYTES
            );
            state.last_flush_at = Instant::now();
            return false;
        }
        let sig = (bytes.len(), bytes_digest(&bytes));
        if state.last_persisted == Some(sig) {
            state.last_flush_at = Instant::now();
            return false;
        }
        match write_atomic(&self.path, &bytes) {
            Ok(()) => {
                state.last_persisted = Some(sig);
                state.persisted_bytes = bytes.len();
                state.last_flush_at = Instant::now();
                self.flushes.fetch_add(1, Ordering::Relaxed);
                true
            }
            Err(err) => {
                // Restore dirty count so a later flush (e.g. shutdown) can retry.
                self.pipelines_created_since_flush
                    .fetch_add(dirty, Ordering::Relaxed);
                state.last_flush_at = Instant::now();
                tracing::warn!(
                    "failed to persist Vulkan pipeline cache at {}: {err}",
                    self.path.display()
                );
                false
            }
        }
    }

    /// Flushes any newly compiled pipelines and logs a one-time summary on shutdown.
    pub fn flush_and_log(&self) {
        self.flush_shutdown();
        if self.summary_logged.swap(true, Ordering::AcqRel) {
            return;
        }
        let s = self.stats();
        if s.pipelines_created > 0 {
            tracing::info!(
                "Vulkan pipeline cache summary: loaded={} ({} bytes) pipelines_created={} persisted_bytes={} flushes={}",
                s.loaded_from_disk,
                s.loaded_bytes,
                s.pipelines_created,
                s.persisted_bytes,
                s.flushes,
            );
        }
    }
}

fn write_atomic(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let seq = TMP_FILE_SEQ.fetch_add(1, Ordering::Relaxed);
    let file_name = path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("vk-pipeline-cache.bin");
    let tmp_path = path.with_file_name(format!("{file_name}.{}.{}.tmp", std::process::id(), seq));
    if let Err(err) = std::fs::write(&tmp_path, bytes) {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(err);
    }
    if let Err(err) = std::fs::rename(&tmp_path, path) {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(err);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::gpu_test_lock;

    static TEST_DIR_SEQ: AtomicU64 = AtomicU64::new(0);

    struct TempDir(PathBuf);

    impl TempDir {
        fn new(label: &str) -> Self {
            let seq = TEST_DIR_SEQ.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!(
                "unbound-vk-pcache-test-{}-{}-{}",
                label,
                std::process::id(),
                seq
            ));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).expect("create temp test dir");
            Self(dir)
        }
    }

    impl Drop for TempDir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn new_vulkan_device() -> Option<(wgpu::Device, wgpu::AdapterInfo)> {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::VULKAN,
            flags: wgpu::InstanceFlags::default(),
            memory_budget_thresholds: wgpu::MemoryBudgetThresholds::default(),
            display: None,
            backend_options: wgpu::BackendOptions::default(),
        });
        let adapter = block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            compatible_surface: None,
            force_fallback_adapter: false,
            apply_limit_buckets: false,
        }))
        .ok()?;
        let info = adapter.get_info();
        if !adapter.features().contains(wgpu::Features::PIPELINE_CACHE) {
            return None;
        }
        let (device, _queue) = block_on(adapter.request_device(&wgpu::DeviceDescriptor {
            label: Some("vk-pcache-test"),
            required_features: wgpu::Features::PIPELINE_CACHE,
            required_limits: adapter.limits(),
            experimental_features: wgpu::ExperimentalFeatures::disabled(),
            memory_hints: wgpu::MemoryHints::MemoryUsage,
            trace: wgpu::Trace::Off,
        }))
        .ok()?;
        Some((device, info))
    }

    const TEST_RENDER_WGSL: &str = r#"
        @vertex
        fn vs_main(@builtin(vertex_index) idx: u32) -> @builtin(position) vec4<f32> {
            let x = f32(i32(idx) - 1);
            let y = f32(i32(idx & 1u) * 2 - 1);
            return vec4<f32>(x, y, 0.0, 1.0);
        }

        @fragment
        fn fs_main() -> @location(0) vec4<f32> {
            return vec4<f32>(0.25, 0.5, 0.75, 1.0);
        }
    "#;

    const TEST_COMPUTE_WGSL: &str = r#"
        @group(0) @binding(0) var<storage, read_write> data: array<u32>;

        @compute @workgroup_size(64)
        fn cs_main(@builtin(global_invocation_id) gid: vec3<u32>) {
            if gid.x < arrayLength(&data) {
                data[gid.x] = data[gid.x] + 1u;
            }
        }
    "#;

    fn create_test_render_pipeline(
        device: &wgpu::Device,
        cache: &VulkanPipelineCache,
        blend: Option<wgpu::BlendState>,
    ) -> wgpu::RenderPipeline {
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("vk-pcache-test-render"),
            source: wgpu::ShaderSource::Wgsl(TEST_RENDER_WGSL.into()),
        });
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("vk-pcache-test-render-layout"),
            bind_group_layouts: &[],
            immediate_size: 0,
        });
        device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("vk-pcache-test-render"),
            layout: Some(&layout),
            vertex: wgpu::VertexState {
                module: &module,
                entry_point: Some("vs_main"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            fragment: Some(wgpu::FragmentState {
                module: &module,
                entry_point: Some("fs_main"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format: wgpu::TextureFormat::Rgba8Unorm,
                    blend,
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            multiview_mask: None,
            cache: Some(cache.wgpu_cache_for_create()),
        })
    }

    fn create_test_compute_pipeline(
        device: &wgpu::Device,
        cache: &VulkanPipelineCache,
    ) -> wgpu::ComputePipeline {
        let bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("vk-pcache-test-compute-bgl"),
            entries: &[wgpu::BindGroupLayoutEntry {
                binding: 0,
                visibility: wgpu::ShaderStages::COMPUTE,
                ty: wgpu::BindingType::Buffer {
                    ty: wgpu::BufferBindingType::Storage { read_only: false },
                    has_dynamic_offset: false,
                    min_binding_size: None,
                },
                count: None,
            }],
        });
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("vk-pcache-test-compute-layout"),
            bind_group_layouts: &[Some(&bgl)],
            immediate_size: 0,
        });
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("vk-pcache-test-compute"),
            source: wgpu::ShaderSource::Wgsl(TEST_COMPUTE_WGSL.into()),
        });
        device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
            label: Some("vk-pcache-test-compute"),
            layout: Some(&layout),
            module: &module,
            entry_point: Some("cs_main"),
            compilation_options: Default::default(),
            cache: Some(cache.wgpu_cache_for_create()),
        })
    }

    #[test]
    fn cache_key_isolates_vendor_device_driver_format_wgpu_and_arch() {
        let root = Path::new("/tmp/unbound-vk-pcache-key-test");
        let base = CacheKey {
            format_version: FORMAT_VERSION,
            vendor: 0x10de,
            device: 0x2882,
            driver: "NVIDIA".into(),
            driver_info: "580.178.04".into(),
            wgpu_version: WGPU_CACHE_VERSION,
            arch: "x86_64",
        };
        let base_path = cache_file_for(root, &base);
        assert!(base_path.starts_with(root.join(CACHE_SUBDIR)));
        assert_eq!(base_path, cache_file_for(root, &base));

        let variants = [
            CacheKey {
                format_version: FORMAT_VERSION + 1,
                ..base.clone()
            },
            CacheKey {
                vendor: 0x1002,
                ..base.clone()
            },
            CacheKey {
                device: 0x2883,
                ..base.clone()
            },
            CacheKey {
                driver: "radv".into(),
                ..base.clone()
            },
            CacheKey {
                driver_info: "580.179.00".into(),
                ..base.clone()
            },
            CacheKey {
                wgpu_version: "wgpu-31",
                ..base.clone()
            },
            CacheKey {
                arch: "aarch64",
                ..base.clone()
            },
        ];
        for variant in &variants {
            assert_ne!(base_path, cache_file_for(root, variant), "{variant:?}");
        }
    }

    #[test]
    fn vulkan_pipeline_cache_roundtrips_and_skips_clean_flush() {
        let _guard = gpu_test_lock();
        let Some((device, info)) = new_vulkan_device() else {
            return;
        };
        let tmp = TempDir::new("roundtrip");
        let cache_path = tmp.0.join("nested").join("vk-cache.bin");

        // Run 1 (cold): no file exists yet; flush without compiling pipelines is a no-op.
        let persisted_len = {
            let cache = VulkanPipelineCache::open_at(&device, &info, cache_path.clone());
            assert!(!cache.stats().loaded_from_disk);
            assert_eq!(cache.stats().loaded_bytes, 0);
            assert!(
                !cache.flush(),
                "flush with zero created pipelines must be a no-op"
            );
            assert!(!cache_path.exists());

            let _rp1 = create_test_render_pipeline(&device, &cache, None);
            let _rp2 = create_test_render_pipeline(
                &device,
                &cache,
                Some(wgpu::BlendState::ALPHA_BLENDING),
            );
            let _cp = create_test_compute_pipeline(&device, &cache);

            assert!(cache.flush(), "dirty cache should persist to disk");
            assert!(
                !cache.flush(),
                "second flush with no new pipelines must be a no-op"
            );
            assert!(
                !cache.flush_shutdown(),
                "shutdown flush with unchanged cache bytes must not rewrite disk"
            );

            let meta = std::fs::metadata(&cache_path).expect("persisted cache file");
            assert!(meta.len() as usize >= WGPU_CACHE_HEADER_BYTES);
            let tmp_files: Vec<_> = std::fs::read_dir(cache_path.parent().unwrap())
                .unwrap()
                .filter_map(|e| e.ok())
                .filter(|e| e.file_name().to_string_lossy().ends_with(".tmp"))
                .collect();
            assert!(tmp_files.is_empty(), "no stray temp files should remain");

            let stats = cache.stats();
            assert_eq!(stats.pipelines_created, 3);
            assert_eq!(stats.flushes, 1);
            assert_eq!(stats.persisted_bytes, meta.len() as usize);
            meta.len() as usize
        };

        // Run 2 (warm): reloads persisted bytes on a fresh Vulkan device and compiles cleanly.
        {
            let Some((device2, info2)) = new_vulkan_device() else {
                return;
            };
            let cache2 = VulkanPipelineCache::open_at(&device2, &info2, cache_path.clone());
            assert!(cache2.stats().loaded_from_disk);
            assert_eq!(cache2.stats().loaded_bytes, persisted_len);

            let _rp1 = create_test_render_pipeline(&device2, &cache2, None);
            let _cp = create_test_compute_pipeline(&device2, &cache2);
            let _ = cache2.flush();
            assert!(cache_path.exists());
        }
    }

    #[test]
    fn corrupt_truncated_and_mismatched_cache_files_recover_gracefully() {
        let _guard = gpu_test_lock();
        let Some((device, info)) = new_vulkan_device() else {
            return;
        };
        let tmp = TempDir::new("corrupt");

        // 1. Corrupt magic payload is deleted and replaced with a fresh empty cache.
        let corrupt_path = tmp.0.join("corrupt.bin");
        std::fs::write(&corrupt_path, b"not-a-valid-wgpu-pipeline-cache").unwrap();
        {
            let cache = VulkanPipelineCache::open_at(&device, &info, corrupt_path.clone());
            assert!(!cache.stats().loaded_from_disk);
            assert!(!corrupt_path.exists());
            let _cp = create_test_compute_pipeline(&device, &cache);
            assert!(cache.flush());
            assert!(corrupt_path.exists());
        }

        // 2. Truncated file with valid WGPUPLCH prefix is removed and recovers without panicking.
        let truncated_path = tmp.0.join("truncated.bin");
        let valid_bytes = std::fs::read(&corrupt_path).unwrap();
        let trunc_len = (valid_bytes.len().saturating_sub(1)).max(WGPU_CACHE_HEADER_BYTES);
        std::fs::write(&truncated_path, &valid_bytes[..trunc_len]).unwrap();
        {
            let cache = VulkanPipelineCache::open_at(&device, &info, truncated_path.clone());
            assert!(
                !cache.stats().loaded_from_disk,
                "truncated cache file must be discarded"
            );
            assert!(!truncated_path.exists());
            let _cp = create_test_compute_pipeline(&device, &cache);
            assert!(cache.flush());
            let repaired = std::fs::read(&truncated_path).unwrap();
            assert!(looks_like_wgpu_cache(&repaired));
        }

        // 3. Foreign adapter vendor/device embedded in WGPUPLCH header triggers validation error
        //    scope recovery and falls back cleanly without panicking.
        let foreign_path = tmp.0.join("foreign.bin");
        let mut foreign = valid_bytes;
        // Bytes 20..28 hold big-endian vendor + device inside `adapter_key` (offset 17..32).
        foreign[20] ^= 0xff;
        foreign[24] ^= 0xff;
        std::fs::write(&foreign_path, &foreign).unwrap();
        {
            let cache = VulkanPipelineCache::open_at(&device, &info, foreign_path.clone());
            assert!(
                !cache.stats().loaded_from_disk,
                "foreign adapter cache must be rejected and recovered cleanly"
            );
            assert!(!foreign_path.exists());
            let _cp = create_test_compute_pipeline(&device, &cache);
            assert!(cache.flush());
            assert!(foreign_path.exists());
        }

        // 4. Empty (0-byte) file is deleted and recovers cleanly.
        let empty_path = tmp.0.join("empty.bin");
        std::fs::write(&empty_path, b"").unwrap();
        {
            let cache = VulkanPipelineCache::open_at(&device, &info, empty_path.clone());
            assert!(
                !cache.stats().loaded_from_disk,
                "empty cache file must be discarded"
            );
            assert!(!empty_path.exists());
            let _cp = create_test_compute_pipeline(&device, &cache);
            assert!(cache.flush());
            assert!(empty_path.exists());
        }

        // 5. Extended file (valid WGPUPLCH payload with trailing bytes appended) is discarded.
        let extended_path = tmp.0.join("extended.bin");
        let mut extended = std::fs::read(&empty_path).unwrap();
        extended.extend_from_slice(&[0xde, 0xad, 0xbe, 0xef]);
        std::fs::write(&extended_path, &extended).unwrap();
        {
            let cache = VulkanPipelineCache::open_at(&device, &info, extended_path.clone());
            assert!(
                !cache.stats().loaded_from_disk,
                "extended cache file must be discarded"
            );
            assert!(!extended_path.exists());
            let _cp = create_test_compute_pipeline(&device, &cache);
            assert!(cache.flush());
            let repaired = std::fs::read(&extended_path).unwrap();
            assert!(looks_like_wgpu_cache(&repaired));
        }
    }
}
