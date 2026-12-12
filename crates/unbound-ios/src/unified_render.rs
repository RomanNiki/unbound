//! Unified iOS rendering runtime backed by `unbound-render` (`GpuBackend` + `UnityRenderer` +
//! `SurfacePresenter`) and host-precompiled `shaders.ushader` bundles on Metal.

use std::path::Path;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

static GPU_SHADER_CAPS: AtomicU32 = AtomicU32::new(0);

use anyhow::Result;
use unbound_render::protocol::{ImportedTextureInfo, MaterialPacket, MeshPacket, TexturePacket};
use unbound_shaders::bundle::{PrecompiledShaderBundle, PrecompiledShaderIndex};

#[cfg(target_os = "ios")]
use std::ffi::c_void;
#[cfg(target_os = "ios")]
use unbound_render::{
    backend::GpuBackend,
    device::RenderResources,
    executor::Presented,
    ffi as render_ffi,
    protocol::{RenderBackend, owned, texture_format},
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
struct IosRenderState {
    backend: Arc<GpuBackend>,
    latest: Arc<Mutex<Option<Presented>>>,
    resources: Option<RenderResources>,
    presenter: Option<SurfacePresenter>,
    installed: bool,
}

#[cfg(target_os = "ios")]
impl Default for IosRenderState {
    fn default() -> Self {
        let backend = Arc::new(GpuBackend::new());
        backend.enable_direct_mode();
        Self {
            backend,
            latest: Arc::new(Mutex::new(None)),
            resources: None,
            presenter: None,
            installed: false,
        }
    }
}

#[cfg(target_os = "ios")]
static RENDER: OnceLock<Mutex<IosRenderState>> = OnceLock::new();

#[cfg(target_os = "ios")]
fn render_state() -> &'static Mutex<IosRenderState> {
    RENDER.get_or_init(|| Mutex::new(IosRenderState::default()))
}

#[cfg(target_os = "ios")]
fn backend_arc() -> Arc<GpuBackend> {
    render_state()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .backend
        .clone()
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
            let shader_names: Vec<String> = bundle.shaders.iter().map(|s| s.name.clone()).collect();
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

    crate::metal_plugin::provide_metal_plugin_interfaces();
    let _ = crate::metal_plugin::attach_device(&resources.device, &resources.queue);

    let presenter = SurfacePresenter::new(
        &resources,
        surface,
        (width.max(1), height.max(1)),
        PresentMode::AutoVsync,
    )?;

    if !st.installed {
        let precompiled = precompiled_state()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .precompiled
            .clone();
        st.backend.enable_direct_mode();
        let caps = unbound_render::install_unity_renderer(
            &resources,
            &st.backend,
            &[],
            None,
            precompiled,
            st.latest.clone(),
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
        st.installed = true;
    }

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
    let mut st = render_state().lock().unwrap_or_else(|e| e.into_inner());
    let frame = st.latest.lock().unwrap_or_else(|e| e.into_inner()).clone();
    if let Some(presenter) = st.presenter.as_mut() {
        let _ = presenter.present_frame(frame.as_ref(), |tex| {
            crate::metal_plugin::with_frame_scope(tex, || {
                let _ = crate::plugins::execute_queued_render_events();
            });
        });
    }
    Ok(())
}

/// Releases the Metal surface and detaches native plugin device handles on shutdown.
#[cfg(target_os = "ios")]
pub fn shutdown() {
    let mut st = render_state().lock().unwrap_or_else(|e| e.into_inner());
    if let Some(presenter) = st.presenter.as_mut() {
        presenter.suspend_surface();
    }
    st.presenter = None;
    st.resources = None;
    crate::metal_plugin::detach_device();
}

/// Dispatches rendering RPCs (`shader-passes`, `shader-warmup`, `graphics-fence`,
/// `texture-sampling-properties`, `texture-mipmap-limit`, `texture-sampler-state`, `shader-list`).
pub fn handle_render_call(method: &str, request: &str) -> Option<Result<String>> {
    if method == "shader-list" {
        let names = precompiled_shader_names();
        return Some(Ok(serde_json::json!(names).to_string()));
    }
    #[cfg(target_os = "ios")]
    {
        let backend = backend_arc();
        render_ffi::handle_render_call(&backend, method, request)
    }
    #[cfg(not(target_os = "ios"))]
    {
        let _ = (method, request);
        None
    }
}

#[cfg(target_os = "ios")]
fn utex_to_protocol_format(fmt: unbound_bundle::utex::UtexFormat, srgb: bool) -> i32 {
    use unbound_bundle::utex::UtexFormat as U;
    match (fmt, srgb) {
        (U::Rgba8, true) => texture_format::SRGB_RGBA8,
        (U::Rgba8, false) => texture_format::LINEAR_RGBA8,
        (U::Etc2Rgb8, true) => 65,
        (U::Etc2Rgb8, false) => 66,
        (U::Etc2Rgba8, true) => 67,
        (U::Etc2Rgba8, false) => 68,
        (U::Astc4x4, true) => 47,
        (U::Astc4x4, false) => 53,
        (U::Astc6x6, true) => 49,
        (U::Astc6x6, false) => 55,
        (U::Astc8x8, true) => 50,
        (U::Astc8x8, false) => 56,
    }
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
        let srgb = meta.srgb;
        let width = utex.width.max(1);
        let height = utex.height.max(1);
        let mip_count = utex.mips.len().max(1) as i32;
        let filter_mode = utex.filter_mode as i32;
        let wrap = utex.wrap_mode as i32;
        let unity_fmt = utex.format.unity_texture_format();

        #[cfg(target_os = "ios")]
        let proto_fmt = utex_to_protocol_format(utex.format, srgb);
        #[cfg(not(target_os = "ios"))]
        let proto_fmt = if srgb { 0 } else { 1 };

        let single_face_bytes: usize = utex.mips.iter().map(|m| m.data.len()).sum();
        let is_cube = meta.is_cubemap && width == height;
        let (layers, dimension, all_bytes) = if is_cube {
            // Packed `.utex` textures currently store a single 2D mip chain; when flagged as a
            // square cubemap in `.meta`, replicate each mip across 6 faces so `wgpu`'s Cube view
            // receives all 6 layers. Non-square panoramic textures stay 2D.
            let mut buf = Vec::with_capacity(single_face_bytes.saturating_mul(6));
            for mip in &utex.mips {
                for _ in 0..6 {
                    buf.extend_from_slice(&mip.data);
                }
            }
            (6, 4, buf)
        } else {
            let mut buf = Vec::with_capacity(single_face_bytes);
            for mip in &utex.mips {
                buf.extend_from_slice(&mip.data);
            }
            (1, 2, buf)
        };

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
                    wrap_u: wrap,
                    wrap_v: wrap,
                    wrap_w: wrap,
                    aniso_level: 1,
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
            wrap_u: wrap,
            wrap_v: wrap,
            aniso_level: 1,
            readable: 0,
            sprite_count,
            format: proto_fmt,
            dimension,
            wrap_w: wrap,
            texture_format: unity_fmt,
            usage_mode: 0,
            ignore_mipmap_limit: 0,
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
