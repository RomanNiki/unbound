//! Shared C-ABI -> [`GpuBackend`] command/resource marshaling helpers used by mobile hosts
//! (`unbound-android` and `unbound-ios`) to execute Unity's binary `CommandStream` and
//! `RenderProtocol` uploads through the unified [`crate::executor::UnityRenderer`].

use crate::protocol::{SubMeshPacket, Vector3, Vector4, owned};
use anyhow::Result;
use serde::Deserialize;
use unbound_shaders::bundle::PrecompiledShaderIndex;

#[cfg(feature = "gpu")]
pub use crate::protocol::submit_direct_world_stream;
#[cfg(feature = "gpu")]
use crate::{
    backend::GpuBackend,
    commands,
    protocol::{
        AsyncReadbackPoll, ExternalTextureInfo, MaterialPacket, MeshPacket, RenderBackend,
        TexturePacket, TextureReadOptions, handle,
    },
};
#[cfg(feature = "gpu")]
use std::collections::HashMap;
#[cfg(feature = "gpu")]
use std::ffi::c_void;
#[cfg(feature = "gpu")]
use std::sync::{Mutex, OnceLock};

pub const SUBMIT_FLAG_HAS_PIPELINE_TAG: u32 = 1 << 0;
pub const SUBMIT_FLAG_HAS_PLUGIN: u32 = 1 << 1;
pub const SUBMIT_FLAG_PERSISTENT_STRINGS: u32 = 1 << 2;
pub const SUBMIT_FLAG_HAS_DEFINES: u32 = 1 << 3;
pub const SUBMIT_FLAG_RESET_SESSION_STRINGS: u32 = 1 << 4;

#[cfg(feature = "gpu")]
mod gpu_ops {
    use super::*;

    pub(super) fn mip_biases() -> &'static Mutex<HashMap<u64, f32>> {
        static MAP: OnceLock<Mutex<HashMap<u64, f32>>> = OnceLock::new();
        MAP.get_or_init(|| Mutex::new(HashMap::new()))
    }

    /// Executes a legacy (non-persistent-string) binary `CommandStream` slice against `backend`.
    ///
    /// # Safety
    /// `bytes`, if non-null, must point to at least `length` valid bytes.
    pub unsafe fn submit_commands(backend: &GpuBackend, bytes: *const u8, length: i64) {
        unsafe { submit_commands_parsed(backend, bytes, length, false, false) };
    }

    /// Executes an extended `CommandStream` slice (`NativeApi.SubmitCommandsEx`) against `backend`,
    /// preserving persistent `SESSION_STRINGS` and using the zero-copy raw command fast path when
    /// eligible.
    ///
    /// # Safety
    /// `bytes`, if non-null, must point to at least `length` valid bytes.
    pub unsafe fn submit_commands_ex(
        backend: &GpuBackend,
        bytes: *const u8,
        length: i64,
        end_frames: i32,
        flags: u32,
    ) {
        if bytes.is_null() || length <= 0 {
            return;
        }
        let persistent = (flags & SUBMIT_FLAG_PERSISTENT_STRINGS) != 0;
        let has_defines = (flags & SUBMIT_FLAG_HAS_DEFINES) != 0;
        let reset_strings = (flags & SUBMIT_FLAG_RESET_SESSION_STRINGS) != 0;
        if persistent {
            if reset_strings {
                backend.flush_commands();
                commands::reset_session_strings();
            }
            if !has_defines
                && !reset_strings
                && (flags & (SUBMIT_FLAG_HAS_PIPELINE_TAG | SUBMIT_FLAG_HAS_PLUGIN)) == 0
                && end_frames >= 0
            {
                let slice = unsafe { std::slice::from_raw_parts(bytes, length as usize) };
                if backend.submit_raw_commands(slice, end_frames as usize) {
                    return;
                }
            }
            unsafe { submit_commands_parsed(backend, bytes, length, true, has_defines) };
            return;
        }
        unsafe { submit_commands_parsed(backend, bytes, length, false, false) };
    }

    unsafe fn submit_commands_parsed(
        backend: &GpuBackend,
        bytes: *const u8,
        length: i64,
        persistent: bool,
        has_defines: bool,
    ) {
        if bytes.is_null() || length <= 0 {
            return;
        }
        let slice = unsafe { std::slice::from_raw_parts(bytes, length as usize) };
        let parsed = if persistent {
            commands::parse_session(slice, has_defines)
        } else {
            commands::parse(slice)
        };
        match parsed {
            Ok(cmds) => backend.submit_commands(cmds),
            Err(err) => tracing::error!("rendering command stream is malformed: {err}"),
        }
    }

    /// Uploads a mesh (full packet, `MESH_PACKET_DEFORMED_ONLY`, `MESH_PACKET_DEFORMED_NATIVE`, or
    /// `MESH_PACKET_PARTICLE_NATIVE` fast path) to `backend`.
    ///
    /// # Safety
    /// `mesh`, if non-null, must point to a valid [`MeshPacket`].
    pub unsafe fn upload_mesh(backend: &GpuBackend, handle: u64, mesh: *const MeshPacket) {
        unsafe { crate::protocol::upload_mesh_packet(backend, handle, mesh) };
    }

    pub fn release_mesh(backend: &GpuBackend, handle: u64) {
        crate::protocol::release_mesh_packet(backend, handle);
    }

    /// Uploads a texture packet to `backend`.
    ///
    /// # Safety
    /// `texture`, if non-null, must point to a valid [`TexturePacket`].
    pub unsafe fn upload_texture(
        backend: &GpuBackend,
        tex_handle: u64,
        texture: *const TexturePacket,
    ) {
        if texture.is_null() {
            return;
        }
        if let Err(err) = handle::plain(tex_handle, "upload_texture") {
            tracing::error!("{err}");
            return;
        }
        let owned_tex = unsafe { owned::Texture::from_packet(&*texture) };
        backend.upload_texture(tex_handle, owned_tex);
    }

    pub fn release_texture(backend: &GpuBackend, tex_handle: u64) {
        if let Err(err) = handle::plain(tex_handle, "release_texture") {
            tracing::error!("{err}");
            return;
        }
        if let Ok(mut map) = mip_biases().lock() {
            map.remove(&tex_handle);
        }
        backend.release_texture(tex_handle);
    }

    /// Returns the backend's native texture pointer (`MTLTexture` / `VkImage` / GL name) for
    /// `Texture.GetNativeTexturePtr` / `RenderTexture.GetNativeDepthBufferPtr`.
    pub fn native_texture(backend: &GpuBackend, tex_handle: u64, depth: bool) -> u64 {
        if let Err(err) = handle::plain(tex_handle, "native_texture") {
            tracing::error!("{err}");
            return 0;
        }
        backend.native_texture(tex_handle, depth)
    }

    /// Binds a native plugin texture (`Texture2D.CreateExternalTexture` / `UpdateExternalTexture`)
    /// to `tex_handle` inside `backend`.
    ///
    /// # Safety
    /// `info`, if non-null, must point to an initialized [`ExternalTextureInfo`].
    pub unsafe fn external_texture(
        backend: &GpuBackend,
        tex_handle: u64,
        native: u64,
        info: *const ExternalTextureInfo,
    ) -> std::result::Result<(), String> {
        let tex_handle = handle::plain(tex_handle, "external_texture")?;
        let info = unsafe { info.as_ref() }
            .ok_or_else(|| "external texture metadata is null".to_string())?;
        info.validate()?;
        backend.external_texture(tex_handle, native, info)
    }

    /// Updates a material packet on `backend`.
    ///
    /// # Safety
    /// `material`, if non-null, must point to a valid [`MaterialPacket`].
    pub unsafe fn update_material(
        backend: &GpuBackend,
        mat_handle: u64,
        material: *const MaterialPacket,
    ) {
        if material.is_null() {
            return;
        }
        let owned_mat = unsafe { owned::material_from_packet(&*material) };
        for (name, value) in &owned_mat.properties {
            if let owned::PropertyValue::Texture { handle: h, .. } = value
                && let Err(err) = handle::sampled_with(*h, || {
                    format!("material {mat_handle} texture `{}`", name.as_str())
                })
            {
                tracing::error!("{err}; the material update is rejected");
                return;
            }
        }
        backend.update_material(mat_handle, owned_mat);
    }

    pub fn release_material(backend: &GpuBackend, mat_handle: u64) {
        backend.release_material(mat_handle);
    }

    pub fn read_pixels(
        backend: &GpuBackend,
        texture: u64,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        float: bool,
    ) -> Option<Vec<u8>> {
        if handle::plain(texture, "read_pixels").is_err() {
            return None;
        }
        backend.read_pixels(texture, [x, y, width, height], float)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn read_texture(
        backend: &GpuBackend,
        texture: u64,
        mip: i32,
        layer: i32,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        flags: i32,
    ) -> Option<Vec<u8>> {
        if mip < 0 || layer < 0 || handle::plain(texture, "read_texture").is_err() {
            return None;
        }
        backend.read_texture(
            texture,
            mip as u32,
            layer as u32,
            [x, y, width, height],
            TextureReadOptions {
                float: flags & 1 != 0,
                current_attachment: flags & 2 != 0,
                unorm16_reciprocal: flags & 4 != 0,
            },
        )
    }

    pub fn read_buffer(
        backend: &GpuBackend,
        buffer: u64,
        offset: i64,
        size: i64,
    ) -> Option<Vec<u8>> {
        backend.read_buffer(buffer, offset.max(0) as u64, size.max(0) as u64)
    }

    pub fn read_buffer_async(backend: &GpuBackend, buffer: u64, offset: i64, size: i64) -> u64 {
        backend.read_buffer_async(buffer, offset.max(0) as u64, size.max(0) as u64)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn read_texture_async(
        backend: &GpuBackend,
        texture: u64,
        mip: i32,
        layer: i32,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        flags: i32,
    ) -> u64 {
        if mip < 0 || layer < 0 || handle::plain(texture, "read_texture_async").is_err() {
            return 0;
        }
        backend.read_texture_async(
            texture,
            mip as u32,
            layer as u32,
            [x, y, width, height],
            TextureReadOptions {
                float: flags & 1 != 0,
                current_attachment: flags & 2 != 0,
                unorm16_reciprocal: flags & 4 != 0,
            },
        )
    }

    pub fn poll_async_readbacks(backend: &GpuBackend) {
        backend.poll_async_readbacks();
    }

    pub fn try_take_async_readback(backend: &GpuBackend, id: u64) -> AsyncReadbackPoll {
        if id == 0 {
            return AsyncReadbackPoll::Error;
        }
        backend.try_take_async_readback(id)
    }

    pub fn wait_async_readback(backend: &GpuBackend, id: u64) -> Option<Vec<u8>> {
        if id == 0 {
            return None;
        }
        backend.wait_async_readback(id)
    }

    pub fn cancel_async_readback(backend: &GpuBackend, id: u64) {
        if id != 0 {
            backend.cancel_async_readback(id);
        }
    }

    pub fn gpu_submitted_frame_id(backend: &GpuBackend) -> u64 {
        backend.gpu_submitted_frame_id()
    }

    pub fn gpu_frame_time_ns(backend: &GpuBackend, gpu_frame_id: u64) -> u64 {
        backend.gpu_frame_time_ns(gpu_frame_id)
    }

    pub fn graphics_fence_completed(backend: &GpuBackend) -> u64 {
        backend.graphics_fence_completed()
    }

    /// Builds and uploads queued particle meshes across `unbound-jobs` workers into `backend`.
    ///
    /// # Safety
    /// `request` must point to a valid `NativeParticleMeshBatchRequest` or be null.
    pub unsafe fn build_and_upload_particle_meshes_batch(
        backend: &GpuBackend,
        request: *const c_void,
    ) -> u32 {
        unsafe { crate::protocol::build_and_upload_particle_meshes_batch(backend, request) }
    }

    /// Merges contiguous compatible 2D sprite meshes into pooled SoA vertex/index buffers and uploads
    /// them into `backend`.
    ///
    /// # Safety
    /// `items_ptr` must point to `item_count` `NativeSpriteBatchItem`s and `out_chunks_ptr` must
    /// point to `max_chunks` writable `NativeSpriteBatchChunk`s.
    pub unsafe fn build_and_upload_sprite_batch(
        backend: &GpuBackend,
        items_ptr: *const c_void,
        item_count: u32,
        out_chunks_ptr: *mut c_void,
        max_chunks: u32,
    ) -> u32 {
        if items_ptr.is_null()
            || out_chunks_ptr.is_null()
            || item_count == 0
            || max_chunks == 0
            || !backend.supports_prepacked_mesh()
        {
            return 0;
        }
        let items = unsafe {
            std::slice::from_raw_parts(
                items_ptr as *const unbound_world::sprite_batch::NativeSpriteBatchItem,
                item_count as usize,
            )
        };
        let out_chunks = unsafe {
            std::slice::from_raw_parts_mut(
                out_chunks_ptr as *mut unbound_world::sprite_batch::NativeSpriteBatchChunk,
                max_chunks as usize,
            )
        };
        let Ok(cache) = unbound_world::sprite_batch::global_cache().read() else {
            return 0;
        };
        let Ok(mut pool) = unbound_world::sprite_batch::global_pool().lock() else {
            return 0;
        };
        let mut first_upload: Option<(u64, owned::PrepackedMesh)> = None;
        let mut extra_uploads: Vec<(u64, owned::PrepackedMesh)> = Vec::new();
        let count = unbound_world::sprite_batch::build_sprite_batch(
            &cache,
            &mut pool,
            items,
            out_chunks,
            |handle, total_verts, total_indices, pack| {
                let mut prepacked = owned::alloc_prepacked_mesh(total_verts, total_indices);
                debug_assert_eq!(
                    prepacked.sections.total_bytes,
                    unbound_world::sprite_batch::SoaSections::of(total_verts).total_bytes
                );
                prepacked.all_positions_zero =
                    pack(&mut prepacked.vertex_bytes, &mut prepacked.indices);
                prepacked.index_count = prepacked.indices.len() as u32;
                if let Some(first) = first_upload.take() {
                    if extra_uploads.is_empty() {
                        extra_uploads.reserve(4);
                    }
                    extra_uploads.push(first);
                    extra_uploads.push((handle, prepacked));
                } else if extra_uploads.is_empty() {
                    first_upload = Some((handle, prepacked));
                } else {
                    extra_uploads.push((handle, prepacked));
                }
            },
        );
        drop(pool);
        drop(cache);
        if let Some((h, m)) = first_upload {
            backend.upload_mesh_prepacked(h, m);
        } else if !extra_uploads.is_empty() {
            backend.upload_meshes_prepacked_batch(extra_uploads);
        }
        count as u32
    }

    /// Resets the dynamic sprite batch handle pool at frame end and releases idle excess GPU meshes.
    pub fn sprite_batch_end_frame(backend: &GpuBackend, release_all: bool) {
        let mut retired = Vec::new();
        if let Ok(mut pool) = unbound_world::sprite_batch::global_pool().lock() {
            if release_all {
                pool.release_all(&mut retired);
            } else {
                pool.end_frame(&mut retired);
            }
        }
        if release_all && let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() {
            cache.clear();
        }
        for handle in retired {
            backend.release_mesh(handle);
        }
    }
} // mod gpu_ops

#[cfg(feature = "gpu")]
pub use gpu_ops::*;

fn quantize_color_channel(v: f32) -> f32 {
    let clamped = if v < 0.0 {
        0.0
    } else if v > 1.0 {
        1.0
    } else {
        v
    };
    let byte = (f64::from(clamped * 255.0_f32).round_ties_even() as f32) as u8;
    f32::from(byte) / 255.0_f32
}

fn decode_le_vec3_slice(raw: &[u8]) -> Result<Vec<Vector3>> {
    if raw.is_empty() {
        return Ok(Vec::new());
    }
    if raw.len() % 12 != 0 {
        anyhow::bail!(
            "umesh vec3 channel byte length {} not divisible by 12",
            raw.len()
        );
    }
    let count = raw.len() / 12;
    let mut out = Vec::with_capacity(count);
    for chunk in raw.chunks_exact(12) {
        out.push(Vector3 {
            x: f32::from_le_bytes(chunk[0..4].try_into().unwrap()),
            y: f32::from_le_bytes(chunk[4..8].try_into().unwrap()),
            z: f32::from_le_bytes(chunk[8..12].try_into().unwrap()),
        });
    }
    Ok(out)
}

fn decode_le_vec4_slice(raw: &[u8], quantize: bool) -> Result<Vec<Vector4>> {
    if raw.is_empty() {
        return Ok(Vec::new());
    }
    if raw.len() % 16 != 0 {
        anyhow::bail!(
            "umesh vec4 channel byte length {} not divisible by 16",
            raw.len()
        );
    }
    let count = raw.len() / 16;
    let mut out = Vec::with_capacity(count);
    for chunk in raw.chunks_exact(16) {
        let x = f32::from_le_bytes(chunk[0..4].try_into().unwrap());
        let y = f32::from_le_bytes(chunk[4..8].try_into().unwrap());
        let z = f32::from_le_bytes(chunk[8..12].try_into().unwrap());
        let w = f32::from_le_bytes(chunk[12..16].try_into().unwrap());
        out.push(if quantize {
            Vector4 {
                x: quantize_color_channel(x),
                y: quantize_color_channel(y),
                z: quantize_color_channel(z),
                w: quantize_color_channel(w),
            }
        } else {
            Vector4 { x, y, z, w }
        });
    }
    Ok(out)
}

fn decode_le_uv_slice(raw: &[u8]) -> Result<Vec<Vector4>> {
    if raw.is_empty() {
        return Ok(Vec::new());
    }
    if raw.len() % 8 != 0 {
        anyhow::bail!(
            "umesh uv channel byte length {} not divisible by 8",
            raw.len()
        );
    }
    let count = raw.len() / 8;
    let mut out = Vec::with_capacity(count);
    for chunk in raw.chunks_exact(8) {
        out.push(Vector4 {
            x: f32::from_le_bytes(chunk[0..4].try_into().unwrap()),
            y: f32::from_le_bytes(chunk[4..8].try_into().unwrap()),
            z: 0.0,
            w: 0.0,
        });
    }
    Ok(out)
}

/// Converts a `.umesh` mesh payload (`UMB1` binary or legacy JSON) directly into an
/// [`owned::Mesh`] matching desktop `model_mesh_owned` (including UNorm8 vertex-color
/// quantization and dropped mismatched channels).
pub fn parse_umesh_payload_to_owned_mesh(
    payload: &[u8],
    decode_base64: impl Fn(&str) -> Result<Vec<u8>>,
) -> Result<owned::Mesh> {
    if !unbound_bundle::umesh::is_binary_mesh(payload) {
        return parse_umesh_json_to_owned_mesh(payload, decode_base64);
    }
    let decoded = unbound_bundle::umesh::decode_binary_mesh(payload)?;
    let positions = decode_le_vec3_slice(decoded.positions)?;
    let n = positions.len();
    let keep = |len: usize| n > 0 && len == n;

    let normals = {
        let v = decode_le_vec3_slice(decoded.normals)?;
        if keep(v.len()) { v } else { Vec::new() }
    };
    let tangents = {
        let v = decode_le_vec4_slice(decoded.tangents, false)?;
        if keep(v.len()) { v } else { Vec::new() }
    };
    let colors = {
        let v = decode_le_vec4_slice(decoded.colors, true)?;
        if keep(v.len()) { v } else { Vec::new() }
    };
    let mut uv: [Vec<Vector4>; 8] = Default::default();
    for (ch, slot) in uv.iter_mut().enumerate() {
        if let Some(&raw) = decoded.uvs.get(ch)
            && !raw.is_empty()
        {
            let v = decode_le_uv_slice(raw)?;
            if keep(v.len()) {
                *slot = v;
            }
        }
    }

    let total_indices: usize = decoded.submeshes.iter().map(|s| s.len() / 4).sum();
    let mut indices = Vec::with_capacity(total_indices);
    let mut submeshes = Vec::with_capacity(decoded.submeshes.len().max(1));
    if decoded.submeshes.is_empty() {
        submeshes.push(SubMeshPacket {
            index_start: 0,
            index_count: 0,
            topology: 0,
            base_vertex: 0,
        });
    } else {
        for raw in &decoded.submeshes {
            let start = indices.len() as i32;
            if raw.len() % 4 != 0 {
                anyhow::bail!(
                    "umesh submesh index byte length {} not divisible by 4",
                    raw.len()
                );
            }
            let count = raw.len() / 4;
            for chunk in raw.chunks_exact(4) {
                indices.push(u32::from_le_bytes(chunk.try_into().unwrap()));
            }
            submeshes.push(SubMeshPacket {
                index_start: start,
                index_count: count as i32,
                topology: 0,
                base_vertex: 0,
            });
        }
    }

    Ok(owned::Mesh {
        positions,
        normals,
        tangents,
        colors,
        uv,
        indices,
        submeshes,
    })
}

/// Converts a `.umesh` mesh JSON payload directly into an [`owned::Mesh`] matching desktop
/// `model_mesh_owned` (including UNorm8 vertex-color quantization and dropped mismatched channels).
pub fn parse_umesh_json_to_owned_mesh(
    json_bytes: &[u8],
    decode_base64: impl Fn(&str) -> Result<Vec<u8>>,
) -> Result<owned::Mesh> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct UmeshMeshJson {
        #[serde(default)]
        positions: String,
        #[serde(default)]
        normals: String,
        #[serde(default)]
        tangents: String,
        #[serde(default)]
        colors: String,
        #[serde(default)]
        uvs: Vec<String>,
        #[serde(default)]
        submeshes: Vec<String>,
    }

    let decode_vec3 = |b64: &str| -> Result<Vec<Vector3>> {
        if b64.is_empty() {
            return Ok(Vec::new());
        }
        decode_le_vec3_slice(&decode_base64(b64)?)
    };

    let decode_vec4 = |b64: &str, quantize: bool| -> Result<Vec<Vector4>> {
        if b64.is_empty() {
            return Ok(Vec::new());
        }
        decode_le_vec4_slice(&decode_base64(b64)?, quantize)
    };

    let decode_uv = |b64: &str| -> Result<Vec<Vector4>> {
        if b64.is_empty() {
            return Ok(Vec::new());
        }
        decode_le_uv_slice(&decode_base64(b64)?)
    };

    let parsed: UmeshMeshJson = serde_json::from_slice(json_bytes)?;
    let positions = decode_vec3(&parsed.positions)?;
    let n = positions.len();
    let keep = |len: usize| n > 0 && len == n;

    let normals = {
        let v = decode_vec3(&parsed.normals)?;
        if keep(v.len()) { v } else { Vec::new() }
    };
    let tangents = {
        let v = decode_vec4(&parsed.tangents, false)?;
        if keep(v.len()) { v } else { Vec::new() }
    };
    let colors = {
        let v = decode_vec4(&parsed.colors, true)?;
        if keep(v.len()) { v } else { Vec::new() }
    };
    let mut uv: [Vec<Vector4>; 8] = Default::default();
    for (ch, slot) in uv.iter_mut().enumerate() {
        if let Some(b64) = parsed.uvs.get(ch)
            && !b64.is_empty()
        {
            let v = decode_uv(b64)?;
            if keep(v.len()) {
                *slot = v;
            }
        }
    }

    let mut indices = Vec::new();
    let mut submeshes = Vec::with_capacity(parsed.submeshes.len().max(1));
    if parsed.submeshes.is_empty() {
        submeshes.push(SubMeshPacket {
            index_start: 0,
            index_count: 0,
            topology: 0,
            base_vertex: 0,
        });
    } else {
        for b64 in &parsed.submeshes {
            let start = indices.len() as i32;
            let raw = if b64.is_empty() {
                Vec::new()
            } else {
                decode_base64(b64)?
            };
            if raw.len() % 4 != 0 {
                anyhow::bail!(
                    "umesh submesh index byte length {} not divisible by 4",
                    raw.len()
                );
            }
            let count = raw.len() / 4;
            indices.reserve(count);
            for chunk in raw.chunks_exact(4) {
                indices.push(u32::from_le_bytes(chunk.try_into().unwrap()));
            }
            submeshes.push(SubMeshPacket {
                index_start: start,
                index_count: count as i32,
                topology: 0,
                base_vertex: 0,
            });
        }
    }

    Ok(owned::Mesh {
        positions,
        normals,
        tangents,
        colors,
        uv,
        indices,
        submeshes,
    })
}

/// Handles precompiled shader/compute metadata RPCs (`shader-declarations`, `compute-declarations`,
/// and `compute-kernel-threads` fallback) directly against a loaded [`PrecompiledShaderIndex`].
pub fn handle_precompiled_declarations_call(
    index: Option<&PrecompiledShaderIndex>,
    method: &str,
    request: &str,
) -> Option<Result<String>> {
    match method {
        "shader-declarations" => Some((|| {
            #[derive(Deserialize)]
            struct Req {
                name: String,
            }
            let r: Req = serde_json::from_str(request)?;
            Ok(match index {
                Some(idx) => idx.shader_declarations_json(&r.name),
                None => serde_json::json!({
                    "found": false,
                    "subshaders_known": false,
                    "keywords_known": false,
                })
                .to_string(),
            })
        })()),
        "compute-declarations" => Some((|| {
            #[derive(Deserialize)]
            struct Req {
                file: String,
            }
            let r: Req = serde_json::from_str(request)?;
            Ok(match index {
                Some(idx) => idx.compute_declarations_json(&r.file),
                None => serde_json::json!({
                    "found": false,
                    "keywords_known": false,
                })
                .to_string(),
            })
        })()),
        "compute-kernel-threads" => {
            let idx = index?;
            Some((|| {
                #[derive(Deserialize)]
                struct Req {
                    file: String,
                    kernel: String,
                    #[serde(default)]
                    keywords: Vec<String>,
                }
                let r: Req = serde_json::from_str(request)?;
                let [x, y, z] = idx
                    .compute_kernel_threads(&r.file, &r.kernel, &r.keywords)
                    .ok_or_else(|| {
                        anyhow::anyhow!(
                            "precompiled compute kernel '{}' not found in '{}'",
                            r.kernel,
                            r.file
                        )
                    })?;
                Ok(serde_json::json!({ "x": x, "y": y, "z": z }).to_string())
            })())
        }
        _ => None,
    }
}

/// Handles rendering-related `Native.Call` JSON RPCs directly against `backend`.
/// Returns `None` if `method` belongs to another subsystem.
#[cfg(feature = "gpu")]
pub fn handle_render_call(
    backend: &GpuBackend,
    method: &str,
    request: &str,
) -> Option<Result<String>> {
    match method {
        "stage-profile-counters" => {
            if request == "sync" {
                crate::stage_profile::sync_burst_watermark();
            }
            Some(Ok(crate::stage_profile::format_rpc_counters()))
        }
        "shader-passes" => Some(
            backend
                .shader_passes(request)
                .map_err(|e| anyhow::anyhow!("{e}")),
        ),
        "shader-warmup" => Some(
            serde_json::from_str(request)
                .map_err(anyhow::Error::from)
                .and_then(|req| {
                    backend
                        .shader_warmup(req)
                        .map_err(|e| anyhow::anyhow!("{e}"))
                }),
        ),
        "compute-kernel-threads" => Some((|| {
            #[derive(Deserialize)]
            struct Req {
                file: String,
                kernel: String,
                #[serde(default)]
                keywords: Vec<String>,
            }
            let r: Req = serde_json::from_str(request)?;
            let [x, y, z] = backend
                .kernel_threads(&r.file, &r.kernel, &r.keywords)
                .map_err(anyhow::Error::msg)?;
            Ok(serde_json::json!({ "x": x, "y": y, "z": z }).to_string())
        })()),
        "graphics-fence" => Some(
            backend
                .graphics_fence(request == "insert")
                .map(|seq| seq.to_string())
                .map_err(|e| anyhow::anyhow!("{e}")),
        ),
        "texture-sampling-properties" => Some((|| {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Req {
                handle: u64,
                filter_mode: i32,
                wrap_u: i32,
                wrap_v: i32,
                wrap_w: i32,
                aniso_level: i32,
            }
            let r: Req = serde_json::from_str(request)?;
            handle::plain(r.handle, method).map_err(anyhow::Error::msg)?;
            anyhow::ensure!(r.handle != 0, "sampler properties require a texture handle");
            backend.texture_sampler(
                r.handle,
                [r.filter_mode, r.wrap_u, r.wrap_v, r.wrap_w, r.aniso_level],
            );
            Ok("true".to_string())
        })()),
        "texture-mipmap-limit" => Some((|| {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Req {
                handle: u64,
                max_drop: u32,
                #[serde(default)]
                fixed: bool,
            }
            let r: Req = serde_json::from_str(request)?;
            handle::plain(r.handle, method).map_err(anyhow::Error::msg)?;
            anyhow::ensure!(r.handle != 0, "a mipmap limit requires a texture handle");
            backend.texture_mip_limit(r.handle, r.max_drop, r.fixed);
            Ok("true".to_string())
        })()),
        "texture-sampler-state" => Some((|| {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Req {
                handle: u64,
                mip_bias: Option<f32>,
            }
            let r: Req = serde_json::from_str(request)?;
            handle::plain(r.handle, method).map_err(anyhow::Error::msg)?;
            let mut map = mip_biases().lock().unwrap_or_else(|e| e.into_inner());
            if let Some(bias) = r.mip_bias {
                map.insert(r.handle, bias);
                backend.texture_mip_bias(r.handle, bias);
            }
            let cur = map.get(&r.handle).copied().unwrap_or(0.0);
            Ok(serde_json::json!(cur).to_string())
        })()),
        _ => None,
    }
}

#[cfg(all(test, feature = "gpu"))]
mod tests {
    use super::*;
    use crate::shaderlab::{SelectionRules, ShaderIndex};
    use unbound_shaders::materials::Resolver;

    #[test]
    fn render_call_answers_shader_passes_and_sampler_state() {
        let src = r#"Shader "Test/MobileFfi" {
            SubShader {
                Tags { "RenderType"="Opaque" }
                Pass {
                    Tags { "LightMode"="ForwardBase" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    // __UNBOUND_PRECOMPILED__:abc123
                    ENDHLSL
                }
            }
        }"#;
        let idx = ShaderIndex::from_in_memory(
            vec![(
                "Test/MobileFfi".to_string(),
                "precompiled/MobileFfi.shader".into(),
                src.to_string(),
            )],
            Some(SelectionRules::Unity6000_0),
        );
        let backend = GpuBackend::with_resolver(
            Resolver::new(idx),
            Some(unbound_compat::ShaderKeywordRules::Unity6000_0),
        );
        let passes_json = handle_render_call(&backend, "shader-passes", "Test/MobileFfi")
            .unwrap()
            .unwrap();
        let val: serde_json::Value = serde_json::from_str(&passes_json).unwrap();
        assert_eq!(val["found"], true);
        assert_eq!(val["passes"].as_array().unwrap().len(), 1);

        let bias = handle_render_call(
            &backend,
            "texture-sampler-state",
            r#"{"handle":42,"mipBias":-0.5}"#,
        )
        .unwrap()
        .unwrap();
        assert_eq!(bias, "-0.5");
        let read_back = handle_render_call(&backend, "texture-sampler-state", r#"{"handle":42}"#)
            .unwrap()
            .unwrap();
        assert_eq!(read_back, "-0.5");
        assert!(handle_render_call(&backend, "unrelated-rpc", "{}").is_none());
    }

    #[test]
    fn parse_umesh_payload_binary_matches_quantization_and_channel_rules() {
        let positions = [[1.0f32, 2.0, 3.0], [4.0, 5.0, 6.0], [7.0, 8.0, 9.0]];
        let normals = [[0.0f32, 1.0, 0.0]; 3];
        // Short tangent channel (len 1 != 3) must be dropped, matching JSON path.
        let tangents = [[1.0f32, 0.0, 0.0, 1.0]];
        let colors = [[-0.5f32, 0.5, 1.5, 1.0]; 3];
        let uvs = vec![vec![[0.25f32, 0.75]; 3]];
        let submeshes = vec![vec![0u32, 1, 2], vec![2u32, 1, 0]];
        let bin =
            unbound_bundle::umesh::encode_binary_mesh(&unbound_bundle::umesh::BinaryMeshInput {
                positions: &positions,
                normals: &normals,
                tangents: &tangents,
                colors: &colors,
                uvs: &uvs,
                submeshes: &submeshes,
                meta_json: br#"{"name":"Test"}"#,
            })
            .unwrap();
        let mesh = parse_umesh_payload_to_owned_mesh(&bin, |_| {
            panic!("binary UMB1 path must not invoke base64 decoder")
        })
        .unwrap();
        assert_eq!(mesh.positions.len(), 3);
        assert_eq!(mesh.normals.len(), 3);
        assert!(mesh.tangents.is_empty());
        assert_eq!(mesh.colors.len(), 3);
        assert_eq!(mesh.colors[0].x, 0.0);
        assert!((mesh.colors[0].y - 128.0 / 255.0).abs() < 1e-6);
        assert_eq!(mesh.colors[0].z, 1.0);
        assert_eq!(mesh.uv[0].len(), 3);
        assert_eq!(mesh.indices, vec![0, 1, 2, 2, 1, 0]);
        assert_eq!(mesh.submeshes.len(), 2);
        assert_eq!(mesh.submeshes[1].index_start, 3);
        assert_eq!(mesh.submeshes[1].index_count, 3);

        // Verify contiguous non-quad indices borrow directly without allocation.
        let (cow_indices, subs) = crate::resources::build_mesh_indices_cow(&mesh);
        assert!(matches!(cow_indices, std::borrow::Cow::Borrowed(_)));
        assert_eq!(&*cow_indices, &[0, 1, 2, 2, 1, 0]);
        assert_eq!(subs.len(), 2);
    }
}
