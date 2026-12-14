//! Shared C-ABI -> [`GpuBackend`] command/resource marshaling helpers used by mobile hosts
//! (`unbound-android` and `unbound-ios`) to execute Unity's binary `CommandStream` and
//! `RenderProtocol` uploads through the unified [`crate::executor::UnityRenderer`].

use crate::{
    backend::GpuBackend,
    commands,
    protocol::{
        ExternalTextureInfo, MESH_PACKET_DEFORMED_ONLY, MaterialPacket, MeshPacket, RenderBackend,
        TexturePacket, TextureReadOptions, handle, owned,
    },
};
use anyhow::Result;
use serde::Deserialize;
use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};

pub const SUBMIT_FLAG_HAS_PIPELINE_TAG: u32 = 1 << 0;
pub const SUBMIT_FLAG_HAS_PLUGIN: u32 = 1 << 1;
pub const SUBMIT_FLAG_PERSISTENT_STRINGS: u32 = 1 << 2;
pub const SUBMIT_FLAG_HAS_DEFINES: u32 = 1 << 3;
pub const SUBMIT_FLAG_RESET_SESSION_STRINGS: u32 = 1 << 4;

fn mip_biases() -> &'static Mutex<HashMap<u64, f32>> {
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

/// Uploads a mesh (full packet or `MESH_PACKET_DEFORMED_ONLY` fast path) to `backend`.
///
/// # Safety
/// `mesh`, if non-null, must point to a valid [`MeshPacket`].
pub unsafe fn upload_mesh(backend: &GpuBackend, handle: u64, mesh: *const MeshPacket) {
    if mesh.is_null() {
        return;
    }
    let packet = unsafe { &*mesh };
    if packet.submesh_count == MESH_PACKET_DEFORMED_ONLY {
        let n = packet.vertex_count.max(0) as usize;
        let positions = if packet.positions.is_null() || n == 0 {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(packet.positions, n) }.to_vec()
        };
        let normals = if packet.normals.is_null() || n == 0 {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(packet.normals, n) }.to_vec()
        };
        let tangents = if packet.tangents.is_null() || n == 0 {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(packet.tangents, n) }.to_vec()
        };
        backend.upload_mesh_deformed(handle, positions, normals, tangents);
        return;
    }
    let owned_mesh = unsafe { owned::Mesh::from_packet(packet) };
    backend.upload_mesh(handle, owned_mesh);
}

pub fn release_mesh(backend: &GpuBackend, handle: u64) {
    backend.release_mesh(handle);
}

/// Uploads a texture packet to `backend`.
///
/// # Safety
/// `texture`, if non-null, must point to a valid [`TexturePacket`].
pub unsafe fn upload_texture(backend: &GpuBackend, tex_handle: u64, texture: *const TexturePacket) {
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
    let info =
        unsafe { info.as_ref() }.ok_or_else(|| "external texture metadata is null".to_string())?;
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

pub fn read_buffer(backend: &GpuBackend, buffer: u64, offset: i64, size: i64) -> Option<Vec<u8>> {
    backend.read_buffer(buffer, offset.max(0) as u64, size.max(0) as u64)
}

/// Handles rendering-related `Native.Call` JSON RPCs directly against `backend`.
/// Returns `None` if `method` belongs to another subsystem.
pub fn handle_render_call(
    backend: &GpuBackend,
    method: &str,
    request: &str,
) -> Option<Result<String>> {
    match method {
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

#[cfg(test)]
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
}
