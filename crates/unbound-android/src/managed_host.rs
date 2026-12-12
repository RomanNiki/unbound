//! Embedded .NET 10 CoreCLR (`libcoreclr.so`, `linux-bionic-arm64`) host inside `libunbound.so`,
//! plus the C-ABI runtime callbacks (`unbound_android_*`) bridging managed `UnityEngine` and
//! `Unbound.AndroidHost` to Android `logcat`, `unbound-scene`/`unbound-yaml`, `unbound-jobs`,
//! `unbound-world`, texture decoding/upload, touch input, and `wgpu` 2D/UI/3D rendering.
use crate::asset_pack::{AndroidPackManifest, PackedTextureMeta};
use std::collections::HashMap;
use std::ffi::{CString, c_char, c_void};
use std::path::PathBuf;
use std::sync::{Mutex, OnceLock};

pub use unbound_mobile_runtime::assets::{dilate_transparent_edges_rgba8, flip_rows_rgba8};
pub use unbound_mobile_runtime::bundles::base64_encode;
pub use unbound_mobile_runtime::input::{
    CutoutRect as AndroidCutoutRect, MAX_ANDROID_CUTOUTS, MobileKeyEvent as AndroidKeyEvent,
    MobileTouchEvent as AndroidTouchEvent, back_button_leaves_app,
    compute_android_safe_area_and_cutouts, push_key_event as push_android_key_event,
    push_touch_event as push_android_touch, target_frame_rate,
};
pub use unbound_mobile_runtime::lighting::{
    LocalLightUniform, MAX_LOCAL_LIGHTS as MAX_ANDROID_LOCAL_LIGHTS, SceneLightingUniform,
};
pub use unbound_mobile_runtime::render_state::{
    CLEAR_COLOR_AND_DEPTH, CLEAR_DEPTH_ONLY, CLEAR_NONE, DRAW_MODE_ALPHA_FONT, DRAW_MODE_LIT_3D,
    DRAW_MODE_PACKED_UI, DRAW_MODE_PREMUL_2D, DRAW_MODE_SKYBOX_6SIDED, DRAW_MODE_SKYBOX_PANORAMIC,
    DRAW_MODE_SKYBOX_PROCEDURAL, DRAW_MODE_TMP_SDF, DRAW_MODE_UNLIT_2D, VERTEX_FLOATS, draw_state,
};

/// Matches `Unbound.Runtime.NativeBuffer` layout.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeBuffer {
    pub data: *mut u8,
    pub length: i64,
}

impl NativeBuffer {
    pub fn from_vec(mut v: Vec<u8>) -> Self {
        v.shrink_to_fit();
        let len = v.len() as i64;
        let ptr = v.as_mut_ptr();
        std::mem::forget(v);
        Self {
            data: ptr,
            length: len,
        }
    }

    pub fn empty() -> Self {
        Self {
            data: std::ptr::null_mut(),
            length: 0,
        }
    }
}

/// Matches `Unbound.Runtime.ImportedTextureInfo` (`managed/UnityEngine/Graphics/RenderProtocol.cs`).
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ImportedTextureInfo {
    pub width: i32,
    pub height: i32,
    pub mip_count: i32,
    pub srgb: i32,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub aniso_level: i32,
    pub readable: i32,
    pub sprite_count: i32,
    pub format: i32,
    pub dimension: i32,
    pub wrap_w: i32,
    pub texture_format: i32,
    pub usage_mode: i32,
    pub ignore_mipmap_limit: i32,
}

/// Matches `Unbound.Runtime.TexturePacket` (`managed/UnityEngine/Graphics/RenderProtocol.cs`).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct TexturePacket {
    pub width: i32,
    pub height: i32,
    pub format: i32,
    pub mip_count: i32,
    pub data: *const u8,
    pub data_length: i64,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub aniso_level: i32,
    pub render_target: i32,
    pub depth_bits: i32,
    pub layers: i32,
    pub dimension: i32,
    pub wrap_w: i32,
    pub logical_width: i32,
    pub logical_height: i32,
}

/// GPU adapter identity reported to managed `MachineIdentity` / `SystemInfo`.
#[derive(Debug, Clone)]
pub struct AndroidGpuIdentity {
    pub device_type: &'static str,
    pub name: String,
    pub vendor: String,
    pub version: String,
    pub vendor_id: i32,
    pub device_id: i32,
}

/// A cached GPU mesh upload submitted from managed `UnityEngine.Mesh` (12 floats per vertex).
#[derive(Debug, Clone)]
pub struct MeshUpload {
    pub mesh_id: u64,
    pub vertices: Vec<f32>,
    pub indices: Vec<u32>,
}

#[derive(Debug, Clone)]
pub enum TextureUploadData {
    Rgba8(Vec<u8>),
    Compressed {
        format: unbound_bundle::utex::UtexFormat,
        blocks: Vec<u8>,
    },
}

/// A texture upload (bottom-up Unity row layout, either RGBA8 or GPU-compressed ETC2/ASTC blocks)
/// queued for `AndroidRenderer`.
#[derive(Debug, Clone)]
pub struct TextureUpload {
    pub handle: u64,
    pub width: u32,
    pub height: u32,
    pub srgb: bool,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub data: TextureUploadData,
}

/// An offscreen `RenderTexture` allocation/update request queued for `AndroidRenderer`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RenderTargetSpec {
    pub handle: u64,
    pub width: u32,
    pub height: u32,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
}

/// A single draw command inside a render pass (either cached `mesh_id != 0` or dynamic vertex/index
/// slice inside `FrameSceneState::dynamic_vertices` / `dynamic_indices`).
#[derive(Debug, Clone, Copy)]
pub struct DrawCmd {
    pub mesh_id: u64,
    pub texture_id: u64,
    pub bump_texture_id: u64,
    pub state_flags: u64,
    pub model: [f32; 16],
    pub color: [f32; 4],
    pub outline_color: [f32; 4],
    /// `[mode as f32, p1, p2, p3]`.
    pub params: [f32; 4],
    /// `[receive_shadows, has_bump_map, alpha_cutoff, shading_hint]` for lit 3D draws.
    pub pbr_extra: [f32; 4],
    /// Screen-space clip rect `[x_min, y_min, x_max, y_max]` (bottom-left origin, in pixels).
    pub clip_rect: [f32; 4],
    pub dynamic_index_start: u32,
    pub dynamic_index_count: u32,
}

/// A render pass (offscreen `RenderTexture` camera pass, screen camera pass, or screen-space overlay UI pass).
#[derive(Debug, Clone)]
pub struct RenderPassCmd {
    /// Non-zero handle of the offscreen `RenderTexture` color+depth target; `0` renders to swapchain.
    pub target_texture_id: u64,
    pub target_width: u32,
    pub target_height: u32,
    pub is_overlay: bool,
    pub clear_flags: u32,
    pub clear_color: [f32; 4],
    pub view_proj: [f32; 16],
    pub lighting: SceneLightingUniform,
    pub draws: Vec<DrawCmd>,
}

/// Scene render state populated by `Unbound.AndroidHost` during `Tick` and consumed by `AndroidRenderer`.
#[derive(Debug, Clone, Default)]
pub struct FrameSceneState {
    pub has_frame: bool,
    pub passes: Vec<RenderPassCmd>,
    pub pending_mesh_uploads: Vec<MeshUpload>,
    pub pending_texture_uploads: Vec<TextureUpload>,
    pub pending_render_targets: Vec<RenderTargetSpec>,
    pub pending_texture_releases: Vec<u64>,
    pub dynamic_vertices: Vec<f32>,
    pub dynamic_indices: Vec<u32>,
}

static SCENE_STATE: OnceLock<Mutex<FrameSceneState>> = OnceLock::new();

pub fn scene_state() -> &'static Mutex<FrameSceneState> {
    SCENE_STATE.get_or_init(|| Mutex::new(FrameSceneState::default()))
}

// -----------------------------------------------------------------------------
// Touch input, hardware key events, haptics & lifecycle bridge
// -----------------------------------------------------------------------------

pub type AndroidLifecycleCallback =
    unsafe extern "C" fn(kind: i32, value: i32, payload: *const c_char);

static LIFECYCLE_CALLBACK: Mutex<Option<AndroidLifecycleCallback>> = Mutex::new(None);

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_poll_touches(
    out: *mut AndroidTouchEvent,
    max_count: i32,
) -> i32 {
    if out.is_null() || max_count <= 0 {
        return 0;
    }
    let slice = unsafe { std::slice::from_raw_parts_mut(out, max_count as usize) };
    unbound_mobile_runtime::input::poll_touch_events(slice) as i32
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_set_target_frame_rate(fps: i32) {
    unbound_mobile_runtime::input::set_target_frame_rate(fps);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_poll_key_events(
    out: *mut AndroidKeyEvent,
    max_count: i32,
) -> i32 {
    if out.is_null() || max_count <= 0 {
        return 0;
    }
    let slice = unsafe { std::slice::from_raw_parts_mut(out, max_count as usize) };
    unbound_mobile_runtime::input::poll_key_events(slice) as i32
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_set_back_button_leaves_app(leaves: i32) {
    unbound_mobile_runtime::input::set_back_button_leaves_app(leaves != 0);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_vibrate() {
    let _ = crate::jni_bridge::vibrate_device(400);
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_register_lifecycle_callback(
    callback: Option<AndroidLifecycleCallback>,
) {
    if let Ok(mut slot) = LIFECYCLE_CALLBACK.lock() {
        *slot = callback;
    }
}

/// Dispatches an Android Activity lifecycle event (`1=Pause`, `2=Focus`, `3=LowMemory`, `4=DeepLink`)
/// into the registered managed `AndroidEntry.OnLifecycle` callback.
pub fn dispatch_lifecycle(kind: i32, value: i32, payload: Option<&str>) {
    let cb = LIFECYCLE_CALLBACK.lock().ok().and_then(|g| *g);
    let Some(callback) = cb else {
        return;
    };
    match payload.and_then(|s| CString::new(s).ok()) {
        Some(cstr) => unsafe { callback(kind, value, cstr.as_ptr()) },
        None => unsafe { callback(kind, value, std::ptr::null()) },
    }
}

// -----------------------------------------------------------------------------
// Display metrics (`Screen.safeArea`, `Screen.cutouts`, `Screen.dpi`, `Screen.orientation`)
// -----------------------------------------------------------------------------

/// Blittable display metrics snapshot matching `Unbound.AndroidHost.AndroidDisplayMetrics`.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AndroidDisplayMetrics {
    pub version: u64,
    pub dpi: f32,
    pub safe_x: f32,
    pub safe_y: f32,
    pub safe_width: f32,
    pub safe_height: f32,
    pub orientation: i32,
    pub cutout_count: i32,
    pub cutouts: [AndroidCutoutRect; MAX_ANDROID_CUTOUTS],
}

impl Default for AndroidDisplayMetrics {
    fn default() -> Self {
        Self {
            version: 0,
            dpi: 0.0,
            safe_x: 0.0,
            safe_y: 0.0,
            safe_width: 0.0,
            safe_height: 0.0,
            orientation: 0,
            cutout_count: 0,
            cutouts: [AndroidCutoutRect::default(); MAX_ANDROID_CUTOUTS],
        }
    }
}

#[derive(Debug, Clone, Copy)]
struct RawAndroidDisplayMetrics {
    version: u64,
    dpi: f32,
    inset_left: i32,
    inset_top: i32,
    inset_right: i32,
    inset_bottom: i32,
    orientation: i32,
    cutout_count: usize,
    raw_cutouts_ltrb: [[i32; 4]; MAX_ANDROID_CUTOUTS],
}

impl Default for RawAndroidDisplayMetrics {
    fn default() -> Self {
        Self {
            version: 0,
            dpi: 0.0,
            inset_left: 0,
            inset_top: 0,
            inset_right: 0,
            inset_bottom: 0,
            orientation: 0,
            cutout_count: 0,
            raw_cutouts_ltrb: [[0; 4]; MAX_ANDROID_CUTOUTS],
        }
    }
}

static DISPLAY_METRICS: OnceLock<Mutex<RawAndroidDisplayMetrics>> = OnceLock::new();

fn display_metrics_slot() -> &'static Mutex<RawAndroidDisplayMetrics> {
    DISPLAY_METRICS.get_or_init(|| Mutex::new(RawAndroidDisplayMetrics::default()))
}

/// Records fresh Android display metrics from `UnityPlayerActivity`.
#[allow(clippy::too_many_arguments)]
pub fn set_android_display_metrics(
    dpi: f32,
    inset_left: i32,
    inset_top: i32,
    inset_right: i32,
    inset_bottom: i32,
    orientation: i32,
    raw_cutouts_ltrb: &[[i32; 4]],
) {
    if let Ok(mut slot) = display_metrics_slot().lock() {
        slot.version = slot.version.wrapping_add(1).max(1);
        if dpi > 0.0 && dpi.is_finite() {
            slot.dpi = dpi;
        }
        slot.inset_left = inset_left.max(0);
        slot.inset_top = inset_top.max(0);
        slot.inset_right = inset_right.max(0);
        slot.inset_bottom = inset_bottom.max(0);
        if orientation > 0 {
            slot.orientation = orientation;
        }
        let n = raw_cutouts_ltrb.len().min(MAX_ANDROID_CUTOUTS);
        slot.cutout_count = n;
        for (dst, src) in slot.raw_cutouts_ltrb[..n]
            .iter_mut()
            .zip(&raw_cutouts_ltrb[..n])
        {
            *dst = *src;
        }
    }
}

/// Populates `out` with current Android display metrics converted to Unity bottom-left coordinates
/// for `(screen_w, screen_h)`. Returns `1` if valid metrics were written, `0` otherwise.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_get_display_metrics(
    screen_w: i32,
    screen_h: i32,
    out: *mut AndroidDisplayMetrics,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    let Ok(slot) = display_metrics_slot().lock() else {
        return 0;
    };
    let raw = *slot;
    drop(slot);
    let (safe, cutouts, cutout_count) = compute_android_safe_area_and_cutouts(
        screen_w,
        screen_h,
        raw.inset_left,
        raw.inset_top,
        raw.inset_right,
        raw.inset_bottom,
        &raw.raw_cutouts_ltrb[..raw.cutout_count],
    );
    let orientation = if raw.orientation > 0 {
        raw.orientation
    } else if screen_w > screen_h {
        3 // LandscapeLeft
    } else {
        1 // Portrait
    };
    unsafe {
        *out = AndroidDisplayMetrics {
            version: raw.version,
            dpi: raw.dpi,
            safe_x: safe[0],
            safe_y: safe[1],
            safe_width: safe[2],
            safe_height: safe[3],
            orientation,
            cutout_count: cutout_count as i32,
            cutouts,
        };
    }
    1
}

// -----------------------------------------------------------------------------
// Extracted asset index & decoded texture pixel cache
// -----------------------------------------------------------------------------

#[derive(Clone)]
struct IndexedAsset {
    guid: String,
    unity_path: String,
    local_file: PathBuf,
    kind: String,
    main_file_id: i64,
    texture: Option<PackedTextureMeta>,
}

struct DecodedTexture {
    width: u32,
    height: u32,
    rgba_bottom_up: Vec<u8>,
}

#[derive(Default)]
struct ExtractedAssetTable {
    data_dir: PathBuf,
    unity_to_local: HashMap<String, PathBuf>,
    by_guid: HashMap<String, IndexedAsset>,
    by_path: HashMap<String, IndexedAsset>,
    resources_by_key: HashMap<String, Vec<IndexedAsset>>,
    /// Cached `(width, height)` of decoded textures so `texture-sprites` resolves full-rect sprites
    /// without retaining raw RGBA8 CPU buffers in native heap after GPU upload.
    texture_dimensions: HashMap<String, (u32, u32)>,
    shaders_by_name: Option<HashMap<String, String>>,
}

static EXTRACTED_ASSETS: OnceLock<Mutex<ExtractedAssetTable>> = OnceLock::new();

fn extracted_assets() -> &'static Mutex<ExtractedAssetTable> {
    EXTRACTED_ASSETS.get_or_init(|| Mutex::new(ExtractedAssetTable::default()))
}

fn resources_key_from_unity_path(unity_path: &str) -> Option<String> {
    let lower = unity_path.replace('\\', "/");
    let marker = "/Resources/";
    let idx = lower.rfind(marker)?;
    let rel = &lower[idx + marker.len()..];
    if rel.is_empty() {
        return None;
    }
    let without_ext = match rel.rsplit_once('.') {
        Some((stem, ext)) if !ext.contains('/') => stem,
        _ => rel,
    };
    Some(without_ext.to_ascii_lowercase())
}

fn yaml_first_file_id(local_file: &std::path::Path) -> i64 {
    let Ok(text) = std::fs::read_to_string(local_file) else {
        return 0;
    };
    for line in text.lines() {
        if let Some(idx) = line.find('&')
            && line.starts_with("--- !u!")
        {
            let rest = &line[idx + 1..];
            let digits: String = rest
                .chars()
                .take_while(|c| c.is_ascii_digit() || *c == '-')
                .collect();
            if let Ok(id) = digits.parse::<i64>() {
                return id;
            }
        }
    }
    0
}

pub fn register_extracted_assets(data_dir: PathBuf, manifest: &AndroidPackManifest) {
    if let Ok(mut table) = extracted_assets().lock() {
        table.data_dir = data_dir.clone();
        table.unity_to_local.clear();
        table.by_guid.clear();
        table.by_path.clear();
        table.resources_by_key.clear();
        table.texture_dimensions.clear();
        table.shaders_by_name = None;
        for scene in &manifest.scenes {
            let local = data_dir.join(&scene.pack_path);
            table
                .unity_to_local
                .insert(scene.unity_path.clone(), local.clone());
            table.unity_to_local.insert(scene.pack_path.clone(), local);
        }
        for asset in &manifest.assets {
            let local = data_dir.join(asset);
            table.unity_to_local.insert(asset.clone(), local.clone());
            if let Some(stripped) = asset.strip_prefix("assets/") {
                table.unity_to_local.insert(stripped.to_string(), local);
            }
        }
        for entry in &manifest.asset_index {
            let local = data_dir.join(&entry.pack_path);
            table
                .unity_to_local
                .insert(entry.unity_path.clone(), local.clone());
            let main_file_id = if entry.kind == "yaml" {
                yaml_first_file_id(&local)
            } else if entry.kind == "model"
                && local.extension().and_then(|e| e.to_str()) == Some("umesh")
            {
                unbound_bundle::umesh::read_main_file_id_from_file(&local).unwrap_or(0)
            } else {
                0
            };
            let indexed = IndexedAsset {
                guid: entry.guid.to_ascii_lowercase(),
                unity_path: entry.unity_path.clone(),
                local_file: local,
                kind: entry.kind.clone(),
                main_file_id,
                texture: entry.texture.clone(),
            };
            if let Some(key) = resources_key_from_unity_path(&entry.unity_path) {
                table
                    .resources_by_key
                    .entry(key)
                    .or_default()
                    .push(indexed.clone());
            }
            table.by_guid.insert(indexed.guid.clone(), indexed.clone());
            table
                .by_path
                .insert(indexed.unity_path.to_ascii_lowercase(), indexed);
        }
    }
    document_loader().invalidate(None);
}

static DOCUMENT_LOADER: OnceLock<
    unbound_scene::DocumentLoader<fn(unbound_yaml::Guid) -> Option<PathBuf>>,
> = OnceLock::new();

fn locate_android_asset_by_guid(guid: unbound_yaml::Guid) -> Option<PathBuf> {
    let hex = guid.to_string().to_ascii_lowercase();
    let table = extracted_assets().lock().ok()?;
    let indexed = table.by_guid.get(&hex)?;
    indexed
        .local_file
        .is_file()
        .then(|| indexed.local_file.clone())
}

/// The name a ShaderLab file declares: `Shader "Group/Name"` (after an optional UTF-8 BOM).
fn declared_shader_name(text: &str) -> Option<&str> {
    text.trim_start_matches('\u{feff}')
        .lines()
        .find_map(|l| {
            l.trim_start_matches('\u{feff}')
                .trim_start()
                .strip_prefix("Shader")
        })
        .and_then(|rest| rest.split('"').nth(1))
}

/// Resolves a project shader's GUID by declared ShaderLab name, caching the scan lazily.
/// Matches Unity 6000.0.71f1: when several files declare the same name, the first by asset path wins.
fn find_packed_shader_guid(name: &str) -> Option<String> {
    if name.is_empty() {
        return None;
    }
    let mut table = extracted_assets().lock().ok()?;
    if table.shaders_by_name.is_none() {
        let mut first: HashMap<String, (String, String)> = HashMap::new();
        for asset in table.by_guid.values() {
            if asset.kind != "shader" && !asset.unity_path.to_ascii_lowercase().ends_with(".shader")
            {
                continue;
            }
            let Ok(text) = std::fs::read_to_string(&asset.local_file) else {
                continue;
            };
            if let Some(declared) = declared_shader_name(&text) {
                match first.get(declared) {
                    Some((path, _)) if path.as_str() <= asset.unity_path.as_str() => {}
                    _ => {
                        first.insert(
                            declared.to_string(),
                            (asset.unity_path.clone(), asset.guid.clone()),
                        );
                    }
                }
            }
        }
        table.shaders_by_name = Some(
            first
                .into_iter()
                .map(|(shader_name, (_, guid))| (shader_name, guid))
                .collect(),
        );
    }
    table.shaders_by_name.as_ref()?.get(name).cloned()
}

fn synthesize_android_umesh(
    _guid: unbound_yaml::Guid,
    file: &std::path::Path,
) -> Option<anyhow::Result<Vec<unbound_yaml::Document>>> {
    if !file
        .extension()
        .and_then(|e| e.to_str())
        .is_some_and(|e| e.eq_ignore_ascii_case("umesh"))
    {
        return None;
    }
    Some(
        unbound_bundle::umesh::read_docs_blob_from_file(file)
            .and_then(|blob| unbound_scene::decode_documents(&blob)),
    )
}

fn document_loader()
-> &'static unbound_scene::DocumentLoader<fn(unbound_yaml::Guid) -> Option<PathBuf>> {
    DOCUMENT_LOADER.get_or_init(|| {
        unbound_scene::DocumentLoader::new(
            locate_android_asset_by_guid as fn(unbound_yaml::Guid) -> Option<PathBuf>,
        )
        .with_synthesizer(Box::new(synthesize_android_umesh))
    })
}

static NATIVE_LIB_DIR: OnceLock<PathBuf> = OnceLock::new();

fn is_runtime_or_system_lib(so_name: &str) -> bool {
    matches!(
        so_name,
        "libunbound.so"
            | "libunbound_physx.so"
            | "libcoreclr.so"
            | "libcrypto.so"
            | "libssl.so"
            | "libc.so"
            | "libm.so"
            | "libdl.so"
            | "liblog.so"
            | "libz.so"
            | "libandroid.so"
            | "libEGL.so"
            | "libGLESv2.so"
            | "libGLESv3.so"
            | "libvulkan.so"
            | "libstdc++.so"
            | "libc++_shared.so"
    ) || so_name.starts_with("libSystem.")
}

/// Resolves a managed P/Invoke native library name against packaged `.so` files in the APK's
/// native library directory, loading it through Java's `System.loadLibrary` (so ART runs
/// `JNI_OnLoad` with the app `ClassLoader`) and `UnityPluginLoad` before returning its `dlopen`
/// handle. Returns null for system or runtime libraries so .NET falls back to its default loader.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_resolve_native_library(
    name: *const u8,
    len: i32,
) -> *mut c_void {
    if name.is_null() || len <= 0 {
        return std::ptr::null_mut();
    }
    let slice = unsafe { std::slice::from_raw_parts(name, len as usize) };
    let Ok(raw) = std::str::from_utf8(slice) else {
        return std::ptr::null_mut();
    };
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.contains('/') || trimmed.contains('\\') {
        return std::ptr::null_mut();
    }
    let so_name = if trimmed.starts_with("lib") && trimmed.ends_with(".so") {
        trimmed.to_string()
    } else if trimmed.ends_with(".so") {
        format!("lib{trimmed}")
    } else if trimmed.starts_with("lib") {
        format!("{trimmed}.so")
    } else {
        format!("lib{trimmed}.so")
    };
    if is_runtime_or_system_lib(&so_name) {
        return std::ptr::null_mut();
    }
    let Some(dir) = NATIVE_LIB_DIR.get() else {
        return std::ptr::null_mut();
    };
    if !dir.join(&so_name).is_file() {
        return std::ptr::null_mut();
    }
    crate::plugins::ensure_plugin_loaded_handle(&so_name)
}

fn resolve_local_document_path(req_path: &str) -> Option<PathBuf> {
    let trimmed = req_path.strip_prefix("raw:").unwrap_or(req_path);
    let normalized = trimmed.replace('\\', "/");
    if let Ok(table) = extracted_assets().lock() {
        let lower = normalized.to_ascii_lowercase();
        if let Some(indexed) = table.by_guid.get(&lower)
            && indexed.local_file.is_file()
        {
            return Some(indexed.local_file.clone());
        }
        if let Some(indexed) = table.by_path.get(&lower)
            && indexed.local_file.is_file()
        {
            return Some(indexed.local_file.clone());
        }
        if let Some(p) = table.unity_to_local.get(&normalized)
            && p.is_file()
        {
            return Some(p.clone());
        }
        let direct = table.data_dir.join(&normalized);
        if direct.is_file() {
            return Some(direct);
        }
        let under_assets = table.data_dir.join("assets").join(&normalized);
        if under_assets.is_file() {
            return Some(under_assets);
        }
    }
    let as_path = PathBuf::from(&normalized);
    as_path.is_file().then_some(as_path)
}

fn decode_image_bytes_bottom_up(bytes: &[u8]) -> Option<(u32, u32, bool, Vec<u8>)> {
    let is_jpeg = bytes.len() >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
    let img = image::load_from_memory(bytes).ok()?;
    let rgba = img.to_rgba8();
    let (w, h) = rgba.dimensions();
    let mut raw = rgba.into_raw();
    flip_rows_rgba8(&mut raw, w as usize, h as usize);
    Some((w, h, is_jpeg, raw))
}

fn decode_indexed_texture(guid_lower: &str) -> Option<(IndexedAsset, DecodedTexture)> {
    let indexed = extracted_assets()
        .lock()
        .ok()
        .and_then(|t| t.by_guid.get(guid_lower).cloned())?;
    let file_bytes = std::fs::read(&indexed.local_file).ok()?;
    let (w, h, rgba_bottom_up) = if unbound_bundle::utex::is_utex(&file_bytes) {
        let utex = unbound_bundle::utex::decode(&file_bytes).ok()?;
        let rgba = unbound_bundle::utex::decode_to_rgba8(
            utex.format,
            utex.width,
            utex.height,
            utex.blocks(),
        )
        .ok()?;
        (utex.width, utex.height, rgba)
    } else {
        let (w, h, _, rgba) = decode_image_bytes_bottom_up(&file_bytes)?;
        (w, h, rgba)
    };
    if let Ok(mut table) = extracted_assets().lock() {
        table
            .texture_dimensions
            .insert(guid_lower.to_string(), (w, h));
    }
    let decoded = DecodedTexture {
        width: w,
        height: h,
        rgba_bottom_up,
    };
    Some((indexed, decoded))
}

// -----------------------------------------------------------------------------
// C-ABI runtime callbacks exported from libunbound.so for Unbound.AndroidHost
// -----------------------------------------------------------------------------

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_log(level: i32, text: *const u8, length: i32) {
    if text.is_null() || length <= 0 {
        return;
    }
    let slice = unsafe { std::slice::from_raw_parts(text, length as usize) };
    let msg = String::from_utf8_lossy(slice);
    match level {
        0 | 1 | 4 => crate::android_log_error(&format!("[Unity] {msg}")),
        2 => crate::android_log_warn(&format!("[Unity] {msg}")),
        _ => crate::android_log_info(&format!("[Unity] {msg}")),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_free_buffer(buf: NativeBuffer) {
    if !buf.data.is_null() && buf.length > 0 {
        let len = buf.length as usize;
        unsafe { drop(Vec::from_raw_parts(buf.data, len, len)) };
    }
}

pub(crate) fn resolve_packed_asset_file_by_guid(guid: &str) -> Option<PathBuf> {
    let key = guid.to_ascii_lowercase();
    extracted_assets()
        .lock()
        .ok()
        .and_then(|t| t.by_guid.get(&key).map(|e| e.local_file.clone()))
}

/// Imports a packed texture asset by GUID (uploading host-compressed `.utex` ETC2/ASTC blocks
/// directly to the GPU when present, otherwise decoding PNG/JPG/TGA/BMP/GIF to RGBA8) and fills
/// `out_info` matching `Native.ImportTexture`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_import_texture(
    handle: u64,
    guid: *const u8,
    guid_len: i32,
    out_info: *mut ImportedTextureInfo,
) -> i32 {
    if guid.is_null() || guid_len <= 0 || out_info.is_null() {
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(guid, guid_len as usize) };
    let guid_str = String::from_utf8_lossy(slice).to_ascii_lowercase();
    let Some(indexed) = extracted_assets()
        .lock()
        .ok()
        .and_then(|t| t.by_guid.get(&guid_str).cloned())
    else {
        return 1;
    };
    let Ok(file_bytes) = std::fs::read(&indexed.local_file) else {
        return 1;
    };

    let meta = indexed.texture.as_ref();
    let filter_mode = meta.map(|m| m.filter_mode).unwrap_or(1);
    let wrap_u = meta.map(|m| m.wrap_u).unwrap_or(1);
    let wrap_v = meta.map(|m| m.wrap_v).unwrap_or(1);
    let wrap_w = meta.map(|m| m.wrap_w).unwrap_or(1);
    let aniso_level = meta.map(|m| m.aniso_level).unwrap_or(1);
    let readable = meta.map(|m| m.readable).unwrap_or(false);
    let sprite_count = meta.map(|m| m.sprites.len() as i32).unwrap_or(0);

    let (width, height, srgb, texture_format, upload_data) =
        if unbound_bundle::utex::is_utex(&file_bytes) {
            let Ok(utex) = unbound_bundle::utex::decode(&file_bytes) else {
                return 1;
            };
            let srgb = meta.map(|m| m.srgb).unwrap_or(utex.srgb);
            let w = utex.width;
            let h = utex.height;
            let fmt = utex.format;
            let unity_fmt = fmt.unity_texture_format();
            let upload_data = if fmt == unbound_bundle::utex::UtexFormat::Rgba8 {
                TextureUploadData::Rgba8(utex.into_base_blocks())
            } else {
                TextureUploadData::Compressed {
                    format: fmt,
                    blocks: utex.into_base_blocks(),
                }
            };
            (w, h, srgb, unity_fmt, upload_data)
        } else {
            let Some((w, h, is_jpeg, mut rgba_bottom_up)) =
                decode_image_bytes_bottom_up(&file_bytes)
            else {
                return 1;
            };
            if !is_jpeg && meta.map(|m| m.alpha_is_transparency).unwrap_or(false) {
                dilate_transparent_edges_rgba8(&mut rgba_bottom_up, w, h);
            }
            let srgb = meta.map(|m| m.srgb).unwrap_or(true);
            (
                w,
                h,
                srgb,
                4, // TextureFormat.RGBA32
                TextureUploadData::Rgba8(rgba_bottom_up),
            )
        };

    if let Ok(mut table) = extracted_assets().lock() {
        table.texture_dimensions.insert(guid_str, (width, height));
    }

    if let Ok(mut state) = scene_state().lock() {
        state.pending_texture_uploads.push(TextureUpload {
            handle,
            width,
            height,
            srgb,
            filter_mode,
            wrap_u,
            wrap_v,
            data: upload_data,
        });
    }

    let is_cubemap = meta.map(|m| m.is_cubemap).unwrap_or(false);
    unsafe {
        *out_info = ImportedTextureInfo {
            width: width as i32,
            height: height as i32,
            mip_count: 1,
            srgb: i32::from(srgb),
            filter_mode,
            wrap_u,
            wrap_v,
            aniso_level,
            readable: i32::from(readable),
            sprite_count,
            format: if srgb { 0 } else { 1 },
            dimension: if is_cubemap { 4 } else { 2 },
            wrap_w,
            texture_format,
            usage_mode: 0,
            ignore_mipmap_limit: 0,
        };
    }
    0
}

/// Uploads a script-created or runtime-updated texture (`Texture2D.Apply`, `LoadImage`, TMP SDF
/// `Alpha8` font atlases, procedural textures) to `AndroidRenderer`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_upload_texture(handle: u64, packet: *const TexturePacket) {
    if packet.is_null() || handle == 0 {
        return;
    }
    let pkt = unsafe { &*packet };
    if pkt.width <= 0 || pkt.height <= 0 {
        return;
    }
    if pkt.render_target != 0 {
        if let Ok(mut state) = scene_state().lock() {
            state.pending_render_targets.push(RenderTargetSpec {
                handle,
                width: pkt.width as u32,
                height: pkt.height as u32,
                filter_mode: pkt.filter_mode,
                wrap_u: pkt.wrap_u,
                wrap_v: pkt.wrap_v,
            });
        }
        return;
    }
    let w = pkt.width as usize;
    let h = pkt.height as usize;
    let pixel_count = w.saturating_mul(h);
    if pixel_count == 0 {
        return;
    }
    let src = if !pkt.data.is_null() && pkt.data_length > 0 {
        unsafe { std::slice::from_raw_parts(pkt.data, pkt.data_length as usize) }
    } else {
        &[]
    };

    if let Some((utex_fmt, compressed_srgb)) =
        unbound_bundle::utex::UtexFormat::from_gpu_packet_format(pkt.format)
    {
        let expected = utex_fmt.expected_byte_len(pkt.width as u32, pkt.height as u32);
        if src.len() >= expected {
            if let Ok(mut state) = scene_state().lock() {
                state.pending_texture_uploads.push(TextureUpload {
                    handle,
                    width: pkt.width as u32,
                    height: pkt.height as u32,
                    srgb: compressed_srgb,
                    filter_mode: pkt.filter_mode,
                    wrap_u: pkt.wrap_u,
                    wrap_v: pkt.wrap_v,
                    data: TextureUploadData::Compressed {
                        format: utex_fmt,
                        blocks: src[..expected].to_vec(),
                    },
                });
            }
            return;
        }
    }

    let mut rgba = Vec::with_capacity(pixel_count * 4);
    let srgb = pkt.format == 0;
    match pkt.format {
        // RGBA8 (sRGB or Linear)
        0 | 1 => {
            let need = pixel_count * 4;
            if src.len() >= need {
                rgba.extend_from_slice(&src[..need]);
            } else {
                rgba.resize(need, 255);
            }
        }
        // Alpha8 (TMP SDF & legacy Font atlases): expand to white RGB + alpha.
        3 => {
            if src.len() >= pixel_count {
                for &a in &src[..pixel_count] {
                    rgba.extend_from_slice(&[255, 255, 255, a]);
                }
            } else {
                rgba.resize(pixel_count * 4, 0);
            }
        }
        // RGBAFloat / RGBAHalf (f32x4 upload stream)
        2 | 9 => {
            let need = pixel_count * 16;
            if src.len() >= need {
                for px in src[..need].chunks_exact(16) {
                    for c in px.chunks_exact(4) {
                        let f = f32::from_le_bytes([c[0], c[1], c[2], c[3]]);
                        rgba.push((f.clamp(0.0, 1.0) * 255.0 + 0.5) as u8);
                    }
                }
            } else {
                rgba.resize(pixel_count * 4, 255);
            }
        }
        // Single-channel float (R32F / R16F / R16 unorm sent as f32x4 or f32)
        6 | 11 | 16 => {
            let need_f4 = pixel_count * 16;
            if src.len() >= need_f4 {
                for px in src[..need_f4].chunks_exact(16) {
                    let f = f32::from_le_bytes([px[0], px[1], px[2], px[3]]);
                    let v = (f.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
                    rgba.extend_from_slice(&[v, v, v, 255]);
                }
            } else {
                rgba.resize(pixel_count * 4, 255);
            }
        }
        _ => {
            // Fallback: treat raw RGBA8 if buffer fits, else solid white.
            let need = pixel_count * 4;
            if src.len() >= need {
                rgba.extend_from_slice(&src[..need]);
            } else {
                rgba.resize(need, 255);
            }
        }
    }

    if let Ok(mut state) = scene_state().lock() {
        state.pending_texture_uploads.push(TextureUpload {
            handle,
            width: pkt.width as u32,
            height: pkt.height as u32,
            srgb,
            filter_mode: pkt.filter_mode,
            wrap_u: pkt.wrap_u,
            wrap_v: pkt.wrap_v,
            data: TextureUploadData::Rgba8(rgba),
        });
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_release_texture(handle: u64) {
    if handle == 0 {
        return;
    }
    if let Ok(mut state) = scene_state().lock() {
        state.pending_texture_releases.push(handle);
    }
}

/// Decodes in-memory PNG/JPG/TGA/BMP/GIF bytes for `ImageConversion.LoadImage` into bottom-up RGBA8.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_image_decode(
    bytes: *const u8,
    length: i32,
    out_width: *mut i32,
    out_height: *mut i32,
    out_is_jpeg: *mut i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if bytes.is_null()
        || length <= 0
        || out_width.is_null()
        || out_height.is_null()
        || out_is_jpeg.is_null()
        || out_buf.is_null()
    {
        return 0;
    }
    let slice = unsafe { std::slice::from_raw_parts(bytes, length as usize) };
    let Some((w, h, is_jpeg, raw)) = decode_image_bytes_bottom_up(slice) else {
        unsafe { *out_buf = NativeBuffer::empty() };
        return 0;
    };
    unsafe {
        *out_width = w as i32;
        *out_height = h as i32;
        *out_is_jpeg = i32::from(is_jpeg);
        *out_buf = NativeBuffer::from_vec(raw);
    }
    1
}

/// Rasterizes a legacy `UnityEngine.Font` glyph into an 8-bit top-row-first coverage buffer.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_font_glyph(
    font: u64,
    codepoint: u32,
    size: f32,
    style: i32,
    out_info: *mut crate::fonts::GlyphInfo,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_info.is_null() || out_buf.is_null() {
        return 0;
    }
    unsafe {
        *out_info = crate::fonts::GlyphInfo::default();
        *out_buf = NativeBuffer::empty();
    }
    let Some((info, cov)) = crate::fonts::render_legacy_glyph(font, codepoint, size, style) else {
        return 0;
    };
    unsafe {
        *out_info = info;
        if !cov.is_empty() {
            *out_buf = NativeBuffer::from_vec(cov);
        }
    }
    1
}

/// Returns the TrueType/OpenType glyph index for `codepoint` in `font` (or 0 if missing).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_font_glyph_index(font: u64, codepoint: u32) -> u32 {
    crate::fonts::glyph_index(font, codepoint)
}

/// Rasterizes a TextCore/TMP glyph by glyph index for dynamic font atlases.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_font_render_glyph(
    font: u64,
    glyph: u32,
    pixel_size: i32,
    load_flags: i32,
    render_mode: i32,
    padding: i32,
    out_info: *mut crate::fonts::TextCoreGlyphInfo,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_info.is_null() || out_buf.is_null() {
        return 0;
    }
    unsafe {
        *out_info = crate::fonts::TextCoreGlyphInfo::default();
        *out_buf = NativeBuffer::empty();
    }
    let Some((info, pixels)) = crate::fonts::render_textcore_glyph(
        font,
        glyph,
        pixel_size,
        load_flags,
        render_mode,
        padding,
    ) else {
        return 0;
    };
    unsafe {
        *out_info = info;
        if !pixels.is_empty() {
            *out_buf = NativeBuffer::from_vec(pixels);
        }
    }
    1
}

/// Handles `Unbound.Runtime.Native.Call(method, request)` for the standalone Android player.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_call(
    method: *const u8,
    method_len: i32,
    request: *const u8,
    request_len: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 1;
    }
    let name = if !method.is_null() && method_len > 0 {
        let s = unsafe { std::slice::from_raw_parts(method, method_len as usize) };
        String::from_utf8_lossy(s)
    } else {
        std::borrow::Cow::Borrowed("")
    };
    let req_str = if !request.is_null() && request_len > 0 {
        let s = unsafe { std::slice::from_raw_parts(request, request_len as usize) };
        String::from_utf8_lossy(s)
    } else {
        std::borrow::Cow::Borrowed("{}")
    };
    match name.as_ref() {
        "asset-info" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let guid = req_json
                .get("guid")
                .and_then(|v| v.as_str())
                .map(|s| s.to_ascii_lowercase());
            let path = req_json
                .get("path")
                .and_then(|v| v.as_str())
                .map(|s| s.replace('\\', "/").to_ascii_lowercase());
            let found = extracted_assets().lock().ok().and_then(|t| {
                if let Some(g) = guid.as_deref() {
                    t.by_guid.get(g).cloned()
                } else if let Some(p) = path.as_deref() {
                    t.by_path.get(p).cloned()
                } else {
                    None
                }
            });
            if let Some(a) = found {
                let reply = serde_json::json!({
                    "guid": a.guid,
                    "path": a.unity_path,
                    "file": a.local_file.to_string_lossy(),
                    "kind": a.kind,
                    "mainFileId": a.main_file_id,
                    "importer": serde_json::Value::Null,
                    "importerFileId": 0,
                    "listedKind": a.kind,
                    "importerOverride": false,
                    "managed": false,
                })
                .to_string();
                unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                0
            } else {
                let err = format!(
                    "no asset {}",
                    guid.as_deref().or(path.as_deref()).unwrap_or("")
                );
                unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                1
            }
        }
        "resources-find" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let key = req_json
                .get("path")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .replace('\\', "/")
                .trim_matches('/')
                .to_ascii_lowercase();
            let folder = req_json
                .get("folder")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let mut list: Vec<serde_json::Value> = Vec::new();
            if let Ok(table) = extracted_assets().lock() {
                if folder {
                    let prefix = if key.is_empty() {
                        String::new()
                    } else {
                        format!("{key}/")
                    };
                    for (k, entries) in &table.resources_by_key {
                        if k.starts_with(&prefix) || *k == key {
                            for e in entries {
                                list.push(serde_json::json!({
                                    "guid": e.guid,
                                    "path": e.unity_path,
                                }));
                            }
                        }
                    }
                } else if let Some(entries) = table.resources_by_key.get(&key) {
                    for e in entries {
                        list.push(serde_json::json!({
                            "guid": e.guid,
                            "path": e.unity_path,
                        }));
                    }
                }
            }
            let reply = serde_json::Value::Array(list).to_string();
            unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
            0
        }
        "shader-find" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let shader_name = req_json.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let guid = find_packed_shader_guid(shader_name).unwrap_or_default();
            let reply = serde_json::json!(guid).to_string();
            unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
            0
        }
        "texture-sprites" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let guid = req_json
                .get("guid")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_ascii_lowercase();
            let (tex_name, dims, sprites) = extracted_assets()
                .lock()
                .ok()
                .and_then(|t| {
                    let a = t.by_guid.get(&guid)?;
                    let dims = t
                        .texture_dimensions
                        .get(&guid)
                        .map(|&(w, h)| (w as f32, h as f32));
                    let name = a
                        .local_file
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or("")
                        .to_string();
                    let list = a
                        .texture
                        .as_ref()
                        .map(|m| m.sprites.clone())
                        .unwrap_or_default();
                    Some((name, dims, list))
                })
                .unwrap_or_default();
            let json_sprites: Vec<serde_json::Value> = sprites
                .iter()
                .map(|s| {
                    let mut rect = s.rect;
                    if let Some((dw, dh)) = dims
                        && sprites.len() == 1
                        && rect[2] <= 1.0
                        && rect[3] <= 1.0
                        && dw > 1.0
                    {
                        rect = [0.0, 0.0, dw, dh];
                    }
                    serde_json::json!({
                        "fileId": s.file_id,
                        "name": s.name,
                        "spriteId": s.sprite_id,
                        "rect": rect,
                        "pivot": s.pivot,
                        "border": s.border,
                        "pixelsPerUnit": s.pixels_per_unit,
                        "meshType": s.mesh_type,
                        "polygon": false,
                    })
                })
                .collect();
            let reply = serde_json::json!({
                "name": tex_name,
                "sprites": json_sprites,
            })
            .to_string();
            unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
            0
        }
        "texture-pixels" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let guid = req_json
                .get("guid")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_ascii_lowercase();
            if let Some((_, decoded)) = decode_indexed_texture(&guid) {
                let reply = serde_json::json!({
                    "width": decoded.width,
                    "height": decoded.height,
                    "format": 0,
                    "rgba": base64_encode(&decoded.rgba_bottom_up),
                })
                .to_string();
                unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                0
            } else {
                let err = format!("texture-pixels: asset {guid} not decoded");
                unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                1
            }
        }
        "texture-sampler-state" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"0.0".to_vec()) };
            0
        }
        "texture-mipmap-limit" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"0".to_vec()) };
            0
        }
        "font-open" => {
            let resolve_guid = |guid: &str| {
                let lower = guid.to_ascii_lowercase();
                let table = extracted_assets().lock().ok()?;
                let indexed = table.by_guid.get(&lower)?;
                indexed
                    .local_file
                    .is_file()
                    .then(|| indexed.local_file.clone())
            };
            let resolve_path = |path: &str| resolve_local_document_path(path);
            match crate::fonts::open(&req_str, resolve_guid, resolve_path) {
                Ok(val) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(val.to_string().into_bytes()) };
                    0
                }
                Err(err) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    1
                }
            }
        }
        "font-face" => {
            let handle = serde_json::from_str::<serde_json::Value>(&req_str)
                .ok()
                .and_then(|v| v.get("handle").and_then(|h| h.as_u64()))
                .unwrap_or(0);
            match crate::fonts::describe(handle) {
                Ok(val) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(val.to_string().into_bytes()) };
                    0
                }
                Err(err) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    1
                }
            }
        }
        "font-strike" => {
            let parsed = serde_json::from_str::<serde_json::Value>(&req_str).ok();
            let handle = parsed
                .as_ref()
                .and_then(|v| v.get("handle").and_then(|h| h.as_u64()))
                .unwrap_or(0);
            let pixels = parsed
                .as_ref()
                .and_then(|v| v.get("pixels").and_then(|p| p.as_i64()))
                .unwrap_or(16) as i32;
            match crate::fonts::strike(handle, pixels) {
                Ok(val) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(val.to_string().into_bytes()) };
                    0
                }
                Err(err) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    1
                }
            }
        }
        "font-has-character" => {
            let parsed = serde_json::from_str::<serde_json::Value>(&req_str).ok();
            let handle = parsed
                .as_ref()
                .and_then(|v| v.get("handle").and_then(|h| h.as_u64()))
                .unwrap_or(0);
            let cp = parsed
                .as_ref()
                .and_then(|v| v.get("codepoint").and_then(|c| c.as_u64()))
                .unwrap_or(0) as u32;
            let body = if crate::fonts::has_char(handle, cp) {
                b"true".to_vec()
            } else {
                b"false".to_vec()
            };
            unsafe { *out_buf = NativeBuffer::from_vec(body) };
            0
        }
        "font-os-fonts" => {
            let reply = crate::fonts::os_fonts().to_string();
            unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
            0
        }
        "font-kerning"
        | "font-legacy-kerning"
        | "font-single-adjustments"
        | "font-marks"
        | "font-ligatures"
        | "font-pair-adjustments" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"[]".to_vec()) };
            0
        }
        "model-mesh" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let guid = req_json
                .get("guid")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_ascii_lowercase();
            let index = req_json.get("index").and_then(|v| v.as_u64()).unwrap_or(0) as usize;
            let local = extracted_assets()
                .lock()
                .ok()
                .and_then(|t| t.by_guid.get(&guid).map(|a| a.local_file.clone()));
            match local {
                Some(path) => match unbound_bundle::umesh::read_mesh_json_from_file(&path, index) {
                    Ok(json_bytes) => {
                        unsafe { *out_buf = NativeBuffer::from_vec(json_bytes) };
                        0
                    }
                    Err(err) => {
                        let msg = format!("model-mesh {guid}[{index}]: {err:#}");
                        unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                        1
                    }
                },
                None => {
                    let msg = format!("model-mesh: no asset {guid}");
                    unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
        }
        "texture-raw" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let guid = req_json
                .get("guid")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_ascii_lowercase();
            let local = extracted_assets()
                .lock()
                .ok()
                .and_then(|t| t.by_guid.get(&guid).map(|a| a.local_file.clone()));
            match local {
                Some(path) => match std::fs::read(&path)
                    .map_err(anyhow::Error::from)
                    .and_then(|bytes| unbound_bundle::utex::decode(&bytes))
                {
                    Ok(utex) => {
                        let reply = serde_json::json!({
                            "format": utex.format.unity_texture_format(),
                            "raw": base64_encode(utex.blocks()),
                        })
                        .to_string();
                        unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                        0
                    }
                    Err(err) => {
                        let msg = format!("texture-raw {guid}: {err:#}");
                        unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                        1
                    }
                },
                None => {
                    let msg = format!("texture-raw: no asset {guid}");
                    unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
        }
        "texture-decode-blocks" => {
            #[derive(serde::Deserialize)]
            struct DecodeBlocksReq {
                format: i32,
                width: u32,
                height: u32,
                data: String,
            }
            let decoded: anyhow::Result<Vec<u8>> =
                serde_json::from_str::<DecodeBlocksReq>(&req_str)
                    .map_err(anyhow::Error::from)
                    .and_then(|r| {
                        let blocks = crate::bundles::decode_base64(&r.data)?;
                        unbound_bundle::bundle::decode_unity_blocks_to_rgba8(
                            r.format,
                            &blocks,
                            r.width as usize,
                            r.height as usize,
                        )
                        .ok_or_else(|| {
                            anyhow::anyhow!(
                                "failed decoding block format {} ({}x{})",
                                r.format,
                                r.width,
                                r.height
                            )
                        })
                    });
            match decoded {
                Ok(rgba) => {
                    let reply = serde_json::json!({
                        "rgba": base64_encode(&rgba),
                    })
                    .to_string();
                    unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                    0
                }
                Err(err) => {
                    let msg = format!("texture-decode-blocks: {err:#}");
                    unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
        }
        "upload-model-mesh" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"false".to_vec()) };
            0
        }
        "model-messages" => {
            unsafe {
                *out_buf = NativeBuffer::from_vec(br#"{"errors":[],"warnings":[]}"#.to_vec())
            };
            0
        }
        "bundle-open" => {
            let data_dir = extracted_assets()
                .lock()
                .ok()
                .and_then(|t| (!t.data_dir.as_os_str().is_empty()).then(|| t.data_dir.clone()));
            match crate::bundles::open_request(&req_str, data_dir.as_deref()) {
                Ok(reply) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                    0
                }
                Err(err) => {
                    let msg = format!("{err:#}");
                    unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
        }
        "bundle-close" => match crate::bundles::close_request(&req_str) {
            Ok(reply) => {
                unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                0
            }
            Err(err) => {
                let msg = format!("{err:#}");
                unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                1
            }
        },
        "bundle-cache-form" => match crate::bundles::cache_form_request(&req_str) {
            Ok(reply) => {
                unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                0
            }
            Err(err) => {
                let msg = format!("{err:#}");
                unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                1
            }
        },
        "audio-settings"
        | "audio-load-clip"
        | "audio-unload-clip"
        | "audio-reset"
        | "audio-mixer-group"
        | "audio-renderer-start"
        | "audio-renderer-stop"
        | "audio-renderer-count"
        | "audio-renderer-render" => match crate::audio::handle_audio_call(name.as_ref(), &req_str)
        {
            Some(Ok(json)) => {
                unsafe { *out_buf = NativeBuffer::from_vec(json.into_bytes()) };
                0
            }
            Some(Err(err)) => {
                let msg = format!("{name}: {err:#}");
                unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                1
            }
            None => {
                unsafe { *out_buf = NativeBuffer::from_vec(b"{}".to_vec()) };
                0
            }
        },
        "asset-list"
        | "audio-mic-devices"
        | "audio-spatializer-names"
        | "audio-mixer-effect-names" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"[]".to_vec()) };
            0
        }
        "audio-spatializer-name" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"\"\"".to_vec()) };
            0
        }
        "lighting-data" | "realtime-gi-load" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"null".to_vec()) };
            0
        }
        _ => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"{}".to_vec()) };
            0
        }
    }
}

/// Loads a Unity YAML document (`.unity`, `.prefab`, `.mat`, `.asset`) from extracted APK assets
/// and returns its binary node encoding via `unbound_scene::encode_documents`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_load_documents(
    path: *const u8,
    length: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 1;
    }
    unsafe { *out_buf = NativeBuffer::empty() };
    if path.is_null() || length <= 0 {
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(path, length as usize) };
    let req = String::from_utf8_lossy(slice);
    if let Some(bundle_key) = req.strip_prefix("bundle:") {
        match crate::bundles::documents(bundle_key) {
            Ok(encoded) => {
                unsafe { *out_buf = NativeBuffer::from_vec(encoded) };
                return 0;
            }
            Err(e) => {
                let err = format!("failed loading bundle documents {req}: {e:#}");
                unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                return 1;
            }
        }
    }
    let Some(local) = resolve_local_document_path(&req) else {
        let err = format!("Android asset not found: {req}");
        unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
        return 1;
    };
    if local
        .extension()
        .and_then(|e| e.to_str())
        .is_some_and(|e| e.eq_ignore_ascii_case("umesh"))
    {
        match unbound_bundle::umesh::read_docs_blob_from_file(&local) {
            Ok(encoded) => {
                unsafe { *out_buf = NativeBuffer::from_vec(encoded) };
                return 0;
            }
            Err(e) => {
                let err = format!("failed loading .umesh {}: {e:#}", local.display());
                unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                return 1;
            }
        }
    }
    let is_raw = req.starts_with("raw:");
    let docs = if is_raw {
        unbound_scene::read_documents(&local)
    } else {
        document_loader().load(&local)
    };
    let docs = match docs {
        Ok(d) => d,
        Err(e) => {
            let err = format!("failed loading YAML {}: {e:#}", local.display());
            unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
            return 1;
        }
    };
    let encoded = unbound_scene::encode_documents(&docs);
    unsafe { *out_buf = NativeBuffer::from_vec(encoded) };
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_jobs_api() -> *const c_void {
    std::ptr::from_ref(unbound_jobs::ffi::api()).cast()
}

#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_world_api() -> *const c_void {
    std::ptr::from_ref(unbound_world::ffi::api()).cast()
}

/// Resets per-frame render passes and dynamic geometry buffers.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_begin_frame() {
    let Ok(mut state) = scene_state().lock() else {
        return;
    };
    state.has_frame = true;
    state.passes.clear();
    state.dynamic_vertices.clear();
    state.dynamic_indices.clear();
}

/// Starts a camera or overlay UI render pass inside the current frame targeting the swapchain.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_begin_pass(
    is_overlay: i32,
    clear_flags: u32,
    r: f32,
    g: f32,
    b: f32,
    a: f32,
    view_proj_16: *const f32,
) {
    unsafe {
        unbound_android_begin_pass_target(
            0,
            0,
            0,
            is_overlay,
            clear_flags,
            r,
            g,
            b,
            a,
            view_proj_16,
        );
    }
}

/// Starts a render pass targeting either the swapchain (`target_texture_id == 0`) or an offscreen
/// GPU `RenderTexture` (`target_texture_id != 0`) with explicit pixel dimensions.
#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn unbound_android_begin_pass_target(
    target_texture_id: u64,
    target_width: u32,
    target_height: u32,
    is_overlay: i32,
    clear_flags: u32,
    r: f32,
    g: f32,
    b: f32,
    a: f32,
    view_proj_16: *const f32,
) {
    let Ok(mut state) = scene_state().lock() else {
        return;
    };
    state.has_frame = true;
    let mut vp = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    if !view_proj_16.is_null() {
        let slice = unsafe { std::slice::from_raw_parts(view_proj_16, 16) };
        vp.copy_from_slice(slice);
    }
    state.passes.push(RenderPassCmd {
        target_texture_id,
        target_width,
        target_height,
        is_overlay: is_overlay != 0,
        clear_flags,
        clear_color: [r, g, b, a],
        view_proj: vp,
        lighting: SceneLightingUniform::default(),
        draws: Vec::new(),
    });
}

#[allow(clippy::too_many_arguments)]
unsafe fn submit_draw_inner(
    mesh_id: u64,
    texture_id: u64,
    bump_texture_id: u64,
    mode: u32,
    state_flags: u64,
    vertices: *const f32,
    vertex_count: u32,
    indices: *const u32,
    index_count: u32,
    model_16: *const f32,
    color_4: *const f32,
    outline_color_4: *const f32,
    sdf_params_4: *const f32,
    pbr_extra_4: *const f32,
    clip_rect_4: *const f32,
) {
    let Ok(mut state) = scene_state().lock() else {
        return;
    };
    let mut dynamic_index_start = 0u32;
    let mut dynamic_index_count = 0u32;

    if mesh_id != 0 {
        if !vertices.is_null() && vertex_count > 0 && !indices.is_null() && index_count > 0 {
            let v_slice = unsafe {
                std::slice::from_raw_parts(vertices, (vertex_count as usize) * VERTEX_FLOATS)
            };
            let i_slice = unsafe { std::slice::from_raw_parts(indices, index_count as usize) };
            state.pending_mesh_uploads.push(MeshUpload {
                mesh_id,
                vertices: v_slice.to_vec(),
                indices: i_slice.to_vec(),
            });
        }
    } else {
        if vertices.is_null() || vertex_count == 0 || indices.is_null() || index_count == 0 {
            return;
        }
        let base_vertex = (state.dynamic_vertices.len() / VERTEX_FLOATS) as u32;
        dynamic_index_start = state.dynamic_indices.len() as u32;
        dynamic_index_count = index_count;
        let v_slice = unsafe {
            std::slice::from_raw_parts(vertices, (vertex_count as usize) * VERTEX_FLOATS)
        };
        let i_slice = unsafe { std::slice::from_raw_parts(indices, index_count as usize) };
        state.dynamic_vertices.extend_from_slice(v_slice);
        state.dynamic_indices.reserve(i_slice.len());
        for &idx in i_slice {
            state.dynamic_indices.push(base_vertex.saturating_add(idx));
        }
    }

    let mut model = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    if !model_16.is_null() {
        model.copy_from_slice(unsafe { std::slice::from_raw_parts(model_16, 16) });
    }
    let mut color = [1.0, 1.0, 1.0, 1.0];
    if !color_4.is_null() {
        color.copy_from_slice(unsafe { std::slice::from_raw_parts(color_4, 4) });
    }
    let mut outline_color = [0.0, 0.0, 0.0, 0.0];
    if !outline_color_4.is_null() {
        outline_color.copy_from_slice(unsafe { std::slice::from_raw_parts(outline_color_4, 4) });
    }
    let mut params = [mode as f32, 0.0, 0.0, 0.0];
    if !sdf_params_4.is_null() {
        let p = unsafe { std::slice::from_raw_parts(sdf_params_4, 4) };
        params[1] = p[0];
        params[2] = p[1];
        params[3] = p[2];
    }
    let mut pbr_extra = [
        if draw_state::receives_shadows(state_flags) {
            1.0
        } else {
            0.0
        },
        if bump_texture_id != 0 { 1.0 } else { 0.0 },
        0.0,
        0.0,
    ];
    if !pbr_extra_4.is_null() {
        pbr_extra.copy_from_slice(unsafe { std::slice::from_raw_parts(pbr_extra_4, 4) });
    }
    let mut clip_rect = [-1.0e9, -1.0e9, 1.0e9, 1.0e9];
    if !clip_rect_4.is_null() {
        clip_rect.copy_from_slice(unsafe { std::slice::from_raw_parts(clip_rect_4, 4) });
    }

    if let Some(pass) = state.passes.last_mut() {
        pass.draws.push(DrawCmd {
            mesh_id,
            texture_id,
            bump_texture_id,
            state_flags,
            model,
            color,
            outline_color,
            params,
            pbr_extra,
            clip_rect,
            dynamic_index_start,
            dynamic_index_count,
        });
    }
}

/// Submits a draw call into the active render pass.
/// - When `mesh_id != 0`: reuses or uploads a cached GPU mesh (`vertices` = `vertex_count * 12` floats).
/// - When `mesh_id == 0`: appends vertices & indices into the per-frame dynamic geometry buffer
///   (used for uGUI `CanvasRenderer`, `TextMeshPro`, `SpriteRenderer`, and animated Spine meshes).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_submit_draw(
    mesh_id: u64,
    texture_id: u64,
    mode: u32,
    state_flags: u64,
    vertices: *const f32,
    vertex_count: u32,
    indices: *const u32,
    index_count: u32,
    model_16: *const f32,
    color_4: *const f32,
    outline_color_4: *const f32,
    sdf_params_4: *const f32,
    clip_rect_4: *const f32,
) {
    unsafe {
        submit_draw_inner(
            mesh_id,
            texture_id,
            0,
            mode,
            state_flags,
            vertices,
            vertex_count,
            indices,
            index_count,
            model_16,
            color_4,
            outline_color_4,
            sdf_params_4,
            std::ptr::null(),
            clip_rect_4,
        );
    }
}

/// Submits a lit 3D PBR draw call (with optional normal map texture and PBR extra parameters)
/// into the active render pass.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_submit_draw_pbr(
    mesh_id: u64,
    texture_id: u64,
    bump_texture_id: u64,
    mode: u32,
    state_flags: u64,
    vertices: *const f32,
    vertex_count: u32,
    indices: *const u32,
    index_count: u32,
    model_16: *const f32,
    color_4: *const f32,
    emission_color_4: *const f32,
    pbr_params_4: *const f32,
    pbr_extra_4: *const f32,
    clip_rect_4: *const f32,
) {
    unsafe {
        submit_draw_inner(
            mesh_id,
            texture_id,
            bump_texture_id,
            mode,
            state_flags,
            vertices,
            vertex_count,
            indices,
            index_count,
            model_16,
            color_4,
            emission_color_4,
            pbr_params_4,
            pbr_extra_4,
            clip_rect_4,
        );
    }
}

/// Partitions and sorts draw keys natively in `unbound_mobile_runtime::batching` (zero alloc).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_sort_draw_keys(
    keys: *const unbound_mobile_runtime::batching::DrawSortKey,
    count: i32,
    out_opaque: *mut u32,
    out_opaque_count: *mut i32,
    out_transparent: *mut u32,
    out_transparent_count: *mut i32,
) {
    unsafe {
        unbound_mobile_runtime::batching::sort_draw_keys_ffi(
            keys,
            count,
            out_opaque,
            out_opaque_count,
            out_transparent,
            out_transparent_count,
        );
    }
}

/// Selects directional + top 4 local lights, computes the directional shadow frustum, and assigns
/// `SceneLightingUniform` to the active render pass natively in Rust.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_build_and_set_pass_lighting(
    input: *const unbound_mobile_runtime::lighting::SceneLightingInput,
    lights: *const unbound_mobile_runtime::lighting::RawSceneLight,
    light_count: i32,
) {
    if input.is_null() {
        return;
    }
    let inp = unsafe { &*input };
    let light_slice = if lights.is_null() || light_count <= 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(lights, light_count as usize) }
    };
    let uniform = unbound_mobile_runtime::lighting::build_scene_lighting_uniform(inp, light_slice);
    if let Ok(mut s) = scene_state().lock()
        && let Some(pass) = s.passes.last_mut()
    {
        pass.lighting = uniform;
    }
}

/// Queues the shared inward-facing unit skybox cube (full 6-face mesh + per-face meshes) built
/// natively in `unbound_mobile_runtime::skybox`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_ensure_skybox_meshes(full_cube_id: u64, face_mesh_base_id: u64) {
    let verts = unbound_mobile_runtime::skybox::build_skybox_cube_floats();
    let indices = unbound_mobile_runtime::skybox::build_skybox_cube_indices();
    if let Ok(mut s) = scene_state().lock() {
        if full_cube_id != 0 {
            s.pending_mesh_uploads.push(MeshUpload {
                mesh_id: full_cube_id,
                vertices: verts.clone(),
                indices: indices.to_vec(),
            });
        }
        if face_mesh_base_id != 0 {
            let face_indices = unbound_mobile_runtime::skybox::SKYBOX_FACE_INDICES.to_vec();
            for face in 0..6u64 {
                let start = (face as usize) * 4 * VERTEX_FLOATS;
                let end = start + 4 * VERTEX_FLOATS;
                s.pending_mesh_uploads.push(MeshUpload {
                    mesh_id: face_mesh_base_id + face,
                    vertices: verts[start..end].to_vec(),
                    indices: face_indices.clone(),
                });
            }
        }
    }
}

// -----------------------------------------------------------------------------
// Android CoreCLR (libcoreclr.so) host implementation
// -----------------------------------------------------------------------------

#[cfg(target_os = "android")]
mod android_coreclr {
    use super::*;
    use crate::asset_pack::read_android_asset;
    use anyhow::{Context, Result, bail};
    use libloading::Library;
    use serde::Serialize;
    use std::ffi::{CStr, CString, c_char, c_int, c_uint};
    use std::fs;
    use std::path::Path;
    use winit::platform::android::activity::AndroidApp;

    type CoreClrInitializeFn = unsafe extern "C" fn(
        exe_path: *const c_char,
        app_domain_friendly_name: *const c_char,
        property_count: c_int,
        property_keys: *const *const c_char,
        property_values: *const *const c_char,
        host_handle: *mut *mut c_void,
        domain_id: *mut c_uint,
    ) -> c_int;

    type CoreClrCreateDelegateFn = unsafe extern "C" fn(
        host_handle: *mut c_void,
        domain_id: c_uint,
        entry_point_assembly_name: *const c_char,
        entry_point_type_name: *const c_char,
        entry_point_method_name: *const c_char,
        delegate: *mut *mut c_void,
    ) -> c_int;

    type ManagedRegisterCallbacksFn = unsafe extern "C" fn() -> c_int;

    type CoreClrShutdownFn =
        unsafe extern "C" fn(host_handle: *mut c_void, domain_id: c_uint) -> c_int;

    type ManagedInitFn = unsafe extern "C" fn(*const u8, i32) -> i32;
    type ManagedTickFn = unsafe extern "C" fn(f32, i32, i32) -> i32;
    type ManagedDeliverMessageFn =
        unsafe extern "C" fn(*const c_char, *const c_char, *const c_char);
    type ManagedShutdownFn = unsafe extern "C" fn();

    #[derive(Clone, Copy)]
    struct RegisteredHostCallbacks {
        init: ManagedInitFn,
        tick: ManagedTickFn,
        deliver_message: ManagedDeliverMessageFn,
        shutdown: ManagedShutdownFn,
    }

    static REGISTERED_CALLBACKS: OnceLock<Mutex<Option<RegisteredHostCallbacks>>> = OnceLock::new();

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_android_register_host_callbacks(
        init: ManagedInitFn,
        tick: ManagedTickFn,
        deliver_message: ManagedDeliverMessageFn,
        shutdown: ManagedShutdownFn,
    ) {
        let cell = REGISTERED_CALLBACKS.get_or_init(|| Mutex::new(None));
        if let Ok(mut guard) = cell.lock() {
            *guard = Some(RegisteredHostCallbacks {
                init,
                tick,
                deliver_message,
                shutdown,
            });
        }
    }

    fn builtin_resources_for_version(unity_version: &str) -> serde_json::Value {
        let version = unity_version
            .parse::<unbound_compat::UnityVersion>()
            .unwrap_or(unbound_compat::UnityVersion::new(6000, 0, 71));
        let Ok(profile) = unbound_compat::Profile::for_version(version).or_else(|_| {
            unbound_compat::Profile::for_version(unbound_compat::UnityVersion::new(6000, 0, 71))
        }) else {
            return serde_json::Value::Object(Default::default());
        };
        let mut table: serde_json::Value =
            serde_json::from_str(profile.builtin_resources()).unwrap_or(serde_json::Value::Null);
        if let Some(map) = table.as_object_mut() {
            map.remove("source");
            map.remove("removed");
        }
        table
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct BootConfigJson<'a> {
        data_dir: String,
        managed_dir: String,
        facade_dir: String,
        product_name: &'a str,
        company_name: &'a str,
        package_name: &'a str,
        version_name: &'a str,
        unity_version: &'a str,
        graphics_device: &'a str,
        graphics_device_name: &'a str,
        graphics_device_vendor: &'a str,
        graphics_device_version: &'a str,
        graphics_device_vendor_id: i32,
        graphics_device_id: i32,
        operating_system: String,
        device_model: String,
        first_scene: String,
        screen_width: i32,
        screen_height: i32,
        build_scenes: Vec<BootSceneJson<'a>>,
        assemblies: Vec<BootAssemblyJson<'a>>,
        preloaded_assets: Vec<BootPreloadedAssetJson<'a>>,
        tags: &'a [String],
        layers: &'a [String],
        sorting_layers: Vec<BootSortingLayerJson<'a>>,
        fixed_delta_time: f32,
        maximum_delta_time: f32,
        time_scale: f32,
        color_space: i32,
        transparency_sort_mode: i32,
        transparency_sort_axis: [f32; 3],
        builtins: serde_json::Value,
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct BootSortingLayerJson<'a> {
        name: &'a str,
        id: i32,
        locked: bool,
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct BootPreloadedAssetJson<'a> {
        guid: &'a str,
        file_id: i64,
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct BootSceneJson<'a> {
        path: &'a str,
        pack_path: &'a str,
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct BootAssemblyJson<'a> {
        name: &'a str,
        dll: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        plugin_guid: Option<&'a str>,
        scripts: Vec<BootScriptJson<'a>>,
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct BootScriptJson<'a> {
        file_name: &'a str,
        class_name: Option<&'a str>,
        guid: &'a str,
        namespace: Option<&'a str>,
    }

    /// Reads an Android system property via Bionic's `__system_property_get`.
    fn read_android_prop(name: &std::ffi::CStr) -> String {
        unsafe extern "C" {
            fn __system_property_get(name: *const c_char, value: *mut c_char) -> c_int;
        }
        let mut buf = [0u8; 128];
        let len = unsafe { __system_property_get(name.as_ptr(), buf.as_mut_ptr().cast()) };
        if len <= 0 {
            return String::new();
        }
        let n = (len as usize).min(buf.len() - 1);
        String::from_utf8_lossy(&buf[..n]).trim().to_string()
    }

    /// Formats `SystemInfo.operatingSystem` matching Unity Android's convention:
    /// `Android OS <release> / API-<sdk> (<build_id>/<incremental>)`.
    fn android_operating_system_string() -> String {
        let release = read_android_prop(c"ro.build.version.release");
        let sdk = read_android_prop(c"ro.build.version.sdk");
        let id = read_android_prop(c"ro.build.id");
        let inc = read_android_prop(c"ro.build.version.incremental");
        let rel = if release.is_empty() { "14" } else { &release };
        let api = if sdk.is_empty() { "34" } else { &sdk };
        if !id.is_empty() && !inc.is_empty() {
            format!("Android OS {rel} / API-{api} ({id}/{inc})")
        } else {
            format!("Android OS {rel} / API-{api}")
        }
    }

    fn android_device_model_string() -> String {
        let mfg = read_android_prop(c"ro.product.manufacturer");
        let model = read_android_prop(c"ro.product.model");
        if !mfg.is_empty() && !model.is_empty() {
            format!("{mfg} {model}")
        } else if !model.is_empty() {
            model
        } else {
            "Android".to_string()
        }
    }

    /// Configures OpenSSL's CA certificate directory on Android (Android 14+ moved root CAs to
    /// `/apex/com.android.conscrypt/cacerts`; older releases use `/system/etc/security/cacerts`).
    fn configure_android_tls_certs() {
        if std::env::var_os("SSL_CERT_DIR").is_some() {
            return;
        }
        let mut dirs = Vec::new();
        for p in [
            "/apex/com.android.conscrypt/cacerts",
            "/system/etc/security/cacerts",
        ] {
            if Path::new(p).is_dir() {
                dirs.push(p);
            }
        }
        if !dirs.is_empty() {
            let joined = dirs.join(":");
            if let Ok(val) = CString::new(joined.as_str()) {
                unsafe {
                    libc::setenv(c"SSL_CERT_DIR".as_ptr(), val.as_ptr(), 0);
                }
            }
            crate::android_log_info(&format!("Unbound: SSL_CERT_DIR={joined}"));
        }
    }

    /// Preloads our bundled OpenSSL 3 `libcrypto.so` / `libssl.so` from the app's native library
    /// directory with `RTLD_LOCAL` so `.NET`'s `libSystem.Security.Cryptography.Native.OpenSsl.so`
    /// resolves our OpenSSL 3 libraries rather than Android's system BoringSSL, without exporting
    /// OpenSSL entries globally to unrelated native plugins.
    fn preload_android_openssl(native_dir: &str) {
        if native_dir.is_empty() {
            return;
        }
        let dir = Path::new(native_dir);
        let crypto = dir.join("libcrypto.so");
        let ssl = dir.join("libssl.so");
        if !crypto.is_file() || !ssl.is_file() {
            return;
        }
        for path in [&crypto, &ssl] {
            if let Ok(c_path) = CString::new(path.to_string_lossy().as_bytes()) {
                unsafe {
                    let handle = libc::dlopen(c_path.as_ptr(), libc::RTLD_NOW | libc::RTLD_LOCAL);
                    if handle.is_null() {
                        let err = libc::dlerror();
                        let msg = if err.is_null() {
                            "unknown dlopen error".to_string()
                        } else {
                            CStr::from_ptr(err).to_string_lossy().into_owned()
                        };
                        crate::android_log_warn(&format!(
                            "Unbound: preload {} failed: {msg}",
                            path.display()
                        ));
                        return;
                    }
                    if path == &ssl {
                        let ver_sym = libc::dlsym(handle, c"OpenSSL_version_num".as_ptr());
                        if !ver_sym.is_null() {
                            let ver_fn: unsafe extern "C" fn() -> libc::c_ulong =
                                std::mem::transmute(ver_sym);
                            let ver = ver_fn();
                            crate::android_log_info(&format!(
                                "Unbound: preloaded OpenSSL from {} (version=0x{ver:08x})",
                                path.display()
                            ));
                        }
                    }
                }
            }
        }
    }

    /// Preloads `libunbound_physx.so` (PhysX 4.1 + NvCloth + Mbed TLS + libtess2) if packaged
    /// in the APK native lib directory so P/Invoke resolves it immediately and logs its API version.
    fn preload_android_physx(native_dir: &str) {
        if native_dir.is_empty() {
            return;
        }
        let physx = Path::new(native_dir).join("libunbound_physx.so");
        if !physx.is_file() {
            return;
        }
        let Ok(c_path) = CString::new(physx.to_string_lossy().as_bytes()) else {
            return;
        };
        unsafe {
            let handle = libc::dlopen(c_path.as_ptr(), libc::RTLD_NOW | libc::RTLD_LOCAL);
            if handle.is_null() {
                let err = libc::dlerror();
                let msg = if err.is_null() {
                    "unknown dlopen error".to_string()
                } else {
                    CStr::from_ptr(err).to_string_lossy().into_owned()
                };
                crate::android_log_warn(&format!(
                    "Unbound: preload {} failed: {msg}",
                    physx.display()
                ));
                return;
            }
            let ver_sym = libc::dlsym(handle, c"ua3_version".as_ptr());
            if !ver_sym.is_null() {
                let ver_fn: unsafe extern "C" fn() -> c_int = std::mem::transmute(ver_sym);
                let ver = ver_fn();
                crate::android_log_info(&format!(
                    "Unbound: preloaded PhysX 4.1 runtime from {} (ua3_version={ver})",
                    physx.display()
                ));
            }
        }
    }

    /// Disables Rust's small 8 KiB alternate signal stack so CoreCLR/Mono's SIGSEGV handler can
    /// install its own stack and convert null dereferences into `NullReferenceException`.
    fn prepare_thread() {
        unsafe {
            let disable = libc::stack_t {
                ss_sp: std::ptr::null_mut(),
                ss_flags: libc::SS_DISABLE,
                ss_size: libc::MINSIGSTKSZ,
            };
            libc::sigaltstack(&disable, std::ptr::null_mut());
        }
    }

    fn detect_native_lib_dir() -> Option<PathBuf> {
        unsafe {
            let mut info: libc::Dl_info = std::mem::zeroed();
            let sym = crate::managed_host::unbound_android_jobs_api as *const c_void;
            if libc::dladdr(sym, &mut info) != 0 && !info.dli_fname.is_null() {
                let path = CStr::from_ptr(info.dli_fname).to_string_lossy();
                return Path::new(path.as_ref()).parent().map(Path::to_path_buf);
            }
        }
        None
    }

    fn extract_apk_payload(app: &AndroidApp, manifest: &AndroidPackManifest) -> Result<PathBuf> {
        let base = app
            .internal_data_path()
            .context("AndroidApp::internal_data_path() returned None")?;
        let data_dir = base.join("unbound");
        fs::create_dir_all(&data_dir)?;

        let stamp_path = data_dir.join(".build_stamp");
        let expected_stamp = format!(
            "{}:{}:{}:{}",
            manifest.build_id,
            manifest.managed_assemblies.len(),
            manifest.managed_facades.len(),
            manifest.game_assemblies.len()
        );
        let already_extracted = !manifest.build_id.is_empty()
            && fs::read_to_string(&stamp_path)
                .ok()
                .is_some_and(|s| s == expected_stamp);

        if !already_extracted {
            for sub in ["managed", "facades", "game", "scenes"] {
                let d = data_dir.join(sub);
                if d.exists() {
                    let _ = fs::remove_dir_all(&d);
                }
            }

            let mut files: Vec<&str> = Vec::new();
            for p in &manifest.managed_assemblies {
                files.push(p.as_str());
            }
            for p in &manifest.managed_facades {
                files.push(p.as_str());
            }
            for a in &manifest.game_assemblies {
                files.push(a.pack_path.as_str());
            }
            for s in &manifest.scenes {
                files.push(s.pack_path.as_str());
            }
            for a in &manifest.assets {
                files.push(a.as_str());
            }

            let mut extracted_count = 0usize;
            for rel in files {
                let asset_key = format!("unbound/{rel}");
                let Some(bytes) = read_android_asset(app, &asset_key) else {
                    crate::android_log_warn(&format!(
                        "Unbound: APK asset missing during extraction: {asset_key}"
                    ));
                    continue;
                };
                let dst = data_dir.join(rel);
                if let Some(parent) = dst.parent() {
                    fs::create_dir_all(parent)?;
                }
                fs::write(&dst, &bytes)?;
                extracted_count += 1;
            }

            fs::write(&stamp_path, &expected_stamp)?;
            crate::android_log_info(&format!(
                "Unbound: extracted {extracted_count} payload files to {}",
                data_dir.display()
            ));
        }

        register_extracted_assets(data_dir.clone(), manifest);
        Ok(data_dir)
    }

    pub struct AndroidManagedHost {
        _lib: Library,
        host_handle: *mut c_void,
        domain_id: c_uint,
        shutdown_coreclr: Option<CoreClrShutdownFn>,
        tick_fn: ManagedTickFn,
        deliver_message_fn: ManagedDeliverMessageFn,
        shutdown_fn: ManagedShutdownFn,
    }

    impl AndroidManagedHost {
        pub fn start(
            app: &AndroidApp,
            manifest: &AndroidPackManifest,
            gpu: &AndroidGpuIdentity,
            screen_width: u32,
            screen_height: u32,
        ) -> Result<Self> {
            prepare_thread();
            configure_android_tls_certs();
            let data_dir = extract_apk_payload(app, manifest)?;
            let managed_dir = data_dir.join("managed");
            let facade_dir = data_dir.join("facades");

            let corelib = managed_dir.join("System.Private.CoreLib.dll");
            if !corelib.is_file() {
                bail!(
                    "managed runtime payload missing System.Private.CoreLib.dll in {}",
                    managed_dir.display()
                );
            }

            let mut tpa_paths: Vec<String> = Vec::new();
            tpa_paths.push(corelib.to_string_lossy().into_owned());
            let mut other_dlls: Vec<PathBuf> = fs::read_dir(&managed_dir)?
                .filter_map(|e| e.ok().map(|e| e.path()))
                .filter(|p| {
                    p.is_file()
                        && p.extension().and_then(|e| e.to_str()) == Some("dll")
                        && p.file_name().and_then(|n| n.to_str())
                            != Some("System.Private.CoreLib.dll")
                })
                .collect();
            other_dlls.sort();
            for p in other_dlls {
                tpa_paths.push(p.to_string_lossy().into_owned());
            }
            let tpa_str = tpa_paths.join(":");

            let native_dir = detect_native_lib_dir()
                .map(|p| {
                    let _ = NATIVE_LIB_DIR.set(p.clone());
                    p.to_string_lossy().into_owned()
                })
                .unwrap_or_default();
            preload_android_openssl(&native_dir);
            preload_android_physx(&native_dir);
            let native_search = if native_dir.is_empty() {
                "/system/lib64:/vendor/lib64".to_string()
            } else {
                format!("{native_dir}:/system/lib64:/vendor/lib64")
            };

            let coreclr_path = if !native_dir.is_empty()
                && Path::new(&native_dir).join("libcoreclr.so").is_file()
            {
                Path::new(&native_dir)
                    .join("libcoreclr.so")
                    .to_string_lossy()
                    .into_owned()
            } else {
                "libcoreclr.so".to_string()
            };

            crate::android_log_info(&format!(
                "Unbound: loading CoreCLR runtime from {coreclr_path} (TPA={} DLLs, native_dir={native_dir})",
                tpa_paths.len()
            ));

            // SAFETY: Loading libcoreclr.so packaged alongside libunbound.so in the APK's native lib dir.
            let lib = unsafe { Library::new(&coreclr_path) }
                .with_context(|| format!("dlopen({coreclr_path}) failed"))?;

            let init_coreclr: CoreClrInitializeFn = unsafe { *lib.get(b"coreclr_initialize\0")? };
            let create_delegate: CoreClrCreateDelegateFn =
                unsafe { *lib.get(b"coreclr_create_delegate\0")? };
            let shutdown_coreclr: Option<CoreClrShutdownFn> = unsafe {
                lib.get::<CoreClrShutdownFn>(b"coreclr_shutdown\0")
                    .ok()
                    .map(|s| *s)
            };

            let exe_path = CString::new(
                managed_dir
                    .join("Unbound.AndroidHost.dll")
                    .to_string_lossy()
                    .as_ref(),
            )?;
            let domain_name = CString::new("UnboundAndroid")?;
            let managed_dir_str = managed_dir.to_string_lossy().into_owned();

            let keys_c = [
                CString::new("TRUSTED_PLATFORM_ASSEMBLIES")?,
                CString::new("APP_PATHS")?,
                CString::new("APP_NI_PATHS")?,
                CString::new("NATIVE_DLL_SEARCH_DIRECTORIES")?,
                CString::new("System.Globalization.Invariant")?,
            ];
            let vals_c = [
                CString::new(tpa_str)?,
                CString::new(managed_dir_str.as_str())?,
                CString::new(managed_dir_str.as_str())?,
                CString::new(native_search)?,
                CString::new("true")?,
            ];
            let key_ptrs: Vec<*const c_char> = keys_c.iter().map(|s| s.as_ptr()).collect();
            let val_ptrs: Vec<*const c_char> = vals_c.iter().map(|s| s.as_ptr()).collect();

            let mut host_handle: *mut c_void = std::ptr::null_mut();
            let mut domain_id: c_uint = 0;
            let hr = unsafe {
                init_coreclr(
                    exe_path.as_ptr(),
                    domain_name.as_ptr(),
                    key_ptrs.len() as c_int,
                    key_ptrs.as_ptr(),
                    val_ptrs.as_ptr(),
                    &mut host_handle,
                    &mut domain_id,
                )
            };
            if hr != 0 {
                bail!("coreclr_initialize failed with HRESULT 0x{hr:08x}");
            }
            crate::android_log_info(&format!(
                "Unbound: CoreCLR initialized (domain_id={domain_id})"
            ));

            // Use `coreclr_create_delegate` rather than `coreclr_execute_assembly`: in .NET's
            // MonoVM Android runtime, returning from `coreclr_execute_assembly` marks the runtime
            // as shutting down, causing subsequent `new Thread().Start()` calls to exit the caller
            // thread via `pthread_exit`.
            let asm_name = CString::new("Unbound.AndroidHost")?;
            let type_name = CString::new("Unbound.AndroidHost.AndroidEntry")?;
            let method_name = CString::new("RegisterCallbacks")?;
            let mut register_ptr: *mut c_void = std::ptr::null_mut();
            let del_hr = unsafe {
                create_delegate(
                    host_handle,
                    domain_id,
                    asm_name.as_ptr(),
                    type_name.as_ptr(),
                    method_name.as_ptr(),
                    &mut register_ptr,
                )
            };
            if del_hr != 0 || register_ptr.is_null() {
                bail!(
                    "coreclr_create_delegate(Unbound.AndroidHost.AndroidEntry.RegisterCallbacks) failed: hr=0x{del_hr:08x}"
                );
            }
            let register_fn: ManagedRegisterCallbacksFn =
                unsafe { std::mem::transmute(register_ptr) };
            let reg_status = unsafe { register_fn() };
            if reg_status != 0 {
                bail!("Unbound.AndroidHost.AndroidEntry.RegisterCallbacks returned {reg_status}");
            }

            let callbacks = REGISTERED_CALLBACKS
                .get()
                .and_then(|m| m.lock().ok())
                .and_then(|g| *g)
                .context("Unbound.AndroidHost.Main did not register host callbacks")?;
            let init_fn = callbacks.init;
            let tick_fn = callbacks.tick;
            let deliver_message_fn = callbacks.deliver_message;
            let shutdown_fn = callbacks.shutdown;

            let first_scene = manifest
                .scenes
                .first()
                .map(|s| s.unity_path.clone())
                .unwrap_or_default();

            let cfg = BootConfigJson {
                data_dir: data_dir.to_string_lossy().into_owned(),
                managed_dir: managed_dir.to_string_lossy().into_owned(),
                facade_dir: facade_dir.to_string_lossy().into_owned(),
                product_name: &manifest.product_name,
                company_name: &manifest.company_name,
                package_name: &manifest.package_name,
                version_name: &manifest.version_name,
                unity_version: &manifest.unity_version,
                graphics_device: gpu.device_type,
                graphics_device_name: &gpu.name,
                graphics_device_vendor: &gpu.vendor,
                graphics_device_version: &gpu.version,
                graphics_device_vendor_id: gpu.vendor_id,
                graphics_device_id: gpu.device_id,
                operating_system: android_operating_system_string(),
                device_model: android_device_model_string(),
                first_scene,
                screen_width: screen_width.max(1) as i32,
                screen_height: screen_height.max(1) as i32,
                build_scenes: manifest
                    .scenes
                    .iter()
                    .map(|s| BootSceneJson {
                        path: &s.unity_path,
                        pack_path: &s.pack_path,
                    })
                    .collect(),
                assemblies: manifest
                    .game_assemblies
                    .iter()
                    .map(|a| BootAssemblyJson {
                        name: &a.name,
                        dll: data_dir.join(&a.pack_path).to_string_lossy().into_owned(),
                        plugin_guid: a.plugin_guid.as_deref(),
                        scripts: a
                            .scripts
                            .iter()
                            .map(|sc| BootScriptJson {
                                file_name: &sc.file_name,
                                class_name: sc.class_name.as_deref(),
                                guid: &sc.guid,
                                namespace: sc.namespace.as_deref(),
                            })
                            .collect(),
                    })
                    .collect(),
                preloaded_assets: manifest
                    .preloaded_assets
                    .iter()
                    .map(|p| BootPreloadedAssetJson {
                        guid: &p.guid,
                        file_id: p.file_id,
                    })
                    .collect(),
                tags: &manifest.tags,
                layers: &manifest.layers,
                sorting_layers: manifest
                    .sorting_layers
                    .iter()
                    .map(|l| BootSortingLayerJson {
                        name: &l.name,
                        id: l.id,
                        locked: l.locked,
                    })
                    .collect(),
                fixed_delta_time: manifest.fixed_delta_time,
                maximum_delta_time: manifest.maximum_delta_time,
                time_scale: manifest.time_scale,
                color_space: manifest.color_space,
                transparency_sort_mode: manifest.transparency_sort_mode,
                transparency_sort_axis: manifest.transparency_sort_axis,
                builtins: builtin_resources_for_version(&manifest.unity_version),
            };
            let cfg_bytes = serde_json::to_vec(&cfg)?;
            let status = unsafe { init_fn(cfg_bytes.as_ptr(), cfg_bytes.len() as i32) };
            if status != 0 {
                bail!("Unbound.AndroidHost.AndroidEntry.Initialize returned status {status}");
            }

            Ok(Self {
                _lib: lib,
                host_handle,
                domain_id,
                shutdown_coreclr,
                tick_fn,
                deliver_message_fn,
                shutdown_fn,
            })
        }

        pub fn tick(&self, delta_time: f32, width: u32, height: u32) -> bool {
            prepare_thread();
            unsafe { (self.tick_fn)(delta_time, width.max(1) as i32, height.max(1) as i32) != 0 }
        }

        pub fn deliver_message(&self, game_object: &str, method: &str, message: &str) {
            prepare_thread();
            if let (Ok(go), Ok(m), Ok(msg)) = (
                CString::new(game_object),
                CString::new(method),
                CString::new(message),
            ) {
                unsafe { (self.deliver_message_fn)(go.as_ptr(), m.as_ptr(), msg.as_ptr()) };
            }
        }

        pub fn shutdown(&mut self) {
            prepare_thread();
            unsafe { (self.shutdown_fn)() };
            if let Some(sh) = self.shutdown_coreclr.take()
                && !self.host_handle.is_null()
            {
                unsafe { sh(self.host_handle, self.domain_id) };
                self.host_handle = std::ptr::null_mut();
            }
        }
    }
}

#[cfg(target_os = "android")]
pub use android_coreclr::AndroidManagedHost;

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicI32, Ordering};

    static SCENE_STATE_TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

    #[test]
    fn scene_submission_records_passes_and_draws() {
        let _guard = SCENE_STATE_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let vp = [2.0f32; 16];
        let model = [3.0f32; 16];
        let color = [0.2, 0.4, 0.6, 1.0];
        let verts = [0.0f32; VERTEX_FLOATS * 3];
        let indices = [0u32, 1, 2];
        unsafe {
            unbound_android_begin_frame();
            unbound_android_begin_pass(0, CLEAR_COLOR_AND_DEPTH, 0.1, 0.2, 0.3, 1.0, vp.as_ptr());
            unbound_android_submit_draw(
                7,
                42,
                DRAW_MODE_LIT_3D,
                draw_state::DEPTH_WRITE | (4u64 << draw_state::DEPTH_COMP_SHIFT),
                verts.as_ptr(),
                3,
                indices.as_ptr(),
                3,
                model.as_ptr(),
                color.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null(),
            );
            unbound_android_begin_pass(1, CLEAR_NONE, 0.0, 0.0, 0.0, 0.0, vp.as_ptr());
            unbound_android_submit_draw(
                0,
                99,
                DRAW_MODE_UNLIT_2D,
                8u64 << draw_state::DEPTH_COMP_SHIFT,
                verts.as_ptr(),
                3,
                indices.as_ptr(),
                3,
                model.as_ptr(),
                color.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null(),
            );
        }
        let state = scene_state().lock().unwrap();
        assert!(state.has_frame);
        assert_eq!(state.passes.len(), 2);
        assert_eq!(state.passes[0].clear_color, [0.1, 0.2, 0.3, 1.0]);
        assert_eq!(state.passes[0].draws.len(), 1);
        assert_eq!(state.passes[0].draws[0].mesh_id, 7);
        assert_eq!(state.passes[0].draws[0].texture_id, 42);
        assert!(state.passes[1].is_overlay);
        assert_eq!(state.passes[1].draws[0].dynamic_index_count, 3);
        assert_eq!(state.dynamic_indices, vec![0, 1, 2]);
        assert!(!state.pending_mesh_uploads.is_empty());
    }

    #[test]
    fn touch_queue_and_target_fps_round_trip() {
        push_android_touch(1, 0, 120.5, 340.25);
        push_android_touch(2, 1, 200.0, 400.0);
        let mut out = [AndroidTouchEvent::default(); 4];
        let count = unsafe { unbound_android_poll_touches(out.as_mut_ptr(), 4) };
        assert_eq!(count, 2);
        assert_eq!(out[0].finger_id, 1);
        assert_eq!(out[0].phase, 0);
        assert_eq!(out[1].finger_id, 2);
        assert_eq!(out[1].phase, 1);

        unbound_android_set_target_frame_rate(30);
        assert_eq!(target_frame_rate(), 30);
    }

    #[test]
    fn image_decode_png_returns_bottom_up_rgba8() {
        // Encode a tiny 2x2 PNG where top row is red and bottom row is blue.
        let mut img = image::RgbaImage::new(2, 2);
        img.put_pixel(0, 0, image::Rgba([255, 0, 0, 255]));
        img.put_pixel(1, 0, image::Rgba([255, 0, 0, 255]));
        img.put_pixel(0, 1, image::Rgba([0, 0, 255, 255]));
        img.put_pixel(1, 1, image::Rgba([0, 0, 255, 255]));
        let mut png_bytes = Vec::new();
        image::DynamicImage::ImageRgba8(img)
            .write_to(
                &mut std::io::Cursor::new(&mut png_bytes),
                image::ImageFormat::Png,
            )
            .unwrap();

        let mut w = 0;
        let mut h = 0;
        let mut is_jpeg = 1;
        let mut buf = NativeBuffer::empty();
        let ok = unsafe {
            unbound_android_image_decode(
                png_bytes.as_ptr(),
                png_bytes.len() as i32,
                &mut w,
                &mut h,
                &mut is_jpeg,
                &mut buf,
            )
        };
        assert_eq!(ok, 1);
        assert_eq!((w, h, is_jpeg), (2, 2, 0));
        assert_eq!(buf.length, 16);
        let pixels = unsafe { std::slice::from_raw_parts(buf.data, 16) };
        // Row 0 in Unity bottom-up layout must be the blue bottom row.
        assert_eq!(&pixels[0..4], &[0, 0, 255, 255]);
        assert_eq!(&pixels[8..12], &[255, 0, 0, 255]);
        unsafe { unbound_android_free_buffer(buf) };
    }

    #[test]
    fn declared_shader_name_handles_bom_and_comments() {
        assert_eq!(
            declared_shader_name("\u{feff}Shader \"Custom/Visibility\"\n{\n}"),
            Some("Custom/Visibility")
        );
        assert_eq!(
            declared_shader_name("// header\n  Shader \"UI/CustomMask\" {"),
            Some("UI/CustomMask")
        );
        assert_eq!(declared_shader_name("SubShader { Pass {} }"), None);
    }

    #[test]
    fn document_loader_expands_prefab_instance_pointing_to_umesh() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_android_umesh_prefab_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let model_guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let model_docs = vec![
            unbound_yaml::Document {
                class_id: 1,
                file_id: 919132149155446097,
                stripped: false,
                type_name: "GameObject".into(),
                body: unbound_yaml::Value::Map(unbound_yaml::Map::from(vec![
                    (
                        "m_Name".into(),
                        unbound_yaml::Value::Scalar("ModelRoot".into()),
                    ),
                    (
                        "m_Component".into(),
                        unbound_yaml::Value::Seq(vec![unbound_yaml::Value::Map(
                            unbound_yaml::Map::from(vec![(
                                "component".into(),
                                unbound_yaml::Value::Map(unbound_yaml::Map::from(vec![(
                                    "fileID".into(),
                                    unbound_yaml::Value::Scalar("400000".into()),
                                )])),
                            )]),
                        )]),
                    ),
                ])),
            },
            unbound_yaml::Document {
                class_id: 4,
                file_id: 400000,
                stripped: false,
                type_name: "Transform".into(),
                body: unbound_yaml::Value::Map(unbound_yaml::Map::from(vec![
                    (
                        "m_GameObject".into(),
                        unbound_yaml::Value::Map(unbound_yaml::Map::from(vec![(
                            "fileID".into(),
                            unbound_yaml::Value::Scalar("919132149155446097".into()),
                        )])),
                    ),
                    (
                        "m_Father".into(),
                        unbound_yaml::Value::Map(unbound_yaml::Map::from(vec![(
                            "fileID".into(),
                            unbound_yaml::Value::Scalar("0".into()),
                        )])),
                    ),
                    ("m_Children".into(), unbound_yaml::Value::Seq(vec![])),
                ])),
            },
        ];
        let docs_blob = unbound_scene::encode_documents(&model_docs);
        let umesh_bytes =
            unbound_bundle::umesh::encode(919132149155446097, &docs_blob, &[]).unwrap();
        let umesh_path = dir.join("prop.umesh");
        std::fs::write(&umesh_path, &umesh_bytes).unwrap();

        let scene_path = dir.join("scene.unity");
        std::fs::write(
            &scene_path,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1001 &1000\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 0}}\n    m_Modifications: []\n    m_RemovedComponents: []\n    m_RemovedGameObjects: []\n    m_AddedGameObjects: []\n    m_AddedComponents: []\n  m_SourcePrefab: {{fileID: 100100000, guid: {model_guid}, type: 3}}\n"
            ),
        )
        .unwrap();

        let umesh_clone = umesh_path.clone();
        let loader = unbound_scene::DocumentLoader::new(move |guid: unbound_yaml::Guid| {
            (guid.to_string().eq_ignore_ascii_case(model_guid)).then(|| umesh_clone.clone())
        })
        .with_synthesizer(Box::new(synthesize_android_umesh));

        let expanded = loader.load(&scene_path).unwrap();
        assert!(
            expanded
                .iter()
                .any(|d| d.type_name == "GameObject" && !d.stripped),
            "expected expanded GameObject from .umesh PrefabInstance"
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn texture_raw_and_decode_blocks_handle_utex_round_trip() {
        let dir =
            std::env::temp_dir().join(format!("unbound_android_utex_call_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let blocks = vec![0u8; unbound_bundle::utex::UtexFormat::Etc2Rgb8.expected_byte_len(4, 4)];
        let utex_bytes = unbound_bundle::utex::encode(
            unbound_bundle::utex::UtexFormat::Etc2Rgb8,
            true,
            4,
            4,
            &blocks,
        )
        .unwrap();
        let utex_path = dir.join("tex.utex");
        std::fs::write(&utex_path, &utex_bytes).unwrap();

        let guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        {
            let mut table = extracted_assets().lock().unwrap();
            table.by_guid.insert(
                guid.into(),
                IndexedAsset {
                    guid: guid.into(),
                    unity_path: "Assets/tex.png".into(),
                    local_file: utex_path.clone(),
                    kind: "texture".into(),
                    main_file_id: 0,
                    texture: None,
                },
            );
        }

        let call_native = |method: &str, req: &str| -> (i32, String) {
            let mut buf = NativeBuffer::empty();
            let rc = unsafe {
                unbound_android_call(
                    method.as_ptr(),
                    method.len() as i32,
                    req.as_ptr(),
                    req.len() as i32,
                    &mut buf,
                )
            };
            let slice = if !buf.data.is_null() && buf.length > 0 {
                unsafe { std::slice::from_raw_parts(buf.data, buf.length as usize) }
            } else {
                &[]
            };
            let s = String::from_utf8_lossy(slice).into_owned();
            unsafe { unbound_android_free_buffer(buf) };
            (rc, s)
        };

        let (rc, raw_json) = call_native("texture-raw", &format!(r#"{{"guid":"{guid}"}}"#));
        assert_eq!(rc, 0, "texture-raw failed: {raw_json}");
        let raw_val: serde_json::Value = serde_json::from_str(&raw_json).unwrap();
        assert_eq!(raw_val["format"].as_i64(), Some(45));
        let raw_b64 = raw_val["raw"].as_str().unwrap();

        let decode_req = serde_json::json!({
            "format": 45,
            "width": 4,
            "height": 4,
            "data": raw_b64,
        })
        .to_string();
        let (rc2, dec_json) = call_native("texture-decode-blocks", &decode_req);
        assert_eq!(rc2, 0, "texture-decode-blocks failed: {dec_json}");
        let dec_val: serde_json::Value = serde_json::from_str(&dec_json).unwrap();
        let rgba = crate::bundles::decode_base64(dec_val["rgba"].as_str().unwrap()).unwrap();
        assert_eq!(rgba.len(), 4 * 4 * 4);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn pass_lighting_and_pbr_draw_submission_preserve_lights_shadows_and_bump() {
        use unbound_mobile_runtime::lighting::{RawSceneLight, SceneLightingInput};
        let _guard = SCENE_STATE_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        assert_eq!(std::mem::size_of::<LocalLightUniform>(), 48);
        assert_eq!(std::mem::size_of::<SceneLightingUniform>(), 416);

        let vp = [1.0f32; 16];
        let model = [2.0f32; 16];
        let color = [0.8, 0.2, 0.1, 1.0];
        let emission = [0.5, 0.4, 0.0, 1.0];
        let pbr_params = [0.9, 0.85, 1.2, 0.0];
        let pbr_extra = [1.0, 1.0, 0.5, 0.0];
        let verts = [0.0f32; VERTEX_FLOATS * 3];
        let indices = [0u32, 1, 2];

        let light_input = SceneLightingInput {
            cam_pos: [0.0, 3.0, -8.0],
            has_shadow_bounds: 1,
            cam_forward: [0.0, 0.0, 1.0],
            ambient_mode: 0, // Skybox
            ambient_sky: [0.25, 0.35, 0.55],
            ambient_intensity: 1.0,
            ambient_equator: [0.15, 0.18, 0.22],
            fog_mode: 1,
            ambient_ground: [0.08, 0.07, 0.06],
            fog_start: 15.0,
            fog_color: [0.6, 0.7, 0.8],
            fog_end: 80.0,
            shadow_min: [-5.0, -1.0, -5.0],
            fog_density: 0.02,
            shadow_max: [5.0, 5.0, 5.0],
            _pad: 0.0,
        };
        let raw_lights = [
            RawSceneLight {
                light_type: 0,
                is_sun: 1,
                casts_shadows: 1,
                forward: [-0.4, -0.8, -0.45],
                intensity: 1.0,
                linear_color: [1.2, 1.1, 0.95],
                shadow_strength: 0.85,
                shadow_bias: 0.05,
                shadow_normal_bias: 0.375,
                ..Default::default()
            },
            RawSceneLight {
                light_type: 1,
                position: [2.0, 2.5, -1.0],
                range: 12.0,
                intensity: 1.0,
                linear_color: [1.0, 0.4, 0.1],
                ..Default::default()
            },
            RawSceneLight {
                light_type: 2,
                position: [-3.0, 4.0, 1.0],
                range: 18.0,
                forward: [0.0, -1.0, 0.0],
                intensity: 1.0,
                linear_color: [0.2, 0.8, 1.0],
                spot_angle_deg: 60.0,
                inner_spot_angle_deg: 30.0,
                ..Default::default()
            },
        ];
        let expected_lighting = unbound_mobile_runtime::lighting::build_scene_lighting_uniform(
            &light_input,
            &raw_lights,
        );

        let lit_flags = draw_state::BLEND_OPAQUE
            | draw_state::DEPTH_WRITE
            | (4u64 << draw_state::DEPTH_COMP_SHIFT)
            | draw_state::LIT_3D_PIPELINE
            | draw_state::CAST_SHADOWS
            | draw_state::RECEIVE_SHADOWS;
        let lit_flags_no_shadow = draw_state::BLEND_OPAQUE
            | draw_state::DEPTH_WRITE
            | (4u64 << draw_state::DEPTH_COMP_SHIFT)
            | draw_state::LIT_3D_PIPELINE;
        assert_eq!(
            draw_state::pipeline_key(lit_flags),
            draw_state::pipeline_key(lit_flags_no_shadow),
            "shadow cast/receive flags must not split pipeline cache keys"
        );
        assert!(draw_state::is_lit_3d(lit_flags));
        assert!(draw_state::casts_shadows(lit_flags));
        assert!(draw_state::receives_shadows(lit_flags));

        unsafe {
            unbound_android_begin_frame();
            unbound_android_begin_pass(0, CLEAR_COLOR_AND_DEPTH, 0.1, 0.2, 0.3, 1.0, vp.as_ptr());
            unbound_android_build_and_set_pass_lighting(
                &light_input,
                raw_lights.as_ptr(),
                raw_lights.len() as i32,
            );
            unbound_android_submit_draw_pbr(
                11,
                101,
                202,
                DRAW_MODE_LIT_3D,
                lit_flags,
                verts.as_ptr(),
                3,
                indices.as_ptr(),
                3,
                model.as_ptr(),
                color.as_ptr(),
                emission.as_ptr(),
                pbr_params.as_ptr(),
                pbr_extra.as_ptr(),
                std::ptr::null(),
            );
        }

        let state = scene_state().lock().unwrap();
        assert_eq!(state.passes.len(), 1);
        let pass = &state.passes[0];
        assert_eq!(pass.lighting, expected_lighting);
        assert_eq!(pass.draws.len(), 1);
        let d = &pass.draws[0];
        assert_eq!(d.mesh_id, 11);
        assert_eq!(d.texture_id, 101);
        assert_eq!(d.bump_texture_id, 202);
        assert_eq!(d.outline_color, emission);
        assert_eq!(d.params, [0.0, 0.9, 0.85, 1.2]);
        assert_eq!(d.pbr_extra, pbr_extra);
    }

    #[test]
    fn android_safe_area_and_cutouts_convert_top_left_to_bottom_left_with_edge_cases() {
        // Portrait Pixel screen (1080x2400): top camera cutout 118px, bottom gesture bar 63px.
        let raw_cutouts = [[490, 0, 590, 118], [0, 0, 0, 0]]; // second rect is degenerate -> skipped
        let (safe, cutouts, count) =
            compute_android_safe_area_and_cutouts(1080, 2400, 0, 118, 0, 63, &raw_cutouts);
        assert_eq!(safe, [0.0, 63.0, 1080.0, 2400.0 - 118.0 - 63.0]);
        assert_eq!(count, 1);
        assert_eq!(
            cutouts[0],
            AndroidCutoutRect {
                x: 490.0,
                y: 2400.0 - 118.0,
                width: 100.0,
                height: 118.0,
            }
        );

        // Landscape screen (2400x1080): left cutout 118px, bottom gesture inset 48px.
        let landscape_cutout = [[0, 490, 118, 590]];
        let (safe_l, cutouts_l, count_l) =
            compute_android_safe_area_and_cutouts(2400, 1080, 118, 0, 0, 48, &landscape_cutout);
        assert_eq!(safe_l, [118.0, 48.0, 2400.0 - 118.0, 1080.0 - 48.0]);
        assert_eq!(count_l, 1);
        assert_eq!(
            cutouts_l[0],
            AndroidCutoutRect {
                x: 0.0,
                y: 1080.0 - 590.0,
                width: 118.0,
                height: 100.0,
            }
        );

        // Edge case: insets exceeding screen collapse safe area -> falls back cleanly to full screen.
        let (fallback, _, fallback_cutouts) =
            compute_android_safe_area_and_cutouts(1080, 2400, 700, 1500, 700, 1500, &[]);
        assert_eq!(fallback, [0.0, 0.0, 1080.0, 2400.0]);
        assert_eq!(fallback_cutouts, 0);

        // Negative insets are clamped to 0.
        let (clamped, _, _) =
            compute_android_safe_area_and_cutouts(1080, 1920, -20, -10, -5, -15, &[]);
        assert_eq!(clamped, [0.0, 0.0, 1080.0, 1920.0]);

        // Round-trip via set_android_display_metrics + C-ABI getter.
        set_android_display_metrics(420.0, 0, 118, 0, 63, 1, &[[490, 0, 590, 118]]);
        let mut dm = AndroidDisplayMetrics::default();
        assert_eq!(
            unsafe { unbound_android_get_display_metrics(1080, 2400, &mut dm) },
            1
        );
        assert!(dm.version >= 1);
        assert_eq!(dm.dpi, 420.0);
        assert_eq!(dm.safe_y, 63.0);
        assert_eq!(dm.safe_height, 2219.0);
        assert_eq!(dm.orientation, 1);
        assert_eq!(dm.cutout_count, 1);
        assert_eq!(dm.cutouts[0].y, 2282.0);
    }

    #[test]
    fn android_key_event_queue_back_button_and_lifecycle_dispatch() {
        // Drain any residual events first.
        let mut drain_buf = [AndroidKeyEvent::default(); 32];
        unsafe {
            unbound_android_poll_key_events(drain_buf.as_mut_ptr(), 32);
        }

        push_android_key_event(27, true);
        push_android_key_event(27, false);
        let mut polled = [AndroidKeyEvent::default(); 8];
        let count = unsafe { unbound_android_poll_key_events(polled.as_mut_ptr(), 8) };
        assert_eq!(count, 2);
        assert_eq!(
            polled[0],
            AndroidKeyEvent {
                key_code: 27,
                pressed: 1
            }
        );
        assert_eq!(
            polled[1],
            AndroidKeyEvent {
                key_code: 27,
                pressed: 0
            }
        );
        assert_eq!(
            unsafe { unbound_android_poll_key_events(polled.as_mut_ptr(), 8) },
            0
        );

        unbound_android_set_back_button_leaves_app(1);
        assert!(back_button_leaves_app());
        unbound_android_set_back_button_leaves_app(0);
        assert!(!back_button_leaves_app());

        static LAST_KIND: AtomicI32 = AtomicI32::new(0);
        static LAST_VAL: AtomicI32 = AtomicI32::new(-1);
        unsafe extern "C" fn on_life(kind: i32, val: i32, _payload: *const c_char) {
            LAST_KIND.store(kind, Ordering::SeqCst);
            LAST_VAL.store(val, Ordering::SeqCst);
        }
        unbound_android_register_lifecycle_callback(Some(on_life));
        dispatch_lifecycle(1, 1, None);
        assert_eq!(LAST_KIND.load(Ordering::SeqCst), 1);
        assert_eq!(LAST_VAL.load(Ordering::SeqCst), 1);
        dispatch_lifecycle(2, 0, None);
        assert_eq!(LAST_KIND.load(Ordering::SeqCst), 2);
        assert_eq!(LAST_VAL.load(Ordering::SeqCst), 0);
        unbound_android_register_lifecycle_callback(None);
    }

    #[test]
    fn android_render_target_upload_pass_and_release_roundtrip() {
        let _guard = SCENE_STATE_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        // Clear any leftover frame state before testing.
        if let Ok(mut s) = scene_state().lock() {
            s.pending_render_targets.clear();
            s.pending_texture_uploads.clear();
            s.pending_texture_releases.clear();
            s.passes.clear();
        }

        // 1. RenderTexture upload routes to pending_render_targets (not pending_textures).
        let rt_pkt = TexturePacket {
            width: 512,
            height: 256,
            format: 0,
            mip_count: 1,
            data: std::ptr::null(),
            data_length: 0,
            filter_mode: 1,
            wrap_u: 1,
            wrap_v: 1,
            aniso_level: 1,
            render_target: 1,
            depth_bits: 24,
            layers: 1,
            dimension: 2,
            wrap_w: 1,
            logical_width: 512,
            logical_height: 256,
        };
        unsafe { unbound_android_upload_texture(901, &rt_pkt) };

        // Control: ordinary 2D texture (render_target = 0) routes to pending_textures, not pending_render_targets.
        let px = [255u8, 0, 0, 255];
        let tex_pkt = TexturePacket {
            width: 1,
            height: 1,
            format: 0,
            mip_count: 1,
            data: px.as_ptr(),
            data_length: px.len() as i64,
            filter_mode: 0,
            wrap_u: 0,
            wrap_v: 0,
            aniso_level: 1,
            render_target: 0,
            depth_bits: 0,
            layers: 1,
            dimension: 2,
            wrap_w: 0,
            logical_width: 1,
            logical_height: 1,
        };
        unsafe { unbound_android_upload_texture(902, &tex_pkt) };

        // 2. Offscreen pass targeting handle 901 vs display pass control (target_texture_id = 0).
        let identity = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        unsafe {
            unbound_android_begin_pass_target(
                901,
                512,
                256,
                0,
                1,
                0.1,
                0.2,
                0.3,
                1.0,
                identity.as_ptr(),
            );
            unbound_android_begin_pass_target(
                0,
                1080,
                2400,
                0,
                1,
                0.0,
                0.0,
                0.0,
                1.0,
                identity.as_ptr(),
            );
        }

        // 3. Texture release queues handle 901 for GPU cleanup.
        unbound_android_release_texture(901);

        let s = scene_state().lock().unwrap();
        assert_eq!(s.pending_render_targets.len(), 1);
        assert_eq!(s.pending_render_targets[0].handle, 901);
        assert_eq!(s.pending_render_targets[0].width, 512);
        assert_eq!(s.pending_render_targets[0].height, 256);
        assert_eq!(s.pending_texture_uploads.len(), 1);
        assert_eq!(s.pending_texture_uploads[0].handle, 902);
        assert_eq!(s.passes.len(), 2);
        assert_eq!(s.passes[0].target_texture_id, 901);
        assert_eq!(s.passes[0].target_width, 512);
        assert_eq!(s.passes[1].target_texture_id, 0);
        assert!(s.pending_texture_releases.contains(&901));

        // 4. FRONT_FACE_CCW winding bit distinguishes offscreen flipped-Y pipelines from CW display pipelines.
        let cw_key = draw_state::pipeline_key(draw_state::BLEND_OPAQUE);
        let ccw_key =
            draw_state::pipeline_key(draw_state::BLEND_OPAQUE | draw_state::FRONT_FACE_CCW);
        assert_ne!(cw_key, ccw_key);
    }
}
