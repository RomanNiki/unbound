//! The GPU backend that draws each graphics device (`unbound_compat::GraphicsDevice`), and the
//! device's conventions as the renderer applies them. Resolved once at startup.
use unbound_compat::GraphicsDevice;

/// Runs a `wgpu` future to completion on the current thread without a runtime dependency.
pub fn block_on<F: std::future::Future>(future: F) -> F::Output {
    use std::pin::pin;
    use std::sync::Arc;
    use std::task::{Context, Poll, Wake, Waker};
    use std::thread::{self, Thread};

    struct ThreadWaker(Thread);
    impl Wake for ThreadWaker {
        fn wake(self: Arc<Self>) {
            self.0.unpark();
        }
        fn wake_by_ref(self: &Arc<Self>) {
            self.0.unpark();
        }
    }

    let waker = Waker::from(Arc::new(ThreadWaker(thread::current())));
    let mut cx = Context::from_waker(&waker);
    let mut future = pin!(future);
    loop {
        match future.as_mut().poll(&mut cx) {
            Poll::Ready(output) => return output,
            Poll::Pending => thread::park(),
        }
    }
}

/// The wgpu backend that draws the device: OpenGL Core by wgpu's OpenGL backend (EGL; its
/// vendored changes are in vendor/wgpu-sampler/PATCHES.md), Vulkan by its Vulkan backend. macOS
/// has neither and draws with Metal.
pub fn backends(device: GraphicsDevice) -> wgpu::Backends {
    backends_on(device, unbound_compat::HostOs::current())
}

fn backends_on(device: GraphicsDevice, os: unbound_compat::HostOs) -> wgpu::Backends {
    match (device, os) {
        (GraphicsDevice::Metal, _) | (_, unbound_compat::HostOs::MacOs) => wgpu::Backends::METAL,
        (device, os) if device.drawn_by_opengl(os) => wgpu::Backends::GL,
        (GraphicsDevice::OpenGLCore | GraphicsDevice::Vulkan, unbound_compat::HostOs::Linux) => {
            wgpu::Backends::VULKAN
        }
    }
}

/// What the renderer needs of a backend beyond WebGPU's downlevel defaults: compute programs and
/// views of a texture in another format (sRGB and linear views of one texture).
const REQUIRED: wgpu::DownlevelFlags =
    wgpu::DownlevelFlags::COMPUTE_SHADERS.union(wgpu::DownlevelFlags::VIEW_FORMATS);

/// The GPU objects created once at startup for the window renderer.
#[derive(Clone)]
pub struct RenderResources {
    pub device: wgpu::Device,
    pub queue: wgpu::Queue,
    pub adapter_info: wgpu::AdapterInfo,
    pub adapter: wgpu::Adapter,
    pub instance: wgpu::Instance,
    pub pipeline_cache: Option<std::sync::Arc<crate::vulkan_pipeline_cache::VulkanPipelineCache>>,
}

/// The renderer's GPU device, made once by [`start`] before the game boots.
static STARTED: std::sync::Mutex<Option<RenderResources>> = std::sync::Mutex::new(None);

/// Whether `$DISPLAY` (its value) names an X11 display.
fn names_x11_display(display: Option<&std::ffi::OsStr>) -> bool {
    display.is_some_and(|name| !name.is_empty())
}

fn adapter_usable(adapter: &wgpu::Adapter) -> bool {
    adapter
        .get_downlevel_capabilities()
        .flags
        .contains(REQUIRED)
}

fn initialize_renderer(backends: wgpu::Backends) -> Option<RenderResources> {
    let stage = crate::stage_profile::StageSpan::begin();
    #[cfg_attr(debug_assertions, allow(unused_mut))]
    let mut flags = wgpu::InstanceFlags::default();
    #[cfg(not(debug_assertions))]
    if !backends.contains(wgpu::Backends::DX12) {
        flags.remove(wgpu::InstanceFlags::VALIDATION_INDIRECT_CALL);
    }
    let flags = flags.with_env();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends,
        flags,
        memory_budget_thresholds: wgpu::MemoryBudgetThresholds::default(),
        display: None,
        backend_options: wgpu::BackendOptions {
            gl: wgpu::GlBackendOptions {
                gles_minor_version: wgpu::Gles3MinorVersion::from_env().unwrap_or_default(),
                fence_behavior: wgpu::GlFenceBehavior::Normal,
                debug_fns: wgpu::GlDebugFns::Auto,
            },
            ..wgpu::BackendOptions::from_env_or_default()
        },
    });

    let force_fallback_adapter = std::env::var("WGPU_FORCE_FALLBACK_ADAPTER")
        .map_or(false, |v| !(v.is_empty() || v == "0" || v == "false"));
    let desired_adapter_name = std::env::var("WGPU_ADAPTER_NAME")
        .ok()
        .filter(|name| !name.is_empty())
        .map(|name| name.to_lowercase());

    let mut selected_adapter = if let Some(adapter_name) = desired_adapter_name {
        block_on(instance.enumerate_adapters(backends))
            .into_iter()
            .find(|adapter| {
                adapter
                    .get_info()
                    .name
                    .to_lowercase()
                    .contains(&adapter_name)
            })
    } else {
        None
    };

    if selected_adapter.is_none() {
        let power_preference =
            wgpu::PowerPreference::from_env().unwrap_or(wgpu::PowerPreference::HighPerformance);
        selected_adapter = block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference,
            compatible_surface: None,
            force_fallback_adapter,
            apply_limit_buckets: false,
        }))
        .ok();
    }

    let adapter = selected_adapter?;
    if !adapter_usable(&adapter) {
        return None;
    }

    let adapter_info = adapter.get_info();
    tracing::info!("{adapter_info:?}");
    if adapter_info.device_type == wgpu::DeviceType::Cpu {
        tracing::warn!(
            "the selected adapter uses software rendering and may be significantly slower"
        );
    }

    let features = safe_desktop_features(adapter.features(), adapter_info.device_type);
    let limits = adapter.limits();

    let (device, queue) = match block_on(adapter.request_device(&wgpu::DeviceDescriptor {
        label: None,
        required_features: features,
        required_limits: limits,
        experimental_features: wgpu::ExperimentalFeatures::disabled(),
        // GPU memory in blocks sized to what is used, not the large blocks of the default
        // (`Performance`): avoids holding hundreds of megabytes of unused allocator block space.
        memory_hints: wgpu::MemoryHints::MemoryUsage,
        trace: wgpu::Trace::Off,
    })) {
        Ok(pair) => pair,
        Err(error) => {
            tracing::warn!(
                "failed to create wgpu device on {}: {error}",
                adapter_info.name
            );
            return None;
        }
    };

    #[cfg(all(feature = "desktop", target_os = "macos"))]
    crate::metal_pso_cache::configure_device(&device);
    let pipeline_cache =
        crate::vulkan_pipeline_cache::VulkanPipelineCache::open(&device, &adapter_info);

    tracing::debug!("configured wgpu adapter limits: {:#?}", device.limits());
    tracing::debug!("configured wgpu adapter features: {:#?}", device.features());

    stage.finish("gpu_device_init");
    Some(RenderResources {
        device,
        queue,
        adapter_info,
        adapter,
        instance,
        pipeline_cache,
    })
}

/// Desktop GPU features to request from `advertised`: preserves every standard and native
/// non-experimental feature while stripping `all_experimental_mask()` (ray tracing, mesh shaders,
/// cooperative matrices), which Unbound does not use and which cause Vulkan drivers to load large
/// optional runtimes (`libnvidia-rtcore`, `libcuda`) and allocate additional host memory. Also
/// strips `MAPPABLE_PRIMARY_BUFFERS` on discrete GPUs to avoid PCIe host-visible primary buffers.
pub fn safe_desktop_features(
    advertised: wgpu::Features,
    device_type: wgpu::DeviceType,
) -> wgpu::Features {
    let mut features = advertised.difference(wgpu::Features::all_experimental_mask());
    if device_type == wgpu::DeviceType::DiscreteGpu {
        // Avoid allocating GPU-visible primary buffers across PCIe on discrete GPUs.
        features.remove(wgpu::Features::MAPPABLE_PRIMARY_BUFFERS);
    }
    features
}

/// Optional GPU features safe to request on mobile adapters (Android Vulkan/GLES and iOS Metal)
/// when advertised by the adapter. Excludes desktop-only or driver-sensitive experimental features
/// such as `MAPPABLE_PRIMARY_BUFFERS`, ray tracing, and mesh shaders.
pub fn safe_mobile_features(advertised: wgpu::Features) -> wgpu::Features {
    let wanted = wgpu::Features::TEXTURE_COMPRESSION_ASTC
        | wgpu::Features::TEXTURE_COMPRESSION_ASTC_HDR
        | wgpu::Features::TEXTURE_COMPRESSION_ASTC_SLICED_3D
        | wgpu::Features::TEXTURE_COMPRESSION_ETC2
        | wgpu::Features::TEXTURE_COMPRESSION_BC
        | wgpu::Features::TEXTURE_COMPRESSION_BC_SLICED_3D
        | wgpu::Features::FLOAT32_FILTERABLE
        | wgpu::Features::DEPTH32FLOAT_STENCIL8
        | wgpu::Features::TEXTURE_FORMAT_16BIT_NORM
        | wgpu::Features::TEXTURE_ADAPTER_SPECIFIC_FORMAT_FEATURES
        | wgpu::Features::DEPTH_CLIP_CONTROL
        | wgpu::Features::POLYGON_MODE_LINE
        | wgpu::Features::POLYGON_MODE_POINT
        | wgpu::Features::CONSERVATIVE_RASTERIZATION
        | wgpu::Features::PIPELINE_CACHE
        | wgpu::Features::CLEAR_TEXTURE
        | wgpu::Features::ADDRESS_MODE_CLAMP_TO_BORDER
        | wgpu::Features::RG11B10UFLOAT_RENDERABLE
        | wgpu::Features::BGRA8UNORM_STORAGE
        | wgpu::Features::DUAL_SOURCE_BLENDING
        | wgpu::Features::TEXTURE_BINDING_ARRAY;
    advertised & wanted
}

/// Creates a `wgpu::Instance`, platform surface (`make_surface`), and mobile-safe GPU device/queue
/// for Android (`ANativeWindow`) or iOS (`CAMetalLayer`).
///
/// Queries the actual mobile adapter's limits and safe optional features (falling back cleanly to
/// minimal `wgpu::Features::empty()` if a mobile driver refuses an advertised feature) so absent
/// desktop features (`POLYGON_MODE_LINE`, `TEXTURE_COMPRESSION_BC`, `FLOAT32_FILTERABLE`, etc.)
/// never prevent startup.
pub fn initialize_mobile_surface_renderer<F>(
    backends: wgpu::Backends,
    make_surface: F,
    pipeline_cache_dir: Option<&std::path::Path>,
) -> anyhow::Result<(RenderResources, wgpu::Surface<'static>)>
where
    F: FnOnce(&wgpu::Instance) -> anyhow::Result<wgpu::Surface<'static>>,
{
    let mut flags = wgpu::InstanceFlags::empty();
    if cfg!(debug_assertions) {
        flags |= wgpu::InstanceFlags::VALIDATION;
    }
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends,
        flags,
        memory_budget_thresholds: wgpu::MemoryBudgetThresholds::default(),
        display: None,
        backend_options: wgpu::BackendOptions {
            gl: wgpu::GlBackendOptions {
                gles_minor_version: wgpu::Gles3MinorVersion::Automatic,
                fence_behavior: wgpu::GlFenceBehavior::Normal,
                debug_fns: wgpu::GlDebugFns::Auto,
            },
            ..Default::default()
        },
    });
    let surface = make_surface(&instance)?;
    let adapter = block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
        power_preference: wgpu::PowerPreference::HighPerformance,
        compatible_surface: Some(&surface),
        force_fallback_adapter: false,
        apply_limit_buckets: false,
    }))
    .map_err(|e| anyhow::anyhow!("no compatible mobile GPU adapter for {backends:?}: {e}"))?;

    let adapter_info = adapter.get_info();
    tracing::info!("mobile wgpu adapter: {adapter_info:?}");

    let limits = adapter.limits();
    let features = safe_mobile_features(adapter.features());
    let (device, queue) = match block_on(adapter.request_device(&wgpu::DeviceDescriptor {
        label: Some("unbound mobile device"),
        required_features: features,
        required_limits: limits.clone(),
        experimental_features: wgpu::ExperimentalFeatures::disabled(),
        memory_hints: wgpu::MemoryHints::MemoryUsage,
        trace: wgpu::Trace::Off,
    })) {
        Ok(pair) => pair,
        Err(first_err) => {
            tracing::warn!(
                "mobile request_device with safe features failed ({first_err}); retrying with empty features"
            );
            block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                label: Some("unbound mobile device (fallback)"),
                required_features: wgpu::Features::empty(),
                required_limits: limits,
                experimental_features: wgpu::ExperimentalFeatures::disabled(),
                memory_hints: wgpu::MemoryHints::MemoryUsage,
                trace: wgpu::Trace::Off,
            }))
            .map_err(|e| anyhow::anyhow!("mobile request_device failed: {e}"))?
        }
    };

    let pipeline_cache = pipeline_cache_dir.and_then(|dir| {
        if adapter_info.backend == wgpu::Backend::Vulkan
            && device.features().contains(wgpu::Features::PIPELINE_CACHE)
        {
            let path = dir.join("unbound-vulkan-pipeline.cache");
            Some(crate::vulkan_pipeline_cache::VulkanPipelineCache::open_at(
                &device,
                &adapter_info,
                path,
            ))
        } else {
            None
        }
    });

    let resources = RenderResources {
        device,
        queue,
        adapter_info,
        adapter,
        instance,
        pipeline_cache,
    };
    Ok((resources, surface))
}

/// Candidate wgpu backends to try for `device` on `os`.
///
/// On Windows, OpenGL Core (X11/EGL) is unavailable; Vulkan runs through wgpu's Vulkan backend
/// (`--force-vulkan` selects Vulkan strictly, `WGPU_BACKEND` overrides it, and otherwise Windows
/// tries Vulkan first and falls back to DX12 when no Vulkan adapter is usable).
fn candidate_backends(
    device: GraphicsDevice,
    os: unbound_compat::HostOs,
    is_windows: bool,
    forced: bool,
    env_override: Option<wgpu::Backends>,
) -> Vec<wgpu::Backends> {
    let primary = backends_on(device, os);
    if !is_windows {
        return vec![primary];
    }
    if primary == wgpu::Backends::GL {
        return Vec::new();
    }
    if let Some(explicit) = env_override {
        return vec![explicit];
    }
    if forced {
        vec![primary]
    } else {
        vec![wgpu::Backends::VULKAN, wgpu::Backends::DX12]
    }
}

/// Makes the device's GPU device, as the Editor makes its graphics device before Play mode (the
/// plugins loaded when the game boots find it); false when its backend has no adapter with what
/// the renderer needs, or no window system it presents to. The window's renderer takes it
/// ([`take_started`]).
pub fn start(device: GraphicsDevice) -> bool {
    start_with_forced(device, false)
}

/// [`start`], knowing whether `device` was explicitly forced on the command line (e.g.
/// `--force-vulkan`, which skips Windows' automatic DX12 fallback).
pub fn start_with_forced(device: GraphicsDevice, forced: bool) -> bool {
    let candidates = candidate_backends(
        device,
        unbound_compat::HostOs::current(),
        cfg!(windows),
        forced,
        wgpu::Backends::from_env(),
    );
    if candidates.is_empty() {
        return false;
    }
    let mut started = None;
    let mut used_backend = wgpu::Backends::empty();
    for backends in candidates {
        if backends == wgpu::Backends::GL
            && !names_x11_display(std::env::var_os("DISPLAY").as_deref())
        {
            // Its EGL display is X11's (below): without one it could draw but not present.
            tracing::warn!(
                "the {device} graphics device draws into an X11 window and $DISPLAY names no X11 \
                 display (under Wayland: Xwayland)"
            );
            return false;
        }
        if let Some(resources) = initialize_renderer(backends) {
            used_backend = backends;
            started = Some(resources);
            break;
        }
    }
    let Some(resources) = started else {
        return false;
    };
    if used_backend == wgpu::Backends::GL {
        // The OpenGL device draws into an X11 window, as the Linux Editor (an X11 application)
        // does: its EGL display is X11's (vendor/wgpu-sampler/PATCHES.md), and EGL presents to
        // windows of its display's window system only. winit takes Wayland where these name it.
        // SAFETY: once, at startup, before the window, the game and its runtime exist. Rust's
        // own reads of the environment are serialized with this; nothing else in the process
        // reads it at this point.
        unsafe {
            std::env::remove_var("WAYLAND_DISPLAY");
            std::env::remove_var("WAYLAND_SOCKET");
        }
    }
    crate::gl_interop::set_renderer(&resources.device);
    *STARTED.lock().unwrap_or_else(|e| e.into_inner()) = Some(resources);
    true
}

/// The GPU device [`start`] made for the run's device (made now when none was), or `None` when
/// its backend has no GPU that can draw it.
pub fn try_take_started(device: GraphicsDevice) -> Option<RenderResources> {
    let started = || STARTED.lock().unwrap_or_else(|e| e.into_inner()).take();
    started().or_else(|| {
        start(device);
        started()
    })
}

/// The GPU device [`start`] made for the run's device (made now when none was).
pub fn take_started(device: GraphicsDevice) -> RenderResources {
    try_take_started(device)
        .unwrap_or_else(|| panic!("the {device} graphics device has no GPU that can draw it"))
}

/// How the renderer draws for the device: Unity's GPU projection, depth direction and target
/// orientation (see `unbound_compat::Conventions`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct DeviceConventions {
    /// The screen's rows are stored top-down (Unity draws it with the projection unflipped);
    /// render textures stay bottom-up (drawn with the projection's y flipped).
    pub screen_top_down: bool,
    /// Depth 1 is near: depth tests, clears and biases are mirrored.
    pub reversed_z: bool,
    /// Clip depth from 0 to w: the GPU projection maps [-1, 1] there.
    pub clip_depth_zero_to_one: bool,
    /// Depth resolve selections for 1, 2, 4 and 8 samples, from the device profile.
    pub depth_resolve_samples: [u32; 4],
    /// Whether measured compute comparisons follow the texture-owned sampler state.
    pub compute_depth_sampler_state: bool,
    /// The screen's 8-bit color is stored blue first (`GraphicsDevice::screen_bgra`).
    pub screen_bgra: bool,
    /// Sampling applies `Texture.mipMapBias` (`GraphicsDevice::applies_mip_bias`).
    pub mip_bias: bool,
    /// Clears of packed targets round to their bits (`GraphicsDevice::packed_clears_round`).
    pub packed_clears_round: bool,
    /// Draws into packed targets round to their bits (`GraphicsDevice::packed_writes_round`).
    pub packed_writes_round: bool,
    /// A counter no dispatch has used is copied too (`GraphicsDevice::copies_unused_counters`).
    pub copies_unused_counters: bool,
    /// `SV_VertexID` counts from the draw's first vertex
    /// (`GraphicsDevice::vertex_id_from_draw_start`).
    pub vertex_id_from_draw_start: bool,
    /// An indirect draw's raw `SV_InstanceID` starts at `startInstance`
    /// (`GraphicsDevice::indirect_instance_id_from_start`).
    pub indirect_instance_id_from_start: bool,
    /// Copies between blue-first and red-first 8-bit textures copy the stored bytes
    /// (`GraphicsDevice::stores_bgra_blue_first`).
    pub bgra_copies_bytes: bool,
    /// Copies between `RG8_UNorm` and fallback `RGBA8_SRGB` (`R8G8_SRGB`) convert sRGB on the GPU
    /// (`GraphicsDevice::copies_rg8_srgb_converted`).
    pub rg8_srgb_copies_convert: bool,
    /// Native 16-bit packed Metal render targets (`MTLPixelFormatB5G6R5Unorm`, `A1BGR5Unorm`,
    /// `ABGR4Unorm`) with same-pass coalescing across `UpdateMaterial` (Metal 6000.0).
    pub native_metal_packed: bool,
    /// Integer render target clears truncate float color components instead of reinterpreting
    /// their IEEE-754 float bits (Metal 6000.0).
    pub integer_clear_truncates_float: bool,
}

impl DeviceConventions {
    pub fn depth_resolve_sample(&self, samples: u32) -> u32 {
        self.depth_resolve_samples[samples.max(1).min(8).trailing_zeros() as usize]
    }

    pub fn of(device: GraphicsDevice) -> Self {
        let c = device.conventions();
        Self {
            screen_top_down: c.uv_starts_at_top,
            reversed_z: c.reversed_z,
            clip_depth_zero_to_one: c.clip_depth_zero_to_one,
            depth_resolve_samples: [1, 2, 4, 8].map(|samples| device.depth_resolve_sample(samples)),
            compute_depth_sampler_state: device.compute_depth_sampler_state(),
            screen_bgra: device.screen_bgra(),
            mip_bias: device.applies_mip_bias(),
            packed_clears_round: device.packed_clears_round(),
            packed_writes_round: device.packed_writes_round(),
            copies_unused_counters: device.copies_unused_counters(),
            vertex_id_from_draw_start: device.vertex_id_from_draw_start(),
            indirect_instance_id_from_start: device.indirect_instance_id_from_start(),
            bgra_copies_bytes: device.stores_bgra_blue_first(),
            rg8_srgb_copies_convert: device.copies_rg8_srgb_converted(),
            native_metal_packed: false,
            integer_clear_truncates_float: false,
        }
    }

    /// Enables Metal 6000.0 measured native packed target storage and integer-clear float
    /// truncation when running on a measured Unity 6000.0 project and capable Metal device.
    pub fn with_metal_measured(
        mut self,
        device: GraphicsDevice,
        measured_6000_0: bool,
        supports_metal_packed: bool,
    ) -> Self {
        self.native_metal_packed =
            measured_6000_0 && device.native_packed_targets() && supports_metal_packed;
        self.integer_clear_truncates_float =
            measured_6000_0 && device.integer_clear_truncates_float();
        self
    }

    /// The format the screen's color is stored in.
    pub fn screen_format(&self) -> wgpu::TextureFormat {
        if self.screen_bgra {
            wgpu::TextureFormat::Bgra8Unorm
        } else {
            wgpu::TextureFormat::Rgba8Unorm
        }
    }
}

impl DeviceConventions {
    /// Whether draws into a target use Unity's flipped projection (render textures on a device
    /// whose UV starts at the top; never the screen).
    pub fn flips(&self, screen: bool) -> bool {
        self.screen_top_down && !screen
    }

    /// Whether the target's rows are stored top-down (the screen on such a device).
    pub fn top_down(&self, screen: bool) -> bool {
        self.screen_top_down && screen
    }

    /// `GL.GetGPUProjectionMatrix`: an OpenGL-convention projection (column-major) as the device
    /// draws with it. Depth from [-1, 1] to [0, 1] (reversed: 1 near), y negated when `flip`.
    /// Matches the Unity 6000.0.71f1 Editor on Vulkan to the bit for the measured perspective
    /// and orthographic matrices.
    pub fn gpu_projection(&self, proj: &[f32; 16], flip: bool) -> [f32; 16] {
        let mut m = *proj;
        if self.clip_depth_zero_to_one {
            let sign = if self.reversed_z { -0.5 } else { 0.5 };
            for column in 0..4 {
                let (z, w) = (proj[column * 4 + 2], proj[column * 4 + 3]);
                m[column * 4 + 2] = z * sign + w * 0.5;
            }
        }
        if flip {
            for column in 0..4 {
                m[column * 4 + 1] = -m[column * 4 + 1];
            }
        }
        m
    }

    /// Depth `d` as the device stores it (reversed: 1 - d).
    pub fn depth(&self, d: f32) -> f32 {
        if self.reversed_z { 1.0 - d } else { d }
    }
}

/// Unity's CompareFunction with its operands swapped (Less and Greater, LessEqual and
/// GreaterEqual trade places; the others stay).
pub fn mirror_compare(f: u8) -> u8 {
    match f {
        2 => 5,
        5 => 2,
        4 => 7,
        7 => 4,
        f => f,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Row-major text as the Editor prints a Matrix4x4, to column-major.
    fn columns(rows: [f32; 16]) -> [f32; 16] {
        let mut m = [0.0; 16];
        for r in 0..4 {
            for c in 0..4 {
                m[c * 4 + r] = rows[r * 4 + c];
            }
        }
        m
    }

    #[test]
    fn vulkan_gpu_projection_matches_the_editor() {
        // Matrix4x4.Perspective(60, 16/9, 0.3, 1000) and Ortho(-5, 5, -3, 3, 1, 11) through
        // GL.GetGPUProjectionMatrix on the 6000.0.71f1 Editor's Vulkan and OpenGL Core devices.
        let persp = columns([
            0.974278569,
            0.0,
            0.0,
            0.0,
            0.0,
            1.73205078,
            0.0,
            0.0,
            0.0,
            0.0,
            -1.0006001,
            -0.60018003,
            0.0,
            0.0,
            -1.0,
            0.0,
        ]);
        let ortho = columns([
            0.2,
            0.0,
            0.0,
            0.0,
            0.0,
            0.333333343,
            0.0,
            0.0,
            0.0,
            0.0,
            -0.2,
            -1.2,
            0.0,
            0.0,
            0.0,
            1.0,
        ]);
        let vulkan = DeviceConventions::of(GraphicsDevice::Vulkan);
        let gl = DeviceConventions::of(GraphicsDevice::OpenGLCore);
        assert_eq!(gl.gpu_projection(&persp, gl.flips(false)), persp);
        assert_eq!(
            vulkan.gpu_projection(&persp, vulkan.flips(true)),
            columns([
                0.974278569,
                0.0,
                0.0,
                0.0,
                0.0,
                1.73205078,
                0.0,
                0.0,
                0.0,
                0.0,
                0.000300049782,
                0.300090015,
                0.0,
                0.0,
                -1.0,
                0.0
            ])
        );
        assert_eq!(
            vulkan.gpu_projection(&ortho, vulkan.flips(false)),
            columns([
                0.2,
                0.0,
                0.0,
                0.0,
                0.0,
                -0.333333343,
                0.0,
                0.0,
                0.0,
                0.0,
                0.1,
                1.1,
                0.0,
                0.0,
                0.0,
                1.0
            ])
        );
        assert_eq!(vulkan.depth(1.0), 0.0);
        // The OpenGL device needs an X11 display to present to.
        use std::ffi::OsStr;
        assert!(names_x11_display(Some(OsStr::new(":0"))));
        assert!(!names_x11_display(Some(OsStr::new(""))));
        assert!(!names_x11_display(None));
        // Each device by its own backend on Linux (macOS: Metal, as before devices).
        use unbound_compat::HostOs;
        assert_eq!(
            backends_on(GraphicsDevice::OpenGLCore, HostOs::Linux),
            wgpu::Backends::GL
        );
        assert_eq!(
            backends_on(GraphicsDevice::Vulkan, HostOs::Linux),
            wgpu::Backends::VULKAN
        );
        assert_eq!(
            backends_on(GraphicsDevice::OpenGLCore, HostOs::MacOs),
            wgpu::Backends::METAL
        );
        // Windows skips X11 OpenGL Core, honours --force-vulkan / WGPU_BACKEND, and falls back to DX12.
        assert_eq!(
            candidate_backends(GraphicsDevice::OpenGLCore, HostOs::Linux, true, false, None),
            Vec::<wgpu::Backends>::new()
        );
        assert_eq!(
            candidate_backends(GraphicsDevice::Vulkan, HostOs::Linux, true, false, None),
            vec![wgpu::Backends::VULKAN, wgpu::Backends::DX12]
        );
        assert_eq!(
            candidate_backends(GraphicsDevice::Vulkan, HostOs::Linux, true, true, None),
            vec![wgpu::Backends::VULKAN]
        );
        assert_eq!(
            candidate_backends(
                GraphicsDevice::Vulkan,
                HostOs::Linux,
                true,
                false,
                Some(wgpu::Backends::DX12),
            ),
            vec![wgpu::Backends::DX12]
        );
        assert_eq!(mirror_compare(4), 7);
        assert_eq!(mirror_compare(8), 8);
    }

    #[test]
    fn metal_measured_conventions_gate_packed_and_integer_clears() {
        let metal_measured = DeviceConventions::of(GraphicsDevice::Metal).with_metal_measured(
            GraphicsDevice::Metal,
            true,
            true,
        );
        assert!(metal_measured.native_metal_packed);
        assert!(metal_measured.integer_clear_truncates_float);

        // Unmeasured release families keep portable 8-bit packed fallback and non-Metal integer clears.
        let metal_unmeasured = DeviceConventions::of(GraphicsDevice::Metal).with_metal_measured(
            GraphicsDevice::Metal,
            false,
            true,
        );
        assert!(!metal_unmeasured.native_metal_packed);
        assert!(!metal_unmeasured.integer_clear_truncates_float);

        // Hardware without format_b5 support disables native packed targets even when measured.
        let metal_no_b5 = DeviceConventions::of(GraphicsDevice::Metal).with_metal_measured(
            GraphicsDevice::Metal,
            true,
            false,
        );
        assert!(!metal_no_b5.native_metal_packed);
        assert!(metal_no_b5.integer_clear_truncates_float);

        // OpenGL Core and Vulkan never enable Metal-specific conventions.
        let gl = DeviceConventions::of(GraphicsDevice::OpenGLCore).with_metal_measured(
            GraphicsDevice::OpenGLCore,
            true,
            true,
        );
        assert!(!gl.native_metal_packed);
        assert!(!gl.integer_clear_truncates_float);
        let vk = DeviceConventions::of(GraphicsDevice::Vulkan).with_metal_measured(
            GraphicsDevice::Vulkan,
            true,
            true,
        );
        assert!(!vk.native_metal_packed);
        assert!(!vk.integer_clear_truncates_float);
    }

    #[test]
    fn safe_mobile_features_keeps_mobile_caps_and_excludes_desktop_experimental() {
        let advertised = wgpu::Features::TEXTURE_COMPRESSION_ASTC
            | wgpu::Features::TEXTURE_COMPRESSION_ETC2
            | wgpu::Features::FLOAT32_FILTERABLE
            | wgpu::Features::DEPTH32FLOAT_STENCIL8
            | wgpu::Features::MAPPABLE_PRIMARY_BUFFERS
            | wgpu::Features::EXPERIMENTAL_RAY_QUERY
            | wgpu::Features::EXPERIMENTAL_MESH_SHADER;
        let selected = safe_mobile_features(advertised);
        assert!(selected.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC));
        assert!(selected.contains(wgpu::Features::TEXTURE_COMPRESSION_ETC2));
        assert!(selected.contains(wgpu::Features::FLOAT32_FILTERABLE));
        assert!(selected.contains(wgpu::Features::DEPTH32FLOAT_STENCIL8));
        // Desktop-only / experimental features must never be requested on mobile adapters.
        assert!(!selected.contains(wgpu::Features::MAPPABLE_PRIMARY_BUFFERS));
        assert!(!selected.contains(wgpu::Features::EXPERIMENTAL_RAY_QUERY));
        assert!(!selected.contains(wgpu::Features::EXPERIMENTAL_MESH_SHADER));
        // Control: empty adapter features stay empty.
        assert_eq!(
            safe_mobile_features(wgpu::Features::empty()),
            wgpu::Features::empty()
        );
    }

    #[test]
    fn safe_desktop_features_excludes_experimental_and_discrete_mappable_primary() {
        let advertised = wgpu::Features::TEXTURE_COMPRESSION_BC
            | wgpu::Features::FLOAT32_FILTERABLE
            | wgpu::Features::DEPTH32FLOAT_STENCIL8
            | wgpu::Features::POLYGON_MODE_LINE
            | wgpu::Features::PIPELINE_CACHE
            | wgpu::Features::TIMESTAMP_QUERY
            | wgpu::Features::PASSTHROUGH_SHADERS
            | wgpu::Features::MAPPABLE_PRIMARY_BUFFERS
            | wgpu::Features::EXPERIMENTAL_RAY_QUERY
            | wgpu::Features::EXPERIMENTAL_RAY_TRACING_PIPELINES
            | wgpu::Features::EXPERIMENTAL_MESH_SHADER
            | wgpu::Features::EXPERIMENTAL_COOPERATIVE_MATRIX;

        let discrete = safe_desktop_features(advertised, wgpu::DeviceType::DiscreteGpu);
        assert!(discrete.contains(wgpu::Features::TEXTURE_COMPRESSION_BC));
        assert!(discrete.contains(wgpu::Features::FLOAT32_FILTERABLE));
        assert!(discrete.contains(wgpu::Features::DEPTH32FLOAT_STENCIL8));
        assert!(discrete.contains(wgpu::Features::POLYGON_MODE_LINE));
        assert!(discrete.contains(wgpu::Features::PIPELINE_CACHE));
        assert!(discrete.contains(wgpu::Features::TIMESTAMP_QUERY));
        assert!(discrete.contains(wgpu::Features::PASSTHROUGH_SHADERS));
        assert!(!discrete.contains(wgpu::Features::MAPPABLE_PRIMARY_BUFFERS));
        assert!(
            !discrete.intersects(wgpu::Features::all_experimental_mask()),
            "desktop device must not enable experimental features"
        );

        // Control: integrated GPUs keep MAPPABLE_PRIMARY_BUFFERS while still stripping experimental.
        let integrated = safe_desktop_features(advertised, wgpu::DeviceType::IntegratedGpu);
        assert!(integrated.contains(wgpu::Features::MAPPABLE_PRIMARY_BUFFERS));
        assert!(!integrated.intersects(wgpu::Features::all_experimental_mask()));
    }
}
