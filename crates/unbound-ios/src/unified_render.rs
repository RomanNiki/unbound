//! Unified iOS rendering runtime backed by `unbound-render` (`GpuBackend` + `UnityRenderer` +
//! `SurfacePresenter`) and host-precompiled `shaders.ushader` bundles on Metal.

use std::path::Path;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

static GPU_SHADER_CAPS: AtomicU32 = AtomicU32::new(0);

#[derive(Clone, Default)]
struct IosGpuIdentity {
    name: String,
    vendor: String,
    version: String,
    vendor_id: u32,
    device_id: u32,
    memory_mb: u32,
}

static GPU_IDENTITY: OnceLock<Mutex<Option<IosGpuIdentity>>> = OnceLock::new();

fn gpu_identity_slot() -> &'static Mutex<Option<IosGpuIdentity>> {
    GPU_IDENTITY.get_or_init(|| Mutex::new(None))
}

use anyhow::Result;
use std::ffi::c_void;
use unbound_render::{
    ffi as render_ffi,
    protocol::{
        ExternalTextureInfo, ImportedTextureInfo, MaterialPacket, MeshPacket, TexturePacket, owned,
    },
};
use unbound_shaders::bundle::{PrecompiledShaderBundle, PrecompiledShaderIndex};

#[cfg(target_os = "ios")]
use unbound_render::{
    backend::GpuBackend,
    device::RenderResources,
    executor::Presented,
    protocol::RenderBackend,
    surface::{PresentMode, SurfacePresenter},
};

struct PrecompiledHolder {
    bundle_shader_names: Vec<String>,
    precompiled: Option<Arc<PrecompiledShaderIndex>>,
    #[cfg(target_os = "ios")]
    resolver: Option<unbound_shaders::materials::Resolver>,
}

impl Default for PrecompiledHolder {
    fn default() -> Self {
        Self {
            bundle_shader_names: Vec::new(),
            precompiled: None,
            #[cfg(target_os = "ios")]
            resolver: None,
        }
    }
}

static PRECOMPILED: OnceLock<Mutex<PrecompiledHolder>> = OnceLock::new();

fn precompiled_state() -> &'static Mutex<PrecompiledHolder> {
    PRECOMPILED.get_or_init(|| Mutex::new(PrecompiledHolder::default()))
}

#[cfg(target_os = "ios")]
#[derive(Default)]
struct IosRenderState {
    resources: Option<RenderResources>,
    presenter: Option<SurfacePresenter>,
}

/// Lock-free handles to the shared `GpuBackend` and latest presented frame, kept outside `RENDER`
/// so `present_latest_frame` never holds the surface/presenter lock across plugin callbacks or
/// stalls concurrent render FFI calls.
#[cfg(target_os = "ios")]
static BACKEND: OnceLock<Arc<GpuBackend>> = OnceLock::new();

#[cfg(target_os = "ios")]
static LATEST: OnceLock<Arc<Mutex<Option<Presented>>>> = OnceLock::new();

#[cfg(target_os = "ios")]
static RENDER: OnceLock<Mutex<IosRenderState>> = OnceLock::new();

#[cfg(target_os = "ios")]
fn render_state() -> &'static Mutex<IosRenderState> {
    RENDER.get_or_init(|| Mutex::new(IosRenderState::default()))
}

#[cfg(target_os = "ios")]
fn backend_arc() -> Arc<GpuBackend> {
    BACKEND
        .get_or_init(|| {
            let backend = Arc::new(GpuBackend::new());
            backend.enable_direct_mode();
            backend
        })
        .clone()
}

#[cfg(target_os = "ios")]
fn latest_slot() -> Arc<Mutex<Option<Presented>>> {
    LATEST.get_or_init(|| Arc::new(Mutex::new(None))).clone()
}

/// Loads `Data/unbound/shaders.ushader` at iOS boot so `Shader.Find` and `shader-passes` work
/// immediately and `UnityRenderer` receives the precompiled Metal WGSL programs on attach.
pub fn load_precompiled_shaders(data_dir: &Path) {
    unbound_graphics::set_current_device(unbound_graphics::GraphicsDevice::Metal);
    let path = data_dir.join("unbound").join("shaders.ushader");
    let Ok(bytes) = std::fs::read(&path) else {
        crate::ios_log_error(&format!(
            "precompiled shader bundle not found at {}",
            path.display()
        ));
        return;
    };
    match PrecompiledShaderBundle::decode(&bytes) {
        Ok(bundle) => {
            let shader_count = bundle.shaders.len();
            let variant_count = bundle.variants.len();
            let shader_names = bundle.shader_names_with_aliases();
            #[cfg(target_os = "ios")]
            let resolver = unbound_shaders::materials::Resolver::new(bundle.build_shader_index(
                Some(unbound_shaders::shaderlab::SelectionRules::Unity6000_0),
            ));
            let index = Arc::new(PrecompiledShaderIndex::from_bundle(bundle));
            {
                let mut holder = precompiled_state()
                    .lock()
                    .unwrap_or_else(|e| e.into_inner());
                holder.bundle_shader_names = shader_names;
                holder.precompiled = Some(index);
                #[cfg(target_os = "ios")]
                {
                    let backend = backend_arc();
                    backend.set_resolver(resolver);
                    holder.resolver = None;
                }
            }
            crate::ios_log_info(&format!(
                "loaded precompiled Metal shader bundle: shaders={shader_count}, variants={variant_count}"
            ));
        }
        Err(err) => {
            crate::ios_log_error(&format!("failed decoding {}: {err:#}", path.display()));
        }
    }
}

/// Lists all shader names present in the loaded `shaders.ushader` bundle.
pub fn precompiled_shader_names() -> Vec<String> {
    precompiled_state()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .bundle_shader_names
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

/// Attaches the Metal `wgpu::Surface` to `ca_metal_layer`, installs `UnityRenderer` on the
/// shared `GpuBackend`, and creates the `SurfacePresenter`.
#[cfg(target_os = "ios")]
pub unsafe fn attach_metal_layer(
    ca_metal_layer: *mut c_void,
    width: u32,
    height: u32,
) -> Result<()> {
    anyhow::ensure!(!ca_metal_layer.is_null(), "CAMetalLayer pointer is null");
    unbound_graphics::set_current_device(unbound_graphics::GraphicsDevice::Metal);

    let mut st = render_state().lock().unwrap_or_else(|e| e.into_inner());
    let st_ref = &mut *st;
    if let (Some(resources), Some(presenter)) =
        (st_ref.resources.as_ref(), st_ref.presenter.as_mut())
    {
        let surface =
            unsafe {
                resources.instance.create_surface_unsafe(
                    wgpu::SurfaceTargetUnsafe::CoreAnimationLayer(ca_metal_layer),
                )
            }?;
        presenter.recreate_surface(surface, (width.max(1), height.max(1)))?;
        return Ok(());
    }

    let gpu_span = unbound_graphics::stage_profile::StageSpan::begin();
    let (resources, surface) = unbound_render::device::initialize_mobile_surface_renderer(
        wgpu::Backends::METAL,
        |instance| unsafe {
            instance
                .create_surface_unsafe(wgpu::SurfaceTargetUnsafe::CoreAnimationLayer(
                    ca_metal_layer,
                ))
                .map_err(anyhow::Error::from)
        },
        None,
    )?;

    unbound_render::executor::provide_metal_plugin_interfaces();
    unbound_render::executor::set_render_buffer_texture_resolver(|handle, which| {
        backend_arc().render_buffer_texture(handle, which)
    });

    let presenter = SurfacePresenter::new(
        &resources,
        surface,
        (width.max(1), height.max(1)),
        PresentMode::AutoVsync,
    )?;
    gpu_span.finish("gpu_device_init");

    // Every newly created `wgpu::Device` gets a fresh `UnityRenderer` and empty `latest` slot so
    // re-attaching after `shutdown()` never presents stale `TextureView`s from a previous device.
    let latest = latest_slot();
    *latest.lock().unwrap_or_else(|e| e.into_inner()) = None;
    let backend = backend_arc();
    backend.enable_direct_mode();
    let precompiled = precompiled_state()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .precompiled
        .clone();
    let adapter_info = resources.adapter.get_info();
    let gpu_name = if adapter_info.name.is_empty() {
        "Apple Metal GPU".to_string()
    } else {
        adapter_info.name.clone()
    };
    let gpu_version = if adapter_info.driver_info.is_empty() {
        "Metal".to_string()
    } else {
        format!("Metal ({})", adapter_info.driver_info)
    };
    let memory_mb = {
        let mut mb = 2048u32;
        unsafe {
            if let Some(hal_dev) = resources.device.as_hal::<wgpu::hal::api::Metal>() {
                use objc2::runtime::NSObjectProtocol;
                use objc2_metal::MTLDevice;
                let raw_dev = hal_dev.raw_device();
                if raw_dev.respondsToSelector(objc2::sel!(recommendedMaxWorkingSetSize)) {
                    let bytes = raw_dev.recommendedMaxWorkingSetSize();
                    if bytes > 0 {
                        mb = (bytes / (1024 * 1024)).clamp(256, i32::MAX as u64) as u32;
                    }
                }
            }
        }
        mb
    };
    *gpu_identity_slot()
        .lock()
        .unwrap_or_else(|e| e.into_inner()) = Some(IosGpuIdentity {
        name: gpu_name,
        vendor: "Apple".to_string(),
        version: gpu_version,
        vendor_id: adapter_info.vendor,
        device_id: adapter_info.device,
        memory_mb,
    });

    let caps = unbound_render::install_unity_renderer(
        &resources,
        &backend,
        &[],
        None,
        precompiled,
        latest,
        None,
        true,
    );
    GPU_SHADER_CAPS.store(caps.encode_shader_caps(), Ordering::Relaxed);
    crate::ios_log_info(&format!(
        "installed unified Metal renderer (max_color_targets={}, limits_bytes_per_sample={})",
        caps.max_color_targets,
        resources
            .device
            .limits()
            .max_color_attachment_bytes_per_sample,
    ));

    st.resources = Some(resources);
    st.presenter = Some(presenter);
    Ok(())
}

/// Resizes the Metal swapchain surface.
#[cfg(target_os = "ios")]
pub fn resize(width: u32, height: u32) {
    let mut st = render_state().lock().unwrap_or_else(|e| e.into_inner());
    if let Some(presenter) = st.presenter.as_mut() {
        presenter.resize(width, height);
    }
}

/// Presents the latest completed frame produced by `UnityRenderer` onto the `CAMetalLayer`.
#[cfg(target_os = "ios")]
pub fn present_latest_frame() -> Result<()> {
    let frame = latest_slot()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .clone();
    let mut st = render_state().lock().unwrap_or_else(|e| e.into_inner());
    if let Some(presenter) = st.presenter.as_mut() {
        let _ = presenter.present_frame(frame.as_ref(), |_tex| {
            if crate::plugins::has_queued_render_events() {
                let _ = crate::plugins::execute_queued_render_events();
                unbound_render::executor::commit_metal_plugin_outside();
            }
        });
    }
    Ok(())
}

/// Releases the Metal surface and detaches native plugin device handles on shutdown.
#[cfg(target_os = "ios")]
pub fn shutdown() {
    let mut st = render_state().lock().unwrap_or_else(|e| e.into_inner());
    *latest_slot().lock().unwrap_or_else(|e| e.into_inner()) = None;
    if let Some(presenter) = st.presenter.as_mut() {
        presenter.suspend_surface();
    }
    st.presenter = None;
    st.resources = None;
}

/// Uploads a model mesh directly into `GpuBackend` (called by iOS's `upload-model-mesh` RPC
/// to bypass C# JSON parsing and managed vertex/index array allocations for non-readable meshes).
pub fn upload_imported_mesh(handle: u64, mesh: owned::Mesh) {
    #[cfg(target_os = "ios")]
    {
        if let Ok(mut sprite_cache) = unbound_world::sprite_batch::global_cache().write() {
            sprite_cache.remove_mesh(handle);
        }
        let backend = backend_arc();
        backend.upload_mesh(handle, mesh);
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (handle, mesh);
}

/// Dispatches rendering RPCs (`shader-passes`, `shader-warmup`, `shader-declarations`,
/// `compute-declarations`, `compute-kernel-threads`, `graphics-fence`,
/// `texture-sampling-properties`, `texture-mipmap-limit`, `texture-sampler-state`, `shader-list`).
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
    #[cfg(target_os = "ios")]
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

/// Imports a packed iOS `.utex` texture by GUID and uploads it directly into `GpuBackend`.
pub fn import_packed_texture(
    handle: u64,
    guid: &str,
    out_info: &mut ImportedTextureInfo,
) -> Result<()> {
    let meta = crate::resources::lookup_packed_texture(guid)
        .ok_or_else(|| anyhow::anyhow!("packed texture '{guid}' not found in assets/index.json"))?;
    let bytes = std::fs::read(&meta.full_path)?;
    let sprite_count = crate::resources::packed_sprite_count_for_texture(guid) as i32;

    if unbound_bundle::utex::is_utex(&bytes) {
        let utex = unbound_bundle::utex::decode(&bytes)?;
        let srgb = if utex.format.is_hdr() {
            false
        } else {
            meta.srgb
        };
        let width = utex.width.max(1);
        let height = utex.height.max(1);
        let filter_mode = utex.filter_mode as i32;
        let wrap_u = meta.wrap_u.unwrap_or(utex.wrap_mode as i32);
        let wrap_v = meta.wrap_v.unwrap_or(utex.wrap_v as i32);
        let wrap_w = meta.wrap_w.unwrap_or(utex.wrap_w as i32);
        let aniso_level = meta.aniso_level.max(1);
        let unity_fmt = utex.format.unity_texture_format();
        let proto_fmt = unbound_mobile_runtime::assets::utex_to_protocol_format(utex.format, srgb);
        let (dimension, layers, mip_count, all_bytes) =
            unbound_mobile_runtime::assets::pack_utex_for_gpu(&utex);

        #[cfg(target_os = "ios")]
        {
            let backend = backend_arc();
            backend.upload_texture(
                handle,
                owned::Texture {
                    width: width as i32,
                    height: height as i32,
                    format: proto_fmt,
                    filter_mode,
                    wrap_u,
                    wrap_v,
                    wrap_w,
                    aniso_level,
                    mip_count,
                    layers,
                    dimension,
                    data: all_bytes,
                    render_target: false,
                    random_write: false,
                    auto_generate_mips: false,
                    defer_mips: false,
                    retain_resolve: false,
                    bind_ms: false,
                    depth_compare: None,
                    samples: 1,
                    depth_bits: 0,
                    logical: None,
                    screen_order: false,
                    blue_first: false,
                    packed: 0,
                },
            );
        }
        #[cfg(not(target_os = "ios"))]
        let _ = (handle, layers, all_bytes);

        *out_info = ImportedTextureInfo {
            width: width as i32,
            height: height as i32,
            mip_count,
            srgb: i32::from(srgb),
            filter_mode,
            wrap_u,
            wrap_v,
            aniso_level,
            readable: i32::from(meta.readable),
            sprite_count,
            format: proto_fmt,
            dimension,
            wrap_w,
            texture_format: unity_fmt,
            usage_mode: meta.usage_mode,
            ignore_mipmap_limit: i32::from(meta.ignore_mipmap_limit),
        };
        return Ok(());
    }

    anyhow::bail!(
        "packed texture '{guid}' at {} is not a valid .utex container",
        meta.full_path.display()
    );
}

// =========================================================================
// C ABI exports wired directly into Unbound.IosHost's NativeApi table
// =========================================================================

/// Direct Rust-to-Rust draw-table command sink registered with `unbound_world::draw_table`.
#[cfg(target_os = "ios")]
pub(crate) extern "C" fn submit_direct_world_stream(bytes: *const u8, len: usize) -> u32 {
    if bytes.is_null() || len == 0 {
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(bytes, len) };
    let backend = backend_arc();
    render_ffi::submit_direct_world_stream(backend.as_ref(), slice)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_submit_commands(bytes: *const u8, length: i64) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::submit_commands(&backend, bytes, length) };
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (bytes, length);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_submit_commands_ex(
    bytes: *const u8,
    length: i64,
    end_frames: i32,
    flags: u32,
) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::submit_commands_ex(&backend, bytes, length, end_frames, flags) };
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (bytes, length, end_frames, flags);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_upload_mesh(handle: u64, mesh: *const MeshPacket) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::upload_mesh(&backend, handle, mesh) };
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (handle, mesh);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_release_mesh(handle: u64) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::release_mesh(&backend, handle);
    }
    #[cfg(not(target_os = "ios"))]
    let _ = handle;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_upload_texture(
    handle: u64,
    texture: *const TexturePacket,
) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::upload_texture(&backend, handle, texture) };
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (handle, texture);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_import_texture(
    handle: u64,
    guid: *const u8,
    guid_len: i32,
    out_info: *mut ImportedTextureInfo,
) -> i32 {
    if guid.is_null() || guid_len <= 0 || out_info.is_null() {
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(guid, guid_len as usize) };
    let guid_str = String::from_utf8_lossy(slice);
    let mut info = unsafe { std::mem::zeroed::<ImportedTextureInfo>() };
    match import_packed_texture(handle, &guid_str, &mut info) {
        Ok(()) => {
            unsafe { *out_info = info };
            0
        }
        Err(err) => {
            crate::ios_log_error(&format!("import_texture '{guid_str}': {err:#}"));
            1
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_release_texture(handle: u64) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::release_texture(&backend, handle);
    }
    #[cfg(not(target_os = "ios"))]
    let _ = handle;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_update_material(
    handle: u64,
    material: *const MaterialPacket,
) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::update_material(&backend, handle, material) };
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (handle, material);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_release_material(handle: u64) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::release_material(&backend, handle);
    }
    #[cfg(not(target_os = "ios"))]
    let _ = handle;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_read_pixels(
    texture: u64,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    float: i32,
    out: *mut crate::IosNativeBuffer,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        if let Some(bytes) =
            render_ffi::read_pixels(&backend, texture, x, y, width, height, float != 0)
        {
            unsafe { *out = crate::IosNativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (texture, x, y, width, height, float);
    0
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_read_texture(
    texture: u64,
    mip: i32,
    layer: i32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    flags: i32,
    out: *mut crate::IosNativeBuffer,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        if let Some(bytes) =
            render_ffi::read_texture(&backend, texture, mip, layer, x, y, width, height, flags)
        {
            unsafe { *out = crate::IosNativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (texture, mip, layer, x, y, width, height, flags);
    0
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_read_buffer(
    buffer: u64,
    offset: i64,
    size: i64,
    out: *mut crate::IosNativeBuffer,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        if let Some(bytes) = render_ffi::read_buffer(&backend, buffer, offset, size) {
            unsafe { *out = crate::IosNativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "ios"))]
    let _ = (buffer, offset, size);
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_gpu_shader_caps() -> u32 {
    GPU_SHADER_CAPS.load(Ordering::Relaxed)
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_native_texture(texture: u64, depth: i32) -> u64 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::native_texture(&backend, texture, depth != 0)
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (texture, depth);
        0
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_external_texture(
    texture: u64,
    native: u64,
    info: *const ExternalTextureInfo,
    out: *mut crate::IosNativeBuffer,
) -> i32 {
    if !out.is_null() {
        unsafe { *out = crate::IosNativeBuffer::empty() };
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        match unsafe { render_ffi::external_texture(&backend, texture, native, info) } {
            Ok(()) => 0,
            Err(err) => {
                if !out.is_null() {
                    unsafe { *out = crate::IosNativeBuffer::from_vec(err.into_bytes()) };
                }
                1
            }
        }
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (texture, native, info);
        if !out.is_null() {
            unsafe {
                *out = crate::IosNativeBuffer::from_vec(
                    b"external textures are only supported on iOS Metal".to_vec(),
                );
            }
        }
        1
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_read_buffer_async(buffer: u64, offset: i64, size: i64) -> u64 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::read_buffer_async(&backend, buffer, offset, size)
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (buffer, offset, size);
        0
    }
}

#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub extern "C" fn unbound_ios_render_read_texture_async(
    texture: u64,
    mip: i32,
    layer: i32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    flags: i32,
) -> u64 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::read_texture_async(&backend, texture, mip, layer, x, y, width, height, flags)
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (texture, mip, layer, x, y, width, height, flags);
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_poll_async_readbacks() {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::poll_async_readbacks(&backend);
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_try_take_async_readback(
    id: u64,
    out: *mut crate::IosNativeBuffer,
) -> i32 {
    if id == 0 || out.is_null() {
        return -1;
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        match render_ffi::try_take_async_readback(&backend, id) {
            unbound_render::protocol::AsyncReadbackPoll::Pending => 0,
            unbound_render::protocol::AsyncReadbackPoll::Ready(bytes) => {
                unsafe { *out = crate::IosNativeBuffer::from_vec(bytes) };
                1
            }
            unbound_render::protocol::AsyncReadbackPoll::Error => -1,
        }
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = id;
        -1
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_wait_async_readback(
    id: u64,
    out: *mut crate::IosNativeBuffer,
) -> i32 {
    if id == 0 || out.is_null() {
        return 0;
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        if let Some(bytes) = render_ffi::wait_async_readback(&backend, id) {
            unsafe { *out = crate::IosNativeBuffer::from_vec(bytes) };
            return 1;
        }
    }
    #[cfg(not(target_os = "ios"))]
    let _ = id;
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_cancel_async_readback(id: u64) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::cancel_async_readback(&backend, id);
    }
    #[cfg(not(target_os = "ios"))]
    let _ = id;
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_gpu_submitted_frame_id() -> u64 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::gpu_submitted_frame_id(&backend)
    }
    #[cfg(not(target_os = "ios"))]
    {
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_gpu_frame_time_ns(gpu_frame_id: u64) -> u64 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::gpu_frame_time_ns(&backend, gpu_frame_id)
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = gpu_frame_id;
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_graphics_fence_completed() -> u64 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::graphics_fence_completed(&backend)
    }
    #[cfg(not(target_os = "ios"))]
    {
        0
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_build_and_upload_particle_meshes_batch(
    request: *const c_void,
) -> u32 {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        unsafe { render_ffi::build_and_upload_particle_meshes_batch(&backend, request) }
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = request;
        0
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_render_build_and_upload_sprite_batch(
    items_ptr: *const c_void,
    item_count: u32,
    out_chunks_ptr: *mut c_void,
    max_chunks: u32,
) -> u32 {
    #[cfg(target_os = "ios")]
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
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (items_ptr, item_count, out_chunks_ptr, max_chunks);
        0
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_render_sprite_batch_end_frame(release_all: i32) {
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::sprite_batch_end_frame(&backend, release_all != 0);
    }
    #[cfg(not(target_os = "ios"))]
    let _ = release_all;
}
