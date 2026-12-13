//! Persistent macOS Metal PSO binary archive configuration and cache-key isolation.
//!
//! Stores sharded `MTLBinaryArchive` files under one isolated directory per
//! `(format_version, device_name, os_build, msl_version, arch, disk_lib_cache)` inside the global
//! Unbound cache (`unbound_project::cache_root()/metal-pso-cache/`), so macOS / Metal driver
//! updates, different GPUs, or AIR library-cache modes never load incompatible compiled binaries.
use std::path::{Path, PathBuf};

use objc2_metal::MTLDevice as _;
use wgpu::hal::api::Metal;

/// Bump whenever the archive layout, keying policy, or MSL codegen contract changes.
pub const FORMAT_VERSION: u32 = 3;

/// Subdirectory under the global Unbound cache root holding persistent Metal binary archives.
const CACHE_SUBDIR: &str = "metal-pso-cache";

/// Complete compatibility key isolating one Metal binary archive store on disk.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CacheKey {
    pub format_version: u32,
    pub device_name: String,
    pub os_build: String,
    pub msl_version: u64,
    pub arch: &'static str,
    pub disk_lib_cache: bool,
}

impl CacheKey {
    /// Reads the live hardware/OS/MSL key from a `wgpu` Metal HAL device.
    pub fn from_hal_device(hal: &wgpu::hal::metal::Device) -> Self {
        let device_name = objc2::rc::autoreleasepool(|_| hal.raw_device().name().to_string());
        Self {
            format_version: FORMAT_VERSION,
            device_name,
            os_build: wgpu::hal::metal::Device::os_version_string(),
            msl_version: hal.msl_language_version_raw(),
            arch: std::env::consts::ARCH,
            disk_lib_cache: wgpu::hal::metal::Device::is_disk_library_cache_enabled(),
        }
    }
}

/// Whether the persistent Metal PSO binary archive is enabled for this process.
/// Defaults to enabled; set `UNBOUND_METAL_PSO_CACHE=0` or `false` to disable.
pub fn is_enabled() -> bool {
    match std::env::var("UNBOUND_METAL_PSO_CACHE") {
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

/// Deterministic 128-bit dual-lane FNV-1a / FNV-1 digest with explicit length-prefixed framing.
fn key_digest_hex(key: &CacheKey) -> String {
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

    feed(&key.format_version.to_le_bytes());
    feed(key.device_name.as_bytes());
    feed(key.os_build.as_bytes());
    feed(&key.msl_version.to_le_bytes());
    feed(key.arch.as_bytes());
    feed(&[u8::from(key.disk_lib_cache)]);

    format!("{a:016x}{b:016x}")
}

/// Computes the isolated on-disk binary archive directory under `cache_root` for `key`.
pub fn archive_dir_for(cache_root: &Path, key: &CacheKey) -> PathBuf {
    let dev = sanitize_segment(&key.device_name, 24);
    let os = sanitize_segment(&key.os_build, 24);
    let digest = key_digest_hex(key);
    cache_root.join(CACHE_SUBDIR).join(format!(
        "pso-v{}-{}-{}-{}",
        key.format_version, dev, os, digest
    ))
}

/// Attaches the persistent `MTLBinaryArchive` store to `device` if running on Metal and enabled.
pub fn configure_device(device: &wgpu::Device) {
    let Some(hal) = (unsafe { device.as_hal::<Metal>() }) else {
        return;
    };
    if !is_enabled() {
        hal.set_library_cache_enabled(false);
        tracing::debug!("Metal PSO binary archive disabled by UNBOUND_METAL_PSO_CACHE");
        return;
    }
    let key = CacheKey::from_hal_device(&hal);
    let dir = archive_dir_for(&unbound_project::cache_root(), &key);
    match hal.configure_binary_archive(dir.clone()) {
        Ok(loaded_shards) => {
            tracing::info!(
                "Metal PSO binary archive {} at {} (shards={}, device={}, os={}, msl=0x{:x})",
                if loaded_shards > 0 {
                    "loaded"
                } else {
                    "initialized"
                },
                dir.display(),
                loaded_shards,
                key.device_name,
                key.os_build,
                key.msl_version,
            );
        }
        Err(err) => {
            tracing::warn!(
                "Metal PSO binary archive disabled after init error at {}: {err}",
                dir.display()
            );
        }
    }
}

/// Synchronously flushes any newly compiled PSOs in `device`'s binary archive to disk without
/// emitting the shutdown summary log (safe for repeated/drop follow-up flushes).
pub fn flush_device_quiet(device: &wgpu::Device) {
    let Some(hal) = (unsafe { device.as_hal::<Metal>() }) else {
        return;
    };
    if let Err(err) = hal.flush_binary_archive() {
        tracing::warn!("failed to flush Metal PSO binary archive: {err}");
    }
}

/// Synchronously flushes any newly compiled PSOs in `device`'s binary archive to disk and
/// logs a summary of pipeline/library cache activity.
pub fn flush_device(device: &wgpu::Device) {
    let Some(hal) = (unsafe { device.as_hal::<Metal>() }) else {
        return;
    };
    if let Err(err) = hal.flush_binary_archive() {
        tracing::warn!("failed to flush Metal PSO binary archive: {err}");
    }
    let s = hal.pipeline_cache_stats();
    if s.render_pso_hits + s.render_pso_misses + s.compute_pso_hits + s.compute_pso_misses > 0
        || s.library_hits + s.library_misses > 0
    {
        tracing::info!(
            "Metal PSO cache summary: archive_enabled={} loaded_shards={} render_pso={}/{} hits ({:.1}ms) compute_pso={}/{} hits ({:.1}ms) msl_lib={}/{} hits ({:.1}ms) archive_adds={} add_errs={} flushes={}",
            s.binary_archive_enabled,
            s.binary_archive_loaded_shards,
            s.render_pso_hits,
            s.render_pso_hits + s.render_pso_misses,
            s.render_pso_compile_ns as f64 / 1_000_000.0,
            s.compute_pso_hits,
            s.compute_pso_hits + s.compute_pso_misses,
            s.compute_pso_compile_ns as f64 / 1_000_000.0,
            s.library_hits,
            s.library_hits + s.library_misses,
            s.library_compile_ns as f64 / 1_000_000.0,
            s.archive_additions,
            s.archive_add_errors,
            s.archive_flushes,
        );
    }
    if let Some(profile) = hal.pipeline_cache_profile_summary() {
        tracing::info!("{profile}");
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::device::block_on;
    use crate::gpu_test_lock;
    use std::sync::atomic::{AtomicU64, Ordering};

    static TEST_DIR_SEQ: AtomicU64 = AtomicU64::new(0);

    struct TempDir(PathBuf);

    impl TempDir {
        fn new(label: &str) -> Self {
            let seq = TEST_DIR_SEQ.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!(
                "unbound-metal-pso-test-{}-{}-{}",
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

    fn new_metal_device() -> wgpu::Device {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::METAL,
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
        .expect("Metal adapter available on macOS");
        let (device, _queue) = block_on(adapter.request_device(&wgpu::DeviceDescriptor {
            label: Some("metal-pso-cache-test"),
            required_features: wgpu::Features::empty(),
            required_limits: adapter.limits(),
            experimental_features: wgpu::ExperimentalFeatures::disabled(),
            memory_hints: wgpu::MemoryHints::MemoryUsage,
            trace: wgpu::Trace::Off,
        }))
        .expect("create Metal device");
        device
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
        module: &wgpu::ShaderModule,
        layout: &wgpu::PipelineLayout,
        blend: Option<wgpu::BlendState>,
        write_mask: wgpu::ColorWrites,
    ) -> wgpu::RenderPipeline {
        device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("pso-cache-test-render"),
            layout: Some(layout),
            vertex: wgpu::VertexState {
                module,
                entry_point: Some("vs_main"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            fragment: Some(wgpu::FragmentState {
                module,
                entry_point: Some("fs_main"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format: wgpu::TextureFormat::Rgba8Unorm,
                    blend,
                    write_mask,
                })],
            }),
            multiview_mask: None,
            cache: None,
        })
    }

    fn create_test_compute_pipeline(device: &wgpu::Device) -> wgpu::ComputePipeline {
        let bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("pso-cache-test-compute-bgl"),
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
            label: Some("pso-cache-test-compute-layout"),
            bind_group_layouts: &[Some(&bgl)],
            immediate_size: 0,
        });
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("pso-cache-test-compute"),
            source: wgpu::ShaderSource::Wgsl(TEST_COMPUTE_WGSL.into()),
        });
        device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
            label: Some("pso-cache-test-compute"),
            layout: Some(&layout),
            module: &module,
            entry_point: Some("cs_main"),
            compilation_options: Default::default(),
            cache: None,
        })
    }

    fn list_shards(dir: &Path) -> Vec<PathBuf> {
        std::fs::read_dir(dir)
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.path())
            .filter(|p| p.extension().and_then(|e| e.to_str()) == Some("binarchive"))
            .collect()
    }

    #[test]
    fn cache_key_isolates_device_os_format_and_msl() {
        let root = Path::new("/tmp/unbound-cache-test");
        let base = CacheKey {
            format_version: FORMAT_VERSION,
            device_name: "Apple M2 Pro".into(),
            os_build: "Version 26.6.2 (Build 25G83)".into(),
            msl_version: 0x30200,
            arch: "aarch64",
            disk_lib_cache: false,
        };
        let base_dir = archive_dir_for(root, &base);
        assert!(base_dir.starts_with(root.join(CACHE_SUBDIR)));

        let diff_device = CacheKey {
            device_name: "Apple M3 Max".into(),
            ..base.clone()
        };
        let diff_os = CacheKey {
            os_build: "Version 26.7.0 (Build 25H10)".into(),
            ..base.clone()
        };
        let diff_ver = CacheKey {
            format_version: FORMAT_VERSION + 1,
            ..base.clone()
        };
        let diff_msl = CacheKey {
            msl_version: 0x40000,
            ..base.clone()
        };
        let diff_arch = CacheKey {
            arch: "x86_64",
            ..base.clone()
        };
        let diff_lib_cache = CacheKey {
            disk_lib_cache: true,
            ..base.clone()
        };

        assert_ne!(base_dir, archive_dir_for(root, &diff_device));
        assert_ne!(base_dir, archive_dir_for(root, &diff_os));
        assert_ne!(base_dir, archive_dir_for(root, &diff_ver));
        assert_ne!(base_dir, archive_dir_for(root, &diff_msl));
        assert_ne!(base_dir, archive_dir_for(root, &diff_arch));
        assert_ne!(base_dir, archive_dir_for(root, &diff_lib_cache));
        assert_eq!(base_dir, archive_dir_for(root, &base));
    }

    #[test]
    fn binary_archive_persists_across_shards_and_hits_render_and_compute_psos() {
        let _guard = gpu_test_lock();
        let tmp = TempDir::new("roundtrip");
        let archive_dir = tmp.0.join("nested").join("key-dir");

        // Device 1 (cold): misses on first compile, deduplicates MTLLibrary, writes shard 1.
        {
            let device = new_metal_device();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            let loaded = hal
                .configure_binary_archive(archive_dir.clone())
                .expect("configure fresh archive");
            assert_eq!(loaded, 0, "fresh archive dir should have 0 shards");
            let before = hal.pipeline_cache_stats();

            let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
                label: Some("pso-cache-test-render"),
                source: wgpu::ShaderSource::Wgsl(TEST_RENDER_WGSL.into()),
            });
            let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
                label: Some("pso-cache-test-render-layout"),
                bind_group_layouts: &[],
                immediate_size: 0,
            });
            let _rp1 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                None,
                wgpu::ColorWrites::ALL,
            );
            let _rp2 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                Some(wgpu::BlendState::ALPHA_BLENDING),
                wgpu::ColorWrites::ALL,
            );
            let _cp = create_test_compute_pipeline(&device);

            assert!(hal.flush_binary_archive().expect("flush shard 1"));
            assert!(
                !hal.flush_binary_archive().expect("second flush"),
                "clean write archive should not write another shard"
            );

            let shards = list_shards(&archive_dir);
            assert_eq!(shards.len(), 1);
            assert!(std::fs::metadata(&shards[0]).unwrap().len() > 0);
            let tmp_files: Vec<_> = std::fs::read_dir(&archive_dir)
                .unwrap()
                .filter_map(|e| e.ok())
                .filter(|e| e.file_name().to_string_lossy().ends_with(".tmp"))
                .collect();
            assert!(tmp_files.is_empty(), "no stray temp files should remain");

            let stats = hal.pipeline_cache_stats();
            assert!(stats.binary_archive_enabled);
            assert_eq!(stats.binary_archive_loaded_shards, 0);
            assert_eq!(stats.render_pso_hits - before.render_pso_hits, 0);
            assert_eq!(stats.render_pso_misses - before.render_pso_misses, 2);
            assert_eq!(stats.compute_pso_hits - before.compute_pso_hits, 0);
            assert_eq!(stats.compute_pso_misses - before.compute_pso_misses, 1);
            assert_eq!(stats.archive_additions, 3);
            assert_eq!(stats.archive_flushes, 1);
            assert_eq!(stats.library_hits - before.library_hits, 2);
            assert_eq!(stats.library_misses - before.library_misses, 3);
            if !wgpu::hal::metal::Device::is_disk_library_cache_enabled() {
                assert_eq!(stats.library_disk_hits, 0);
                assert!(
                    !archive_dir.join("msl-lib-v1").exists(),
                    "default opt-out mode must not create offline msl-lib-v1 directory"
                );
            }
        }

        // Device 2 (warm + incremental miss): hits all 3 PSOs from shard 1, adds 1 new render
        // PSO, and writes shard 2 without losing shard 1!
        {
            let device = new_metal_device();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            let loaded = hal
                .configure_binary_archive(archive_dir.clone())
                .expect("load shard 1");
            assert_eq!(loaded, 1);
            let before = hal.pipeline_cache_stats();

            let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
                label: Some("pso-cache-test-render"),
                source: wgpu::ShaderSource::Wgsl(TEST_RENDER_WGSL.into()),
            });
            let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
                label: Some("pso-cache-test-render-layout"),
                bind_group_layouts: &[],
                immediate_size: 0,
            });
            let _rp1 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                None,
                wgpu::ColorWrites::ALL,
            );
            let _rp2 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                Some(wgpu::BlendState::ALPHA_BLENDING),
                wgpu::ColorWrites::ALL,
            );
            let _cp = create_test_compute_pipeline(&device);
            // New variant (different color write mask) misses and lands in shard 2.
            let _rp3 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                None,
                wgpu::ColorWrites::RED,
            );

            assert!(hal.flush_binary_archive().expect("flush shard 2"));
            assert_eq!(list_shards(&archive_dir).len(), 2);

            let stats = hal.pipeline_cache_stats();
            assert_eq!(stats.binary_archive_loaded_shards, 1);
            assert_eq!(stats.render_pso_hits - before.render_pso_hits, 2);
            assert_eq!(stats.render_pso_misses - before.render_pso_misses, 1);
            assert_eq!(stats.compute_pso_hits - before.compute_pso_hits, 1);
            assert_eq!(stats.compute_pso_misses - before.compute_pso_misses, 0);
            assert_eq!(stats.archive_additions, 1);
            assert_eq!(stats.archive_flushes, 1);
        }

        // Device 3 (warm across both shards): hits ALL 3 render PSOs + 1 compute PSO!
        {
            let device = new_metal_device();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            let loaded = hal
                .configure_binary_archive(archive_dir.clone())
                .expect("load shards 1 and 2");
            assert_eq!(loaded, 2);
            let before = hal.pipeline_cache_stats();

            let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
                label: Some("pso-cache-test-render"),
                source: wgpu::ShaderSource::Wgsl(TEST_RENDER_WGSL.into()),
            });
            let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
                label: Some("pso-cache-test-render-layout"),
                bind_group_layouts: &[],
                immediate_size: 0,
            });
            let _rp1 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                None,
                wgpu::ColorWrites::ALL,
            );
            let _rp2 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                Some(wgpu::BlendState::ALPHA_BLENDING),
                wgpu::ColorWrites::ALL,
            );
            let _rp3 = create_test_render_pipeline(
                &device,
                &module,
                &layout,
                None,
                wgpu::ColorWrites::RED,
            );
            let _cp = create_test_compute_pipeline(&device);

            let stats = hal.pipeline_cache_stats();
            assert_eq!(stats.render_pso_hits - before.render_pso_hits, 3);
            assert_eq!(stats.render_pso_misses - before.render_pso_misses, 0);
            assert_eq!(stats.compute_pso_hits - before.compute_pso_hits, 1);
            assert_eq!(stats.compute_pso_misses - before.compute_pso_misses, 0);
            assert!(!hal.flush_binary_archive().expect("clean device 3 flush"));
        }
    }

    #[test]
    fn corrupt_archive_shard_is_removed_and_recovers_cleanly() {
        let _guard = gpu_test_lock();
        let tmp = TempDir::new("corrupt");
        let archive_dir = tmp.0.join("corrupt-dir");
        std::fs::create_dir_all(&archive_dir).unwrap();
        let corrupt_shard = archive_dir.join("corrupt.binarchive");
        std::fs::write(&corrupt_shard, b"corrupt-metal-binary-archive-payload").unwrap();

        {
            let device = new_metal_device();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            let loaded = hal
                .configure_binary_archive(archive_dir.clone())
                .expect("recover from corrupt shard");
            assert_eq!(loaded, 0, "corrupt shard must be ignored and removed");
            assert!(!corrupt_shard.exists(), "corrupt shard should be deleted");

            let _cp = create_test_compute_pipeline(&device);
            assert!(hal.flush_binary_archive().expect("flush rebuilt shard"));
        }

        // Subsequent fresh device loads the newly flushed shard and hits.
        {
            let device = new_metal_device();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            let loaded = hal
                .configure_binary_archive(archive_dir.clone())
                .expect("load rebuilt shard");
            assert_eq!(loaded, 1);
            let before = hal.pipeline_cache_stats();

            let _cp = create_test_compute_pipeline(&device);
            let stats = hal.pipeline_cache_stats();
            assert_eq!(stats.compute_pso_hits - before.compute_pso_hits, 1);
            assert_eq!(stats.compute_pso_misses - before.compute_pso_misses, 0);
        }
    }

    #[test]
    fn unity_renderer_drop_persists_metal_pso_shards_and_warm_reloads() {
        let _guard = gpu_test_lock();
        let tmp = TempDir::new("unity-renderer-drop");
        let archive_dir = tmp.0.join("renderer-pso");

        let make_env = || {
            let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
                backends: wgpu::Backends::METAL,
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
            .expect("Metal adapter available on macOS");
            let (device, queue) = block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                label: Some("metal-pso-unity-renderer-test"),
                required_features: wgpu::Features::empty(),
                required_limits: adapter.limits(),
                experimental_features: wgpu::ExperimentalFeatures::disabled(),
                memory_hints: wgpu::MemoryHints::MemoryUsage,
                trace: wgpu::Trace::Off,
            }))
            .expect("create Metal device");
            (adapter, device, queue)
        };

        let run_viewport_clear = |renderer: &mut crate::executor::UnityRenderer| {
            use crate::commands::{self, Command, CommandBatch};
            let mut batch = CommandBatch::new();
            batch.push(Command::BeginFrame {
                screen_width: 64,
                screen_height: 64,
                color_space: 0,
                fixed_game_view: false,
            });
            batch.push(Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            });
            batch.push(Command::Viewport([0.0, 0.0, 0.5, 0.5]));
            batch.push(Command::Clear {
                flags: 1,
                color: [0.2, 0.4, 0.6, 1.0],
                depth: 1.0,
                stencil: 0,
            });
            batch.push(Command::EndFrame);
            renderer.execute(batch);
        };

        // Cold headless UnityRenderer: keep an extra `device` clone alive past `drop(renderer)`
        // (matching process-lifetime GpuBackend/gl_interop clones) so persistence MUST come from
        // `UnityRenderer::drop` rather than `wgpu_hal::metal::Device::drop`.
        {
            let (adapter, device, queue) = make_env();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            assert_eq!(
                hal.configure_binary_archive(archive_dir.clone())
                    .expect("configure cold archive"),
                0
            );
            let resolver =
                crate::materials::Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
            let compiled = crate::compiled::CompiledPrograms::new(None);
            let presented = std::sync::Arc::new(std::sync::Mutex::new(None));
            let conventions =
                crate::device::DeviceConventions::of(unbound_compat::GraphicsDevice::Metal);
            let mut renderer = crate::executor::UnityRenderer::new(
                adapter,
                device.clone(),
                queue,
                resolver,
                compiled,
                presented,
                conventions,
                true,
                None,
            );
            run_viewport_clear(&mut renderer);
            drop(renderer);

            let shards = list_shards(&archive_dir);
            assert!(
                !shards.is_empty(),
                "UnityRenderer::drop must persist Metal PSO binary archive shards even while device clones remain alive"
            );
            // Control: quiet follow-up flush with no new PSOs writes no extra shard.
            let count_before = shards.len();
            flush_device_quiet(&device);
            assert_eq!(list_shards(&archive_dir).len(), count_before);
        }

        // Warm headless UnityRenderer: reloads persisted shards (> 0) and hits the clear PSO.
        {
            let (adapter, device, queue) = make_env();
            let hal = unsafe { device.as_hal::<Metal>() }.expect("Metal HAL device");
            let loaded = hal
                .configure_binary_archive(archive_dir.clone())
                .expect("load persisted shards");
            assert!(
                loaded > 0,
                "warm run must reload persisted Metal PSO shards (got {loaded})"
            );
            let before = hal.pipeline_cache_stats();
            let resolver =
                crate::materials::Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
            let compiled = crate::compiled::CompiledPrograms::new(None);
            let presented = std::sync::Arc::new(std::sync::Mutex::new(None));
            let conventions =
                crate::device::DeviceConventions::of(unbound_compat::GraphicsDevice::Metal);
            let mut renderer = crate::executor::UnityRenderer::new(
                adapter,
                device.clone(),
                queue,
                resolver,
                compiled,
                presented,
                conventions,
                true,
                None,
            );
            run_viewport_clear(&mut renderer);
            let after = hal.pipeline_cache_stats();
            assert!(
                after.render_pso_hits > before.render_pso_hits,
                "warm headless UnityRenderer should hit persisted Metal PSO archive (hits {} -> {})",
                before.render_pso_hits,
                after.render_pso_hits
            );
            assert_eq!(
                after.render_pso_misses, before.render_pso_misses,
                "warm viewport clear should incur zero Metal PSO misses"
            );
            drop(renderer);
        }
    }
}
