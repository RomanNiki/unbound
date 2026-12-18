//! Unified Android rendering runtime backed by `unbound-render` (`GpuBackend` + `UnityRenderer` +
//! `SurfacePresenter`) and host-precompiled `shaders.ushader` bundles on Vulkan / OpenGL ES 3.

use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

static GPU_SHADER_CAPS: AtomicU32 = AtomicU32::new(0);

use crate::managed_host::AndroidGpuIdentity;
use anyhow::Result;
use std::ffi::c_void;
use unbound_render::{
    ffi as render_ffi,
    protocol::{ExternalTextureInfo, MaterialPacket, MeshPacket, TexturePacket, owned},
};
use unbound_shaders::bundle::{PrecompiledShaderBundle, PrecompiledShaderIndex};

#[cfg(target_os = "android")]
use crate::asset_pack::AndroidPackManifest;
#[cfg(target_os = "android")]
use crate::plugins;
#[cfg(target_os = "android")]
use unbound_render::{
    backend::GpuBackend,
    device::RenderResources,
    executor::Presented,
    protocol::RenderBackend,
    surface::{PresentMode, SurfacePresenter},
};
#[cfg(target_os = "android")]
use winit::platform::android::activity::AndroidApp;
#[cfg(target_os = "android")]
use winit::window::Window;

#[derive(Default)]
struct PrecompiledHolder {
    shader_names: Vec<String>,
    precompiled: Option<Arc<PrecompiledShaderIndex>>,
}

static PRECOMPILED: OnceLock<Mutex<PrecompiledHolder>> = OnceLock::new();
static GPU_IDENTITY: OnceLock<Mutex<Option<AndroidGpuIdentity>>> = OnceLock::new();

fn precompiled_state() -> &'static Mutex<PrecompiledHolder> {
    PRECOMPILED.get_or_init(|| Mutex::new(PrecompiledHolder::default()))
}

fn gpu_identity_slot() -> &'static Mutex<Option<AndroidGpuIdentity>> {
    GPU_IDENTITY.get_or_init(|| Mutex::new(None))
}

/// Updates the cached Android GPU adapter identity returned by the `gpu-info` RPC.
pub fn set_gpu_identity(identity: Option<AndroidGpuIdentity>) {
    *gpu_identity_slot()
        .lock()
        .unwrap_or_else(|e| e.into_inner()) = identity;
}

/// Maps well-known PCI / mobile GPU vendor IDs to human-readable vendor names for `SystemInfo`.
pub fn gpu_vendor_name(vendor_id: u32) -> String {
    match vendor_id {
        0x5143 => "Qualcomm".to_string(),
        0x13B5 => "ARM".to_string(),
        0x1010 => "Imagination Technologies".to_string(),
        0x10DE => "NVIDIA".to_string(),
        0x1002 => "AMD".to_string(),
        0x8086 => "Intel".to_string(),
        0x144D => "Samsung".to_string(),
        0x1AE0 => "Google".to_string(),
        _ => format!("0x{vendor_id:04x}"),
    }
}

#[cfg(target_os = "android")]
struct GlobalAndroidRender {
    backend: Arc<GpuBackend>,
    latest: Arc<Mutex<Option<Presented>>>,
}

#[cfg(target_os = "android")]
impl Default for GlobalAndroidRender {
    fn default() -> Self {
        let backend = Arc::new(GpuBackend::new());
        backend.enable_direct_mode();
        Self {
            backend,
            latest: Arc::new(Mutex::new(None)),
        }
    }
}

#[cfg(target_os = "android")]
static GLOBAL_RENDER: OnceLock<Mutex<GlobalAndroidRender>> = OnceLock::new();

#[cfg(target_os = "android")]
fn global_render() -> &'static Mutex<GlobalAndroidRender> {
    GLOBAL_RENDER.get_or_init(|| Mutex::new(GlobalAndroidRender::default()))
}

#[cfg(target_os = "android")]
fn backend_arc() -> Arc<GpuBackend> {
    global_render()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .backend
        .clone()
}

/// Decodes `shaders.ushader` bytes into the precompiled shader index and seeds `GpuBackend`'s
/// `Resolver` so `Shader.Find` / `shader-passes` work immediately.
pub fn install_precompiled_bundle_bytes(bytes: &[u8]) -> Result<(usize, usize)> {
    let bundle = PrecompiledShaderBundle::decode(bytes)?;
    let shader_count = bundle.shaders.len();
    let variant_count = bundle.variants.len();
    let shader_names = bundle.shader_names_with_aliases();
    #[cfg(target_os = "android")]
    let resolver = unbound_shaders::materials::Resolver::new(bundle.build_shader_index(Some(
        unbound_shaders::shaderlab::SelectionRules::Unity6000_0,
    )));
    let index = Arc::new(PrecompiledShaderIndex::from_bundle(bundle));
    {
        let mut holder = precompiled_state()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        holder.shader_names = shader_names;
        holder.precompiled = Some(index);
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        backend.set_resolver(resolver);
    }
    Ok((shader_count, variant_count))
}

#[cfg(target_os = "android")]
pub(crate) fn precompiled_shaders_loaded() -> bool {
    precompiled_state()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .precompiled
        .is_some()
}

#[cfg(target_os = "android")]
pub(crate) fn spawn_precompiled_shader_load(
    android_app: AndroidApp,
) -> std::thread::JoinHandle<()> {
    std::thread::spawn(move || {
        load_precompiled_shaders_from_apk(&android_app);
    })
}

#[cfg(target_os = "android")]
fn load_precompiled_shaders_from_apk(android_app: &AndroidApp) {
    use std::ffi::CString;
    let Ok(cname) = CString::new("unbound/shaders.ushader") else {
        return;
    };
    let Some(mut asset) = android_app.asset_manager().open(&cname) else {
        crate::android_log_warn("Unbound: assets/unbound/shaders.ushader not found in APK");
        return;
    };
    let t0 = std::time::Instant::now();
    match asset.buffer() {
        Ok(bytes) => match install_precompiled_bundle_bytes(bytes) {
            Ok((shaders, variants)) => {
                crate::android_log_info(&format!(
                    "Unbound: loaded precompiled shader bundle (shaders={shaders}, variants={variants}, bytes={}) in {}ms",
                    bytes.len(),
                    t0.elapsed().as_millis(),
                ));
            }
            Err(err) => {
                crate::android_log_error(&format!(
                    "Unbound: failed decoding shaders.ushader: {err:#}"
                ));
            }
        },
        Err(err) => {
            crate::android_log_error(&format!(
                "Unbound: failed reading shaders.ushader from APK: {err}"
            ));
        }
    }
}

/// Lists all shader names present in the loaded `shaders.ushader` bundle.
pub fn precompiled_shader_names() -> Vec<String> {
    precompiled_state()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .shader_names
        .clone()
}

/// Looks up a shader GUID from the loaded `shaders.ushader` bundle.
pub fn precompiled_shader_guid(name: &str) -> Option<String> {
    precompiled_state()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .precompiled
        .as_ref()
        .and_then(|idx| idx.shader_guid(name))
        .map(str::to_string)
}

/// Uploads an imported texture directly into `GpuBackend` (called by `unbound_android_import_texture`).
pub fn upload_imported_texture(handle: u64, texture: owned::Texture) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        backend.upload_texture(handle, texture);
    }
    #[cfg(not(target_os = "android"))]
    let _ = (handle, texture);
}

/// Uploads a model mesh directly into `GpuBackend` (called by Android's `upload-model-mesh` RPC
/// to bypass C# JSON parsing and managed vertex/index array allocations for non-readable meshes).
pub fn upload_imported_mesh(handle: u64, mesh: owned::Mesh) {
    #[cfg(target_os = "android")]
    {
        if let Ok(mut sprite_cache) = unbound_world::sprite_batch::global_cache().write() {
            sprite_cache.remove_mesh(handle);
        }
        let backend = backend_arc();
        backend.upload_mesh(handle, mesh);
    }
    #[cfg(not(target_os = "android"))]
    let _ = (handle, mesh);
}

/// Dispatches rendering RPCs (`shader-passes`, `shader-list`, `shader-declarations`,
/// `compute-declarations`, `compute-kernel-threads`, `gpu-info`, `shader-warmup`,
/// `graphics-fence`, `texture-sampling-properties`, `texture-mipmap-limit`, `texture-sampler-state`).
pub fn handle_render_call(method: &str, request: &str) -> Option<Result<String>> {
    if method == "stage-profile-counters" {
        if request == "sync" {
            unbound_graphics::stage_profile::sync_burst_watermark();
        }
        return Some(Ok(unbound_graphics::stage_profile::format_rpc_counters()));
    }
    if method == "shader-list" {
        let names = precompiled_shader_names();
        return Some(Ok(serde_json::json!(names).to_string()));
    }
    if method == "gpu-info" {
        let info = gpu_identity_slot()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        let payload = match info {
            Some(g) => serde_json::json!({
                "available": true,
                "name": g.name,
                "vendor": g.vendor,
                "version": g.version,
                "vendorId": g.vendor_id,
                "deviceId": g.device_id,
                "memoryMb": g.memory_mb,
            }),
            None => serde_json::json!({ "available": false }),
        };
        return Some(Ok(payload.to_string()));
    }
    if matches!(method, "shader-declarations" | "compute-declarations") {
        let precompiled = precompiled_state()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .precompiled
            .clone();
        return render_ffi::handle_precompiled_declarations_call(
            precompiled.as_deref(),
            method,
            request,
        );
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        if let Some(res) = render_ffi::handle_render_call(&backend, method, request) {
            return Some(res);
        }
    }
    if method == "compute-kernel-threads" {
        let precompiled = precompiled_state()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .precompiled
            .clone();
        return render_ffi::handle_precompiled_declarations_call(
            precompiled.as_deref(),
            method,
            request,
        );
    }
    None
}

/// Unified Android surface + `unbound-render` host driven by `UnboundAndroidApp`.
#[cfg(target_os = "android")]
pub struct AndroidUnifiedRenderer {
    resources: RenderResources,
    presenter: SurfacePresenter,
    gpu_identity: AndroidGpuIdentity,
    latest: Arc<Mutex<Option<Presented>>>,
}

#[cfg(target_os = "android")]
impl AndroidUnifiedRenderer {
    pub fn new(
        window: Arc<Window>,
        android_app: &AndroidApp,
        manifest: &AndroidPackManifest,
        prefetched_shaders: Option<std::thread::JoinHandle<()>>,
    ) -> Result<Self> {
        // Start decoding `shaders.ushader` on a background thread if not already prefetched in
        // `android_main` so LZ4 decompression and ShaderIndex construction overlap with Vulkan/GLES3
        // device and surface initialization.
        let shader_load = prefetched_shaders.or_else(|| {
            (!precompiled_shaders_loaded())
                .then(|| spawn_precompiled_shader_load(android_app.clone()))
        });

        let size = window.inner_size();
        let w = size.width.max(1);
        let h = size.height.max(1);
        let cache_dir = android_app.internal_data_path();

        let mut backend_order = select_backend_order(&manifest.graphics_apis);
        // Prefer Vulkan before OpenGL ES when both are listed in the project's graphics APIs:
        // Android's precompiled shader bundle and renderer conventions are native Vulkan
        // (reversed-Z, native MSAA, direct SPIR-V without GLES translation overhead).
        if backend_order.contains(&wgpu::Backends::VULKAN)
            && backend_order.first() != Some(&wgpu::Backends::VULKAN)
        {
            backend_order.retain(|b| *b != wgpu::Backends::VULKAN);
            backend_order.insert(0, wgpu::Backends::VULKAN);
        }
        let gpu_span = unbound_graphics::stage_profile::StageSpan::begin();
        let mut last_err = None;
        let mut created = None;
        for backends in backend_order {
            let win = window.clone();
            match unbound_render::device::initialize_mobile_surface_renderer(
                backends,
                |instance| instance.create_surface(win).map_err(anyhow::Error::from),
                cache_dir.as_deref(),
            ) {
                Ok(pair) => {
                    created = Some(pair);
                    break;
                }
                Err(err) => {
                    crate::android_log_warn(&format!(
                        "Unbound: mobile backend {backends:?} unavailable: {err:#}"
                    ));
                    last_err = Some(err);
                }
            }
        }
        let (resources, surface) = created.ok_or_else(|| {
            last_err.unwrap_or_else(|| anyhow::anyhow!("no compatible Android GPU backend"))
        })?;

        let (renderer_id, device_type_name) = match resources.adapter_info.backend {
            wgpu::Backend::Vulkan => (unbound_plugin_api::RENDERER_VULKAN, "Vulkan"),
            _ => (unbound_plugin_api::RENDERER_OPENGLES30, "OpenGLES3"),
        };
        // Android's host-precompiled `shaders.ushader` bundle is compiled with Vulkan conventions
        // (reversed-Z and top-down wgpu NDC, which wgpu's GL backend translates automatically),
        // so both Vulkan and GLES3 runtime paths must use `GraphicsDevice::Vulkan` conventions.
        unbound_graphics::set_current_device(unbound_graphics::GraphicsDevice::Vulkan);
        plugins::init_graphics_interface(renderer_id);
        if resources.adapter_info.backend == wgpu::Backend::Vulkan {
            expose_vulkan_handles(&resources.device, &resources.queue);
        }

        let presenter = SurfacePresenter::new(&resources, surface, (w, h), PresentMode::AutoVsync)?;
        gpu_span.finish("gpu_device_init");

        if let Some(handle) = shader_load
            && handle.join().is_err()
        {
            crate::android_log_warn(
                "Unbound: background shader bundle loader panicked; retrying on main thread",
            );
            load_precompiled_shaders_from_apk(android_app);
        }

        let latest = {
            // Every newly created `wgpu::Device` (initial launch, resume fallback, or Activity
            // recreation in the same process) clears `latest` and reinstalls `UnityRenderer` so
            // `present_frame` never binds a `TextureView` created on a previous device.
            let global = global_render().lock().unwrap_or_else(|e| e.into_inner());
            *global.latest.lock().unwrap_or_else(|e| e.into_inner()) = None;
            let precompiled = precompiled_state()
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .precompiled
                .clone();
            global.backend.enable_direct_mode();
            let mut caps = unbound_render::install_unity_renderer(
                &resources,
                &global.backend,
                &[],
                None,
                precompiled,
                global.latest.clone(),
                None,
                false,
            );
            // When the adapter cannot render to signed-normalized GBuffer normal targets
            // (`Rgba8Snorm`), cap `max_color_targets` to 4 so URP uses Forward rendering
            // instead of corrupting signed normals in a 5-MRT Deferred GBuffer.
            let snorm_renderable = resources
                .adapter
                .get_texture_format_features(wgpu::TextureFormat::Rgba8Snorm)
                .allowed_usages
                .contains(wgpu::TextureUsages::RENDER_ATTACHMENT);
            if !snorm_renderable {
                caps.max_color_targets = caps.max_color_targets.min(4);
            }
            GPU_SHADER_CAPS.store(caps.encode_shader_caps(), Ordering::Relaxed);
            crate::android_log_info(&format!(
                "Unbound: installed unified Android renderer (max_color_targets={}, limits_bytes_per_sample={}, snorm_renderable={}, msaa_mask=0x{:x})",
                caps.max_color_targets,
                resources
                    .device
                    .limits()
                    .max_color_attachment_bytes_per_sample,
                snorm_renderable,
                caps.msaa_sample_mask,
            ));
            global.latest.clone()
        };

        let info = &resources.adapter_info;
        let memory_mb = query_android_gpu_memory_mb(&resources.device);
        let gpu_identity = AndroidGpuIdentity {
            device_type: device_type_name,
            name: info.name.clone(),
            vendor: gpu_vendor_name(info.vendor),
            version: if info.driver_info.is_empty() {
                format!("{:?}", info.backend)
            } else {
                info.driver_info.clone()
            },
            vendor_id: info.vendor as i32,
            device_id: info.device as i32,
            memory_mb,
        };
        set_gpu_identity(Some(gpu_identity.clone()));

        Ok(Self {
            resources,
            presenter,
            gpu_identity,
            latest,
        })
    }

    pub fn backend(&self) -> wgpu::Backend {
        self.resources.adapter_info.backend
    }

    pub fn gpu_identity(&self) -> &AndroidGpuIdentity {
        &self.gpu_identity
    }

    pub fn surface_size(&self) -> (u32, u32) {
        self.presenter.surface_size()
    }

    pub fn resize(&mut self, width: u32, height: u32) {
        self.presenter.resize(width, height);
    }

    pub fn suspend_surface(&mut self) {
        plugins::notify_before_reset();
        self.presenter.suspend_surface();
    }

    pub fn recreate_surface(&mut self, window: Arc<Window>) -> Result<()> {
        let size = window.inner_size();
        let surface = self.resources.instance.create_surface(window)?;
        self.presenter
            .recreate_surface(surface, (size.width.max(1), size.height.max(1)))?;
        plugins::notify_after_reset();
        Ok(())
    }

    pub fn render_frame(&mut self) -> Result<()> {
        let frame = self
            .latest
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        let _ = self.presenter.present_frame(frame.as_ref(), |_| {});
        Ok(())
    }
}

#[cfg(target_os = "android")]
impl Drop for AndroidUnifiedRenderer {
    fn drop(&mut self) {
        if self.resources.adapter_info.backend == wgpu::Backend::Vulkan {
            plugins::vulkan::detach_device();
        }
    }
}

#[cfg(target_os = "android")]
fn select_backend_order(apis: &[String]) -> Vec<wgpu::Backends> {
    let mut order = Vec::new();
    for api in apis {
        let b = match api.to_ascii_lowercase().as_str() {
            "vulkan" => Some(wgpu::Backends::VULKAN),
            "opengles3" | "gles3" | "gles" | "opengl" => Some(wgpu::Backends::GL),
            _ => None,
        };
        if let Some(b) = b
            && !order.contains(&b)
        {
            order.push(b);
        }
    }
    if order.is_empty() {
        vec![wgpu::Backends::VULKAN, wgpu::Backends::GL]
    } else {
        order
    }
}

#[cfg(target_os = "android")]
fn query_android_gpu_memory_mb(device: &wgpu::Device) -> u32 {
    use ash::vk;
    use wgpu::hal::api::Vulkan;

    let Some(hal) = (unsafe { device.as_hal::<Vulkan>() }) else {
        return 1024;
    };
    let props = unsafe {
        hal.shared_instance()
            .raw_instance()
            .get_physical_device_memory_properties(hal.raw_physical_device())
    };
    let mut device_local_bytes = 0u64;
    for i in 0..(props.memory_heap_count as usize).min(props.memory_heaps.len()) {
        let heap = props.memory_heaps[i];
        if heap.flags.contains(vk::MemoryHeapFlags::DEVICE_LOCAL) {
            device_local_bytes = device_local_bytes.saturating_add(heap.size);
        }
    }
    if device_local_bytes > 0 {
        (device_local_bytes / (1024 * 1024)).clamp(256, i32::MAX as u64) as u32
    } else {
        1024
    }
}

#[cfg(target_os = "android")]
fn expose_vulkan_handles(device: &wgpu::Device, queue: &wgpu::Queue) {
    use ash::vk;
    use plugins::vulkan::UnityVulkanInstance;
    use wgpu::hal::api::Vulkan;

    let Some(hal) = (unsafe { device.as_hal::<Vulkan>() }) else {
        return;
    };
    let Some(queue_hal) = (unsafe { queue.as_hal::<Vulkan>() }) else {
        return;
    };
    let raw_device = hal.raw_device().clone();
    let family = hal.queue_family_index();
    let pipeline_cache =
        unsafe { raw_device.create_pipeline_cache(&vk::PipelineCacheCreateInfo::default(), None) }
            .unwrap_or_default();
    let command_pool = unsafe {
        raw_device.create_command_pool(
            &vk::CommandPoolCreateInfo::default()
                .queue_family_index(family)
                .flags(vk::CommandPoolCreateFlags::TRANSIENT),
            None,
        )
    }
    .unwrap_or_default();

    let shared = hal.shared_instance();
    let handles = UnityVulkanInstance {
        pipeline_cache,
        instance: shared.raw_instance().handle(),
        physical_device: hal.raw_physical_device(),
        device: raw_device.handle(),
        graphics_queue: queue_hal.as_raw(),
        get_instance_proc_addr: Some(shared.entry().static_fn().get_instance_proc_addr),
        queue_family_index: family,
        reserved: [0; 8],
    };
    plugins::vulkan::attach_device(raw_device, command_pool, pipeline_cache);
    plugins::vulkan::provide(handles);
}

// =========================================================================
// C ABI exports wired directly into Unbound.AndroidHost's NativeApi table
// =========================================================================

/// Direct Rust-to-Rust draw-table command sink registered with `unbound_world::draw_table`.
#[cfg(target_os = "android")]
pub(crate) extern "C" fn submit_direct_world_stream(bytes: *const u8, len: usize) -> u32 {
    if bytes.is_null() || len == 0 {
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(bytes, len) };
    let backend = backend_arc();
    render_ffi::submit_direct_world_stream(backend.as_ref(), slice)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_submit_commands(bytes: *const u8, length: i64) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::submit_commands(&backend, bytes, length) };
    }
    #[cfg(not(target_os = "android"))]
    let _ = (bytes, length);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_submit_commands_ex(
    bytes: *const u8,
    length: i64,
    end_frames: i32,
    flags: u32,
) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::submit_commands_ex(&backend, bytes, length, end_frames, flags) };
    }
    #[cfg(not(target_os = "android"))]
    let _ = (bytes, length, end_frames, flags);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_upload_mesh(handle: u64, mesh: *const MeshPacket) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::upload_mesh(&backend, handle, mesh) };
    }
    #[cfg(not(target_os = "android"))]
    let _ = (handle, mesh);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_release_mesh(handle: u64) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::release_mesh(&backend, handle);
    }
    #[cfg(not(target_os = "android"))]
    let _ = handle;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_upload_texture(
    handle: u64,
    texture: *const TexturePacket,
) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::upload_texture(&backend, handle, texture) };
    }
    #[cfg(not(target_os = "android"))]
    let _ = (handle, texture);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_release_texture(handle: u64) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::release_texture(&backend, handle);
    }
    #[cfg(not(target_os = "android"))]
    let _ = handle;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_update_material(
    handle: u64,
    material: *const MaterialPacket,
) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::update_material(&backend, handle, material) };
    }
    #[cfg(not(target_os = "android"))]
    let _ = (handle, material);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_release_material(handle: u64) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::release_material(&backend, handle);
    }
    #[cfg(not(target_os = "android"))]
    let _ = handle;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_read_pixels(
    texture: u64,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    float: i32,
    out: *mut crate::managed_host::NativeBuffer,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        if let Some(bytes) =
            render_ffi::read_pixels(&backend, texture, x, y, width, height, float != 0)
        {
            unsafe { *out = crate::managed_host::NativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "android"))]
    let _ = (texture, x, y, width, height, float);
    0
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_read_texture(
    texture: u64,
    mip: i32,
    layer: i32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    flags: i32,
    out: *mut crate::managed_host::NativeBuffer,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        if let Some(bytes) =
            render_ffi::read_texture(&backend, texture, mip, layer, x, y, width, height, flags)
        {
            unsafe { *out = crate::managed_host::NativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "android"))]
    let _ = (texture, mip, layer, x, y, width, height, flags);
    0
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_read_buffer(
    buffer: u64,
    offset: i64,
    size: i64,
    out: *mut crate::managed_host::NativeBuffer,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        if let Some(bytes) = render_ffi::read_buffer(&backend, buffer, offset, size) {
            unsafe { *out = crate::managed_host::NativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "android"))]
    let _ = (buffer, offset, size);
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_gpu_shader_caps() -> u32 {
    GPU_SHADER_CAPS.load(Ordering::Relaxed)
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_native_texture(texture: u64, depth: i32) -> u64 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::native_texture(&backend, texture, depth != 0)
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = (texture, depth);
        0
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_external_texture(
    texture: u64,
    native: u64,
    info: *const ExternalTextureInfo,
    out: *mut crate::managed_host::NativeBuffer,
) -> i32 {
    if !out.is_null() {
        unsafe { *out = crate::managed_host::NativeBuffer::empty() };
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        match unsafe { render_ffi::external_texture(&backend, texture, native, info) } {
            Ok(()) => 0,
            Err(err) => {
                if !out.is_null() {
                    unsafe { *out = crate::managed_host::NativeBuffer::from_vec(err.into_bytes()) };
                }
                1
            }
        }
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = (texture, native, info);
        if !out.is_null() {
            unsafe {
                *out = crate::managed_host::NativeBuffer::from_vec(
                    b"external textures are only supported on Android Vulkan/GLES".to_vec(),
                );
            }
        }
        1
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_read_buffer_async(buffer: u64, offset: i64, size: i64) -> u64 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::read_buffer_async(&backend, buffer, offset, size)
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = (buffer, offset, size);
        0
    }
}

#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub extern "C" fn unbound_android_read_texture_async(
    texture: u64,
    mip: i32,
    layer: i32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    flags: i32,
) -> u64 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::read_texture_async(&backend, texture, mip, layer, x, y, width, height, flags)
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = (texture, mip, layer, x, y, width, height, flags);
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_poll_async_readbacks() {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::poll_async_readbacks(&backend);
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_try_take_async_readback(
    id: u64,
    out: *mut crate::managed_host::NativeBuffer,
) -> i32 {
    if id == 0 || out.is_null() {
        return -1;
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        match render_ffi::try_take_async_readback(&backend, id) {
            unbound_render::protocol::AsyncReadbackPoll::Pending => 0,
            unbound_render::protocol::AsyncReadbackPoll::Ready(bytes) => {
                unsafe { *out = crate::managed_host::NativeBuffer::from_vec(bytes) };
                1
            }
            unbound_render::protocol::AsyncReadbackPoll::Error => -1,
        }
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = id;
        -1
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_wait_async_readback(
    id: u64,
    out: *mut crate::managed_host::NativeBuffer,
) -> i32 {
    if id == 0 || out.is_null() {
        return 0;
    }
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        if let Some(bytes) = render_ffi::wait_async_readback(&backend, id) {
            unsafe { *out = crate::managed_host::NativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "android"))]
    let _ = id;
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_cancel_async_readback(id: u64) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::cancel_async_readback(&backend, id);
    }
    #[cfg(not(target_os = "android"))]
    let _ = id;
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_gpu_submitted_frame_id() -> u64 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::gpu_submitted_frame_id(&backend)
    }
    #[cfg(not(target_os = "android"))]
    {
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_gpu_frame_time_ns(gpu_frame_id: u64) -> u64 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::gpu_frame_time_ns(&backend, gpu_frame_id)
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = gpu_frame_id;
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_graphics_fence_completed() -> u64 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::graphics_fence_completed(&backend)
    }
    #[cfg(not(target_os = "android"))]
    {
        0
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_build_and_upload_particle_meshes_batch(
    request: *const c_void,
) -> u32 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::build_and_upload_particle_meshes_batch(&backend, request) }
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = request;
        0
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_build_and_upload_sprite_batch(
    items_ptr: *const c_void,
    item_count: u32,
    out_chunks_ptr: *mut c_void,
    max_chunks: u32,
) -> u32 {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        unsafe {
            render_ffi::build_and_upload_sprite_batch(
                &backend,
                items_ptr,
                item_count,
                out_chunks_ptr,
                max_chunks,
            )
        }
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = (items_ptr, item_count, out_chunks_ptr, max_chunks);
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_sprite_batch_end_frame(release_all: i32) {
    #[cfg(target_os = "android")]
    {
        let backend = backend_arc();
        render_ffi::sprite_batch_end_frame(&backend, release_all != 0);
    }
    #[cfg(not(target_os = "android"))]
    let _ = release_all;
}
