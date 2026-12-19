//! Embedded .NET 10 CoreCLR (`libcoreclr.so`, `linux-bionic-arm64`) host inside `libunbound.so`,
//! plus the C-ABI runtime callbacks (`unbound_android_*`) bridging managed `UnityEngine` and
//! `Unbound.AndroidHost` to Android `logcat`, `unbound-scene`/`unbound-yaml`, `unbound-jobs`,
//! `unbound-world`, texture decoding/upload, touch input, and `wgpu` 2D/UI/3D rendering.
use crate::asset_pack::{AndroidPackManifest, PackedTextureMeta};
use std::collections::HashMap;
use std::ffi::{CString, c_char, c_void};
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

pub use unbound_mobile_runtime::assets::{dilate_transparent_edges_rgba8, flip_rows_rgba8};
pub use unbound_mobile_runtime::bundles::base64_encode;
pub use unbound_mobile_runtime::input::{
    CutoutRect as AndroidCutoutRect, MAX_ANDROID_CUTOUTS, MobileKeyEvent as AndroidKeyEvent,
    MobileTouchEvent as AndroidTouchEvent, back_button_leaves_app,
    compute_android_safe_area_and_cutouts, effective_target_frame_rate,
    push_key_event as push_android_key_event, push_touch_event as push_android_touch,
    target_frame_rate,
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

/// GPU adapter identity reported to managed `MachineIdentity` / `SystemInfo`.
#[derive(Debug, Clone)]
pub struct AndroidGpuIdentity {
    pub device_type: &'static str,
    pub name: String,
    pub vendor: String,
    pub version: String,
    pub vendor_id: i32,
    pub device_id: i32,
    pub memory_mb: u32,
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
pub extern "C" fn unbound_android_effective_target_frame_rate() -> i32 {
    effective_target_frame_rate()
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
    screen_width: i32,
    screen_height: i32,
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
            version: 1,
            screen_width: 1080,
            screen_height: 1920,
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
static DISPLAY_METRICS_VERSION: AtomicU64 = AtomicU64::new(1);

fn display_metrics_slot() -> &'static Mutex<RawAndroidDisplayMetrics> {
    DISPLAY_METRICS.get_or_init(|| Mutex::new(RawAndroidDisplayMetrics::default()))
}

/// Lock-free version counter bumped whenever `UnityPlayerActivity` reports updated display metrics
/// or the Android surface changes size.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_android_display_metrics_version() -> u64 {
    DISPLAY_METRICS_VERSION.load(Ordering::Acquire)
}

/// Records the live Android surface pixel dimensions `(width, height)` for `display-info`.
/// Only bumps `DISPLAY_METRICS_VERSION` when the dimensions actually change.
pub fn set_android_display_size(width: i32, height: i32) {
    if width <= 0 || height <= 0 {
        return;
    }
    if let Ok(mut slot) = display_metrics_slot().lock() {
        if slot.screen_width != width || slot.screen_height != height {
            slot.screen_width = width;
            slot.screen_height = height;
            let next_version = slot.version.wrapping_add(1).max(1);
            slot.version = next_version;
            DISPLAY_METRICS_VERSION.store(next_version, Ordering::Release);
        }
    }
}

/// Records fresh Android display metrics from `UnityPlayerActivity`.
/// Only bumps `DISPLAY_METRICS_VERSION` when at least one metric changes so repeated identical
/// layout callbacks never trigger redundant `display-info` RPCs.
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
        let mut changed = false;
        if dpi > 0.0 && dpi.is_finite() && slot.dpi.to_bits() != dpi.to_bits() {
            slot.dpi = dpi;
            changed = true;
        }
        let il = inset_left.max(0);
        let it = inset_top.max(0);
        let ir = inset_right.max(0);
        let ib = inset_bottom.max(0);
        if slot.inset_left != il
            || slot.inset_top != it
            || slot.inset_right != ir
            || slot.inset_bottom != ib
        {
            slot.inset_left = il;
            slot.inset_top = it;
            slot.inset_right = ir;
            slot.inset_bottom = ib;
            changed = true;
        }
        if orientation > 0 && slot.orientation != orientation {
            slot.orientation = orientation;
            changed = true;
        }
        let n = raw_cutouts_ltrb.len().min(MAX_ANDROID_CUTOUTS);
        if slot.cutout_count != n || slot.raw_cutouts_ltrb[..n] != raw_cutouts_ltrb[..n] {
            slot.cutout_count = n;
            for (dst, src) in slot.raw_cutouts_ltrb[..n]
                .iter_mut()
                .zip(&raw_cutouts_ltrb[..n])
            {
                *dst = *src;
            }
            changed = true;
        }
        if changed {
            let next_version = slot.version.wrapping_add(1).max(1);
            slot.version = next_version;
            DISPLAY_METRICS_VERSION.store(next_version, Ordering::Release);
        }
    }
}

/// Handles the `display-info` native RPC for `Screen.currentResolution`, `Screen.resolutions`,
/// `Screen.dpi`, and `Screen.mainWindowDisplayInfo` using live Android display metrics.
pub fn handle_display_info(request: &str) -> anyhow::Result<String> {
    let raw = *display_metrics_slot()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let width = raw.screen_width.max(1);
    let height = raw.screen_height.max(1);
    let (safe, _, _) = compute_android_safe_area_and_cutouts(
        width,
        height,
        raw.inset_left,
        raw.inset_top,
        raw.inset_right,
        raw.inset_bottom,
        &raw.raw_cutouts_ltrb[..raw.cutout_count],
    );
    unbound_mobile_runtime::input::build_display_info_json(
        request,
        &unbound_mobile_runtime::input::MobileDisplayInfo {
            version: raw.version,
            name: "Android Display",
            width,
            height,
            dpi: raw.dpi,
            default_dpi: 320.0,
            scale_factor: 0.0,
            safe_area_x: safe[0],
            safe_area_y: safe[1],
            safe_area_width: safe[2],
            safe_area_height: safe[3],
            refresh_numerator: 60,
            refresh_denominator: 1,
        },
    )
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
    pack_path: String,
    local_file: PathBuf,
    kind: String,
    main_file_id: i64,
    main_name: Option<String>,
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
    pack_path_by_local: HashMap<PathBuf, String>,
    by_guid: HashMap<String, IndexedAsset>,
    by_path: HashMap<String, IndexedAsset>,
    resources_by_key: HashMap<String, Vec<IndexedAsset>>,
    /// Cached `(width, height)` of decoded textures so `texture-sprites` resolves full-rect sprites
    /// without retaining raw RGBA8 CPU buffers in native heap after GPU upload.
    texture_dimensions: HashMap<String, (u32, u32)>,
    shaders_by_name: Option<HashMap<String, String>>,
    shader_headers: HashMap<String, String>,
}

static EXTRACTED_ASSETS: OnceLock<Mutex<ExtractedAssetTable>> = OnceLock::new();

#[cfg(target_os = "android")]
static ANDROID_APP_HANDLE: OnceLock<winit::platform::android::activity::AndroidApp> =
    OnceLock::new();

#[cfg(target_os = "android")]
fn set_android_app_handle(app: &winit::platform::android::activity::AndroidApp) {
    let _ = ANDROID_APP_HANDLE.set(app.clone());
}

/// Reads an asset from disk if already extracted, otherwise directly from APK `assets/unbound/`
/// in memory without copying it onto `/data`.
fn read_asset_bytes(pack_path: &str, local_file: &std::path::Path) -> Option<Vec<u8>> {
    if let Ok(bytes) = std::fs::read(local_file) {
        return Some(bytes);
    }
    #[cfg(target_os = "android")]
    if !pack_path.is_empty()
        && let Some(app) = ANDROID_APP_HANDLE.get()
    {
        let key = format!("unbound/{pack_path}");
        return crate::asset_pack::read_android_asset(app, &key);
    }
    #[cfg(not(target_os = "android"))]
    let _ = pack_path;
    None
}

/// Maximum byte size of a single `.umesh` file kept in the 1-entry MRU APK cache so multi-mesh
/// models avoid re-reading and re-decompressing the same APK entry for every sub-mesh without
/// retaining unbounded memory.
const UMESH_MRU_CACHE_MAX_BYTES: usize = 4 * 1024 * 1024;

static LAST_UMESH_BYTES: OnceLock<Mutex<Option<(String, std::sync::Arc<Vec<u8>>)>>> =
    OnceLock::new();

static SUBDOC_INDEX_CACHE: OnceLock<Mutex<unbound_scene::Uyb2DocIndexCache>> = OnceLock::new();

fn subdoc_index_cache() -> &'static Mutex<unbound_scene::Uyb2DocIndexCache> {
    SUBDOC_INDEX_CACHE
        .get_or_init(|| Mutex::new(unbound_scene::Uyb2DocIndexCache::new(8, 8 * 1024 * 1024)))
}

fn load_android_subdoc_standalone(file_id: i64, target: &str) -> anyhow::Result<Vec<u8>> {
    let cache_key = target.to_ascii_lowercase();
    let cached = subdoc_index_cache()
        .lock()
        .ok()
        .and_then(|mut c| c.get(&cache_key));
    let index = if let Some(idx) = cached {
        idx
    } else {
        let raw_uyb2 = if let Some((pack_path, local_file)) = resolve_document_candidate(target) {
            if local_file
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("umesh"))
            {
                read_umesh_docs_fast(&pack_path, &local_file)?
            } else if local_file
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("udoc"))
            {
                let bytes = read_asset_bytes(&pack_path, &local_file)
                    .ok_or_else(|| anyhow::anyhow!("missing .udoc asset {pack_path}"))?;
                unbound_bundle::udoc::decode(&bytes)?
            } else {
                return Ok(unbound_scene::empty_uyb2());
            }
        } else {
            return Ok(unbound_scene::empty_uyb2());
        };
        let built = std::sync::Arc::new(unbound_scene::Uyb2DocIndex::build(raw_uyb2)?);
        if let Ok(mut cache) = subdoc_index_cache().lock() {
            cache.insert(cache_key, std::sync::Arc::clone(&built));
        }
        built
    };
    Ok(index
        .extract_single_document(
            file_id,
            Some(&unbound_scene::STANDALONE_MODEL_SUBASSET_CLASSES),
        )?
        .unwrap_or_else(unbound_scene::empty_uyb2))
}

fn read_umesh_bytes_cached(
    pack_path: &str,
    local_file: &std::path::Path,
) -> anyhow::Result<std::sync::Arc<Vec<u8>>> {
    let cache = LAST_UMESH_BYTES.get_or_init(|| Mutex::new(None));
    if let Ok(guard) = cache.lock()
        && let Some((cached_path, cached_bytes)) = guard.as_ref()
        && cached_path == pack_path
    {
        return Ok(std::sync::Arc::clone(cached_bytes));
    }
    let bytes = read_asset_bytes(pack_path, local_file)
        .ok_or_else(|| anyhow::anyhow!("missing .umesh asset {pack_path}"))?;
    let arc = std::sync::Arc::new(bytes);
    if arc.len() <= UMESH_MRU_CACHE_MAX_BYTES
        && let Ok(mut guard) = cache.lock()
    {
        *guard = Some((pack_path.to_string(), std::sync::Arc::clone(&arc)));
    }
    Ok(arc)
}

/// Reads a `.umesh` document blob directly from disk (if extracted) or in-memory from the APK
/// without copying the `.umesh` onto `/data`.
fn read_umesh_docs_fast(pack_path: &str, local_file: &std::path::Path) -> anyhow::Result<Vec<u8>> {
    if local_file.is_file() {
        return unbound_bundle::umesh::read_docs_blob_from_file(local_file);
    }
    let bytes = read_umesh_bytes_cached(pack_path, local_file)?;
    unbound_bundle::umesh::read_docs_blob(&bytes)
}

/// Reads an indexed raw mesh payload (`UMB1` binary or legacy JSON) from a `.umesh` directly
/// from disk (if extracted) or in-memory from the APK without copying the `.umesh` onto `/data`.
fn read_umesh_payload_fast(
    pack_path: &str,
    local_file: &std::path::Path,
    index: usize,
) -> anyhow::Result<Vec<u8>> {
    if local_file.is_file() {
        return unbound_bundle::umesh::read_mesh_payload_from_file(local_file, index);
    }
    let bytes = read_umesh_bytes_cached(pack_path, local_file)?;
    unbound_bundle::umesh::read_mesh_payload(&bytes, index)
}

/// Reads an indexed mesh JSON payload from a `.umesh` directly from disk (if extracted) or
/// in-memory from the APK without copying the `.umesh` onto `/data`.
fn read_umesh_json_fast(
    pack_path: &str,
    local_file: &std::path::Path,
    index: usize,
) -> anyhow::Result<Vec<u8>> {
    if local_file.is_file() {
        return unbound_bundle::umesh::read_mesh_json_from_file(local_file, index);
    }
    let bytes = read_umesh_bytes_cached(pack_path, local_file)?;
    unbound_bundle::umesh::read_mesh_json(&bytes, index)
}

/// Converts a `.umesh` mesh payload (`UMB1` binary or legacy JSON) directly into an
/// `unbound_render::protocol::owned::Mesh` via `unbound_render::ffi`.
fn parse_umesh_payload_to_owned_mesh(
    payload: &[u8],
) -> anyhow::Result<unbound_render::protocol::owned::Mesh> {
    unbound_render::ffi::parse_umesh_payload_to_owned_mesh(payload, crate::bundles::decode_base64)
}

/// Ensures `local_file` exists on disk, lazily extracting `"unbound/{pack_path}"` from the APK on
/// first access when needed by path-based loaders (`DocumentLoader`, `AssetBundle`, `TextAsset`,
/// FreeType fonts, audio decoding).
fn ensure_extracted_asset(pack_path: &str, local_file: &std::path::Path) -> Option<PathBuf> {
    if local_file.is_file() {
        return Some(local_file.to_path_buf());
    }
    #[cfg(target_os = "android")]
    if !pack_path.is_empty()
        && let Some(app) = ANDROID_APP_HANDLE.get()
    {
        let key = format!("unbound/{pack_path}");
        match crate::asset_pack::extract_android_asset_to_file(app, &key, local_file) {
            Ok(true) => return Some(local_file.to_path_buf()),
            Ok(false) => {}
            Err(err) => {
                crate::android_log_warn(&format!(
                    "Unbound: lazy extraction of {key} failed: {err:#}"
                ));
            }
        }
    }
    #[cfg(not(target_os = "android"))]
    let _ = pack_path;
    None
}

/// Resolves a local path under `<data_dir>` (e.g. a lazily skipped `.bundle` or scene) and
/// extracts it from the APK if not yet present on disk.
fn ensure_extracted_local_path(local_path: &std::path::Path) -> Option<PathBuf> {
    if local_path.is_file() {
        return Some(local_path.to_path_buf());
    }
    let pack_path = extracted_assets().lock().ok().and_then(|t| {
        if let Some(p) = t.pack_path_by_local.get(local_path) {
            return Some(p.clone());
        }
        if !t.data_dir.as_os_str().is_empty()
            && let Ok(rel) = local_path.strip_prefix(&t.data_dir)
        {
            return Some(rel.to_string_lossy().replace('\\', "/"));
        }
        None
    })?;
    ensure_extracted_asset(&pack_path, local_path)
}

/// Returns whether a manifest asset under `assets/unbound/` should be extracted upfront at cold
/// launch (`ProjectSettings/*` and small non-`.bundle` `StreamingAssets/*` files that game C#
/// code or native plugins may read via direct filesystem APIs). All other assets (`.utex`,
/// `.umesh`, `.unity`, `.prefab`, `.mat`, `.asset`, `.wav`, `.bundle`, etc.) are read directly
/// from the APK or lazily extracted on first access.
pub(crate) fn should_extract_asset_upfront(pack_path: &str) -> bool {
    if pack_path.starts_with("ProjectSettings/") {
        return true;
    }
    if pack_path.starts_with("assets/Assets/StreamingAssets/") {
        return !pack_path.to_ascii_lowercase().ends_with(".bundle");
    }
    false
}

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
        table.pack_path_by_local.clear();
        table.by_guid.clear();
        table.by_path.clear();
        table.resources_by_key.clear();
        table.texture_dimensions.clear();
        table.shaders_by_name = None;
        table.shader_headers = manifest
            .shader_headers
            .iter()
            .map(|(k, v)| (k.clone(), v.clone()))
            .collect();
        for scene in &manifest.scenes {
            let local = data_dir.join(&scene.pack_path);
            table
                .pack_path_by_local
                .insert(local.clone(), scene.pack_path.clone());
            table
                .unity_to_local
                .insert(scene.unity_path.clone(), local.clone());
            table.unity_to_local.insert(scene.pack_path.clone(), local);
        }
        for asset in &manifest.assets {
            let local = data_dir.join(asset);
            table
                .pack_path_by_local
                .insert(local.clone(), asset.clone());
            table.unity_to_local.insert(asset.clone(), local.clone());
            if let Some(stripped) = asset.strip_prefix("assets/") {
                table.unity_to_local.insert(stripped.to_string(), local);
            }
        }
        let mut preindexed_shaders: HashMap<String, (String, String)> = HashMap::new();
        let mut has_preindexed_shader_names = false;
        let mut has_missing_shader_name = false;
        for entry in &manifest.asset_index {
            let local = data_dir.join(&entry.pack_path);
            table
                .pack_path_by_local
                .insert(local.clone(), entry.pack_path.clone());
            table
                .unity_to_local
                .insert(entry.unity_path.clone(), local.clone());
            let main_file_id = if entry.main_file_id != 0 {
                entry.main_file_id
            } else if entry.kind == "yaml" && local.is_file() {
                yaml_first_file_id(&local)
            } else if entry.kind == "model"
                && local.extension().and_then(|e| e.to_str()) == Some("umesh")
                && local.is_file()
            {
                unbound_bundle::umesh::read_main_file_id_from_file(&local).unwrap_or(0)
            } else {
                0
            };
            if let Some(declared) = entry.shader_name.as_deref()
                && !declared.is_empty()
            {
                has_preindexed_shader_names = true;
                match preindexed_shaders.get(declared) {
                    Some((path, _)) if path.as_str() <= entry.unity_path.as_str() => {}
                    _ => {
                        preindexed_shaders.insert(
                            declared.to_string(),
                            (entry.unity_path.clone(), entry.guid.to_ascii_lowercase()),
                        );
                    }
                }
            } else if entry.kind == "shader" {
                let lower_path = entry.unity_path.to_ascii_lowercase();
                if lower_path.ends_with(".shader") || lower_path.ends_with(".shadergraph") {
                    has_missing_shader_name = true;
                }
            }
            let indexed = IndexedAsset {
                guid: entry.guid.to_ascii_lowercase(),
                unity_path: entry.unity_path.clone(),
                pack_path: entry.pack_path.clone(),
                local_file: local,
                kind: entry.kind.clone(),
                main_file_id,
                main_name: entry.main_name.clone(),
                texture: entry.texture.clone(),
            };
            let lower_path = indexed.unity_path.to_ascii_lowercase();
            let first_for_path = !table.by_path.contains_key(&lower_path);
            if first_for_path && let Some(key) = resources_key_from_unity_path(&entry.unity_path) {
                table
                    .resources_by_key
                    .entry(key)
                    .or_default()
                    .push(indexed.clone());
            }
            table.by_guid.insert(indexed.guid.clone(), indexed.clone());
            if first_for_path {
                table.by_path.insert(lower_path, indexed);
            }
        }
        if has_preindexed_shader_names && !has_missing_shader_name {
            table.shaders_by_name = Some(
                preindexed_shaders
                    .into_iter()
                    .map(|(shader_name, (_, guid))| (shader_name, guid))
                    .collect(),
            );
        }
    }
    document_loader().invalidate(None);
}

static DOCUMENT_LOADER: OnceLock<
    unbound_scene::DocumentLoader<fn(unbound_yaml::Guid) -> Option<PathBuf>>,
> = OnceLock::new();

fn locate_android_asset_by_guid(guid: unbound_yaml::Guid) -> Option<PathBuf> {
    let hex = guid.to_string().to_ascii_lowercase();
    let (pack_path, local_file) = extracted_assets().lock().ok().and_then(|t| {
        t.by_guid
            .get(&hex)
            .map(|e| (e.pack_path.clone(), e.local_file.clone()))
    })?;
    ensure_extracted_asset(&pack_path, &local_file)
}

/// The name a ShaderLab file declares: `Shader "Group/Name"` (after an optional UTF-8 BOM).
/// ShaderLab keywords are ASCII case-insensitive (`shader`, `Shader`, `SHADER`).
fn declared_shader_name(text: &str) -> Option<&str> {
    text.trim_start_matches('\u{feff}').lines().find_map(|l| {
        let trimmed = l.trim_start_matches('\u{feff}').trim();
        if trimmed.len() < 6
            || !trimmed.is_char_boundary(6)
            || !trimmed[..6].eq_ignore_ascii_case("Shader")
        {
            return None;
        }
        let rest = &trimmed[6..];
        if !rest.starts_with(|c: char| c.is_whitespace() || c == '"') {
            return None;
        }
        let start = rest.find('"')?;
        let end = rest[start + 1..].find('"')?;
        let name = rest[start + 1..start + 1 + end].trim();
        (!name.is_empty()).then_some(name)
    })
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
            let Some(bytes) = read_asset_bytes(&asset.pack_path, &asset.local_file) else {
                continue;
            };
            let text = String::from_utf8_lossy(&bytes);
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
            | "libclrjit.so"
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

fn resolve_document_candidate(req_path: &str) -> Option<(String, PathBuf)> {
    let trimmed = req_path.strip_prefix("raw:").unwrap_or(req_path);
    let normalized = trimmed.replace('\\', "/");
    extracted_assets().lock().ok().and_then(|table| {
        let lower = normalized.to_ascii_lowercase();
        if let Some(indexed) = table.by_guid.get(&lower) {
            return Some((indexed.pack_path.clone(), indexed.local_file.clone()));
        }
        if let Some(indexed) = table.by_path.get(&lower) {
            return Some((indexed.pack_path.clone(), indexed.local_file.clone()));
        }
        if let Some(p) = table.unity_to_local.get(&normalized) {
            let pack = table.pack_path_by_local.get(p).cloned().unwrap_or_default();
            return Some((pack, p.clone()));
        }
        let direct = table.data_dir.join(&normalized);
        if direct.is_file() || table.pack_path_by_local.contains_key(&direct) {
            let pack = table
                .pack_path_by_local
                .get(&direct)
                .cloned()
                .unwrap_or_else(|| normalized.clone());
            return Some((pack, direct));
        }
        let under_assets = table.data_dir.join("assets").join(&normalized);
        if under_assets.is_file() || table.pack_path_by_local.contains_key(&under_assets) {
            let pack = table
                .pack_path_by_local
                .get(&under_assets)
                .cloned()
                .unwrap_or_else(|| format!("assets/{normalized}"));
            return Some((pack, under_assets));
        }
        None
    })
}

fn resolve_local_document_path(req_path: &str) -> Option<PathBuf> {
    if let Some((pack_path, local_file)) = resolve_document_candidate(req_path)
        && let Some(resolved) = ensure_extracted_asset(&pack_path, &local_file)
    {
        return Some(resolved);
    }
    let trimmed = req_path.strip_prefix("raw:").unwrap_or(req_path);
    let normalized = trimmed.replace('\\', "/");
    let as_path = PathBuf::from(&normalized);
    ensure_extracted_local_path(&as_path)
}

fn decode_image_bytes_bottom_up(
    path_hint: Option<&std::path::Path>,
    bytes: &[u8],
) -> Option<(u32, u32, bool, Vec<u8>)> {
    let is_jpeg = bytes.len() >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
    let img = image::load_from_memory(bytes)
        .or_else(|e| {
            if let Some(p) = path_hint
                && let Ok(fmt) = image::ImageFormat::from_path(p)
            {
                image::load_from_memory_with_format(bytes, fmt)
            } else {
                Err(e)
            }
        })
        .ok()?;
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
    let file_bytes = read_asset_bytes(&indexed.pack_path, &indexed.local_file)?;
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
        let (w, h, _, rgba) = decode_image_bytes_bottom_up(Some(&indexed.local_file), &file_bytes)?;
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
    let (pack_path, local_file) = extracted_assets().lock().ok().and_then(|t| {
        t.by_guid
            .get(&key)
            .map(|e| (e.pack_path.clone(), e.local_file.clone()))
    })?;
    ensure_extracted_asset(&pack_path, &local_file)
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
    let Some(file_bytes) = read_asset_bytes(&indexed.pack_path, &indexed.local_file) else {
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

    let is_cubemap_meta = meta.map(|m| m.is_cubemap).unwrap_or(false);
    let usage_mode = meta.map(|m| m.usage_mode).unwrap_or(0);
    let ignore_mipmap_limit = meta.map(|m| i32::from(m.ignore_mipmap_limit)).unwrap_or(0);
    let (
        width,
        height,
        mip_count,
        layers,
        dimension,
        srgb,
        proto_fmt,
        texture_format,
        eff_wrap_u,
        eff_wrap_v,
        eff_wrap_w,
        eff_filter,
        all_bytes,
    ) = if unbound_bundle::utex::is_utex(&file_bytes) {
        let Ok(utex) = unbound_bundle::utex::decode(&file_bytes) else {
            return 1;
        };
        let srgb = if utex.format.is_hdr() {
            false
        } else {
            meta.map(|m| m.srgb).unwrap_or(utex.srgb)
        };
        let w = utex.width.max(1);
        let h = utex.height.max(1);
        let fmt = utex.format;
        let unity_fmt = fmt.unity_texture_format();
        let proto_fmt = unbound_mobile_runtime::assets::utex_to_protocol_format(fmt, srgb);
        let (dim, layers, mips, bytes) = unbound_mobile_runtime::assets::pack_utex_for_gpu(&utex);
        let wu = meta.map(|m| m.wrap_u).unwrap_or(utex.wrap_mode as i32);
        let wv = meta.map(|m| m.wrap_v).unwrap_or(utex.wrap_v as i32);
        let ww = meta.map(|m| m.wrap_w).unwrap_or(utex.wrap_w as i32);
        let flt = meta
            .map(|m| m.filter_mode)
            .unwrap_or(utex.filter_mode as i32);
        (
            w, h, mips, layers, dim, srgb, proto_fmt, unity_fmt, wu, wv, ww, flt, bytes,
        )
    } else {
        let Some((w, h, is_jpeg, mut rgba_bottom_up)) =
            decode_image_bytes_bottom_up(Some(&indexed.local_file), &file_bytes)
        else {
            return 1;
        };
        if !is_jpeg && meta.map(|m| m.alpha_is_transparency).unwrap_or(false) {
            dilate_transparent_edges_rgba8(&mut rgba_bottom_up, w, h);
        }
        let srgb = meta.map(|m| m.srgb).unwrap_or(true);
        let is_cube = is_cubemap_meta && w == h;
        let (dim, layers, data) = if is_cube {
            let mut buf = Vec::with_capacity(rgba_bottom_up.len().saturating_mul(6));
            for _ in 0..6 {
                buf.extend_from_slice(&rgba_bottom_up);
            }
            (4, 6, buf)
        } else {
            (2, 1, rgba_bottom_up)
        };
        (
            w,
            h,
            1,
            layers,
            dim,
            srgb,
            if srgb { 0 } else { 1 },
            4, // TextureFormat.RGBA32
            wrap_u,
            wrap_v,
            wrap_w,
            filter_mode,
            data,
        )
    };

    if let Ok(mut table) = extracted_assets().lock() {
        table.texture_dimensions.insert(guid_str, (width, height));
    }

    crate::unified_render::upload_imported_texture(
        handle,
        unbound_render::protocol::owned::Texture {
            width: width as i32,
            height: height as i32,
            format: proto_fmt,
            filter_mode: eff_filter,
            wrap_u: eff_wrap_u,
            wrap_v: eff_wrap_v,
            wrap_w: eff_wrap_w,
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

    unsafe {
        *out_info = ImportedTextureInfo {
            width: width as i32,
            height: height as i32,
            mip_count,
            srgb: i32::from(srgb),
            filter_mode: eff_filter,
            wrap_u: eff_wrap_u,
            wrap_v: eff_wrap_v,
            aniso_level,
            readable: i32::from(readable),
            sprite_count,
            format: proto_fmt,
            dimension,
            wrap_w: eff_wrap_w,
            texture_format,
            usage_mode,
            ignore_mipmap_limit,
        };
    }
    0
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
    let Some((w, h, is_jpeg, raw)) = decode_image_bytes_bottom_up(None, slice) else {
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
    if let Some(res) = crate::unified_render::handle_render_call(name.as_ref(), &req_str) {
        return match res {
            Ok(reply) => {
                unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                0
            }
            Err(err) => {
                unsafe { *out_buf = NativeBuffer::from_vec(err.to_string().into_bytes()) };
                1
            }
        };
    }
    match name.as_ref() {
        "display-info" => match handle_display_info(&req_str) {
            Ok(reply) => {
                unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
                0
            }
            Err(err) => {
                let msg = format!("display-info: {err:#}");
                unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                1
            }
        },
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
                // Lazily materialize files that managed importers open directly via `info.File`
                // (`TextAsset`, `Font`, UI Toolkit, ComputeShader, VideoClip, scripts, unknown),
                // without extracting textures, shaders, audio, or models resolved directly from APK.
                if matches!(
                    a.kind.as_str(),
                    "text"
                        | "font"
                        | "uxml"
                        | "uss"
                        | "tss"
                        | "compute"
                        | "video"
                        | "script"
                        | "unknown"
                ) {
                    let _ = ensure_extracted_asset(&a.pack_path, &a.local_file);
                }
                let reply = serde_json::json!({
                    "guid": a.guid,
                    "path": a.unity_path,
                    "file": a.local_file.to_string_lossy(),
                    "kind": a.kind,
                    "mainFileId": a.main_file_id,
                    "mainName": a.main_name,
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
            let guid = find_packed_shader_guid(shader_name)
                .or_else(|| crate::unified_render::precompiled_shader_guid(shader_name))
                .unwrap_or_default();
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
                        "polygon": s.polygon,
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
            let mip_idx = req_json.get("mip").and_then(|v| v.as_u64()).unwrap_or(0) as u16;
            let layer_opt = req_json
                .get("layer")
                .and_then(|v| v.as_u64())
                .map(|l| l as u32);
            let resolved: Option<(u32, u32, i32, Vec<u8>)> = (|| {
                let indexed = extracted_assets()
                    .lock()
                    .ok()
                    .and_then(|t| t.by_guid.get(&guid).cloned())?;
                let file_bytes = read_asset_bytes(&indexed.pack_path, &indexed.local_file)?;
                if unbound_bundle::utex::is_utex(&file_bytes) {
                    let utex = unbound_bundle::utex::decode(&file_bytes).ok()?;
                    let sub = utex.subresource(layer_opt.unwrap_or(0), mip_idx)?;
                    if utex.format.is_hdr() {
                        let f32s = unbound_bundle::utex::decode_to_rgba32f(
                            utex.format,
                            sub.width,
                            sub.height,
                            &sub.data,
                        )
                        .ok()?;
                        Some((sub.width, sub.height, 2, f32s))
                    } else {
                        let rgba8 = unbound_bundle::utex::decode_to_rgba8(
                            utex.format,
                            sub.width,
                            sub.height,
                            &sub.data,
                        )
                        .ok()?;
                        Some((sub.width, sub.height, 0, rgba8))
                    }
                } else {
                    let (_, decoded) = decode_indexed_texture(&guid)?;
                    Some((decoded.width, decoded.height, 0, decoded.rgba_bottom_up))
                }
            })();
            if let Some((w, h, fmt, data)) = resolved {
                let reply = serde_json::json!({
                    "width": w,
                    "height": h,
                    "format": fmt,
                    "rgba": base64_encode(&data),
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
        method if method.starts_with("font-") => {
            let resolve_guid = |guid: &str| {
                let lower = guid.to_ascii_lowercase();
                let (pack_path, local_file) = extracted_assets().lock().ok().and_then(|t| {
                    t.by_guid
                        .get(&lower)
                        .map(|e| (e.pack_path.clone(), e.local_file.clone()))
                })?;
                ensure_extracted_asset(&pack_path, &local_file)
            };
            let resolve_path = |path: &str| resolve_local_document_path(path);
            match crate::fonts::handle_font_call(method, &req_str, resolve_guid, resolve_path) {
                Some(Ok(body)) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(body.into_bytes()) };
                    0
                }
                Some(Err(err)) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    1
                }
                None => {
                    let msg = format!("unsupported font method: {method}");
                    unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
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
            let entry = extracted_assets().lock().ok().and_then(|t| {
                t.by_guid
                    .get(&guid)
                    .map(|a| (a.pack_path.clone(), a.local_file.clone()))
            });
            match entry {
                Some((pack, local)) => match read_umesh_json_fast(&pack, &local, index) {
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
            let entry = extracted_assets().lock().ok().and_then(|t| {
                t.by_guid
                    .get(&guid)
                    .map(|a| (a.pack_path.clone(), a.local_file.clone()))
            });
            match entry {
                Some((pack_path, local_file)) => match read_asset_bytes(&pack_path, &local_file)
                    .ok_or_else(|| anyhow::anyhow!("asset not readable"))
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
            let measured = MEASURED_RUNTIME_ENCODER.load(Ordering::Relaxed);
            match unbound_mobile_runtime::rpc::decode_blocks_json(&req_str, measured) {
                Ok(reply) => {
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
            #[derive(serde::Deserialize)]
            struct UploadModelMeshReq {
                handle: u64,
                guid: String,
                #[serde(default)]
                index: usize,
            }
            match serde_json::from_str::<UploadModelMeshReq>(&req_str)
                .map_err(anyhow::Error::from)
                .and_then(|r| {
                    let guid = r.guid.to_ascii_lowercase();
                    let (pack, local) = extracted_assets()
                        .lock()
                        .ok()
                        .and_then(|t| {
                            t.by_guid
                                .get(&guid)
                                .map(|a| (a.pack_path.clone(), a.local_file.clone()))
                        })
                        .ok_or_else(|| anyhow::anyhow!("upload-model-mesh: no asset {guid}"))?;
                    let payload = read_umesh_payload_fast(&pack, &local, r.index)?;
                    let owned = parse_umesh_payload_to_owned_mesh(&payload)?;
                    crate::unified_render::upload_imported_mesh(r.handle, owned);
                    Ok(())
                }) {
                Ok(()) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(b"{}".to_vec()) };
                    0
                }
                Err(err) => {
                    crate::android_log_warn(&format!(
                        "Unbound: upload-model-mesh fallback ({err:#})"
                    ));
                    unsafe { *out_buf = NativeBuffer::from_vec(b"false".to_vec()) };
                    0
                }
            }
        }
        "model-messages" => {
            unsafe {
                *out_buf = NativeBuffer::from_vec(br#"{"errors":[],"warnings":[]}"#.to_vec())
            };
            0
        }
        "ensure-asset" => {
            let req_json: serde_json::Value =
                serde_json::from_str(&req_str).unwrap_or(serde_json::Value::Null);
            let exists = req_json
                .get("path")
                .and_then(|v| v.as_str())
                .and_then(|p| ensure_extracted_local_path(std::path::Path::new(p)))
                .is_some();
            let reply = if exists { "true" } else { "false" };
            unsafe { *out_buf = NativeBuffer::from_vec(reply.as_bytes().to_vec()) };
            0
        }
        "bundle-open" => {
            let data_dir = extracted_assets()
                .lock()
                .ok()
                .and_then(|t| (!t.data_dir.as_os_str().is_empty()).then(|| t.data_dir.clone()));
            if let Ok(req_json) = serde_json::from_str::<serde_json::Value>(&req_str)
                && let Some(p) = req_json.get("path").and_then(|v| v.as_str())
                && !p.is_empty()
            {
                let candidate = std::path::Path::new(p);
                if !candidate.is_file() {
                    if candidate.is_absolute() {
                        let _ = ensure_extracted_local_path(candidate);
                    } else if let Some(ref base) = data_dir {
                        let _ = ensure_extracted_local_path(&base.join(candidate));
                    }
                }
            }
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
        "asset-list" => {
            let entries: Vec<serde_json::Value> = extracted_assets()
                .lock()
                .ok()
                .map(|t| {
                    t.by_guid
                        .values()
                        .map(|a| {
                            serde_json::json!({
                                "guid": a.guid,
                                "path": a.unity_path,
                                "kind": a.kind,
                            })
                        })
                        .collect()
                })
                .unwrap_or_default();
            let reply = serde_json::Value::Array(entries).to_string();
            unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
            0
        }
        "memory-stats" => {
            let sprite_textures = extracted_assets()
                .lock()
                .ok()
                .map(|t| {
                    t.by_guid
                        .values()
                        .filter(|a| a.kind.eq_ignore_ascii_case("texture"))
                        .count()
                })
                .unwrap_or(0);
            let (cached_models, cached_model_bytes) = LAST_UMESH_BYTES
                .get()
                .and_then(|m| m.lock().ok())
                .and_then(|g| g.as_ref().map(|(_, bytes)| (1usize, bytes.len())))
                .unwrap_or((0, 0));
            let reply = unbound_mobile_runtime::rpc::memory_stats_json(
                sprite_textures,
                0,
                0,
                cached_models,
                cached_model_bytes,
            );
            unsafe { *out_buf = NativeBuffer::from_vec(reply.into_bytes()) };
            0
        }
        "builtin-shader-source" => {
            unsafe { *out_buf = NativeBuffer::from_vec(b"null".to_vec()) };
            0
        }
        "lighting-data" => {
            let resolve = |guid: &str| {
                let hex = guid.to_ascii_lowercase();
                let (pack_path, local_file) = extracted_assets().lock().ok().and_then(|t| {
                    t.by_guid
                        .get(&hex)
                        .map(|e| (e.pack_path.clone(), e.local_file.clone()))
                })?;
                ensure_extracted_asset(&pack_path, &local_file)
            };
            match unbound_mobile_runtime::lighting::lighting_data_request(&req_str, resolve) {
                Ok(json) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(json.into_bytes()) };
                    0
                }
                Err(e) => {
                    let err = format!("lighting-data failed: {e:#}");
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    1
                }
            }
        }
        other => {
            if let Some(res) =
                unbound_mobile_runtime::rpc::handle_common_mobile_call(other, &req_str)
            {
                match res {
                    Ok(json) => {
                        unsafe { *out_buf = NativeBuffer::from_vec(json.into_bytes()) };
                        0
                    }
                    Err(err) => {
                        let msg = format!("{other}: {err:#}");
                        unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                        1
                    }
                }
            } else {
                let msg = format!("unsupported Android native RPC method: {other}");
                crate::android_log_warn(&msg);
                unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
                1
            }
        }
    }
}

/// Resolves the compatibility profile for a packed Unity version string (falling back to the
/// measured `6000.0.71f1` profile if parsing fails).
pub(crate) fn compat_profile_for_version(unity_version: &str) -> Option<unbound_compat::Profile> {
    let version = unity_version
        .parse::<unbound_compat::UnityVersion>()
        .unwrap_or(unbound_compat::UnityVersion::new(6000, 0, 71));
    unbound_compat::Profile::for_version(version)
        .or_else(|_| {
            unbound_compat::Profile::for_version(unbound_compat::UnityVersion::new(6000, 0, 71))
        })
        .ok()
}

/// Returns the compatibility-profile feature names enabled for `unity_version`,
/// matching desktop `Unbound.Host` (`ProjectInfo.Features`) so legacy script GUID
/// remapping (e.g. `ImplicitUguiReferences` for pre-package `UnityEngine.UI.dll`
/// GUIDs) resolves identically on Android.
pub(crate) fn compat_features_for_version(unity_version: &str) -> Vec<&'static str> {
    let Some(profile) = compat_profile_for_version(unity_version) else {
        return Vec::new();
    };
    unbound_compat::Feature::ALL
        .iter()
        .copied()
        .filter(|&feature| profile.has(feature))
        .map(unbound_compat::Feature::name)
        .collect()
}

/// Returns the built-in resource table JSON for `unity_version`.
#[cfg(target_os = "android")]
fn builtin_resources_for_version(unity_version: &str) -> serde_json::Value {
    let Some(profile) = compat_profile_for_version(unity_version) else {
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

/// Handles a binary `Native.CallBinary` request (`bundle-open`) on Android without Base64
/// overhead, keeping raw downloaded AssetBundle bytes in a direct slice.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_call_binary(
    method: *const u8,
    method_len: i32,
    req: *const u8,
    req_len: i32,
    blob: *const u8,
    blob_len: i64,
    out_json: *mut NativeBuffer,
    out_blob: *mut NativeBuffer,
) -> i32 {
    if out_json.is_null() || out_blob.is_null() {
        return 1;
    }
    unsafe {
        *out_json = NativeBuffer::empty();
        *out_blob = NativeBuffer::empty();
    }
    if method.is_null() || method_len <= 0 {
        return 1;
    }
    let method_str =
        String::from_utf8_lossy(unsafe { std::slice::from_raw_parts(method, method_len as usize) });
    let req_str = if !req.is_null() && req_len > 0 {
        String::from_utf8_lossy(unsafe { std::slice::from_raw_parts(req, req_len as usize) })
            .into_owned()
    } else {
        String::new()
    };
    let blob_slice: &[u8] = if !blob.is_null() && blob_len > 0 {
        unsafe { std::slice::from_raw_parts(blob, blob_len as usize) }
    } else {
        &[]
    };

    match method_str.as_ref() {
        "bundle-open" => {
            #[derive(serde::Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Req {
                #[serde(default)]
                crc: u32,
                #[serde(default)]
                report_crc: bool,
            }
            let parsed: Req = match serde_json::from_str(&req_str) {
                Ok(r) => r,
                Err(err) => {
                    let msg = format!("bundle-open invalid request: {err}");
                    unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
                    return 1;
                }
            };
            let opened = crate::bundles::open_owned(blob_slice.to_vec(), parsed.crc);
            let reply = match opened {
                Ok(ok) => Ok(ok),
                Err(err) if parsed.report_crc => {
                    match err.downcast_ref::<unbound_bundle::bundle::CrcMismatch>() {
                        Some(m) => Ok(serde_json::json!({
                            "crcMismatch": { "expected": m.expected, "actual": m.actual }
                        })
                        .to_string()),
                        None => Err(err),
                    }
                }
                Err(err) => Err(err),
            };
            match reply {
                Ok(json_str) => {
                    unsafe { *out_json = NativeBuffer::from_vec(json_str.into_bytes()) };
                    0
                }
                Err(err) => {
                    let msg = format!("{err:#}");
                    unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
                    1
                }
            }
        }
        other => {
            if let Some(res) = unbound_mobile_runtime::rpc::handle_common_mobile_call_binary(
                other, &req_str, blob_slice,
            ) {
                match res {
                    Ok((json_str, out_bytes)) => {
                        unsafe {
                            *out_json = NativeBuffer::from_vec(json_str.into_bytes());
                            *out_blob = NativeBuffer::from_vec(out_bytes);
                        }
                        return 0;
                    }
                    Err(err) => {
                        let msg = format!("{err:#}");
                        unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
                        return 1;
                    }
                }
            }
            let msg = format!("unsupported Android binary call '{other}'");
            unsafe { *out_json = NativeBuffer::from_vec(msg.into_bytes()) };
            1
        }
    }
}

/// Tracks whether the active project's compat profile selects the measured runtime EAC16 encoder.
static MEASURED_RUNTIME_ENCODER: std::sync::atomic::AtomicBool =
    std::sync::atomic::AtomicBool::new(true);

/// Decodes a Unity block-compressed texture level (BC/ETC2/ASTC/DXT) to RGBA8 — or unsigned EAC
/// (`flags == 0x2`, `eac16`) to normalized RGBA `f32` — via direct binary FFI without JSON overhead.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_texture_decode_blocks(
    format: i32,
    width: u32,
    height: u32,
    flags: u32,
    blocks: *const u8,
    blocks_len: i64,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 1;
    }
    unsafe { *out_buf = NativeBuffer::empty() };
    if blocks.is_null() || blocks_len <= 0 || width == 0 || height == 0 {
        let msg = b"invalid block texture decode arguments".to_vec();
        unsafe { *out_buf = NativeBuffer::from_vec(msg) };
        return 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(blocks, blocks_len as usize) };
    let measured = MEASURED_RUNTIME_ENCODER.load(Ordering::Relaxed);
    match unbound_mobile_runtime::rpc::decode_blocks_binary(
        format, width, height, flags, slice, measured,
    ) {
        Ok(rgba) => {
            unsafe { *out_buf = NativeBuffer::from_vec(rgba) };
            0
        }
        Err(err) => {
            let msg = format!("{err:#}");
            unsafe { *out_buf = NativeBuffer::from_vec(msg.into_bytes()) };
            1
        }
    }
}

/// Decodes one texel from a single compressed texture block (`NativeApi.DecodeBlockTexel`).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_decode_block_texel(
    format: i32,
    block: *const u8,
    index: u32,
    output: *mut f32,
) -> i32 {
    if block.is_null() || output.is_null() {
        return 0;
    }
    let Some((_, _, block_bytes)) = unbound_mobile_runtime::rpc::unity_block_geometry(format)
    else {
        return 0;
    };
    let slice = unsafe { std::slice::from_raw_parts(block, block_bytes) };
    let Some(pixel) =
        unbound_mobile_runtime::rpc::decode_block_texel(format, slice, index as usize)
    else {
        return 0;
    };
    unsafe { std::slice::from_raw_parts_mut(output, 4) }.copy_from_slice(&pixel);
    1
}

/// Encodes Unity bottom-up RGBA8 or RGBA32F pixels (`0` PNG, `1` JPG, `2` TGA) for `NativeApi.ImageEncode`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_image_encode(
    encoding: i32,
    quality: i32,
    pixels: *const u8,
    width: i32,
    height: i32,
    float: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 0;
    }
    unsafe { *out_buf = NativeBuffer::empty() };
    if pixels.is_null() || width <= 0 || height <= 0 {
        return 0;
    }
    let bpp = if float != 0 { 16usize } else { 4usize };
    let Some(byte_len) = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(bpp))
    else {
        return 0;
    };
    let slice = unsafe { std::slice::from_raw_parts(pixels, byte_len) };
    let Some(encoded) = unbound_mobile_runtime::rpc::image_encode(
        encoding,
        quality,
        slice,
        width as u32,
        height as u32,
        float != 0,
    ) else {
        return 0;
    };
    unsafe { *out_buf = NativeBuffer::from_vec(encoded) };
    1
}

/// Loads a Unity YAML or host-baked `.udoc` binary document (`.unity`, `.prefab`, `.mat`, `.asset`,
/// `.udoc`, `.umesh`) from APK assets and returns its `UYB2` binary node encoding.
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
    if let Some((file_id, target)) = unbound_scene::parse_subdoc_key(&req) {
        match load_android_subdoc_standalone(file_id, target) {
            Ok(encoded) => {
                unsafe { *out_buf = NativeBuffer::from_vec(encoded) };
                return 0;
            }
            Err(e) => {
                let err = format!("failed loading subdoc {req}: {e:#}");
                unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                return 1;
            }
        }
    }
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
    // Fast path: if the resolved asset is a host-baked `.udoc` (`UYB2` binary) or `.umesh`,
    // read its bytes directly from the APK (or disk) without extracting to `/data` or parsing YAML!
    if let Some((pack_path, local_file)) = resolve_document_candidate(&req) {
        if local_file
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("udoc"))
        {
            match read_asset_bytes(&pack_path, &local_file) {
                Some(bytes) => match unbound_bundle::udoc::decode(&bytes) {
                    Ok(decoded) => {
                        unsafe { *out_buf = NativeBuffer::from_vec(decoded) };
                        return 0;
                    }
                    Err(e) => {
                        let err = format!("invalid .udoc in {}: {e:#}", local_file.display());
                        unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                        return 1;
                    }
                },
                None => {
                    let err = format!("failed reading .udoc {}", local_file.display());
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    return 1;
                }
            }
        }
        if local_file
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("umesh"))
        {
            match read_umesh_docs_fast(&pack_path, &local_file) {
                Ok(decoded) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(decoded) };
                    return 0;
                }
                Err(e) => {
                    let err = format!("failed loading .umesh {}: {e:#}", local_file.display());
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    return 1;
                }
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
        .is_some_and(|e| e.eq_ignore_ascii_case("udoc"))
    {
        match std::fs::read(&local) {
            Ok(bytes) => match unbound_bundle::udoc::decode(&bytes) {
                Ok(decoded) => {
                    unsafe { *out_buf = NativeBuffer::from_vec(decoded) };
                    return 0;
                }
                Err(e) => {
                    let err = format!("invalid .udoc in {}: {e:#}", local.display());
                    unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                    return 1;
                }
            },
            Err(e) => {
                let err = format!("failed reading .udoc {}: {e:#}", local.display());
                unsafe { *out_buf = NativeBuffer::from_vec(err.into_bytes()) };
                return 1;
            }
        }
    }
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
    #[cfg(target_os = "android")]
    unbound_world::draw_table::set_direct_stream_sink(Some(
        crate::unified_render::submit_direct_world_stream,
    ));
    std::ptr::from_ref(unbound_world::ffi::api()).cast()
}

/// One serialized input axis from `ProjectSettings/InputManager.asset`, matching
/// `Unbound.Host` (`inputAxes`) and `Unbound.AndroidHost.AndroidInputAxisEntry`.
#[derive(Debug, Clone, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct BootInputAxisJson {
    pub(crate) name: String,
    pub(crate) negative: String,
    pub(crate) positive: String,
    pub(crate) alt_negative: String,
    pub(crate) alt_positive: String,
    pub(crate) gravity: f32,
    pub(crate) dead: f32,
    pub(crate) sensitivity: f32,
    pub(crate) snap: bool,
    pub(crate) invert: bool,
    #[serde(rename = "type")]
    pub(crate) kind: i32,
    pub(crate) axis: i32,
    pub(crate) joy_num: i32,
}

fn parse_input_axes_yaml(text: &str) -> Vec<BootInputAxisJson> {
    let Ok(docs) = unbound_yaml::parse_documents(text) else {
        return Vec::new();
    };
    let Some(body) = docs.first().map(|d| &d.body) else {
        return Vec::new();
    };
    let mut axes = Vec::new();
    for axis in body
        .get("m_Axes")
        .and_then(unbound_yaml::Value::as_seq)
        .unwrap_or_default()
    {
        let s = |k: &str| {
            axis.get(k)
                .and_then(unbound_yaml::Value::as_str)
                .unwrap_or("")
                .to_string()
        };
        let f = |k: &str| {
            axis.get(k)
                .and_then(unbound_yaml::Value::as_f64)
                .unwrap_or(0.0) as f32
        };
        let i = |k: &str| {
            axis.get(k)
                .and_then(unbound_yaml::Value::as_i64)
                .unwrap_or(0) as i32
        };
        let name = s("m_Name");
        if name.is_empty() {
            continue;
        }
        axes.push(BootInputAxisJson {
            name,
            negative: s("negativeButton"),
            positive: s("positiveButton"),
            alt_negative: s("altNegativeButton"),
            alt_positive: s("altPositiveButton"),
            gravity: f("gravity"),
            dead: f("dead"),
            sensitivity: f("sensitivity"),
            snap: i("snap") != 0,
            invert: i("invert") != 0,
            kind: i("type"),
            axis: i("axis"),
            joy_num: i("joyNum"),
        });
    }
    axes
}

/// Loads input axes from `<data_dir>/ProjectSettings/InputManager.asset` (falling back to the
/// release compatibility profile's default `InputManager.asset` when absent or unreadable),
/// matching desktop `unbound-runtime::config::input_axes`.
pub(crate) fn load_input_axes(
    data_dir: &std::path::Path,
    unity_version: &str,
) -> Vec<BootInputAxisJson> {
    let settings_path = data_dir.join("ProjectSettings/InputManager.asset");
    if let Ok(text) = std::fs::read_to_string(&settings_path) {
        let axes = parse_input_axes_yaml(&text);
        if !axes.is_empty() {
            return axes;
        }
    }
    if let Some(profile) = compat_profile_for_version(unity_version) {
        let axes = parse_input_axes_yaml(profile.default_input_manager());
        if !axes.is_empty() {
            return axes;
        }
    }
    Vec::new()
}

/// Ensures `opt` is present in a comma-separated `MONO_DEBUG` option string without duplicating it.
pub(crate) fn merge_mono_debug_option(existing: Option<&str>, opt: &str) -> String {
    let mut parts: Vec<&str> = existing
        .unwrap_or("")
        .split(',')
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .collect();
    if !parts.iter().any(|p| *p == opt) {
        parts.push(opt);
    }
    parts.join(",")
}

/// CoreCLR relies on its POSIX hardware-exception signal handlers (`SIGSEGV`, `SIGBUS`, `SIGFPE`,
/// `SIGILL`) running first to translate faults inside JIT/R2R managed frames into managed
/// exceptions (for example, `NullReferenceException`). Third-party Android native crash SDKs
/// loaded after `coreclr_initialize` (such as Firebase Crashlytics or AppMetrica) call
/// `sigaction(SIGSEGV, ...)` and preempt CoreCLR, turning even caught managed
/// `NullReferenceException`s into fatal native aborts. This guard snapshots CoreCLR's installed
/// `sigaction` dispositions immediately after `coreclr_initialize` and restores them whenever a
/// native SDK overwrites them.
#[cfg(unix)]
#[derive(Clone, Copy)]
struct SavedSignalHandler {
    sig: libc::c_int,
    name: &'static str,
    action: libc::sigaction,
    active: bool,
    last_preemptor: Option<usize>,
}

#[cfg(unix)]
pub(crate) struct CoreClrSignalGuard<const N: usize> {
    entries: [SavedSignalHandler; N],
}

#[cfg(unix)]
const CORECLR_MANAGED_SIGNALS: [(libc::c_int, &'static str); 4] = [
    (libc::SIGSEGV, "SIGSEGV"),
    (libc::SIGBUS, "SIGBUS"),
    (libc::SIGFPE, "SIGFPE"),
    (libc::SIGILL, "SIGILL"),
];

#[cfg(unix)]
impl CoreClrSignalGuard<4> {
    pub(crate) fn capture_default() -> Self {
        Self::capture_for(CORECLR_MANAGED_SIGNALS)
    }
}

#[cfg(unix)]
impl<const N: usize> CoreClrSignalGuard<N> {
    pub(crate) fn capture_for(signals: [(libc::c_int, &'static str); N]) -> Self {
        let mut entries = [SavedSignalHandler {
            sig: 0,
            name: "",
            // SAFETY: `libc::sigaction` is a plain C struct initialized via `libc::sigaction`.
            action: unsafe { std::mem::zeroed() },
            active: false,
            last_preemptor: None,
        }; N];
        for (slot, (sig, name)) in entries.iter_mut().zip(signals) {
            let mut action: libc::sigaction = unsafe { std::mem::zeroed() };
            let ok = unsafe { libc::sigaction(sig, std::ptr::null(), &mut action) == 0 };
            let active =
                ok && action.sa_sigaction != libc::SIG_DFL && action.sa_sigaction != libc::SIG_IGN;
            *slot = SavedSignalHandler {
                sig,
                name,
                action,
                active,
                last_preemptor: None,
            };
        }
        Self { entries }
    }

    pub(crate) fn active_count(&self) -> usize {
        self.entries.iter().filter(|e| e.active).count()
    }

    pub(crate) fn handler_addr(&self, sig: libc::c_int) -> Option<usize> {
        self.entries
            .iter()
            .find(|e| e.active && e.sig == sig)
            .map(|e| e.action.sa_sigaction)
    }

    /// Checks each captured signal disposition and restores CoreCLR's handler if another native
    /// library overwrote it. Invokes `on_restore(sig_name, preemptor_addr, restored_addr)` once
    /// per distinct preemptor address so steady-state frames perform zero allocations and avoid
    /// log spam.
    pub(crate) fn restore_if_preempted(
        &mut self,
        mut on_restore: impl FnMut(&'static str, usize, usize),
    ) -> usize {
        let mut restored = 0usize;
        for entry in &mut self.entries {
            if !entry.active {
                continue;
            }
            let mut current: libc::sigaction = unsafe { std::mem::zeroed() };
            if unsafe { libc::sigaction(entry.sig, std::ptr::null(), &mut current) } != 0 {
                continue;
            }
            if current.sa_sigaction != entry.action.sa_sigaction {
                if unsafe { libc::sigaction(entry.sig, &entry.action, std::ptr::null_mut()) } == 0 {
                    restored += 1;
                    if entry.last_preemptor != Some(current.sa_sigaction) {
                        entry.last_preemptor = Some(current.sa_sigaction);
                        on_restore(entry.name, current.sa_sigaction, entry.action.sa_sigaction);
                    }
                }
            }
        }
        restored
    }
}

#[cfg(target_os = "android")]
static CORECLR_SIGNAL_GUARD: OnceLock<Mutex<CoreClrSignalGuard<4>>> = OnceLock::new();

#[cfg(target_os = "android")]
fn describe_symbol_module(addr: usize) -> String {
    if addr == 0 {
        return "SIG_DFL".to_string();
    }
    unsafe {
        let mut info: libc::Dl_info = std::mem::zeroed();
        if libc::dladdr(addr as *const c_void, &mut info) != 0 && !info.dli_fname.is_null() {
            let full = std::ffi::CStr::from_ptr(info.dli_fname).to_string_lossy();
            let file = full.rsplit('/').next().unwrap_or(&full);
            return file.to_string();
        }
    }
    "unknown".to_string()
}

#[cfg(target_os = "android")]
pub(crate) fn restore_coreclr_signals_if_preempted() {
    let Some(cell) = CORECLR_SIGNAL_GUARD.get() else {
        return;
    };
    if let Ok(mut guard) = cell.lock() {
        guard.restore_if_preempted(|sig_name, preemptor, restored| {
            let preemptor_mod = describe_symbol_module(preemptor);
            let restored_mod = describe_symbol_module(restored);
            crate::android_log_info(&format!(
                "Unbound: restored CoreCLR {sig_name} handler (0x{restored:x} {restored_mod}) preempted by 0x{preemptor:x} ({preemptor_mod})"
            ));
        });
    }
}

// -----------------------------------------------------------------------------
// Android CoreCLR (libcoreclr.so) host implementation
// -----------------------------------------------------------------------------

// -----------------------------------------------------------------------------
// Compact binary wire format for Android boot configs (`UBC1` / `UBS1`)
// -----------------------------------------------------------------------------

pub(crate) const BOOT_CONFIG_MAGIC: &[u8; 4] = b"UBC1";
pub(crate) const BOOT_CONFIG_VERSION: u32 = 3;
pub(crate) const START_PLAYER_MAGIC: &[u8; 4] = b"UBS1";
pub(crate) const START_PLAYER_VERSION: u32 = 1;

/// Core .NET 10 BCL + Unbound host assemblies extracted upfront before `coreclr_initialize`.
/// All other BCL DLLs (~132 assemblies, ~44 MB raw) stay inside the APK on cold boot and are
/// extracted on demand via `unbound_android_ensure_managed_dll` the first time CoreCLR resolves
/// them through `AssemblyLoadContext.Default.Resolving`.
pub(crate) fn is_upfront_managed_dll(pack_path: &str) -> bool {
    let fname = std::path::Path::new(pack_path)
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or(pack_path);
    matches!(
        fname,
        "System.Private.CoreLib.dll"
            | "Unbound.AndroidHost.dll"
            | "UnityEngine.CoreModule.dll"
            | "mscorlib.dll"
            | "netstandard.dll"
            | "System.Runtime.dll"
            | "System.Runtime.InteropServices.dll"
            | "System.Runtime.Loader.dll"
            | "System.Runtime.Extensions.dll"
            | "System.Runtime.Numerics.dll"
            | "System.Runtime.CompilerServices.Unsafe.dll"
            | "System.Collections.dll"
            | "System.Collections.Concurrent.dll"
            | "System.Collections.NonGeneric.dll"
            | "System.Collections.Specialized.dll"
            | "System.Linq.dll"
            | "System.Memory.dll"
            | "System.Buffers.dll"
            | "System.ObjectModel.dll"
            | "System.Private.Uri.dll"
            | "System.Threading.dll"
            | "System.Threading.Thread.dll"
            | "System.Threading.ThreadPool.dll"
            | "System.Threading.Tasks.dll"
            | "System.IO.dll"
            | "System.IO.FileSystem.dll"
            | "System.IO.FileSystem.Primitives.dll"
            | "System.Text.Encoding.dll"
            | "System.Text.Encoding.Extensions.dll"
            | "System.Text.RegularExpressions.dll"
            | "System.Diagnostics.Debug.dll"
            | "System.Diagnostics.Process.dll"
            | "System.Diagnostics.StackTrace.dll"
            | "System.Diagnostics.Tracing.dll"
            | "System.Console.dll"
            | "System.Numerics.Vectors.dll"
            | "System.ComponentModel.Primitives.dll"
            | "System.Reflection.dll"
            | "System.Reflection.Primitives.dll"
            | "System.Reflection.Extensions.dll"
            | "System.Globalization.dll"
            | "System.Resources.ResourceManager.dll"
    )
}

#[derive(Default)]
struct LazyDllRegistry {
    data_dir: PathBuf,
    managed_by_lower: HashMap<String, String>,
    facades_by_lower: HashMap<String, String>,
}

static LAZY_DLLS: OnceLock<Mutex<LazyDllRegistry>> = OnceLock::new();

fn lazy_dlls() -> &'static Mutex<LazyDllRegistry> {
    LAZY_DLLS.get_or_init(|| Mutex::new(LazyDllRegistry::default()))
}

pub(crate) fn register_lazy_dll_tables(data_dir: PathBuf, manifest: &AndroidPackManifest) {
    let mut reg = lazy_dlls().lock().unwrap_or_else(|e| e.into_inner());
    reg.data_dir = data_dir;
    reg.managed_by_lower.clear();
    reg.facades_by_lower.clear();
    for rel in &manifest.managed_assemblies {
        if let Some(stem) = std::path::Path::new(rel)
            .file_stem()
            .and_then(|s| s.to_str())
        {
            reg.managed_by_lower
                .insert(stem.to_ascii_lowercase(), rel.clone());
        }
    }
    for rel in &manifest.managed_facades {
        if let Some(stem) = std::path::Path::new(rel)
            .file_stem()
            .and_then(|s| s.to_str())
        {
            reg.facades_by_lower
                .insert(stem.to_ascii_lowercase(), rel.clone());
        }
    }
}

/// Ensures a lazily-deferred managed BCL assembly (`<name>.dll`) is extracted onto disk under
/// `<data_dir>/managed/` and returns its full UTF-8 path in `out_buf`. Returns `1` on success,
/// `0` if the assembly is not part of the packed BCL payload.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_ensure_managed_dll(
    name: *const u8,
    name_len: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 0;
    }
    unsafe {
        *out_buf = NativeBuffer::empty();
    }
    if name.is_null() || name_len <= 0 {
        return 0;
    }
    let key_lower =
        String::from_utf8_lossy(unsafe { std::slice::from_raw_parts(name, name_len as usize) })
            .to_ascii_lowercase();
    let key = key_lower.trim_end_matches(".dll");
    let (data_dir, rel) = {
        let reg = lazy_dlls().lock().unwrap_or_else(|e| e.into_inner());
        let Some(rel) = reg.managed_by_lower.get(key).cloned() else {
            return 0;
        };
        (reg.data_dir.clone(), rel)
    };
    let dst = data_dir.join(&rel);
    if !dst.is_file() {
        #[cfg(target_os = "android")]
        {
            let Some(app) = ANDROID_APP_HANDLE.get() else {
                return 0;
            };
            let asset_key = format!("unbound/{rel}");
            match crate::asset_pack::extract_android_asset_to_file(app, &asset_key, &dst) {
                Ok(true) => {}
                Ok(false) => return 0,
                Err(err) => {
                    crate::android_log_warn(&format!(
                        "Unbound: lazy BCL extract failed for {asset_key}: {err:#}"
                    ));
                    return 0;
                }
            }
        }
        #[cfg(not(target_os = "android"))]
        return 0;
    }
    let path_str = dst.to_string_lossy().into_owned();
    unsafe {
        *out_buf = NativeBuffer::from_vec(path_str.into_bytes());
    }
    1
}

/// Reads a Unity module facade DLL (`facades/<name>.dll`) directly from the APK into memory
/// without writing it to `/data`. Returns `1` on success, `0` if not found.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_read_facade_dll(
    name: *const u8,
    name_len: i32,
    out_buf: *mut NativeBuffer,
) -> i32 {
    if out_buf.is_null() {
        return 0;
    }
    unsafe {
        *out_buf = NativeBuffer::empty();
    }
    if name.is_null() || name_len <= 0 {
        return 0;
    }
    let key_lower =
        String::from_utf8_lossy(unsafe { std::slice::from_raw_parts(name, name_len as usize) })
            .to_ascii_lowercase();
    let key = key_lower.trim_end_matches(".dll");
    let (data_dir, rel) = {
        let reg = lazy_dlls().lock().unwrap_or_else(|e| e.into_inner());
        let Some(rel) = reg.facades_by_lower.get(key).cloned() else {
            return 0;
        };
        (reg.data_dir.clone(), rel)
    };
    let local = data_dir.join(&rel);
    let Some(bytes) = read_asset_bytes(&rel, &local) else {
        return 0;
    };
    unsafe {
        *out_buf = NativeBuffer::from_vec(bytes);
    }
    1
}

struct BootBinWriter {
    buf: Vec<u8>,
}

impl BootBinWriter {
    fn with_capacity(cap: usize) -> Self {
        Self {
            buf: Vec::with_capacity(cap),
        }
    }

    fn write_u8(&mut self, v: u8) {
        self.buf.push(v);
    }

    fn write_bool(&mut self, v: bool) {
        self.buf.push(u8::from(v));
    }

    fn write_i32(&mut self, v: i32) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }

    fn write_u32(&mut self, v: u32) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }

    fn write_i64(&mut self, v: i64) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }

    fn write_f32(&mut self, v: f32) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }

    fn write_len(&mut self, len: usize) {
        self.write_u32(u32::try_from(len).expect("boot config sequence exceeds u32::MAX"));
    }

    fn write_str(&mut self, s: &str) {
        self.write_len(s.len());
        self.buf.extend_from_slice(s.as_bytes());
    }

    fn write_opt_str(&mut self, s: Option<&str>) {
        match s {
            Some(v) => {
                self.write_bool(true);
                self.write_str(v);
            }
            None => self.write_bool(false),
        }
    }
}

pub(crate) fn encode_boot_config_binary(
    data_dir: &std::path::Path,
    managed_dir: &std::path::Path,
    facade_dir: &std::path::Path,
    manifest: &AndroidPackManifest,
    operating_system: &str,
    device_model: &str,
    builtins: &serde_json::Value,
    features: &[&str],
    input_axes: &[BootInputAxisJson],
) -> Vec<u8> {
    let mut w = BootBinWriter::with_capacity(256 * 1024);
    w.buf.extend_from_slice(BOOT_CONFIG_MAGIC);
    w.write_u32(BOOT_CONFIG_VERSION);

    w.write_str(&data_dir.to_string_lossy());
    w.write_str(&managed_dir.to_string_lossy());
    w.write_str(&facade_dir.to_string_lossy());
    w.write_str(&manifest.product_name);
    w.write_str(&manifest.company_name);
    w.write_str(&manifest.package_name);
    w.write_str(&manifest.version_name);
    w.write_str(&manifest.unity_version);
    w.write_str(operating_system);
    w.write_str(device_model);
    let first_scene = manifest
        .scenes
        .first()
        .map(|s| s.unity_path.as_str())
        .unwrap_or("");
    w.write_str(first_scene);

    w.write_f32(manifest.fixed_delta_time);
    w.write_f32(manifest.maximum_delta_time);
    w.write_f32(manifest.time_scale);
    w.write_i32(manifest.color_space);
    w.write_i32(manifest.transparency_sort_mode);
    for c in manifest.transparency_sort_axis {
        w.write_f32(c);
    }
    for h in manifest.tier_use_hdr {
        w.write_bool(h);
    }

    w.write_len(manifest.tags.len());
    for t in &manifest.tags {
        w.write_str(t);
    }
    w.write_len(manifest.layers.len());
    for l in &manifest.layers {
        w.write_str(l);
    }
    w.write_len(manifest.sorting_layers.len());
    for sl in &manifest.sorting_layers {
        w.write_str(&sl.name);
        w.write_i32(sl.id);
        w.write_bool(sl.locked);
    }
    w.write_len(manifest.scenes.len());
    for s in &manifest.scenes {
        w.write_str(&s.unity_path);
        w.write_str(&s.pack_path);
    }

    w.write_len(manifest.game_assemblies.len());
    for a in &manifest.game_assemblies {
        w.write_str(&a.name);
        w.write_str(&data_dir.join(&a.pack_path).to_string_lossy());
        w.write_opt_str(a.plugin_guid.as_deref());
        let has_id = a.identity_name.is_some();
        w.write_bool(has_id);
        w.write_str(a.identity_name.as_deref().unwrap_or(""));
        w.write_str(a.identity_version.as_deref().unwrap_or(""));
        w.write_bool(a.is_reference_assembly);
        w.write_len(a.scripts.len());
        for sc in &a.scripts {
            w.write_str(&sc.file_name);
            w.write_opt_str(sc.class_name.as_deref());
            w.write_str(&sc.guid);
            w.write_opt_str(sc.namespace.as_deref());
            w.write_i32(sc.execution_order);
        }
        w.write_bool(a.has_prebaked_plugin_scripts);
        w.write_len(a.plugin_scripts.len());
        for ps in &a.plugin_scripts {
            w.write_i64(ps.file_id);
            w.write_str(&ps.type_full_name);
            let flags = u8::from(ps.is_script_class)
                | (u8::from(ps.is_plugin_asset) << 1)
                | (u8::from(ps.is_nested) << 2);
            w.write_u8(flags);
        }
    }

    w.write_len(manifest.preloaded_assets.len());
    for p in &manifest.preloaded_assets {
        w.write_str(&p.guid);
        w.write_i64(p.file_id);
    }

    // Built-in resource tables (`extra` and `default`).
    if let Some(root_map) = builtins.as_object() {
        let mut tables: Vec<(&str, Vec<(i64, i32, &str, &str)>)> = Vec::new();
        for (kind, val) in root_map {
            let Some(entries_map) = val.as_object() else {
                continue;
            };
            let mut rows = Vec::with_capacity(entries_map.len());
            for (id_str, item) in entries_map {
                let Ok(file_id) = id_str.parse::<i64>() else {
                    continue;
                };
                let Some(obj) = item.as_object() else {
                    continue;
                };
                let class_id = obj.get("class").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
                let name = obj.get("name").and_then(|v| v.as_str()).unwrap_or("");
                let path = obj.get("path").and_then(|v| v.as_str()).unwrap_or("");
                rows.push((file_id, class_id, name, path));
            }
            tables.push((kind.as_str(), rows));
        }
        w.write_len(tables.len());
        for (kind, rows) in tables {
            w.write_str(kind);
            w.write_len(rows.len());
            for (file_id, class_id, name, path) in rows {
                w.write_i64(file_id);
                w.write_i32(class_id);
                w.write_str(name);
                w.write_str(path);
            }
        }
    } else {
        w.write_len(0);
    }

    w.write_bool(true); // has_features
    w.write_len(features.len());
    for f in features {
        w.write_str(f);
    }

    w.write_len(input_axes.len());
    for ax in input_axes {
        w.write_str(&ax.name);
        w.write_str(&ax.negative);
        w.write_str(&ax.positive);
        w.write_str(&ax.alt_negative);
        w.write_str(&ax.alt_positive);
        w.write_f32(ax.gravity);
        w.write_f32(ax.dead);
        w.write_f32(ax.sensitivity);
        w.write_bool(ax.snap);
        w.write_bool(ax.invert);
        w.write_i32(ax.kind);
        w.write_i32(ax.axis);
        w.write_i32(ax.joy_num);
    }

    let shader_guids: Vec<(String, &str)> = manifest
        .asset_index
        .iter()
        .filter_map(|e| {
            e.shader_name
                .as_deref()
                .map(|sn| (e.guid.to_ascii_lowercase(), sn))
        })
        .collect();
    w.write_len(shader_guids.len());
    for (guid, name) in &shader_guids {
        w.write_str(guid);
        w.write_str(name);
    }

    w.write_len(manifest.shader_headers.len());
    for (name, hdr) in &manifest.shader_headers {
        w.write_str(name);
        w.write_str(hdr);
    }

    w.write_bool(manifest.has_runtime_initializer_manifest);
    w.write_len(manifest.runtime_initializers.len());
    for init in &manifest.runtime_initializers {
        w.write_str(&init.assembly_name);
        w.write_str(&init.type_full_name);
        w.write_str(&init.method_name);
    }

    // Available Unity module facade assembly stems (loaded lazily from APK memory without disk
    // extraction on Android).
    let facade_names: Vec<&str> = manifest
        .managed_facades
        .iter()
        .filter_map(|p| std::path::Path::new(p).file_stem().and_then(|s| s.to_str()))
        .collect();
    w.write_len(facade_names.len());
    for name in facade_names {
        w.write_str(name);
    }

    w.write_len(manifest.shader_defines.len());
    for def in &manifest.shader_defines {
        w.write_str(def);
    }

    w.buf
}

pub(crate) fn encode_start_player_config_binary(
    gpu: &AndroidGpuIdentity,
    screen_width: u32,
    screen_height: u32,
) -> Vec<u8> {
    let mut w = BootBinWriter::with_capacity(256);
    w.buf.extend_from_slice(START_PLAYER_MAGIC);
    w.write_u32(START_PLAYER_VERSION);
    w.write_str(gpu.device_type);
    w.write_str(&gpu.name);
    w.write_str(&gpu.vendor);
    w.write_str(&gpu.version);
    w.write_i32(gpu.vendor_id);
    w.write_i32(gpu.device_id);
    w.write_u32(gpu.memory_mb);
    w.write_i32(screen_width.max(1) as i32);
    w.write_i32(screen_height.max(1) as i32);
    w.buf
}

#[cfg(target_os = "android")]
mod android_coreclr {
    use super::*;
    use anyhow::{Context, Result, bail};
    use libloading::Library;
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
        prepare: ManagedInitFn,
        start: ManagedInitFn,
        tick: ManagedTickFn,
        deliver_message: ManagedDeliverMessageFn,
        shutdown: ManagedShutdownFn,
    }

    static REGISTERED_CALLBACKS: OnceLock<Mutex<Option<RegisteredHostCallbacks>>> = OnceLock::new();

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_android_register_host_callbacks(
        prepare: ManagedInitFn,
        start: ManagedInitFn,
        tick: ManagedTickFn,
        deliver_message: ManagedDeliverMessageFn,
        shutdown: ManagedShutdownFn,
    ) {
        let cell = REGISTERED_CALLBACKS.get_or_init(|| Mutex::new(None));
        if let Ok(mut guard) = cell.lock() {
            *guard = Some(RegisteredHostCallbacks {
                prepare,
                start,
                tick,
                deliver_message,
                shutdown,
            });
        }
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

    /// Enables `explicit-null-checks` in `MONO_DEBUG` before initializing `.NET`'s Android MonoVM
    /// (`libcoreclr.so`) so managed null dereferences emit explicit branch checks instead of raising
    /// hardware `SIGSEGV`. Native SDK crash handlers loaded at runtime can replace or preempt the
    /// process `SIGSEGV` handler, which otherwise turns caught `NullReferenceException`s into fatal
    /// native crashes.
    fn configure_mono_explicit_null_checks() {
        let existing = std::env::var("MONO_DEBUG").ok();
        let merged = super::merge_mono_debug_option(existing.as_deref(), "explicit-null-checks");
        if let Ok(val) = CString::new(merged.as_str()) {
            unsafe {
                libc::setenv(c"MONO_DEBUG".as_ptr(), val.as_ptr(), 1);
            }
        }
        crate::android_log_info(&format!("Unbound: MONO_DEBUG={merged}"));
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

    /// Pre-booted CoreCLR + `GameDomain.Load` state produced on a background thread during
    /// `android_main` so extraction, CoreCLR init, and managed assembly loading overlap with
    /// `wgpu` Vulkan/GLES3 device initialization and precompiled shader loading.
    pub struct AndroidManagedPreboot {
        lib: Library,
        host_handle: *mut c_void,
        domain_id: c_uint,
        shutdown_coreclr: Option<CoreClrShutdownFn>,
        callbacks: RegisteredHostCallbacks,
    }

    // SAFETY: `AndroidManagedPreboot` owns the CoreCLR host handle and function pointers and is
    // moved once across the JoinHandle boundary to the `android_main` thread before any gameplay
    // or UI callbacks execute.
    unsafe impl Send for AndroidManagedPreboot {}

    /// Spawns background APK payload extraction, native library preloading, CoreCLR initialization,
    /// and `AndroidEntry.PrepareDomain` (`GameDomain.Load` + pre-baked initializer seeding) so
    /// cold boot overlaps with GPU surface initialization.
    pub(crate) fn spawn_managed_preboot(
        app: AndroidApp,
        manifest: AndroidPackManifest,
    ) -> std::thread::JoinHandle<Result<AndroidManagedPreboot>> {
        std::thread::spawn(move || preboot_managed_host(&app, &manifest))
    }

    fn extract_apk_payload(app: &AndroidApp, manifest: &AndroidPackManifest) -> Result<PathBuf> {
        let t0 = std::time::Instant::now();
        super::set_android_app_handle(app);
        let base = app
            .internal_data_path()
            .context("AndroidApp::internal_data_path() returned None")?;
        let data_dir = base.join("unbound");
        fs::create_dir_all(&data_dir)?;

        let stamp_path = data_dir.join(".build_stamp");
        let expected_stamp = format!(
            "v4:{}:{}:{}:{}",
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
            for sub in [
                "managed",
                "facades",
                "game",
                "scenes",
                "assets",
                "ProjectSettings",
            ] {
                let d = data_dir.join(sub);
                if d.exists() {
                    let _ = fs::remove_dir_all(&d);
                }
            }

            // Longest-processing-time (LPT) scheduling: place the multi-megabyte R2R assemblies
            // first so worker threads finish balanced instead of stalling on UnityEngine.CoreModule
            // at the tail. Non-core BCL DLLs (~132 files, ~44 MB) and module facades (~65 files)
            // are deferred and extracted/loaded lazily on first demand.
            let mut upfront_large: Vec<&str> = Vec::new();
            let mut upfront: Vec<&str> = Vec::new();
            let mut deferred = 0usize;
            for p in &manifest.managed_assemblies {
                if !super::is_upfront_managed_dll(p) {
                    deferred += 1;
                    continue;
                }
                if p.ends_with("UnityEngine.CoreModule.dll")
                    || p.ends_with("System.Private.CoreLib.dll")
                {
                    upfront_large.push(p.as_str());
                } else {
                    upfront.push(p.as_str());
                }
            }
            upfront_large.extend(upfront);
            let mut upfront = upfront_large;
            // Facade DLLs are loaded directly from APK memory via `unbound_android_read_facade_dll`.
            deferred += manifest.managed_facades.len();
            for a in &manifest.game_assemblies {
                upfront.push(a.pack_path.as_str());
            }
            // Scenes and non-upfront assets (`.utex`, `.umesh`, `.prefab`, `.mat`, `.asset`,
            // `.wav`, `.bundle`, etc.) are read directly from APK or lazily extracted on demand.
            deferred += manifest.scenes.len();
            for a in &manifest.assets {
                if super::should_extract_asset_upfront(a) {
                    upfront.push(a.as_str());
                } else {
                    deferred += 1;
                }
            }

            let mut unique_dirs = std::collections::BTreeSet::new();
            for rel in &upfront {
                if let Some(parent) = data_dir.join(rel).parent() {
                    unique_dirs.insert(parent.to_path_buf());
                }
            }
            for dir in unique_dirs {
                fs::create_dir_all(dir)?;
            }

            let workers = std::thread::available_parallelism()
                .map(|n| n.get())
                .unwrap_or(2)
                .clamp(2, 4);
            let next_idx = std::sync::atomic::AtomicUsize::new(0);
            let extracted_count = std::sync::atomic::AtomicUsize::new(0);
            let first_err: std::sync::Mutex<Option<anyhow::Error>> = std::sync::Mutex::new(None);
            std::thread::scope(|s| {
                for _ in 0..workers {
                    let app_ref = app;
                    let data_ref = &data_dir;
                    let files_ref = &upfront;
                    let next_ref = &next_idx;
                    let count_ref = &extracted_count;
                    let err_ref = &first_err;
                    s.spawn(move || {
                        loop {
                            let i = next_ref.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                            if i >= files_ref.len() {
                                break;
                            }
                            let rel = files_ref[i];
                            let asset_key = format!("unbound/{rel}");
                            let dst = data_ref.join(rel);
                            match crate::asset_pack::extract_android_asset_direct(
                                app_ref, &asset_key, &dst,
                            ) {
                                Ok(true) => {
                                    count_ref.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                                }
                                Ok(false) => {
                                    crate::android_log_warn(&format!(
                                        "Unbound: APK asset missing during extraction: {asset_key}"
                                    ));
                                }
                                Err(err) => {
                                    if let Ok(mut slot) = err_ref.lock()
                                        && slot.is_none()
                                    {
                                        *slot = Some(err);
                                    }
                                    break;
                                }
                            }
                        }
                    });
                }
            });
            if let Some(err) = first_err.into_inner().ok().and_then(|e| e) {
                return Err(err);
            }
            let extracted = extracted_count.load(std::sync::atomic::Ordering::Relaxed);

            fs::write(&stamp_path, &expected_stamp)?;
            crate::android_log_info(&format!(
                "Unbound: extracted {extracted} upfront payload files in {}ms (deferred={deferred}, workers={workers}) to {}",
                t0.elapsed().as_millis(),
                data_dir.display()
            ));
        } else {
            crate::android_log_info(&format!(
                "Unbound: reused extracted payload in {}ms at {}",
                t0.elapsed().as_millis(),
                data_dir.display()
            ));
        }

        let t_reg = std::time::Instant::now();
        super::register_lazy_dll_tables(data_dir.clone(), manifest);
        register_extracted_assets(data_dir.clone(), manifest);
        crate::android_log_info(&format!(
            "Unbound: registered {} indexed assets in {}ms",
            manifest.asset_index.len(),
            t_reg.elapsed().as_millis()
        ));
        Ok(data_dir)
    }

    /// Configures process-wide environment variables (`SSL_CERT_DIR`, `DOTNET_*`, `MONO_DEBUG`,
    /// `TMPDIR`) synchronously on `android_main` BEFORE any background preboot/audio/shader
    /// threads or `winit`/`wgpu` drivers are spawned so `libc::setenv` never races with concurrent
    /// `getenv` calls.
    pub fn configure_android_process_env(app: &AndroidApp) {
        configure_android_tls_certs();
        unsafe {
            libc::setenv(c"DOTNET_EnableDiagnostics".as_ptr(), c"0".as_ptr(), 0);
            // Compile hot methods containing loops directly to Tier-1 optimized code on first
            // invocation so physics/simulation update loops do not stall in Tier-0 QuickJIT.
            libc::setenv(c"DOTNET_TC_QuickJitForLoops".as_ptr(), c"0".as_ptr(), 0);
        }
        let native_dir = detect_native_lib_dir()
            .map(|p| {
                let _ = NATIVE_LIB_DIR.set(p.clone());
                p.to_string_lossy().into_owned()
            })
            .unwrap_or_default();
        let has_extracted_coreclr =
            !native_dir.is_empty() && Path::new(&native_dir).join("libcoreclr.so").is_file();
        let is_coreclr = if has_extracted_coreclr {
            Path::new(&native_dir).join("libclrjit.so").is_file()
        } else {
            cfg!(target_pointer_width = "64")
        };
        if !is_coreclr {
            configure_mono_explicit_null_checks();
        }
        let base_dir = app
            .internal_data_path()
            .unwrap_or_else(|| PathBuf::from("/data/local/tmp"));
        let cache_dir = base_dir.join("unbound").join("cache");
        let _ = fs::create_dir_all(&cache_dir);
        if let Ok(c_tmp) = CString::new(cache_dir.to_string_lossy().as_bytes()) {
            unsafe {
                libc::setenv(c"TMPDIR".as_ptr(), c_tmp.as_ptr(), 0);
            }
        }
    }

    fn preboot_managed_host(
        app: &AndroidApp,
        manifest: &AndroidPackManifest,
    ) -> Result<AndroidManagedPreboot> {
        prepare_thread();

        // Start APK payload extraction while preloading native shared libraries (`libcoreclr.so`,
        // `libunbound_physx.so`, OpenSSL).
        let extract_handle = {
            let app_clone = app.clone();
            let manifest_clone = manifest.clone();
            std::thread::spawn(move || extract_apk_payload(&app_clone, &manifest_clone))
        };

        let native_dir = NATIVE_LIB_DIR
            .get()
            .cloned()
            .or_else(|| {
                let detected = detect_native_lib_dir();
                if let Some(ref p) = detected {
                    let _ = NATIVE_LIB_DIR.set(p.clone());
                }
                detected
            })
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_default();
        let has_extracted_coreclr =
            !native_dir.is_empty() && Path::new(&native_dir).join("libcoreclr.so").is_file();
        let is_coreclr = if has_extracted_coreclr {
            Path::new(&native_dir).join("libclrjit.so").is_file()
        } else {
            cfg!(target_pointer_width = "64")
        };
        preload_android_openssl(&native_dir);
        preload_android_physx(&native_dir);
        let native_search = if native_dir.is_empty() {
            "/system/lib64:/vendor/lib64".to_string()
        } else {
            format!("{native_dir}:/system/lib64:/vendor/lib64")
        };

        let coreclr_path = if has_extracted_coreclr {
            Path::new(&native_dir)
                .join("libcoreclr.so")
                .to_string_lossy()
                .into_owned()
        } else {
            "libcoreclr.so".to_string()
        };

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

        let data_dir = match extract_handle.join() {
            Ok(res) => res?,
            Err(_) => extract_apk_payload(app, manifest)?,
        };
        let runtime_span = unbound_graphics::stage_profile::StageSpan::begin();
        let managed_dir = data_dir.join("managed");
        let facade_dir = data_dir.join("facades");

        let cache_dir = data_dir.join("cache");
        let _ = fs::create_dir_all(&cache_dir);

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
                    && p.file_name().and_then(|n| n.to_str()) != Some("System.Private.CoreLib.dll")
            })
            .collect();
        other_dlls.sort();
        for p in other_dlls {
            tpa_paths.push(p.to_string_lossy().into_owned());
        }
        let tpa_str = tpa_paths.join(":");

        crate::android_log_info(&format!(
            "Unbound: loading {} runtime from {coreclr_path} (TPA={} DLLs, native_dir={native_dir})",
            if is_coreclr { "CoreCLR" } else { "MonoVM" },
            tpa_paths.len()
        ));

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
            CString::new("System.Globalization.PredefinedCulturesOnly")?,
            // Tune CoreCLR GC for mobile memory budgets: Workstation GC (single heap),
            // release unused GC segments back to Android OS (`RetainVM=false`), and use
            // balanced memory conservation (`ConserveMemory=5`) so PSS stays low without
            // triggering Gen2 compaction storms during allocation-heavy scene loads.
            CString::new("System.GC.Server")?,
            CString::new("System.GC.RetainVM")?,
            CString::new("System.GC.ConserveMemory")?,
            CString::new("System.GC.HeapCount")?,
        ];
        let vals_c = [
            CString::new(tpa_str)?,
            CString::new(managed_dir_str.as_str())?,
            CString::new(managed_dir_str.as_str())?,
            CString::new(native_search)?,
            CString::new("true")?,
            CString::new("false")?,
            CString::new("false")?,
            CString::new("false")?,
            CString::new("5")?,
            CString::new("1")?,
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
        if is_coreclr {
            let guard = super::CoreClrSignalGuard::capture_default();
            let active = guard.active_count();
            let segv_addr = guard.handler_addr(libc::SIGSEGV).unwrap_or(0);
            let segv_mod = super::describe_symbol_module(segv_addr);
            let _ = super::CORECLR_SIGNAL_GUARD.set(Mutex::new(guard));
            crate::android_log_info(&format!(
                "Unbound: armed CoreCLR signal guard (active={active}, SIGSEGV=0x{segv_addr:x} {segv_mod})"
            ));
        }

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
        let t_del = std::time::Instant::now();
        let register_fn: ManagedRegisterCallbacksFn = unsafe { std::mem::transmute(register_ptr) };
        let reg_status = unsafe { register_fn() };
        super::restore_coreclr_signals_if_preempted();
        if reg_status != 0 {
            bail!("Unbound.AndroidHost.AndroidEntry.RegisterCallbacks returned {reg_status}");
        }
        crate::android_log_info(&format!(
            "Unbound: RegisterCallbacks completed in {}ms",
            t_del.elapsed().as_millis()
        ));
        runtime_span.finish("runtime_init");

        let callbacks = REGISTERED_CALLBACKS
            .get()
            .and_then(|m| m.lock().ok())
            .and_then(|g| *g)
            .context("Unbound.AndroidHost.RegisterCallbacks did not register host callbacks")?;

        let parsed_ver = manifest
            .unity_version
            .parse::<unbound_compat::UnityVersion>()
            .unwrap_or(unbound_compat::UnityVersion::new(6000, 0, 71));
        let measured_eac = unbound_compat::TextureCompressionRules::for_version(parsed_ver)
            .measured_runtime_encoder;
        super::MEASURED_RUNTIME_ENCODER.store(measured_eac, Ordering::Relaxed);

        let t_cfg = std::time::Instant::now();
        let os_str = android_operating_system_string();
        let dev_model = android_device_model_string();
        let builtins = super::builtin_resources_for_version(&manifest.unity_version);
        let features = super::compat_features_for_version(&manifest.unity_version);
        let input_axes = super::load_input_axes(&data_dir, &manifest.unity_version);
        let cfg_bytes = super::encode_boot_config_binary(
            &data_dir,
            &managed_dir,
            &facade_dir,
            manifest,
            &os_str,
            &dev_model,
            &builtins,
            &features,
            &input_axes,
        );
        crate::android_log_info(&format!(
            "Unbound: BootConfig binary encoded ({} bytes) in {}ms",
            cfg_bytes.len(),
            t_cfg.elapsed().as_millis()
        ));

        let t_prep = std::time::Instant::now();
        let prep_status =
            unsafe { (callbacks.prepare)(cfg_bytes.as_ptr(), cfg_bytes.len() as i32) };
        super::restore_coreclr_signals_if_preempted();
        crate::android_log_info(&format!(
            "Unbound: AndroidEntry.PrepareDomain returned status={prep_status} in {}ms",
            t_prep.elapsed().as_millis()
        ));
        if prep_status != 0 {
            bail!("Unbound.AndroidHost.AndroidEntry.PrepareDomain returned status {prep_status}");
        }

        Ok(AndroidManagedPreboot {
            lib,
            host_handle,
            domain_id,
            shutdown_coreclr,
            callbacks,
        })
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
            prefetched_managed: Option<std::thread::JoinHandle<Result<AndroidManagedPreboot>>>,
        ) -> Result<Self> {
            prepare_thread();
            crate::jni_bridge::ensure_looper_prepared();
            let t_join = std::time::Instant::now();
            let preboot = match prefetched_managed {
                Some(handle) => match handle.join() {
                    Ok(res) => res?,
                    Err(_) => preboot_managed_host(app, manifest)?,
                },
                None => preboot_managed_host(app, manifest)?,
            };
            crate::android_log_info(&format!(
                "Unbound: joined managed preboot in {}ms",
                t_join.elapsed().as_millis()
            ));

            set_android_display_size(screen_width.max(1) as i32, screen_height.max(1) as i32);
            let start_bytes =
                super::encode_start_player_config_binary(gpu, screen_width, screen_height);
            super::restore_coreclr_signals_if_preempted();
            let t_start = std::time::Instant::now();
            let status = unsafe {
                (preboot.callbacks.start)(start_bytes.as_ptr(), start_bytes.len() as i32)
            };
            super::restore_coreclr_signals_if_preempted();
            crate::android_log_info(&format!(
                "Unbound: AndroidEntry.StartPlayer returned status={status} in {}ms",
                t_start.elapsed().as_millis()
            ));
            if status != 0 {
                bail!("Unbound.AndroidHost.AndroidEntry.StartPlayer returned status {status}");
            }

            Ok(Self {
                _lib: preboot.lib,
                host_handle: preboot.host_handle,
                domain_id: preboot.domain_id,
                shutdown_coreclr: preboot.shutdown_coreclr,
                tick_fn: preboot.callbacks.tick,
                deliver_message_fn: preboot.callbacks.deliver_message,
                shutdown_fn: preboot.callbacks.shutdown,
            })
        }

        pub fn tick(&self, delta_time: f32, width: u32, height: u32) -> bool {
            prepare_thread();
            super::restore_coreclr_signals_if_preempted();
            unsafe { (self.tick_fn)(delta_time, width.max(1) as i32, height.max(1) as i32) != 0 }
        }

        pub fn deliver_message(&self, game_object: &str, method: &str, message: &str) {
            prepare_thread();
            super::restore_coreclr_signals_if_preempted();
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
pub use android_coreclr::{AndroidManagedHost, AndroidManagedPreboot};
#[cfg(target_os = "android")]
pub(crate) use android_coreclr::{configure_android_process_env, spawn_managed_preboot};

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicI32, Ordering};

    static SCENE_STATE_TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

    #[test]
    fn unified_render_precompiled_bundle_answers_shader_list_and_find() {
        let _guard = SCENE_STATE_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let bundle = unbound_shaders::bundle::PrecompiledShaderBundle {
            device: "Vulkan".to_string(),
            unity_version: "6000.0.71f1".to_string(),
            shaders: vec![unbound_shaders::bundle::PackedShaderEntry {
                name: "UnboundTest/MobileUnified".to_string(),
                guid: Some("0123456789abcdef0123456789abcdef".to_string()),
                virtual_path: "precompiled/MobileUnified.shader".to_string(),
                stripped_shaderlab:
                    "Shader \"UnboundTest/MobileUnified\" { SubShader { Pass { } } }".to_string(),
            }],
            variants: Vec::new(),
            compute_kernels: Vec::new(),
        };
        let bytes = bundle.encode().expect("encode bundle");
        let (shaders, variants) =
            crate::unified_render::install_precompiled_bundle_bytes(&bytes).expect("install");
        assert_eq!(shaders, 1);
        assert_eq!(variants, 0);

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

        let (rc_list, list_json) = call_native("shader-list", "{}");
        assert_eq!(rc_list, 0);
        let names: Vec<String> = serde_json::from_str(&list_json).unwrap();
        assert!(names.contains(&"UnboundTest/MobileUnified".to_string()));

        let (rc_find, find_json) =
            call_native("shader-find", r#"{"name":"UnboundTest/MobileUnified"}"#);
        assert_eq!(rc_find, 0);
        assert_eq!(find_json, "\"0123456789abcdef0123456789abcdef\"");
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

        unbound_android_set_target_frame_rate(-1);
        assert_eq!(target_frame_rate(), -1);
        assert_eq!(unbound_android_effective_target_frame_rate(), 30);

        for explicit in [60, 120, 24] {
            unbound_android_set_target_frame_rate(explicit);
            assert_eq!(target_frame_rate(), explicit);
            assert_eq!(unbound_android_effective_target_frame_rate(), explicit);
        }

        unbound_android_set_target_frame_rate(-1);
        assert_eq!(target_frame_rate(), -1);
        assert_eq!(unbound_android_effective_target_frame_rate(), 30);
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
                    pack_path: "assets/Assets/tex.png.utex".into(),
                    local_file: utex_path.clone(),
                    kind: "texture".into(),
                    main_file_id: 0,
                    main_name: None,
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
        let _guard = DISPLAY_METRICS_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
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
    fn utex_format_maps_to_expected_render_protocol_codes() {
        use unbound_bundle::utex::UtexFormat;
        use unbound_mobile_runtime::assets::utex_to_protocol_format;
        assert_eq!(utex_to_protocol_format(UtexFormat::Rgba8, true), 0);
        assert_eq!(utex_to_protocol_format(UtexFormat::Rgba8, false), 1);
        assert_eq!(utex_to_protocol_format(UtexFormat::Etc2Rgb8, true), 65);
        assert_eq!(utex_to_protocol_format(UtexFormat::Etc2Rgba8, false), 68);
        assert_eq!(utex_to_protocol_format(UtexFormat::Astc4x4, true), 47);
        assert_eq!(utex_to_protocol_format(UtexFormat::Astc6x6, false), 55);
        assert_eq!(utex_to_protocol_format(UtexFormat::Astc8x8, true), 50);
    }

    static DISPLAY_METRICS_TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn android_display_metrics_version_and_orientation_rotation_flip_cleanly() {
        let _guard = DISPLAY_METRICS_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let before = unbound_android_display_metrics_version();
        set_android_display_metrics(420.0, 0, 128, 0, 48, 1, &[[492, 0, 610, 128]]);
        let after = unbound_android_display_metrics_version();
        assert!(after > before || (before == u64::MAX && after == 1));

        let mut out = AndroidDisplayMetrics::default();
        assert_eq!(
            unsafe { unbound_android_get_display_metrics(1080, 2400, &mut out) },
            1
        );
        assert_eq!(out.version, after);
        assert_eq!(out.dpi, 420.0);
        assert_eq!(out.orientation, 1);
        assert_eq!(
            (out.safe_x, out.safe_y, out.safe_width, out.safe_height),
            (0.0, 48.0, 1080.0, 2224.0)
        );
        assert_eq!(out.cutout_count, 1);
        assert_eq!(
            out.cutouts[0],
            AndroidCutoutRect {
                x: 492.0,
                y: 2272.0,
                width: 118.0,
                height: 128.0,
            }
        );

        // Rotate to LandscapeLeft (2400x1080) with left cutout.
        set_android_display_metrics(420.0, 128, 0, 0, 48, 3, &[[0, 481, 128, 599]]);
        let rotated = unbound_android_display_metrics_version();
        assert_ne!(rotated, after);
        assert_eq!(
            unsafe { unbound_android_get_display_metrics(2400, 1080, &mut out) },
            1
        );
        assert_eq!(out.orientation, 3);
        assert_eq!(
            (out.safe_x, out.safe_y, out.safe_width, out.safe_height),
            (128.0, 48.0, 2272.0, 1032.0)
        );
        assert_eq!(out.cutouts[0].y, 1080.0 - 599.0);

        // Identical display metrics must not spuriously bump version.
        set_android_display_metrics(420.0, 128, 0, 0, 48, 3, &[[0, 481, 128, 599]]);
        assert_eq!(unbound_android_display_metrics_version(), rotated);
    }

    #[test]
    fn android_display_info_and_gpu_info_rpcs_return_live_data_and_cache_versions() {
        let _guard = DISPLAY_METRICS_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());

        set_android_display_size(1440, 3120);
        set_android_display_metrics(560.0, 0, 104, 0, 52, 1, &[[660, 0, 780, 104]]);
        let ver = unbound_android_display_metrics_version();
        assert!(ver >= 1);

        let call_rpc = |method: &str, req: &str| -> (i32, String) {
            let mut out = NativeBuffer::empty();
            let rc = unsafe {
                unbound_android_call(
                    method.as_ptr(),
                    method.len() as i32,
                    req.as_ptr(),
                    req.len() as i32,
                    &mut out,
                )
            };
            let text = if !out.data.is_null() && out.length > 0 {
                let bytes = unsafe { std::slice::from_raw_parts(out.data, out.length as usize) };
                String::from_utf8_lossy(bytes).into_owned()
            } else {
                String::new()
            };
            unsafe { unbound_android_free_buffer(out) };
            (rc, text)
        };

        let (rc, body) = call_rpc("display-info", "{}");
        assert_eq!(rc, 0, "display-info failed: {body}");
        let v: serde_json::Value = serde_json::from_str(&body).unwrap();
        assert_eq!(v["available"], true);
        assert_eq!(v["version"], ver);
        assert_eq!(v["name"], "Android Display");
        assert_eq!(v["width"], 1440);
        assert_eq!(v["height"], 3120);
        assert_eq!(v["dpi"], 560.0);
        assert_eq!(v["workArea"], serde_json::json!([0, 52, 1440, 2964]));

        let (rc_same, body_same) = call_rpc("display-info", &format!(r#"{{"since":{ver}}}"#));
        assert_eq!(rc_same, 0);
        let same: serde_json::Value = serde_json::from_str(&body_same).unwrap();
        assert_eq!(same["version"], ver);
        assert_eq!(same["unchanged"], true);

        // Resizing bumps version and invalidates the cached display-info answer.
        set_android_display_size(3120, 1440);
        let ver2 = unbound_android_display_metrics_version();
        assert_ne!(ver2, ver);
        let (rc2, body2) = call_rpc("display-info", &format!(r#"{{"since":{ver}}}"#));
        assert_eq!(rc2, 0);
        let v2: serde_json::Value = serde_json::from_str(&body2).unwrap();
        assert_eq!(v2["version"], ver2);
        assert_eq!(v2["available"], true);
        assert_eq!(v2["width"], 3120);
        assert_eq!(v2["height"], 1440);

        // gpu-info RPC: unavailable before adapter attaches, populated afterward.
        crate::unified_render::set_gpu_identity(None);
        let (rc_none, body_none) = call_rpc("gpu-info", "{}");
        assert_eq!(rc_none, 0);
        let none_json: serde_json::Value = serde_json::from_str(&body_none).unwrap();
        assert_eq!(none_json["available"], false);

        assert_eq!(crate::unified_render::gpu_vendor_name(0x5143), "Qualcomm");
        assert_eq!(crate::unified_render::gpu_vendor_name(0x13B5), "ARM");
        assert_eq!(crate::unified_render::gpu_vendor_name(0x9999), "0x9999");

        crate::unified_render::set_gpu_identity(Some(AndroidGpuIdentity {
            device_type: "Vulkan",
            name: "Adreno (TM) 750".to_string(),
            vendor: crate::unified_render::gpu_vendor_name(0x5143),
            version: "Vulkan 1.3.268".to_string(),
            vendor_id: 0x5143,
            device_id: 0x4305,
            memory_mb: 4096,
        }));
        let (rc_gpu, body_gpu) = call_rpc("gpu-info", "{}");
        assert_eq!(rc_gpu, 0);
        let gpu_json: serde_json::Value = serde_json::from_str(&body_gpu).unwrap();
        assert_eq!(gpu_json["available"], true);
        assert_eq!(gpu_json["name"], "Adreno (TM) 750");
        assert_eq!(gpu_json["vendor"], "Qualcomm");
        assert_eq!(gpu_json["version"], "Vulkan 1.3.268");
        assert_eq!(gpu_json["vendorId"], 0x5143);
        assert_eq!(gpu_json["deviceId"], 0x4305);
        assert_eq!(gpu_json["memoryMb"], 4096);
        crate::unified_render::set_gpu_identity(None);
    }

    #[test]
    fn merge_mono_debug_option_appends_without_duplicating() {
        assert_eq!(
            merge_mono_debug_option(None, "explicit-null-checks"),
            "explicit-null-checks"
        );
        assert_eq!(
            merge_mono_debug_option(Some(""), "explicit-null-checks"),
            "explicit-null-checks"
        );
        assert_eq!(
            merge_mono_debug_option(Some("casts, mdb-optimizations"), "explicit-null-checks"),
            "casts,mdb-optimizations,explicit-null-checks"
        );
        assert_eq!(
            merge_mono_debug_option(
                Some("casts, explicit-null-checks , gdb"),
                "explicit-null-checks"
            ),
            "casts,explicit-null-checks,gdb"
        );
    }

    #[cfg(unix)]
    #[test]
    fn coreclr_signal_guard_restores_preempted_handler_and_skips_default() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        static MOCK_TAG: AtomicUsize = AtomicUsize::new(0);

        #[inline(never)]
        extern "C" fn mock_coreclr_handler(
            _sig: libc::c_int,
            _info: *mut libc::siginfo_t,
            _ctx: *mut libc::c_void,
        ) {
            MOCK_TAG.fetch_add(1, Ordering::SeqCst);
        }
        #[inline(never)]
        extern "C" fn mock_sdk_handler(
            _sig: libc::c_int,
            _info: *mut libc::siginfo_t,
            _ctx: *mut libc::c_void,
        ) {
            MOCK_TAG.fetch_add(2, Ordering::SeqCst);
        }
        assert_eq!(std::hint::black_box(MOCK_TAG.load(Ordering::SeqCst)), 0);
        assert_ne!(
            mock_coreclr_handler as *const () as usize,
            mock_sdk_handler as *const () as usize
        );

        struct RestoreSig(libc::c_int, libc::sigaction);
        impl Drop for RestoreSig {
            fn drop(&mut self) {
                unsafe {
                    libc::sigaction(self.0, &self.1, std::ptr::null_mut());
                }
            }
        }

        let mut prev_usr1: libc::sigaction = unsafe { std::mem::zeroed() };
        let mut prev_usr2: libc::sigaction = unsafe { std::mem::zeroed() };
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR1, std::ptr::null(), &mut prev_usr1) },
            0
        );
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR2, std::ptr::null(), &mut prev_usr2) },
            0
        );
        let _restore1 = RestoreSig(libc::SIGUSR1, prev_usr1);
        let _restore2 = RestoreSig(libc::SIGUSR2, prev_usr2);

        // Install mock CoreCLR handler on SIGUSR1 and explicit SIG_DFL on SIGUSR2 (control).
        let mut coreclr_act: libc::sigaction = unsafe { std::mem::zeroed() };
        coreclr_act.sa_flags = libc::SA_SIGINFO;
        coreclr_act.sa_sigaction = mock_coreclr_handler as *const () as usize;
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR1, &coreclr_act, std::ptr::null_mut()) },
            0
        );
        let mut dfl_act: libc::sigaction = unsafe { std::mem::zeroed() };
        dfl_act.sa_sigaction = libc::SIG_DFL;
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR2, &dfl_act, std::ptr::null_mut()) },
            0
        );

        let mut guard = CoreClrSignalGuard::capture_for([
            (libc::SIGUSR1, "SIGUSR1"),
            (libc::SIGUSR2, "SIGUSR2"),
        ]);
        assert_eq!(guard.active_count(), 1);
        assert_eq!(
            guard.handler_addr(libc::SIGUSR1),
            Some(mock_coreclr_handler as *const () as usize)
        );
        assert_eq!(guard.handler_addr(libc::SIGUSR2), None);

        // Unpreempted: no restore and no callback.
        let mut logged = Vec::new();
        assert_eq!(
            guard.restore_if_preempted(|n, p, r| logged.push((n, p, r))),
            0
        );
        assert!(logged.is_empty());

        // Simulate a native crash SDK overwriting SIGUSR1 and SIGUSR2.
        let mut sdk_act: libc::sigaction = unsafe { std::mem::zeroed() };
        sdk_act.sa_flags = libc::SA_SIGINFO;
        sdk_act.sa_sigaction = mock_sdk_handler as *const () as usize;
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR1, &sdk_act, std::ptr::null_mut()) },
            0
        );
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR2, &sdk_act, std::ptr::null_mut()) },
            0
        );

        assert_eq!(
            guard.restore_if_preempted(|n, p, r| logged.push((n, p, r))),
            1
        );
        assert_eq!(logged.len(), 1);
        assert_eq!(
            logged[0],
            (
                "SIGUSR1",
                mock_sdk_handler as *const () as usize,
                mock_coreclr_handler as *const () as usize,
            )
        );

        // SIGUSR1 is restored to CoreCLR; SIGUSR2 control remains untouched at SDK handler.
        let mut after1: libc::sigaction = unsafe { std::mem::zeroed() };
        let mut after2: libc::sigaction = unsafe { std::mem::zeroed() };
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR1, std::ptr::null(), &mut after1) },
            0
        );
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR2, std::ptr::null(), &mut after2) },
            0
        );
        assert_eq!(
            after1.sa_sigaction,
            mock_coreclr_handler as *const () as usize
        );
        assert_eq!(after2.sa_sigaction, mock_sdk_handler as *const () as usize);

        // Re-preemption by the same SDK restores again without duplicating the callback.
        assert_eq!(
            unsafe { libc::sigaction(libc::SIGUSR1, &sdk_act, std::ptr::null_mut()) },
            0
        );
        assert_eq!(
            guard.restore_if_preempted(|n, p, r| logged.push((n, p, r))),
            1
        );
        assert_eq!(logged.len(), 1);

        // Read-only capture of the default CoreCLR signal set succeeds without mutating handlers.
        let default_guard = CoreClrSignalGuard::capture_default();
        assert!(default_guard.active_count() <= CORECLR_MANAGED_SIGNALS.len());
    }

    #[test]
    fn compat_features_for_version_matches_release_profile() {
        let f6000 = compat_features_for_version("6000.0.71f1");
        assert!(f6000.contains(&"ImplicitUguiReferences"));
        assert!(f6000.contains(&"RigidbodyLinearVelocity"));
        assert!(f6000.contains(&"UguiContainsTextMeshPro"));

        let f2019_1 = compat_features_for_version("2019.1.0f1");
        assert!(!f2019_1.contains(&"ImplicitUguiReferences"));
        assert!(!f2019_1.contains(&"RigidbodyLinearVelocity"));

        let f2022 = compat_features_for_version("2022.3.20f1");
        assert!(f2022.contains(&"ImplicitUguiReferences"));
        assert!(!f2022.contains(&"RigidbodyLinearVelocity"));

        // Unparseable version falls back to the measured 6000.0 profile rather than empty.
        let fallback = compat_features_for_version("not-a-version");
        assert!(fallback.contains(&"ImplicitUguiReferences"));
    }

    #[test]
    fn upfront_extraction_policy_defers_assets_and_bundles() {
        assert!(should_extract_asset_upfront(
            "ProjectSettings/GraphicsSettings.asset"
        ));
        assert!(should_extract_asset_upfront(
            "assets/Assets/StreamingAssets/aa/settings.json"
        ));
        assert!(should_extract_asset_upfront(
            "assets/Assets/StreamingAssets/aa/catalog.json"
        ));
        assert!(should_extract_asset_upfront(
            "assets/Assets/StreamingAssets/Audio/Init.bnk"
        ));
        assert!(!should_extract_asset_upfront(
            "assets/Assets/StreamingAssets/aa/Android/core.bundle"
        ));
        assert!(!should_extract_asset_upfront(
            "assets/Assets/Textures/Hero.png.utex"
        ));
        assert!(!should_extract_asset_upfront(
            "assets/Assets/Models/Tree.fbx.umesh"
        ));
        assert!(!should_extract_asset_upfront(
            "assets/Assets/Prefabs/Player.prefab"
        ));
    }

    #[test]
    fn register_extracted_assets_uses_precomputed_file_id_and_shader_name_without_disk_io() {
        use crate::asset_pack::PackedAssetEntry;
        let missing_dir = std::env::temp_dir().join("unbound_android_nonexistent_test_dir");
        let manifest = AndroidPackManifest {
            asset_index: vec![
                PackedAssetEntry {
                    guid: "11111111111111111111111111111111".into(),
                    unity_path: "Assets/Data/Settings.asset".into(),
                    pack_path: "assets/Assets/Data/Settings.asset".into(),
                    kind: "yaml".into(),
                    main_file_id: 11400000,
                    main_name: None,
                    shader_name: None,
                    texture: None,
                },
                PackedAssetEntry {
                    guid: "22222222222222222222222222222222".into(),
                    unity_path: "Packages/com.unity.render-pipelines.universal/Shaders/PostProcessing/Bloom.shader".into(),
                    pack_path: "assets/Packages/com.unity.render-pipelines.universal/Shaders/PostProcessing/Bloom.shader".into(),
                    kind: "shader".into(),
                    main_file_id: 0,
                    main_name: None,
                    shader_name: Some("Hidden/Universal Render Pipeline/Bloom".into()),
                    texture: None,
                },
            ],
            ..AndroidPackManifest::default()
        };
        register_extracted_assets(missing_dir, &manifest);
        let table = extracted_assets().lock().unwrap();
        assert_eq!(
            table
                .by_guid
                .get("11111111111111111111111111111111")
                .map(|a| a.main_file_id),
            Some(11400000)
        );
        assert_eq!(
            table
                .shaders_by_name
                .as_ref()
                .and_then(|m| m.get("Hidden/Universal Render Pipeline/Bloom"))
                .map(String::as_str),
            Some("22222222222222222222222222222222")
        );
    }

    #[test]
    fn texture_decode_blocks_decodes_etc2_rgba8_and_rejects_unsupported_flags() {
        let blocks = vec![0u8; 8];
        let mut out = NativeBuffer::empty();
        // Unity TextureFormat.ETC2_RGB = 45.
        let rc = unsafe {
            unbound_android_texture_decode_blocks(
                45,
                4,
                4,
                0,
                blocks.as_ptr(),
                blocks.len() as i64,
                &mut out,
            )
        };
        assert_eq!(rc, 0, "expected ETC2_RGB 4x4 decode to succeed");
        assert_eq!(out.length, 4 * 4 * 4);
        unsafe { unbound_android_free_buffer(out) };

        // eac16 (flags = 2) on EAC_R (format 41) decodes normalized RGBA f32 (16 bytes/texel).
        let eac_r = [128u8, 13, 255, 255, 255, 255, 255, 255];
        let mut eac_out = NativeBuffer::empty();
        let rc_eac = unsafe {
            unbound_android_texture_decode_blocks(
                41,
                4,
                4,
                2,
                eac_r.as_ptr(),
                eac_r.len() as i64,
                &mut eac_out,
            )
        };
        assert_eq!(rc_eac, 0, "expected EAC_R eac16 4x4 decode to succeed");
        assert_eq!(eac_out.length, 4 * 4 * 16);
        let first_r = unsafe {
            let bytes = std::slice::from_raw_parts(eac_out.data, 4);
            f32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
        };
        assert!((first_r - 33200.0 / 65535.0).abs() < 1e-6);
        unsafe { unbound_android_free_buffer(eac_out) };

        // Float flag (flags = 1) succeeds on HDR formats (e.g. ASTC_HDR_4x4 = 66) and fails
        // loudly on non-HDR LDR formats (e.g. ETC2_RGB = 45).
        let mut astc_hdr = [0u8; 16];
        astc_hdr[0] = 0xFC;
        astc_hdr[1] = 0xFF;
        astc_hdr[2..8].fill(0xFF);
        for (i, v) in [3.5f32, 1.25, 0.5, 1.0].iter().enumerate() {
            astc_hdr[8 + i * 2..10 + i * 2]
                .copy_from_slice(&unbound_bundle::utex::f32_to_f16(*v).to_le_bytes());
        }
        let mut hdr_out = NativeBuffer::empty();
        let rc_hdr = unsafe {
            unbound_android_texture_decode_blocks(
                66,
                4,
                4,
                1,
                astc_hdr.as_ptr(),
                astc_hdr.len() as i64,
                &mut hdr_out,
            )
        };
        assert_eq!(rc_hdr, 0, "expected ASTC_HDR_4x4 float decode to succeed");
        assert_eq!(hdr_out.length, 4 * 4 * 16);
        let hdr_r = unsafe {
            let bytes = std::slice::from_raw_parts(hdr_out.data, 4);
            f32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
        };
        assert!((hdr_r - 3.5).abs() < 1e-3);
        unsafe { unbound_android_free_buffer(hdr_out) };

        let mut err_ldr = NativeBuffer::empty();
        let rc_ldr = unsafe {
            unbound_android_texture_decode_blocks(
                45,
                4,
                4,
                1,
                blocks.as_ptr(),
                blocks.len() as i64,
                &mut err_ldr,
            )
        };
        assert_ne!(rc_ldr, 0);
        let ldr_msg = unsafe {
            String::from_utf8_lossy(std::slice::from_raw_parts(
                err_ldr.data,
                err_ldr.length as usize,
            ))
            .into_owned()
        };
        assert!(
            ldr_msg.contains("unsupported HDR block format"),
            "msg={ldr_msg}"
        );
        unsafe { unbound_android_free_buffer(err_ldr) };

        // Unknown flags (flags = 4) must still fail loudly.
        let mut err_out = NativeBuffer::empty();
        let rc_flags = unsafe {
            unbound_android_texture_decode_blocks(
                45,
                4,
                4,
                4,
                blocks.as_ptr(),
                blocks.len() as i64,
                &mut err_out,
            )
        };
        assert_ne!(rc_flags, 0);
        let err_msg = unsafe {
            String::from_utf8_lossy(std::slice::from_raw_parts(
                err_out.data,
                err_out.length as usize,
            ))
            .into_owned()
        };
        assert!(
            err_msg.contains("block texture decode flags"),
            "msg={err_msg}"
        );
        unsafe { unbound_android_free_buffer(err_out) };
    }

    #[test]
    fn load_documents_reads_prebaked_udoc_directly() {
        let dir =
            std::env::temp_dir().join(format!("unbound_android_udoc_test_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let yaml_path = dir.join("Sample.asset");
        std::fs::write(
            &yaml_path,
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: Sample\n",
        )
        .unwrap();
        let docs = unbound_scene::read_documents(&yaml_path).unwrap();
        let udoc_bytes = unbound_scene::encode_documents(&docs);
        let udoc_path = dir.join("Sample.asset.udoc");
        std::fs::write(&udoc_path, &udoc_bytes).unwrap();

        let path_str = udoc_path.to_string_lossy().into_owned();
        let mut out = NativeBuffer::empty();
        let rc = unsafe {
            unbound_android_load_documents(path_str.as_ptr(), path_str.len() as i32, &mut out)
        };
        assert_eq!(rc, 0, "expected udoc load to succeed");
        let got = unsafe { std::slice::from_raw_parts(out.data, out.length as usize) };
        assert_eq!(got, udoc_bytes.as_slice());
        unsafe { unbound_android_free_buffer(out) };

        // LZ4-compressed UDZ1 .udoc must also decompress transparently back to UYB2.
        let mut big_uyb2 = udoc_bytes.clone();
        for _ in 0..32 {
            big_uyb2.extend_from_slice(b"Transform\0m_LocalPosition\0m_LocalRotation\0");
        }
        let compressed_udoc = unbound_bundle::udoc::encode(&big_uyb2).unwrap();
        assert_eq!(&compressed_udoc[..4], unbound_bundle::udoc::UDOC_LZ4_MAGIC);
        let comp_path = dir.join("Compressed.asset.udoc");
        std::fs::write(&comp_path, &compressed_udoc).unwrap();
        let comp_str = comp_path.to_string_lossy().into_owned();
        let mut comp_out = NativeBuffer::empty();
        let comp_rc = unsafe {
            unbound_android_load_documents(comp_str.as_ptr(), comp_str.len() as i32, &mut comp_out)
        };
        assert_eq!(comp_rc, 0, "expected compressed UDZ1 udoc load to succeed");
        let comp_got =
            unsafe { std::slice::from_raw_parts(comp_out.data, comp_out.length as usize) };
        assert_eq!(comp_got, big_uyb2.as_slice());
        unsafe { unbound_android_free_buffer(comp_out) };

        // Reject corrupt .udoc header cleanly.
        let bad_path = dir.join("Corrupt.asset.udoc");
        std::fs::write(&bad_path, b"NOPE1234").unwrap();
        let bad_str = bad_path.to_string_lossy().into_owned();
        let mut bad_out = NativeBuffer::empty();
        let bad_rc = unsafe {
            unbound_android_load_documents(bad_str.as_ptr(), bad_str.len() as i32, &mut bad_out)
        };
        assert_ne!(bad_rc, 0);
        unsafe { unbound_android_free_buffer(bad_out) };

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn call_binary_rejects_unknown_method_and_empty_bundle() {
        let mut out_json = NativeBuffer::empty();
        let mut out_blob = NativeBuffer::empty();
        let method = "unknown-op";
        let req = "{}";
        let rc = unsafe {
            unbound_android_call_binary(
                method.as_ptr(),
                method.len() as i32,
                req.as_ptr(),
                req.len() as i32,
                std::ptr::null(),
                0,
                &mut out_json,
                &mut out_blob,
            )
        };
        assert_ne!(rc, 0);
        let err_text = unsafe {
            String::from_utf8_lossy(std::slice::from_raw_parts(
                out_json.data,
                out_json.length as usize,
            ))
            .into_owned()
        };
        assert!(err_text.contains("unsupported Android binary call"));
        unsafe {
            unbound_android_free_buffer(out_json);
            unbound_android_free_buffer(out_blob);
        }

        let mut out_json2 = NativeBuffer::empty();
        let mut out_blob2 = NativeBuffer::empty();
        let method2 = "bundle-open";
        let rc2 = unsafe {
            unbound_android_call_binary(
                method2.as_ptr(),
                method2.len() as i32,
                req.as_ptr(),
                req.len() as i32,
                std::ptr::null(),
                0,
                &mut out_json2,
                &mut out_blob2,
            )
        };
        assert_ne!(rc2, 0);
        unsafe {
            unbound_android_free_buffer(out_json2);
            unbound_android_free_buffer(out_blob2);
        }
    }

    #[test]
    fn parse_umesh_json_to_owned_mesh_quantizes_colors_drops_short_channels_and_builds_submeshes() {
        fn b64_f32(vals: &[f32]) -> String {
            let mut bytes = Vec::with_capacity(vals.len() * 4);
            for v in vals {
                bytes.extend_from_slice(&v.to_le_bytes());
            }
            base64_encode(&bytes)
        }
        fn b64_u32(vals: &[u32]) -> String {
            let mut bytes = Vec::with_capacity(vals.len() * 4);
            for v in vals {
                bytes.extend_from_slice(&v.to_le_bytes());
            }
            base64_encode(&bytes)
        }

        let payload = serde_json::json!({
            "name": "TestMesh",
            "vertexCount": 3,
            "positions": b64_f32(&[0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0]),
            "normals": b64_f32(&[0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0]),
            // Intentionally short (2 verts instead of 3): must be dropped like model_mesh_owned.
            "tangents": b64_f32(&[1.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 1.0]),
            // Out-of-range and fractional colors: must clamp and UNorm8-quantize.
            "colors": b64_f32(&[-0.5, 0.5, 1.5, 1.0, 0.0, 1.0, 0.0, 1.0, 1.0, 1.0, 1.0, 0.0]),
            "uvs": [
                b64_f32(&[0.0, 0.0, 1.0, 0.0, 0.0, 1.0]),
                // Short UV1 (1 vert): must be dropped.
                b64_f32(&[0.5, 0.5]),
            ],
            "submeshes": [b64_u32(&[0, 1, 2]), b64_u32(&[2, 1, 0])],
        });
        let mesh =
            parse_umesh_payload_to_owned_mesh(&serde_json::to_vec(&payload).unwrap()).unwrap();
        assert_eq!(mesh.positions.len(), 3);
        assert_eq!(mesh.normals.len(), 3);
        assert!(
            mesh.tangents.is_empty(),
            "short tangent channel must be dropped"
        );
        assert_eq!(mesh.colors.len(), 3);
        assert_eq!(mesh.colors[0].x, 0.0);
        assert_eq!(mesh.colors[0].y, 128.0 / 255.0);
        assert_eq!(mesh.colors[0].z, 1.0);
        assert_eq!(mesh.uv[0].len(), 3);
        assert!(mesh.uv[1].is_empty(), "short UV1 channel must be dropped");
        assert_eq!(mesh.indices, vec![0, 1, 2, 2, 1, 0]);
        assert_eq!(mesh.submeshes.len(), 2);
        assert_eq!(mesh.submeshes[0].index_start, 0);
        assert_eq!(mesh.submeshes[0].index_count, 3);
        assert_eq!(mesh.submeshes[1].index_start, 3);
        assert_eq!(mesh.submeshes[1].index_count, 3);
    }

    #[test]
    fn load_input_axes_reads_project_input_manager_and_falls_back_to_profile() {
        let dir =
            std::env::temp_dir().join(format!("unbound_android_input_axes_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let settings = dir.join("ProjectSettings");
        std::fs::create_dir_all(&settings).unwrap();

        // Fallback when InputManager.asset is absent: profile defaults (18 Unity 6000.0 axes).
        let fallback = load_input_axes(&dir, "6000.0.71f1");
        assert!(
            fallback.len() >= 11,
            "expected default profile axes, got {}",
            fallback.len()
        );
        assert!(fallback.iter().any(|a| a.name == "Horizontal"));
        assert!(fallback.iter().any(|a| a.name == "Submit"));
        assert!(!fallback.iter().any(|a| a.name == "Tap"));

        // Project-specific InputManager.asset with custom buttons & duplicate axis names.
        let yaml = r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!13 &1
InputManager:
  m_ObjectHideFlags: 0
  serializedVersion: 2
  m_Axes:
  - serializedVersion: 3
    m_Name: Tap
    negativeButton:
    positiveButton: space
    altNegativeButton:
    altPositiveButton: mouse 0
    gravity: 1000
    dead: 0.001
    sensitivity: 1000
    snap: 1
    invert: 0
    type: 0
    axis: 0
    joyNum: 0
  - serializedVersion: 3
    m_Name: Tap
    negativeButton:
    positiveButton: up
    altNegativeButton:
    altPositiveButton:
    gravity: 1000
    dead: 0.001
    sensitivity: 1000
    snap: 0
    invert: 1
    type: 0
    axis: 0
    joyNum: 0
  - serializedVersion: 3
    m_Name: Music
    negativeButton:
    positiveButton: m
    altNegativeButton:
    altPositiveButton:
    gravity: 1000
    dead: 0.001
    sensitivity: 1000
    snap: 0
    invert: 0
    type: 0
    axis: 0
    joyNum: 0
"#;
        std::fs::write(settings.join("InputManager.asset"), yaml).unwrap();
        let axes = load_input_axes(&dir, "6000.0.71f1");
        assert_eq!(axes.len(), 3);
        assert_eq!(axes[0].name, "Tap");
        assert_eq!(axes[0].positive, "space");
        assert_eq!(axes[0].alt_positive, "mouse 0");
        assert!(axes[0].snap);
        assert!(!axes[0].invert);
        assert_eq!(axes[1].name, "Tap");
        assert_eq!(axes[1].positive, "up");
        assert!(axes[1].invert);
        assert_eq!(axes[2].name, "Music");
        assert_eq!(axes[2].positive, "m");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn declared_shader_name_is_case_insensitive_with_boundary_check() {
        assert_eq!(
            declared_shader_name("Shader \"Custom/Lit\" {}"),
            Some("Custom/Lit")
        );
        assert_eq!(
            declared_shader_name("\u{feff}  shader \"Custom/Lower\" {}"),
            Some("Custom/Lower")
        );
        assert_eq!(
            declared_shader_name("SHADER\"Custom/Tight\" {}"),
            Some("Custom/Tight")
        );
        assert_eq!(declared_shader_name("ShaderGraph \"Not/AShader\" {}"), None);
        assert_eq!(declared_shader_name("shader \"\" {}"), None);
    }

    #[test]
    fn unknown_android_rpc_fails_explicitly_and_common_mobile_rpcs_work() {
        let call = |method: &str, req: &str| -> (i32, String) {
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
            let text = if buf.data.is_null() || buf.length <= 0 {
                String::new()
            } else {
                unsafe {
                    String::from_utf8_lossy(std::slice::from_raw_parts(
                        buf.data,
                        buf.length as usize,
                    ))
                    .into_owned()
                }
            };
            unsafe { unbound_android_free_buffer(buf) };
            (rc, text)
        };

        let (rc, err) = call("nonexistent-android-rpc", "{}");
        assert_eq!(rc, 1, "unknown RPC must return error status 1, got: {err}");
        assert!(err.contains("unsupported Android native RPC"), "err={err}");

        let (rc_set, _) = call("clipboard-set", r#"{"text":"android-clip"}"#);
        assert_eq!(rc_set, 0);
        let (rc_get, clip) = call("clipboard-get", "{}");
        assert_eq!(rc_get, 0);
        let clip_val: serde_json::Value = serde_json::from_str(&clip).unwrap();
        assert_eq!(clip_val["text"], "android-clip");

        let (rc_stats, stats_str) = call("memory-stats", "{}");
        assert_eq!(rc_stats, 0);
        let stats: serde_json::Value = serde_json::from_str(&stats_str).unwrap();
        assert!(stats["audioClips"].is_u64());
        assert!(stats["spriteTextures"].is_u64());

        let (rc_decl, decl_str) = call("compute-declarations", r#"{"file":"Assets/Test.compute"}"#);
        assert_eq!(rc_decl, 0);
        let decl: serde_json::Value = serde_json::from_str(&decl_str).unwrap();
        assert!(decl.get("found").is_some());
    }

    #[test]
    fn binary_boot_config_and_start_player_wire_encoding() {
        use crate::asset_pack::{
            PackedAssemblyEntry, PackedPluginScript, PackedPreloadedAsset,
            PackedRuntimeInitializer, PackedSceneEntry, PackedScriptEntry, PackedSortingLayer,
        };
        let mut manifest = AndroidPackManifest {
            format_version: 3,
            build_id: "b1".into(),
            product_name: "TestApp".into(),
            company_name: "TestCo".into(),
            package_name: "com.test.app".into(),
            version_name: "1.2.3".into(),
            unity_version: "6000.0.71f1".into(),
            scenes: vec![PackedSceneEntry {
                build_index: 0,
                unity_path: "Assets/Main.unity".into(),
                pack_path: "scenes/0.unity".into(),
            }],
            game_assemblies: vec![PackedAssemblyEntry {
                name: "TestPlugin".into(),
                pack_path: "game/TestPlugin.dll".into(),
                plugin_guid: Some("0123456789abcdef0123456789abcdef".into()),
                scripts: vec![PackedScriptEntry {
                    file_name: "Foo".into(),
                    class_name: Some("Foo".into()),
                    guid: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa".into(),
                    namespace: Some("Game.Core".into()),
                    execution_order: -50,
                }],
                identity_name: Some("TestPlugin".into()),
                identity_version: Some("2.0.0.0".into()),
                is_reference_assembly: false,
                has_prebaked_plugin_scripts: true,
                plugin_scripts: vec![PackedPluginScript {
                    file_id: 11500042,
                    type_full_name: "Game.Core.PluginMono".into(),
                    is_script_class: true,
                    is_plugin_asset: true,
                    is_nested: false,
                }],
            }],
            preloaded_assets: vec![PackedPreloadedAsset {
                guid: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".into(),
                file_id: 11400000,
            }],
            tags: vec!["Untagged".into()],
            layers: vec!["Default".into()],
            sorting_layers: vec![PackedSortingLayer {
                name: "Default".into(),
                id: 0,
                locked: false,
            }],
            has_runtime_initializer_manifest: true,
            runtime_initializers: vec![PackedRuntimeInitializer {
                assembly_name: "TestPlugin".into(),
                type_full_name: "Game.Core.Bootstrap".into(),
                method_name: "Init".into(),
            }],
            ..AndroidPackManifest::default()
        };
        manifest
            .shader_headers
            .insert("Custom/Unlit".into(), "Shader \"Custom/Unlit\" {}".into());
        manifest.shader_defines = vec![
            "SHADER_API_MOBILE".into(),
            "UNITY_NO_DXT5nm".into(),
            "UNITY_NO_SCREENSPACE_SHADOWS".into(),
        ];

        let builtins = serde_json::json!({
            "extra": {
                "10754": { "class": 21, "name": "Sprites-Default", "path": "Sprites-Default.mat" }
            }
        });
        let axes = vec![BootInputAxisJson {
            name: "Horizontal".into(),
            negative: "left".into(),
            positive: "right".into(),
            alt_negative: "a".into(),
            alt_positive: "d".into(),
            gravity: 3.0,
            dead: 0.001,
            sensitivity: 3.0,
            snap: true,
            invert: false,
            kind: 0,
            axis: 0,
            joy_num: 0,
        }];
        let bytes = encode_boot_config_binary(
            std::path::Path::new("/data/unbound"),
            std::path::Path::new("/data/unbound/managed"),
            std::path::Path::new("/data/unbound/facades"),
            &manifest,
            "Android OS 15",
            "TestDevice",
            &builtins,
            &["ImplicitUguiReferences"],
            &axes,
        );
        assert_eq!(&bytes[..4], BOOT_CONFIG_MAGIC);
        assert_eq!(
            u32::from_le_bytes(bytes[4..8].try_into().unwrap()),
            BOOT_CONFIG_VERSION
        );
        // Verify pre-baked runtime initializer & plugin script names made it into the binary stream.
        let as_lossy = String::from_utf8_lossy(&bytes);
        assert!(as_lossy.contains("Game.Core.PluginMono"));
        assert!(as_lossy.contains("Game.Core.Bootstrap"));
        assert!(as_lossy.contains("Sprites-Default"));
        assert!(as_lossy.contains("UNITY_NO_SCREENSPACE_SHADOWS"));

        let gpu = AndroidGpuIdentity {
            device_type: "Vulkan",
            name: "TestGPU".into(),
            vendor: "Qualcomm".into(),
            version: "1.3".into(),
            vendor_id: 0x5143,
            device_id: 42,
            memory_mb: 2048,
        };
        let start_bytes = encode_start_player_config_binary(&gpu, 1080, 2400);
        assert_eq!(&start_bytes[..4], START_PLAYER_MAGIC);
        assert_eq!(
            u32::from_le_bytes(start_bytes[4..8].try_into().unwrap()),
            START_PLAYER_VERSION
        );
        assert!(String::from_utf8_lossy(&start_bytes).contains("TestGPU"));
    }

    #[test]
    fn upfront_bcl_filter_and_lazy_dll_registry() {
        assert!(is_upfront_managed_dll("managed/System.Private.CoreLib.dll"));
        assert!(is_upfront_managed_dll("managed/UnityEngine.CoreModule.dll"));
        assert!(is_upfront_managed_dll("managed/Unbound.AndroidHost.dll"));
        assert!(is_upfront_managed_dll("managed/System.Runtime.dll"));
        // Large cold BCL assemblies stay deferred until first reference.
        assert!(!is_upfront_managed_dll("managed/System.Private.Xml.dll"));
        assert!(!is_upfront_managed_dll("managed/System.Data.Common.dll"));
        assert!(!is_upfront_managed_dll(
            "managed/Microsoft.VisualBasic.Core.dll"
        ));
        assert!(!is_upfront_managed_dll("managed/System.Text.Json.dll"));

        let tmp =
            std::env::temp_dir().join(format!("unbound_lazy_dll_test_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        std::fs::create_dir_all(tmp.join("managed")).unwrap();
        std::fs::create_dir_all(tmp.join("facades")).unwrap();
        std::fs::write(tmp.join("managed/System.Private.Xml.dll"), b"XMLDLL").unwrap();
        std::fs::write(tmp.join("facades/UnityEngine.PhysicsModule.dll"), b"FACADE").unwrap();

        let manifest = AndroidPackManifest {
            managed_assemblies: vec!["managed/System.Private.Xml.dll".into()],
            managed_facades: vec!["facades/UnityEngine.PhysicsModule.dll".into()],
            ..AndroidPackManifest::default()
        };
        register_lazy_dll_tables(tmp.clone(), &manifest);

        let mut out = NativeBuffer::empty();
        let name = b"System.Private.Xml";
        let ok = unsafe {
            unbound_android_ensure_managed_dll(name.as_ptr(), name.len() as i32, &mut out)
        };
        assert_eq!(ok, 1);
        let path = unsafe {
            std::str::from_utf8(std::slice::from_raw_parts(out.data, out.length as usize))
                .unwrap()
                .to_string()
        };
        unsafe { unbound_android_free_buffer(out) };
        assert!(path.ends_with("managed/System.Private.Xml.dll"));

        let mut f_out = NativeBuffer::empty();
        let fname = b"UnityEngine.PhysicsModule";
        let fok = unsafe {
            unbound_android_read_facade_dll(fname.as_ptr(), fname.len() as i32, &mut f_out)
        };
        assert_eq!(fok, 1);
        let fbytes =
            unsafe { std::slice::from_raw_parts(f_out.data, f_out.length as usize).to_vec() };
        unsafe { unbound_android_free_buffer(f_out) };
        assert_eq!(fbytes, b"FACADE");

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn aliased_resources_asset_resolves_both_guids_without_duplicating_resources_load_all() {
        let tmp = std::env::temp_dir().join(format!(
            "unbound_android_alias_resources_test_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&tmp);
        let asset_file = tmp.join("assets/Packages/com.unbound.sample/Resources/Settings.asset");
        std::fs::create_dir_all(asset_file.parent().unwrap()).unwrap();
        std::fs::write(&asset_file, "%YAML 1.1\n").unwrap();

        let primary = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".to_string();
        let alias = "11111111111111111111111111111111".to_string();
        let unity_path = "Packages/com.unbound.sample/Resources/Settings.asset".to_string();
        let pack_path = "assets/Packages/com.unbound.sample/Resources/Settings.asset".to_string();

        let manifest = AndroidPackManifest {
            asset_index: vec![
                crate::asset_pack::PackedAssetEntry {
                    guid: primary.clone(),
                    unity_path: unity_path.clone(),
                    pack_path: pack_path.clone(),
                    kind: "yaml".into(),
                    main_file_id: 11400000,
                    main_name: None,
                    shader_name: None,
                    texture: None,
                },
                crate::asset_pack::PackedAssetEntry {
                    guid: alias.clone(),
                    unity_path: unity_path.clone(),
                    pack_path,
                    kind: "yaml".into(),
                    main_file_id: 11400000,
                    main_name: None,
                    shader_name: None,
                    texture: None,
                },
            ],
            ..AndroidPackManifest::default()
        };

        register_extracted_assets(tmp.clone(), &manifest);
        let table = extracted_assets().lock().unwrap();
        assert!(table.by_guid.contains_key(&primary));
        assert!(table.by_guid.contains_key(&alias));
        let key = resources_key_from_unity_path(&unity_path).unwrap();
        let entries = table.resources_by_key.get(&key).unwrap();
        assert_eq!(
            entries.len(),
            1,
            "Resources lookup must deduplicate primary + alias rows sharing one unity_path"
        );
        assert_eq!(entries[0].guid, primary);
        drop(table);

        let _ = std::fs::remove_dir_all(&tmp);
    }
}
