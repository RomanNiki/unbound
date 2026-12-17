#![recursion_limit = "256"]
//! Shared `wgpu` + `CommandStream` (`RenderProtocol`) Unity renderer for Desktop, Android, and iOS.
//!
//! With `default-features = false`, this crate exports only the lightweight command stream protocol
//! ([`protocol`], [`commands`], [`stats`]) with zero `wgpu` or shader-compiler dependencies.
//!
//! With `features = ["gpu"]` (mobile runtime builds), it adds the full `wgpu` rendering engine
//! ([`backend`], [`compiled`], [`device`], [`dots`], [`executor`], [`mipmaps`], [`pipelines`],
//! [`resources`], [`surface`]) powered by host-precompiled `shaders.ushader` bundles
//! (`unbound_shaders::bundle::PrecompiledShaderBundle`) with zero `winit` and zero on-device
//! `shaderc`/`naga` dependencies.
//!
//! With default features (`["gpu", "runtime-shader-compile", "desktop"]`), it also enables
//! on-the-fly HLSL/ShaderLab compilation and desktop native plugin/interop hooks.

pub mod async_shader_config;
pub mod commands;
pub mod frame_debugger;
pub mod protocol;
pub use unbound_graphics::stage_profile;
pub mod stats;

const FORCED_MT_UNSET: u8 = 0;
const FORCED_MT_FALSE: u8 = 1;
const FORCED_MT_TRUE: u8 = 2;

static FORCED_MULTITHREADED: std::sync::atomic::AtomicU8 =
    std::sync::atomic::AtomicU8::new(FORCED_MT_UNSET);

/// Records whether `-force-gfx-mt` forced multithreaded rendering for this process.
///
/// Must be called at startup before plugin interfaces are published or a `GpuBackend` handles
/// plugin work.
pub fn set_forced_multithreading(enabled: bool) {
    let value = if enabled {
        FORCED_MT_TRUE
    } else {
        FORCED_MT_FALSE
    };
    FORCED_MULTITHREADED.store(value, std::sync::atomic::Ordering::Release);
}

/// Returns the process-wide forced multithreading setting, or `None` if not explicitly set.
pub fn forced_multithreading() -> Option<bool> {
    match FORCED_MULTITHREADED.load(std::sync::atomic::Ordering::Acquire) {
        FORCED_MT_FALSE => Some(false),
        FORCED_MT_TRUE => Some(true),
        _ => None,
    }
}

#[cfg(test)]
pub(crate) fn clear_forced_multithreading_for_test() {
    FORCED_MULTITHREADED.store(FORCED_MT_UNSET, std::sync::atomic::Ordering::Release);
}

pub use stats::RenderStats;
pub use unbound_shaders::{materials, shaderlab};

#[cfg(feature = "gpu")]
pub mod async_shader;
#[cfg(feature = "gpu")]
pub mod backend;
#[cfg(feature = "gpu")]
pub mod compiled;
#[cfg(feature = "gpu")]
pub mod device;
#[cfg(feature = "gpu")]
pub mod dots;
#[cfg(feature = "gpu")]
pub mod executor;
pub mod ffi;
#[cfg(all(
    test,
    feature = "desktop",
    feature = "runtime-shader-compile",
    target_os = "linux"
))]
mod gl_backend_tests;
#[cfg(feature = "gpu")]
pub mod gl_interop;
#[cfg(all(test, feature = "desktop", feature = "runtime-shader-compile"))]
mod layout_gpu_tests;
#[cfg(all(test, feature = "desktop", feature = "runtime-shader-compile"))]
mod metal_cb_tests;
#[cfg(all(feature = "desktop", target_os = "macos"))]
pub mod metal_pso_cache;
#[cfg(feature = "gpu")]
pub mod mipmaps;
#[cfg(feature = "gpu")]
pub mod pipelines;
#[cfg(feature = "gpu")]
pub mod resources;
#[cfg(feature = "gpu")]
pub mod surface;
#[cfg(feature = "gpu")]
pub mod vulkan_pipeline_cache;

#[cfg(all(test, feature = "gpu"))]
pub(crate) fn gpu_test_lock() -> std::sync::MutexGuard<'static, ()> {
    static LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
    LOCK.lock().unwrap_or_else(|e| e.into_inner())
}

/// GPU capabilities discovered when creating [`device::RenderResources`], published to the host
/// runtime (`unbound-runtime` on desktop, or mobile hosts on Android/iOS).
#[cfg(feature = "gpu")]
#[derive(Clone, Copy, Debug)]
pub struct GpuCapabilities {
    pub bc7: bool,
    pub geometry_shaders: bool,
    pub tessellation_shaders: bool,
    pub conservative_raster: bool,
    pub astc: bool,
    pub etc2: bool,
    /// Effective simultaneous RGBA color render target count bounded by both
    /// `max_color_attachments` and `max_color_attachment_bytes_per_sample / 8`.
    pub max_color_targets: u32,
    /// Bitmask of supported MSAA sample counts (`1 | 2 | 4 | 8`) across standard color and depth
    /// render-target formats (`0` when not populated from a live adapter).
    pub msaa_sample_mask: u8,
}

#[cfg(feature = "gpu")]
impl Default for GpuCapabilities {
    fn default() -> Self {
        Self {
            bc7: false,
            geometry_shaders: false,
            tessellation_shaders: false,
            conservative_raster: false,
            astc: false,
            etc2: false,
            max_color_targets: 8,
            msaa_sample_mask: 0,
        }
    }
}

#[cfg(feature = "gpu")]
impl GpuCapabilities {
    pub fn from_device(device: &wgpu::Device) -> Self {
        let features = device.features();
        let limits = device.limits();
        let max_color_targets = (limits.max_color_attachment_bytes_per_sample / 8)
            .min(limits.max_color_attachments)
            .clamp(1, 8);
        Self {
            bc7: features.contains(wgpu::Features::TEXTURE_COMPRESSION_BC),
            geometry_shaders: device.supports_native_geometry_shaders(),
            tessellation_shaders: device.supports_native_tessellation_shaders(),
            conservative_raster: features.contains(wgpu::Features::CONSERVATIVE_RASTERIZATION),
            astc: features.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC),
            etc2: features.contains(wgpu::Features::TEXTURE_COMPRESSION_ETC2),
            max_color_targets,
            msaa_sample_mask: 0,
        }
    }

    /// Encodes GPU capability flags for `NativeApi::gpu_shader_caps`:
    /// - bit 31: capabilities populated by a live renderer
    /// - bit 0: geometry shaders
    /// - bit 1: tessellation shaders
    /// - bit 2: conservative rasterization
    /// - bits 16..=19: effective simultaneous color render target count (`1..=8`)
    /// - bits 20..=23: supported MSAA sample count mask (`1 | 2 | 4 | 8`, `0` = unspecified)
    pub fn encode_shader_caps(self) -> u32 {
        let mut bits = 1u32 << 31;
        if self.geometry_shaders {
            bits |= 1 << 0;
        }
        if self.tessellation_shaders {
            bits |= 1 << 1;
        }
        if self.conservative_raster {
            bits |= 1 << 2;
        }
        bits |= (self.max_color_targets.clamp(1, 8) & 0xF) << 16;
        bits |= u32::from(self.msaa_sample_mask & 0xF) << 20;
        bits
    }
}

/// Installs [`executor::UnityRenderer`] on `backend` using `resources`, initializing format
/// capabilities and returning the discovered [`GpuCapabilities`].
#[cfg(feature = "gpu")]
#[allow(clippy::too_many_arguments)]
pub fn install_unity_renderer(
    resources: &device::RenderResources,
    backend: &std::sync::Arc<backend::GpuBackend>,
    shader_roots: &[std::path::PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    precompiled: Option<std::sync::Arc<unbound_shaders::bundle::PrecompiledShaderIndex>>,
    latest: std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
    viewport_slots: Option<(
        std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
        std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
    )>,
    metal_packed_measured: bool,
) -> GpuCapabilities {
    install_unity_renderer_with_preview(
        resources,
        backend,
        shader_roots,
        shader_compiler,
        precompiled,
        latest,
        viewport_slots,
        None,
        metal_packed_measured,
    )
}

/// Like [`install_unity_renderer`], also attaching an optional native GPU preview texture slot for
/// the Editor Asset Preview Pane.
#[cfg(feature = "gpu")]
#[allow(clippy::too_many_arguments)]
pub fn install_unity_renderer_with_preview(
    resources: &device::RenderResources,
    backend: &std::sync::Arc<backend::GpuBackend>,
    shader_roots: &[std::path::PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    precompiled: Option<std::sync::Arc<unbound_shaders::bundle::PrecompiledShaderIndex>>,
    latest: std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
    viewport_slots: Option<(
        std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
        std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
    )>,
    preview_slot: Option<
        std::sync::Arc<std::sync::Mutex<Option<executor::PublishedPreviewTexture>>>,
    >,
    metal_packed_measured: bool,
) -> GpuCapabilities {
    install_unity_renderer_with_editor_slots(
        resources,
        backend,
        shader_roots,
        shader_compiler,
        precompiled,
        latest,
        viewport_slots,
        preview_slot,
        None,
        metal_packed_measured,
    )
}

#[cfg(feature = "gpu")]
#[allow(clippy::too_many_arguments)]
pub fn install_unity_renderer_with_editor_slots(
    resources: &device::RenderResources,
    backend: &std::sync::Arc<backend::GpuBackend>,
    shader_roots: &[std::path::PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    precompiled: Option<std::sync::Arc<unbound_shaders::bundle::PrecompiledShaderIndex>>,
    latest: std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
    viewport_slots: Option<(
        std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
        std::sync::Arc<std::sync::Mutex<Option<executor::Presented>>>,
    )>,
    preview_slot: Option<
        std::sync::Arc<std::sync::Mutex<Option<executor::PublishedPreviewTexture>>>,
    >,
    thumbnail_slot: Option<
        std::sync::Arc<std::sync::Mutex<Vec<executor::PublishedPreviewTexture>>>,
    >,
    metal_packed_measured: bool,
) -> GpuCapabilities {
    let resolver = backend.take_resolver(shader_roots);
    let mut caps = GpuCapabilities::from_device(&resources.device);
    let norm_caps = resources::NormFormatCaps::query_with_swizzle(
        &resources.adapter,
        resources.device.features(),
        resources.device.supports_texture_view_swizzle(),
    );
    caps.msaa_sample_mask = norm_caps.msaa_sample_mask;
    resources::set_norm_format_caps(norm_caps);
    let gfx_device = unbound_graphics::current_device();
    let conventions = device::DeviceConventions::of(gfx_device).with_metal_measured(
        gfx_device,
        metal_packed_measured,
        resources.device.supports_metal_packed_formats(),
    );
    let rendering_measured = backend.rendering_measured();
    let mut programs = compiled::CompiledPrograms::new(shader_compiler)
        .with_pipeline_cache(resources.pipeline_cache.clone())
        .with_worker_gpu_create(resources.adapter.get_info().backend != wgpu::Backend::Gl);
    if let Some(bundle) = precompiled {
        programs = programs.with_precompiled(bundle);
    }
    let mut renderer = executor::UnityRenderer::new(
        resources.adapter.clone(),
        resources.device.clone(),
        resources.queue.clone(),
        resolver,
        programs,
        latest,
        conventions,
        rendering_measured,
        resources.pipeline_cache.clone(),
    );
    if let Some((scene_slot, game_slot)) = viewport_slots {
        renderer = renderer.with_viewport_slots(scene_slot, game_slot);
    }
    if let Some(preview_slot) = preview_slot {
        renderer = renderer.with_preview_slot(preview_slot);
    }
    if let Some(thumbnail_slot) = thumbnail_slot {
        renderer = renderer.with_thumbnail_slot(thumbnail_slot);
    }
    backend.install(renderer);
    caps
}

#[cfg(all(test, feature = "gpu"))]
mod gpu_caps_tests {
    use super::GpuCapabilities;

    #[test]
    fn gpu_capabilities_encode_shader_caps_packs_flags_and_mrt_limit() {
        let low_mrt = GpuCapabilities {
            geometry_shaders: false,
            tessellation_shaders: true,
            conservative_raster: false,
            max_color_targets: 4,
            msaa_sample_mask: 1 | 4,
            ..Default::default()
        };
        let encoded = low_mrt.encode_shader_caps();
        assert_ne!(encoded & (1u32 << 31), 0, "ready bit must be set");
        assert_eq!(encoded & (1u32 << 0), 0);
        assert_ne!(encoded & (1u32 << 1), 0);
        assert_eq!(encoded & (1u32 << 2), 0);
        assert_eq!((encoded >> 16) & 0xF, 4);
        assert_eq!((encoded >> 20) & 0xF, 1 | 4);

        let no_msaa = GpuCapabilities {
            msaa_sample_mask: 1,
            ..Default::default()
        };
        assert_eq!((no_msaa.encode_shader_caps() >> 20) & 0xF, 1);

        let clamped_low = GpuCapabilities {
            max_color_targets: 0,
            ..Default::default()
        };
        assert_eq!((clamped_low.encode_shader_caps() >> 16) & 0xF, 1);

        let clamped_high = GpuCapabilities {
            max_color_targets: 16,
            ..Default::default()
        };
        assert_eq!((clamped_high.encode_shader_caps() >> 16) & 0xF, 8);
    }
}
