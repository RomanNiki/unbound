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

pub mod commands;
pub mod protocol;
pub mod stats;

pub use stats::RenderStats;
pub use unbound_shaders::{materials, shaderlab};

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
#[cfg(feature = "gpu")]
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
#[derive(Clone, Copy, Debug, Default)]
pub struct GpuCapabilities {
    pub bc7: bool,
    pub geometry_shaders: bool,
    pub tessellation_shaders: bool,
    pub conservative_raster: bool,
    pub astc: bool,
    pub etc2: bool,
}

#[cfg(feature = "gpu")]
impl GpuCapabilities {
    pub fn from_device(device: &wgpu::Device) -> Self {
        let features = device.features();
        Self {
            bc7: features.contains(wgpu::Features::TEXTURE_COMPRESSION_BC),
            geometry_shaders: device.supports_native_geometry_shaders(),
            tessellation_shaders: device.supports_native_tessellation_shaders(),
            conservative_raster: features.contains(wgpu::Features::CONSERVATIVE_RASTERIZATION),
            astc: features.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC),
            etc2: features.contains(wgpu::Features::TEXTURE_COMPRESSION_ETC2),
        }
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
    let resolver = backend.take_resolver(shader_roots);
    let caps = GpuCapabilities::from_device(&resources.device);
    resources::set_norm_format_caps(resources::NormFormatCaps::query_with_swizzle(
        &resources.adapter,
        resources.device.features(),
        resources.device.supports_texture_view_swizzle(),
    ));
    let gfx_device = unbound_graphics::current_device();
    let conventions = device::DeviceConventions::of(gfx_device).with_metal_measured(
        gfx_device,
        metal_packed_measured,
        resources.device.supports_metal_packed_formats(),
    );
    let rendering_measured = backend.rendering_measured();
    let mut programs = compiled::CompiledPrograms::new(shader_compiler)
        .with_pipeline_cache(resources.pipeline_cache.clone());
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
    backend.install(renderer);
    caps
}
