//! Meshes stored in Unity's serialized files (the install's built-in meshes: the primitives,
//! the sky's icosphere), read by their type trees and decoded from Unity's vertex layout.
use crate::{Importer, serialized::SerializedFile};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::path::Path;
use unbound_yaml::Value;

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct SerializedMesh {
    pub name: String,
    pub positions: Vec<[f32; 3]>,
    pub normals: Vec<[f32; 3]>,
    pub tangents: Vec<[f32; 4]>,
    pub colors: Vec<[f32; 4]>,
    /// uv0..uv7 (two components each; absent channels empty).
    pub uvs: Vec<Vec<[f32; 2]>>,
    /// Per-vertex skinning weights (up to 4 influences; empty when unskinned).
    pub bone_weights: Vec<[f32; 4]>,
    /// Per-vertex skinning bone indices (up to 4 influences; empty when unskinned).
    pub bone_indices: Vec<[u32; 4]>,
    pub indices: Vec<u32>,
    /// Per submesh: first index, index count, base vertex, topology (Unity's MeshTopology).
    pub submeshes: Vec<[i32; 4]>,
    /// `m_IsReadable`: whether scripts may read the mesh's data (Mesh.isReadable).
    pub readable: bool,
}

fn int(v: &Value, key: &str) -> i64 {
    v.get(key)
        .and_then(Value::as_str)
        .and_then(|s| s.parse().ok())
        .unwrap_or(0)
}

fn decode_hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

fn decode_hex(s: &str) -> Result<Vec<u8>> {
    let raw = s.trim().as_bytes();
    let mut out = Vec::with_capacity(raw.len() / 2);
    for pair in raw.chunks_exact(2) {
        let hi = decode_hex_nibble(pair[0]).context("bad hex")?;
        let lo = decode_hex_nibble(pair[1]).context("bad hex")?;
        out.push((hi << 4) | lo);
    }
    Ok(out)
}

fn hex(v: &Value, key: &str) -> Result<Vec<u8>> {
    let h = v
        .get(key)
        .and_then(Value::as_str)
        .with_context(|| format!("no {key}"))?;
    decode_hex(h)
}

fn half(bits: u16) -> f32 {
    let sign = if bits & 0x8000 != 0 { -1.0 } else { 1.0 };
    let exp = ((bits >> 10) & 0x1f) as i32;
    let man = (bits & 0x3ff) as f32;
    sign * match exp {
        0 => man * 2f32.powi(-24),
        31 => f32::INFINITY,
        e => (1.0 + man / 1024.0) * 2f32.powi(e - 15),
    }
}

/// One component of a vertex attribute in Unity's VertexAttributeFormat.
fn component(format: i64, b: &[u8]) -> f32 {
    match format {
        0 => f32::from_le_bytes([b[0], b[1], b[2], b[3]]),
        1 => half(u16::from_le_bytes([b[0], b[1]])),
        2 => b[0] as f32 / 255.0,
        3 => (b[0] as i8 as f32 / 127.0).max(-1.0),
        4 => u16::from_le_bytes([b[0], b[1]]) as f32 / 65535.0,
        5 => (i16::from_le_bytes([b[0], b[1]]) as f32 / 32767.0).max(-1.0),
        6 => b[0] as f32,
        7 => b[0] as i8 as f32,
        8 => u16::from_le_bytes([b[0], b[1]]) as f32,
        9 => i16::from_le_bytes([b[0], b[1]]) as f32,
        10 => u32::from_le_bytes([b[0], b[1], b[2], b[3]]) as f32,
        _ => i32::from_le_bytes([b[0], b[1], b[2], b[3]]) as f32,
    }
}

/// One integer component of a vertex attribute (such as BlendIndices).
fn component_u32(format: i64, b: &[u8]) -> u32 {
    match format {
        6 => b[0] as u32,
        7 => (b[0] as i8).max(0) as u32,
        8 => u16::from_le_bytes([b[0], b[1]]) as u32,
        9 => i16::from_le_bytes([b[0], b[1]]).max(0) as u32,
        10 => u32::from_le_bytes([b[0], b[1], b[2], b[3]]),
        11 => i32::from_le_bytes([b[0], b[1], b[2], b[3]]).max(0) as u32,
        _ => component(format, b).max(0.0) as u32,
    }
}

fn format_size(format: i64) -> usize {
    match format {
        0 | 10 | 11 => 4,
        1 | 4 | 5 | 8 | 9 => 2,
        _ => 1,
    }
}

fn float(v: &Value, key: &str) -> f32 {
    v.get(key)
        .and_then(Value::as_str)
        .and_then(|s| s.parse().ok())
        .unwrap_or(0.0)
}

fn packed_bytes(v: &Value, key: &str) -> Result<Vec<u8>> {
    match v.get(key) {
        Some(Value::Seq(seq)) => Ok(seq
            .iter()
            .map(|e| e.as_str().and_then(|s| s.parse::<i64>().ok()).unwrap_or(0) as u8)
            .collect()),
        Some(Value::Scalar(h)) => decode_hex(h),
        _ => Ok(Vec::new()),
    }
}

const MAX_CONSTANT_PACKED_ITEMS: usize = 64 * 1024 * 1024;
const MAX_VERTEX_STREAMS: usize = 8;

fn unpack_int_vector(v: Option<&Value>) -> Result<Vec<u32>> {
    let Some(v) = v else {
        return Ok(Vec::new());
    };
    let num_items = int(v, "m_NumItems").max(0) as usize;
    if num_items == 0 {
        return Ok(Vec::new());
    }
    let bit_size = int(v, "m_BitSize").clamp(0, 32) as usize;
    if bit_size == 0 {
        if num_items > MAX_CONSTANT_PACKED_ITEMS {
            bail!(
                "compressed mesh constant packed vector too large: {num_items} items (max {MAX_CONSTANT_PACKED_ITEMS})"
            );
        }
        return Ok(vec![0u32; num_items]);
    }
    let data = packed_bytes(v, "m_Data")?;
    let required_bytes = (num_items as u128 * bit_size as u128).div_ceil(8);
    if required_bytes > data.len() as u128 {
        bail!(
            "compressed mesh packed vector truncated: need {required_bytes} bytes for {num_items} items at {bit_size} bits, have {}",
            data.len()
        );
    }
    let mut out = vec![0u32; num_items];
    let mask = if bit_size == 32 {
        u32::MAX
    } else {
        (1u32 << bit_size) - 1
    };
    let mut byte_pos = 0usize;
    let mut bit_pos = 0usize;
    for slot in &mut out {
        let mut value = 0u32;
        let mut bits_read = 0usize;
        while bits_read < bit_size {
            let b = data[byte_pos] as u32;
            value |= (b >> bit_pos) << bits_read;
            let take = (bit_size - bits_read).min(8 - bit_pos);
            bit_pos += take;
            bits_read += take;
            if bit_pos == 8 {
                bit_pos = 0;
                byte_pos += 1;
            }
        }
        *slot = value & mask;
    }
    Ok(out)
}

fn unpack_float_vector(v: Option<&Value>) -> Result<Vec<f32>> {
    let Some(v) = v else {
        return Ok(Vec::new());
    };
    let num_items = int(v, "m_NumItems").max(0) as usize;
    if num_items == 0 {
        return Ok(Vec::new());
    }
    let bit_size = int(v, "m_BitSize").clamp(0, 32) as usize;
    let start = float(v, "m_Start") as f64;
    let range = float(v, "m_Range") as f64;
    if bit_size == 0 {
        if num_items > MAX_CONSTANT_PACKED_ITEMS {
            bail!(
                "compressed mesh constant packed float vector too large: {num_items} items (max {MAX_CONSTANT_PACKED_ITEMS})"
            );
        }
        return Ok(vec![start as f32; num_items]);
    }
    let raw = unpack_int_vector(Some(v))?;
    let mask = if bit_size == 32 {
        u32::MAX as f64
    } else {
        ((1u32 << bit_size) - 1) as f64
    };
    let scale = range / mask;
    Ok(raw
        .into_iter()
        .map(|val| (start + val as f64 * scale) as f32)
        .collect())
}

fn quantize_unorm8(v: f32) -> f32 {
    if v.is_nan() {
        return 0.0;
    }
    let b = (v.clamp(0.0, 1.0) * 255.0 + 0.5) as u8;
    b as f32 / 255.0
}

fn reconstruct_unit_vec(mut x: f32, mut y: f32, sign: u32) -> [f32; 3] {
    let z_sq = 1.0 - x * x - y * y;
    let mut z = if z_sq >= 0.0 {
        z_sq.sqrt()
    } else {
        let len = (x * x + y * y).sqrt();
        if len > 0.0 {
            x /= len;
            y /= len;
        }
        0.0
    };
    if sign == 0 {
        z = -z;
    }
    [x, y, z]
}

fn unpack_compressed_weights(
    weights: &[u32],
    bone_indices: &[u32],
    v_count: usize,
) -> (Vec<[f32; 4]>, Vec<[u32; 4]>) {
    const WEIGHT_SCALE: f64 = 31.0;
    const WEIGHT_SUM_MAX: u32 = 31;
    let mut out_weights = vec![[0.0f32; 4]; v_count];
    let mut out_indices = vec![[0u32; 4]; v_count];
    let mut v = 0usize;
    let mut j = 0usize;
    let mut sum = 0u32;
    let mut b_pos = 0usize;
    for &w in weights {
        if v >= v_count || b_pos >= bone_indices.len() {
            break;
        }
        out_weights[v][j] = (w as f64 / WEIGHT_SCALE) as f32;
        out_indices[v][j] = bone_indices[b_pos];
        b_pos += 1;
        j += 1;
        sum = sum.saturating_add(w);
        if sum >= WEIGHT_SUM_MAX {
            v += 1;
            j = 0;
            sum = 0;
        } else if j == 3 {
            out_weights[v][3] = ((WEIGHT_SUM_MAX - sum) as f64 / WEIGHT_SCALE) as f32;
            out_indices[v][3] = bone_indices.get(b_pos).copied().unwrap_or(0);
            b_pos += 1;
            v += 1;
            j = 0;
            sum = 0;
        }
    }
    (out_weights, out_indices)
}

/// A Mesh's fields: vertex channels decoded from their streams (or packed compressed streams),
/// indices, submeshes.
pub fn read_mesh(object: &Value) -> Result<SerializedMesh> {
    let vd = object.get("m_VertexData");
    let compressed = object.get("m_CompressedMesh");
    if vd.is_none() && compressed.is_none() {
        bail!("no vertex data");
    }
    let count = vd.map_or(0, |v| int(v, "m_VertexCount").max(0) as usize);
    let data = vd
        .and_then(|v| {
            hex(v, "_typelessdata")
                .ok()
                .or_else(|| hex(v, "m_DataSize").ok())
        })
        .unwrap_or_default();
    let channels: Vec<(usize, usize, i64, usize)> = vd
        .and_then(|v| v.get("m_Channels"))
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .map(|c| {
            (
                int(c, "stream").max(0) as usize,
                int(c, "offset").max(0) as usize,
                int(c, "format"),
                (int(c, "dimension").max(0) as usize) & 0xf,
            )
        })
        .collect();
    // Streams: each holds its channels interleaved; a stream starts 16-byte aligned.
    let streams = channels
        .iter()
        .filter(|c| c.3 > 0 && c.0 < MAX_VERTEX_STREAMS)
        .map(|c| c.0 + 1)
        .max()
        .unwrap_or(0);
    let mut stride = vec![0usize; streams];
    for &(s, offset, format, dim) in &channels {
        if dim > 0 && s < streams {
            stride[s] =
                stride[s].max(offset.saturating_add(format_size(format).saturating_mul(dim)));
        }
    }
    let mut start = vec![0usize; streams];
    let mut at = 0usize;
    for s in 0..streams {
        start[s] = at;
        at = at.saturating_add(stride[s].saturating_mul(count));
        at = at.saturating_add(15) & !15;
    }
    let read = |channel: usize| -> Option<Vec<[f32; 4]>> {
        let &(s, offset, format, dim) = channels.get(channel)?;
        if dim == 0 || s >= streams {
            return None;
        }
        let size = format_size(format);
        let mut out = Vec::with_capacity(count);
        for v in 0..count {
            let base = start[s]
                .checked_add(v.checked_mul(stride[s])?)?
                .checked_add(offset)?;
            let mut value = [
                0.0,
                0.0,
                0.0,
                if channel == 2 || channel == 3 {
                    1.0
                } else {
                    0.0
                },
            ];
            for (k, slot) in value.iter_mut().enumerate().take(dim.min(4)) {
                let end = base.checked_add((k + 1).checked_mul(size)?)?;
                let b = data.get(base + k * size..end)?;
                *slot = component(format, b);
            }
            out.push(value);
        }
        Some(out)
    };
    let read_u32 = |channel: usize| -> Option<Vec<[u32; 4]>> {
        let &(s, offset, format, dim) = channels.get(channel)?;
        if dim == 0 || s >= streams {
            return None;
        }
        let size = format_size(format);
        let mut out = Vec::with_capacity(count);
        for v in 0..count {
            let base = start[s]
                .checked_add(v.checked_mul(stride[s])?)?
                .checked_add(offset)?;
            let mut value = [0u32; 4];
            for (k, slot) in value.iter_mut().enumerate().take(dim.min(4)) {
                let end = base.checked_add((k + 1).checked_mul(size)?)?;
                let b = data.get(base + k * size..end)?;
                *slot = component_u32(format, b);
            }
            out.push(value);
        }
        Some(out)
    };
    let mut mesh = SerializedMesh {
        name: object
            .get("m_Name")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string(),
        // Binary serialized files emit "true"/"false"; YAML emits "1"/"0".
        readable: matches!(
            object.get("m_IsReadable").and_then(Value::as_str),
            Some("true" | "1")
        ),
        ..Default::default()
    };
    mesh.positions = read(0)
        .unwrap_or_default()
        .iter()
        .map(|v| [v[0], v[1], v[2]])
        .collect();
    mesh.normals = read(1)
        .unwrap_or_default()
        .iter()
        .map(|v| [v[0], v[1], v[2]])
        .collect();
    mesh.tangents = read(2).unwrap_or_default();
    mesh.colors = read(3).unwrap_or_default();
    for uv in 4..12 {
        mesh.uvs.push(
            read(uv)
                .unwrap_or_default()
                .iter()
                .map(|v| [v[0], v[1]])
                .collect(),
        );
    }
    if let Some(bone_indices) = read_u32(13) {
        let weight_dim = channels.get(12).map_or(0, |c| c.3);
        let index_dim = channels.get(13).map_or(0, |c| c.3);
        if weight_dim > 0 {
            if let Some(bone_weights) = read(12) {
                mesh.bone_weights = bone_weights;
                mesh.bone_indices = bone_indices;
            }
        } else if index_dim == 1 {
            mesh.bone_weights = vec![[1.0, 0.0, 0.0, 0.0]; bone_indices.len()];
            mesh.bone_indices = bone_indices;
        }
    }
    if mesh.bone_weights.is_empty()
        && count > 0
        && let Some(skin) = object.get("m_Skin").and_then(Value::as_seq)
        && skin.len() == count
    {
        let mut weights = Vec::with_capacity(skin.len());
        let mut indices = Vec::with_capacity(skin.len());
        for entry in skin {
            weights.push([
                float(entry, "weight[0]"),
                float(entry, "weight[1]"),
                float(entry, "weight[2]"),
                float(entry, "weight[3]"),
            ]);
            indices.push([
                int(entry, "boneIndex[0]").max(0) as u32,
                int(entry, "boneIndex[1]").max(0) as u32,
                int(entry, "boneIndex[2]").max(0) as u32,
                int(entry, "boneIndex[3]").max(0) as u32,
            ]);
        }
        mesh.bone_weights = weights;
        mesh.bone_indices = indices;
    }
    let indices = hex(object, "m_IndexBuffer").unwrap_or_default();
    mesh.indices = if int(object, "m_IndexFormat") == 1 {
        indices
            .chunks_exact(4)
            .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
            .collect()
    } else {
        indices
            .chunks_exact(2)
            .map(|b| u16::from_le_bytes([b[0], b[1]]) as u32)
            .collect()
    };

    if let Some(cm) = compressed {
        let c_verts = unpack_float_vector(cm.get("m_Vertices"))?;
        if !c_verts.is_empty() {
            if c_verts.len() % 3 != 0 {
                bail!(
                    "corrupt compressed mesh: vertex float count {} is not divisible by 3",
                    c_verts.len()
                );
            }
            mesh.positions = c_verts
                .chunks_exact(3)
                .map(|c| [c[0], c[1], c[2]])
                .collect();
            let v_count = mesh.positions.len();
            if mesh.normals.len() != v_count {
                mesh.normals.clear();
            }
            if mesh.tangents.len() != v_count {
                mesh.tangents.clear();
            }
            if mesh.colors.len() != v_count {
                mesh.colors.clear();
            }
            for uv in &mut mesh.uvs {
                if uv.len() != v_count {
                    uv.clear();
                }
            }
            if mesh.bone_weights.len() != v_count {
                mesh.bone_weights.clear();
                mesh.bone_indices.clear();
            }
        }
        let v_count = mesh.positions.len();
        let c_uvs = unpack_float_vector(cm.get("m_UV"))?;
        if !c_uvs.is_empty() && v_count > 0 {
            let uv_info = int(cm, "m_UVInfo") as u32;
            if uv_info != 0 {
                let mut offset = 0usize;
                for ch in 0..8usize {
                    let bits = (uv_info >> (ch * 4)) & 0xf;
                    if (bits & 4) == 0 {
                        continue;
                    }
                    let dim = (bits & 3) as usize + 1;
                    let needed = v_count.saturating_mul(dim);
                    if offset.saturating_add(needed) > c_uvs.len() {
                        break;
                    }
                    mesh.uvs[ch] = (0..v_count)
                        .map(|v| {
                            let p = offset + v * dim;
                            [c_uvs[p], if dim > 1 { c_uvs[p + 1] } else { 0.0 }]
                        })
                        .collect();
                    offset += needed;
                }
            } else {
                if c_uvs.len() >= v_count.saturating_mul(2) {
                    mesh.uvs[0] = (0..v_count)
                        .map(|v| [c_uvs[v * 2], c_uvs[v * 2 + 1]])
                        .collect();
                }
                if c_uvs.len() >= v_count.saturating_mul(4) {
                    let base = v_count * 2;
                    mesh.uvs[1] = (0..v_count)
                        .map(|v| [c_uvs[base + v * 2], c_uvs[base + v * 2 + 1]])
                        .collect();
                }
            }
        }
        let c_normals = unpack_float_vector(cm.get("m_Normals"))?;
        if !c_normals.is_empty() {
            if v_count == 0 || c_normals.len() != v_count.saturating_mul(2) {
                bail!(
                    "corrupt compressed mesh: normal float count {} does not match {} vertices",
                    c_normals.len(),
                    v_count
                );
            }
            let n_signs = unpack_int_vector(cm.get("m_NormalSigns"))?;
            if n_signs.len() != v_count {
                bail!(
                    "corrupt compressed mesh: normal sign count {} does not match {} vertices",
                    n_signs.len(),
                    v_count
                );
            }
            mesh.normals = c_normals
                .chunks_exact(2)
                .enumerate()
                .map(|(i, xy)| reconstruct_unit_vec(xy[0], xy[1], n_signs[i]))
                .collect();
        }
        let c_tangents = unpack_float_vector(cm.get("m_Tangents"))?;
        if !c_tangents.is_empty() {
            if v_count == 0 || c_tangents.len() != v_count.saturating_mul(2) {
                bail!(
                    "corrupt compressed mesh: tangent float count {} does not match {} vertices",
                    c_tangents.len(),
                    v_count
                );
            }
            let t_signs = unpack_int_vector(cm.get("m_TangentSigns"))?;
            if t_signs.len() != v_count.saturating_mul(2) {
                bail!(
                    "corrupt compressed mesh: tangent sign count {} does not match {} vertices",
                    t_signs.len(),
                    v_count
                );
            }
            mesh.tangents = c_tangents
                .chunks_exact(2)
                .enumerate()
                .map(|(i, xy)| {
                    let z_sign = t_signs[i * 2];
                    let w_sign = t_signs[i * 2 + 1];
                    let [x, y, z] = reconstruct_unit_vec(xy[0], xy[1], z_sign);
                    [x, y, z, if w_sign == 0 { -1.0 } else { 1.0 }]
                })
                .collect();
        }
        let fc_node = cm.get("m_FloatColors");
        let fc_declared = fc_node.map_or(0, |v| int(v, "m_NumItems"));
        let c_colors = unpack_float_vector(fc_node)?;
        if !c_colors.is_empty() {
            if v_count == 0 || c_colors.len() != v_count.saturating_mul(4) {
                bail!(
                    "corrupt compressed mesh: color float count {} does not match {} vertices",
                    c_colors.len(),
                    v_count
                );
            }
            let fc = fc_node.unwrap();
            let start = float(fc, "m_Start");
            let range = float(fc, "m_Range");
            // Matches Unity 6000.0.71f1: colors whose packed range stays within [0, 1]
            // decompress as UNorm8 Color32; HDR/negative ranges stay Float32.
            let is_unorm8 = start >= 0.0 && (start + range) <= 1.0;
            mesh.colors = c_colors
                .chunks_exact(4)
                .map(|c| {
                    if is_unorm8 {
                        [
                            quantize_unorm8(c[0]),
                            quantize_unorm8(c[1]),
                            quantize_unorm8(c[2]),
                            quantize_unorm8(c[3]),
                        ]
                    } else {
                        [c[0], c[1], c[2], c[3]]
                    }
                })
                .collect();
        } else if fc_declared <= 0 {
            // Legacy Unity 3.5/4.x compressed mesh vertex colors: PackedIntVector of RGBA32.
            let c_legacy_colors = unpack_int_vector(cm.get("m_Colors"))?;
            if !c_legacy_colors.is_empty() {
                if v_count == 0 || c_legacy_colors.len() != v_count {
                    bail!(
                        "corrupt compressed mesh: legacy color count {} does not match {} vertices",
                        c_legacy_colors.len(),
                        v_count
                    );
                }
                mesh.colors = c_legacy_colors
                    .into_iter()
                    .map(|rgba| {
                        [
                            (rgba & 0xff) as f32 / 255.0,
                            ((rgba >> 8) & 0xff) as f32 / 255.0,
                            ((rgba >> 16) & 0xff) as f32 / 255.0,
                            ((rgba >> 24) & 0xff) as f32 / 255.0,
                        ]
                    })
                    .collect();
            }
        }
        let c_weights = unpack_int_vector(cm.get("m_Weights"))?;
        let c_bone_indices = unpack_int_vector(cm.get("m_BoneIndices"))?;
        if !c_weights.is_empty() && !c_bone_indices.is_empty() && v_count > 0 {
            let (bw, bi) = unpack_compressed_weights(&c_weights, &c_bone_indices, v_count);
            mesh.bone_weights = bw;
            mesh.bone_indices = bi;
        }
        let c_tris = unpack_int_vector(cm.get("m_Triangles"))?;
        if !c_tris.is_empty() {
            mesh.indices = c_tris;
        }
    }

    let index_size = if int(object, "m_IndexFormat") == 1 {
        4
    } else {
        2
    };
    let total_indices = mesh.indices.len();
    for sub in object
        .get("m_SubMeshes")
        .and_then(Value::as_seq)
        .unwrap_or_default()
    {
        let first_byte = int(sub, "firstByte").max(0) as usize;
        let first = (first_byte / index_size).min(total_indices);
        let available = total_indices.saturating_sub(first);
        let count = (int(sub, "indexCount").max(0) as usize).min(available);
        mesh.submeshes.push([
            first.min(i32::MAX as usize) as i32,
            count.min(i32::MAX as usize) as i32,
            int(sub, "baseVertex").clamp(i32::MIN as i64, i32::MAX as i64) as i32,
            int(sub, "topology").clamp(i32::MIN as i64, i32::MAX as i64) as i32,
        ]);
    }
    if mesh.submeshes.is_empty() && !mesh.indices.is_empty() {
        mesh.submeshes
            .push([0, mesh.indices.len().min(i32::MAX as usize) as i32, 0, 0]);
    }
    Ok(mesh)
}

/// The mesh `path_id` of a serialized file.
pub struct SerializedMeshImporter {
    pub path_id: i64,
}

impl Importer for SerializedMeshImporter {
    type Output = SerializedMesh;
    const KIND: &'static str = "serialized-mesh";
    // 2: `readable`.
    // 3: compressed mesh (`m_CompressedMesh`) decompression.
    // 4: bone weights/indices, 8 UV channels, legacy compressed colors, hardened submesh ranges.
    const VERSION: u32 = 4;

    fn import(&self, _source: &Path, bytes: &[u8], _meta: &Value) -> Result<SerializedMesh> {
        read_mesh(&SerializedFile::parse(bytes)?.read(self.path_id)?)
    }

    fn options_key(&self) -> String {
        self.path_id.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The installed 6000.0.71f1's built-in Cube (skipped without it): 24 vertices, 36 indices.
    #[test]
    fn the_builtin_cube_decodes() {
        let Some(data) = unbound_project::install::installed_data("6000.0.71f1") else {
            eprintln!("no 6000.0.71f1 install: skipped");
            return;
        };
        let file = data.join("Resources/unity default resources");
        let Ok(bytes) = std::fs::read(&file) else {
            eprintln!("no 6000.0.71f1 install: skipped");
            return;
        };
        let cube = SerializedMeshImporter { path_id: 10202 }
            .import(&file, &bytes, &Value::Null)
            .unwrap();
        assert_eq!(cube.name, "Cube");
        assert_eq!((cube.positions.len(), cube.indices.len()), (24, 36));
        // The primitives are readable, the pyramid is not (tests/projects/builtinresources).
        assert!(cube.readable);
        let pyramid = SerializedMeshImporter { path_id: 10213 }
            .import(&file, &bytes, &Value::Null)
            .unwrap();
        assert_eq!(
            (pyramid.name.as_str(), pyramid.readable),
            ("pyramid", false)
        );
        assert!(
            cube.positions
                .iter()
                .all(|p| p.iter().all(|c| (c.abs() - 0.5).abs() < 1e-6))
        );
        assert_eq!(cube.normals.len(), 24);
        assert_eq!(cube.uvs[0].len(), 24);
    }

    #[test]
    fn compressed_mesh_decodes_packed_streams() {
        let yaml = r#"
m_Name: CompressedTri
m_IsReadable: true
m_MeshCompression: 2
m_IndexFormat: 0
m_IndexBuffer: ""
m_SubMeshes:
  - firstByte: 0
    indexCount: 3
    baseVertex: 0
    topology: 0
m_VertexData:
  m_VertexCount: 0
  m_Channels: []
  m_DataSize: ""
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 9
    m_Range: 2.0
    m_Start: -1.0
    m_Data: 000000000000ffff000000000000ffff0000
    m_BitSize: 16
  m_Normals:
    m_NumItems: 6
    m_Range: 0.0
    m_Start: 0.0
    m_Data: ""
    m_BitSize: 0
  m_NormalSigns:
    m_NumItems: 3
    m_Data: "05"
    m_BitSize: 1
  m_Triangles:
    m_NumItems: 3
    m_Data: "24"
    m_BitSize: 2
  m_UVInfo: 0
"#;
        let doc = unbound_yaml::parse_value(yaml).unwrap();
        let mesh = read_mesh(&doc).unwrap();
        assert_eq!(mesh.name, "CompressedTri");
        assert!(mesh.readable);
        assert_eq!(mesh.positions.len(), 3);
        assert!((mesh.positions[0][0] - (-1.0)).abs() < 1e-4);
        assert!((mesh.positions[1][0] - 1.0).abs() < 1e-4);
        assert!((mesh.positions[2][1] - 1.0).abs() < 1e-4);
        assert_eq!(mesh.normals.len(), 3);
        // Signs bits from 0x05 = 0b101 -> signs [1, 0, 1] -> z = [+1, -1, +1]
        assert!((mesh.normals[0][2] - 1.0).abs() < 1e-5);
        assert!((mesh.normals[1][2] - (-1.0)).abs() < 1e-5);
        assert!((mesh.normals[2][2] - 1.0).abs() < 1e-5);
        // Triangles from 0x24 = 0b00_10_01_00 -> indices [0, 1, 2]
        assert_eq!(mesh.indices, vec![0, 1, 2]);
        assert_eq!(mesh.submeshes, vec![[0, 3, 0, 0]]);
    }

    fn pack_ints_hex(values: &[u32], bit_size: usize) -> String {
        if bit_size == 0 || values.is_empty() {
            return String::new();
        }
        let mut bytes = vec![0u8; (values.len() * bit_size).div_ceil(8)];
        let mask = if bit_size == 32 {
            u32::MAX
        } else {
            (1u32 << bit_size) - 1
        };
        let mut byte_pos = 0usize;
        let mut bit_pos = 0usize;
        for &raw in values {
            let v = raw & mask;
            let mut written = 0usize;
            while written < bit_size {
                let take = (bit_size - written).min(8 - bit_pos);
                let chunk = (v >> written) & ((1u32 << take) - 1);
                bytes[byte_pos] |= (chunk as u8) << bit_pos;
                bit_pos += take;
                written += take;
                if bit_pos == 8 {
                    bit_pos = 0;
                    byte_pos += 1;
                }
            }
        }
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    #[test]
    fn compressed_mesh_matches_unity_6000_static_multi_uv_and_submeshes() {
        // Real Unity 6000.0.71f1 Medium-compressed static mesh with UV0/UV1/UV2(3D)/UV4/UV7(4D),
        // [0, 1] UNorm8 colors, normals, tangents, and two submeshes with baseVertex=3 on submesh 1.
        let yaml = r#"
m_Name: Static_Med
m_SubMeshes:
  - firstByte: 0
    indexCount: 6
    topology: 0
    baseVertex: 0
  - firstByte: 12
    indexCount: 3
    topology: 0
    baseVertex: 3
m_MeshCompression: 2
m_IsReadable: 1
m_IndexFormat: 0
m_IndexBuffer: ""
m_VertexData:
  m_VertexCount: 0
  m_Channels: []
  m_DataSize: 0
  _typelessdata: ""
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 18
    m_Range: 6.25
    m_Start: -2
    m_Data: b81eeb5151b847e1703de17a8fc2ffff7b140000cccc333366665c8f09d71e850000295c
    m_BitSize: 16
  m_UV:
    m_NumItems: 78
    m_Range: 24
    m_Start: 0
    m_Data: 000000405501005055a82a0000aa0aab8255415500809008880868064404ab829901ef8088d04c480444049a0989808880664044b02a9819f00e8808cd84aac0aa0080d04c4804ac0a3403338388c0aa0200525551d50080aa4aaa2a0058554d550700ac2a561556150090aa8aaa06005455525501c0aa6aaa3a0060555155f9ffacaaaa6affbf556555f5ff9baaaeaaffff03
    m_BitSize: 15
  m_Normals:
    m_NumItems: 12
    m_Range: 2
    m_Start: -1
    m_Data: 8080cc80ff8059b380004040
    m_BitSize: 8
  m_Tangents:
    m_NumItems: 12
    m_Range: 1
    m_Start: 0
    m_Data: 0000000099009900ff0000ff
    m_BitSize: 8
  m_Weights:
    m_NumItems: 0
    m_Data: ""
    m_BitSize: 0
  m_NormalSigns:
    m_NumItems: 6
    m_Data: "09"
    m_BitSize: 1
  m_TangentSigns:
    m_NumItems: 12
    m_Data: "2702"
    m_BitSize: 1
  m_FloatColors:
    m_NumItems: 24
    m_Range: 1
    m_Start: 0
    m_Data: 3f00fcc00f8000f0432008fe463ebd7293fd
    m_BitSize: 6
  m_BoneIndices:
    m_NumItems: 0
    m_Data: ""
    m_BitSize: 0
  m_Triangles:
    m_NumItems: 9
    m_Data: 244e02
    m_BitSize: 2
  m_UVInfo: 1879377493
"#;
        let doc = unbound_yaml::parse_value(yaml).unwrap();
        let mesh = read_mesh(&doc).unwrap();
        assert_eq!(mesh.name, "Static_Med");
        assert!(mesh.readable);
        assert_eq!(mesh.positions.len(), 6);
        assert!((mesh.positions[0][0] - (-1.2500191)).abs() < 1e-5);
        assert!((mesh.positions[2][1] - 4.25).abs() < 1e-5);
        assert!((mesh.normals[1][0] - 0.6).abs() < 1e-5);
        assert!((mesh.normals[1][2] - (-0.79999036)).abs() < 1e-5);
        assert!((mesh.tangents[2][2] - (-0.8)).abs() < 1e-5);
        assert_eq!(mesh.tangents[2][3], 1.0);
        assert_eq!(mesh.tangents[3][3], -1.0);
        // [0, 1] colors quantize to UNorm8 matching Unity 6000.0.71f1 (130/255 = 0.50980395).
        assert!((mesh.colors[1][3] - 130.0 / 255.0).abs() < 1e-6);
        assert!((mesh.colors[4][0] - 24.0 / 255.0).abs() < 1e-6);
        assert!((mesh.colors[4][1] - 231.0 / 255.0).abs() < 1e-6);
        // All 8 UV channels decoded: UV0, UV1, UV2, UV4, UV7 present; UV3, UV5, UV6 absent.
        assert_eq!(mesh.uvs.len(), 8);
        assert_eq!(mesh.uvs[0].len(), 6);
        assert_eq!(mesh.uvs[1].len(), 6);
        assert_eq!(mesh.uvs[2].len(), 6);
        assert!(mesh.uvs[3].is_empty());
        assert_eq!(mesh.uvs[4].len(), 6);
        assert!(mesh.uvs[5].is_empty());
        assert!(mesh.uvs[6].is_empty());
        assert_eq!(mesh.uvs[7].len(), 6);
        assert!((mesh.uvs[4][5][0] - 12.000366).abs() < 1e-4);
        assert!((mesh.uvs[4][5][1] - 13.000153).abs() < 1e-4);
        assert!((mesh.uvs[7][5][0] - 20.999908).abs() < 1e-4);
        assert!((mesh.uvs[7][5][1] - 21.999695).abs() < 1e-4);
        assert_eq!(mesh.indices, vec![0, 1, 2, 0, 2, 3, 0, 1, 2]);
        assert_eq!(mesh.submeshes, vec![[0, 6, 0, 0], [6, 3, 3, 0]]);
    }

    #[test]
    fn compressed_mesh_preserves_hdr_float_colors_and_decodes_unity_6000_skinned_weights() {
        // HDR FloatColors (m_Start < 0 or m_Start + m_Range > 1) must stay Float32 without clamping.
        let hdr_yaml = r#"
m_Name: HdrColor_Med
m_SubMeshes:
  - firstByte: 0
    indexCount: 3
    topology: 0
    baseVertex: 0
m_IndexFormat: 1
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 18
    m_Range: 6.25
    m_Start: -2
    m_Data: b81eeb5151b847e1703de17a8fc2ffff7b140000cccc333366665c8f09d71e850000295c
    m_BitSize: 16
  m_FloatColors:
    m_NumItems: 24
    m_Range: 2.25
    m_Start: -0.25
    m_Data: f1718c805a55c7f13b55558d0af8705d238d
    m_BitSize: 6
  m_Triangles:
    m_NumItems: 9
    m_Data: 244e02
    m_BitSize: 2
"#;
        let hdr = read_mesh(&unbound_yaml::parse_value(hdr_yaml).unwrap()).unwrap();
        assert!((hdr.colors[0][0] - 1.5).abs() < 1e-5);
        assert!((hdr.colors[1][0] - (-0.25)).abs() < 1e-5);
        assert!((hdr.colors[2][2] - 2.0).abs() < 1e-5);
        assert!((hdr.colors[4][0] - 0.10714286).abs() < 1e-5);

        // Real Unity 6000.0.71f1 compressed skinned mesh (1-, 2-, 3-, and implicit 4-bone vertices).
        let skin_yaml = r#"
m_Name: Skinned_Med
m_SubMeshes:
  - firstByte: 0
    indexCount: 9
    topology: 0
    baseVertex: 0
m_IsReadable: 1
m_IndexFormat: 0
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 18
    m_Range: 1
    m_Start: 0
    m_Data: 000000000000ffff00000000ffffffff00000000ffff000000000000ffffffffffffffff
    m_BitSize: 16
  m_Weights:
    m_NumItems: 14
    m_Data: 9fae970e4be69ce303
    m_BitSize: 5
  m_BoneIndices:
    m_NumItems: 16
    m_Data: 220c404e10454e650008
    m_BitSize: 5
  m_Triangles:
    m_NumItems: 9
    m_Data: 88a08905
    m_BitSize: 3
"#;
        let skinned = read_mesh(&unbound_yaml::parse_value(skin_yaml).unwrap()).unwrap();
        assert_eq!(skinned.bone_weights.len(), 6);
        assert_eq!(skinned.bone_indices.len(), 6);
        assert_eq!(skinned.bone_indices[0], [2, 0, 0, 0]);
        assert!((skinned.bone_weights[0][0] - 1.0).abs() < 1e-6);
        assert_eq!(skinned.bone_indices[1], [1, 3, 0, 0]);
        assert!((skinned.bone_weights[1][0] - 20.0 / 31.0).abs() < 1e-6);
        assert!((skinned.bone_weights[1][1] - 11.0 / 31.0).abs() < 1e-6);
        assert_eq!(skinned.bone_indices[2], [0, 4, 7, 0]);
        assert!((skinned.bone_weights[2][2] - 7.0 / 31.0).abs() < 1e-6);
        assert_eq!(skinned.bone_indices[3], [1, 2, 5, 18]);
        assert!((skinned.bone_weights[3][3] - 4.0 / 31.0).abs() < 1e-6);
        assert_eq!(skinned.bone_indices[4], [19, 10, 6, 0]);
        assert!((skinned.bone_weights[4][3] - 10.0 / 31.0).abs() < 1e-6);
        assert_eq!(skinned.bone_indices[5], [0, 1, 0, 0]);
        assert!((skinned.bone_weights[5][1] - 1.0 / 31.0).abs() < 1e-6);
    }

    #[test]
    fn compressed_mesh_decodes_legacy_rgba32_colors_and_uncompressed_skin_paths() {
        // Legacy Unity 3.5/4.x PackedIntVector RGBA32 colors (r in low byte, a in high byte).
        let packed_colors = pack_ints_hex(&[0xFF_33_66_CC, 0x80_00_FF_11, 0x40_AA_55_00], 32);
        let legacy_yaml = format!(
            r#"
m_Name: LegacyColors
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 9
    m_Range: 0
    m_Start: 1.5
    m_Data: ""
    m_BitSize: 0
  m_Colors:
    m_NumItems: 3
    m_Data: "{packed_colors}"
    m_BitSize: 32
  m_Triangles:
    m_NumItems: 3
    m_Data: "24"
    m_BitSize: 2
"#
        );
        let legacy = read_mesh(&unbound_yaml::parse_value(&legacy_yaml).unwrap()).unwrap();
        assert_eq!(legacy.colors.len(), 3);
        assert!((legacy.colors[0][0] - 0xCC as f32 / 255.0).abs() < 1e-6);
        assert!((legacy.colors[0][1] - 0x66 as f32 / 255.0).abs() < 1e-6);
        assert!((legacy.colors[0][2] - 0x33 as f32 / 255.0).abs() < 1e-6);
        assert!((legacy.colors[0][3] - 1.0).abs() < 1e-6);
        assert!((legacy.colors[1][0] - 0x11 as f32 / 255.0).abs() < 1e-6);
        assert!((legacy.colors[1][1] - 1.0).abs() < 1e-6);
        assert!((legacy.colors[1][3] - 0x80 as f32 / 255.0).abs() < 1e-6);
        // Empty m_SubMeshes synthesizes default triangle submesh over compressed triangles.
        assert_eq!(legacy.submeshes, vec![[0, 3, 0, 0]]);

        // Legacy uncompressed m_Skin sequence.
        let skin_yaml = r#"
m_Name: LegacySkin
m_VertexData:
  m_VertexCount: 2
  m_Channels:
    - stream: 0
      offset: 0
      format: 0
      dimension: 3
  _typelessdata: 0000000000000000000000000000803f0000000000000000
m_Skin:
  - 'weight[0]': 0.75
    'weight[1]': 0.25
    'weight[2]': 0
    'weight[3]': 0
    'boneIndex[0]': 3
    'boneIndex[1]': 5
    'boneIndex[2]': 0
    'boneIndex[3]': 0
  - 'weight[0]': 1
    'weight[1]': 0
    'weight[2]': 0
    'weight[3]': 0
    'boneIndex[0]': 9
    'boneIndex[1]': 0
    'boneIndex[2]': 0
    'boneIndex[3]': 0
"#;
        let legacy_skin = read_mesh(&unbound_yaml::parse_value(skin_yaml).unwrap()).unwrap();
        assert_eq!(
            legacy_skin.bone_weights,
            vec![[0.75, 0.25, 0.0, 0.0], [1.0, 0.0, 0.0, 0.0]]
        );
        assert_eq!(legacy_skin.bone_indices, vec![[3, 5, 0, 0], [9, 0, 0, 0]]);

        // Uncompressed m_VertexData channel 12 (BlendWeight) + channel 13 (BlendIndices) in stream 1.
        let mut raw = Vec::new();
        // Stream 0: 1 vertex pos (12 bytes) + 4 bytes padding to 16-byte alignment.
        raw.extend_from_slice(&1.0f32.to_le_bytes());
        raw.extend_from_slice(&2.0f32.to_le_bytes());
        raw.extend_from_slice(&3.0f32.to_le_bytes());
        raw.extend_from_slice(&[0u8; 4]);
        // Stream 1: 4*f32 weights + 4*u32 bone indices.
        for w in [0.6f32, 0.4, 0.0, 0.0] {
            raw.extend_from_slice(&w.to_le_bytes());
        }
        for bi in [4u32, 12, 0, 0] {
            raw.extend_from_slice(&bi.to_le_bytes());
        }
        let hex_data: String = raw.iter().map(|b| format!("{b:02x}")).collect();
        let mut channels_yaml =
            String::from("    - {stream: 0, offset: 0, format: 0, dimension: 3}\n");
        for _ in 1..12 {
            channels_yaml.push_str("    - {stream: 0, offset: 0, format: 0, dimension: 0}\n");
        }
        channels_yaml.push_str("    - {stream: 1, offset: 0, format: 0, dimension: 4}\n");
        channels_yaml.push_str("    - {stream: 1, offset: 16, format: 10, dimension: 4}\n");
        let ch_skin_yaml = format!(
            "m_Name: ChannelSkin\nm_VertexData:\n  m_VertexCount: 1\n  m_Channels:\n{channels_yaml}  _typelessdata: \"{hex_data}\"\n"
        );
        let ch_skin = read_mesh(&unbound_yaml::parse_value(&ch_skin_yaml).unwrap()).unwrap();
        assert_eq!(ch_skin.bone_weights, vec![[0.6, 0.4, 0.0, 0.0]]);
        assert_eq!(ch_skin.bone_indices, vec![[4, 12, 0, 0]]);

        // Uncompressed 1-bone skinning: channel 13 (BlendIndices) dim=1 with channel 12 absent -> weight [1, 0, 0, 0].
        let mut raw_1b = Vec::new();
        raw_1b.extend_from_slice(&0.0f32.to_le_bytes());
        raw_1b.extend_from_slice(&0.0f32.to_le_bytes());
        raw_1b.extend_from_slice(&0.0f32.to_le_bytes());
        raw_1b.extend_from_slice(&[0u8; 4]);
        raw_1b.extend_from_slice(&7u32.to_le_bytes());
        let hex_1b: String = raw_1b.iter().map(|b| format!("{b:02x}")).collect();
        let mut ch_1b_yaml =
            String::from("    - {stream: 0, offset: 0, format: 0, dimension: 3}\n");
        for _ in 1..13 {
            ch_1b_yaml.push_str("    - {stream: 0, offset: 0, format: 0, dimension: 0}\n");
        }
        ch_1b_yaml.push_str("    - {stream: 1, offset: 0, format: 10, dimension: 1}\n");
        let one_bone_yaml = format!(
            "m_Name: OneBoneSkin\nm_VertexData:\n  m_VertexCount: 1\n  m_Channels:\n{ch_1b_yaml}  _typelessdata: \"{hex_1b}\"\n"
        );
        let one_bone = read_mesh(&unbound_yaml::parse_value(&one_bone_yaml).unwrap()).unwrap();
        assert_eq!(one_bone.bone_weights, vec![[1.0, 0.0, 0.0, 0.0]]);
        assert_eq!(one_bone.bone_indices, vec![[7, 0, 0, 0]]);

        // When both m_FloatColors and legacy m_Colors are present, m_FloatColors takes precedence.
        let both_colors_yaml = format!(
            r#"
m_Name: FloatColorsPrecedence
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 3
    m_Range: 0
    m_Start: 0
    m_Data: ""
    m_BitSize: 0
  m_FloatColors:
    m_NumItems: 4
    m_Range: 0
    m_Start: 0.5
    m_Data: ""
    m_BitSize: 0
  m_Colors:
    m_NumItems: 1
    m_Data: "{}"
    m_BitSize: 32
"#,
            pack_ints_hex(&[0xFF_00_00_FF], 32)
        );
        let both = read_mesh(&unbound_yaml::parse_value(&both_colors_yaml).unwrap()).unwrap();
        assert_eq!(both.colors.len(), 1);
        assert!((both.colors[0][0] - 128.0 / 255.0).abs() < 1e-6);
        assert!((both.colors[0][3] - 128.0 / 255.0).abs() < 1e-6);
    }

    #[test]
    fn compressed_mesh_hardens_submesh_ranges_and_rejects_corrupt_streams() {
        assert_eq!(SerializedMeshImporter::VERSION, 4);

        // Out-of-bounds and negative submesh ranges are clamped; truncated weights stay zeroed.
        let yaml = r#"
m_Name: EdgeCases
m_IndexFormat: 1
m_SubMeshes:
  - firstByte: -8
    indexCount: 99
    baseVertex: 2
    topology: 0
  - firstByte: 1000
    indexCount: 5
    baseVertex: 0
    topology: 0
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 9
    m_Range: 0
    m_Start: 0
    m_Data: ""
    m_BitSize: 0
  m_Weights:
    m_NumItems: 1
    m_Data: "1f"
    m_BitSize: 5
  m_BoneIndices:
    m_NumItems: 1
    m_Data: "03"
    m_BitSize: 4
  m_Triangles:
    m_NumItems: 3
    m_Data: "24"
    m_BitSize: 2
"#;
        let mesh = read_mesh(&unbound_yaml::parse_value(yaml).unwrap()).unwrap();
        assert_eq!(mesh.submeshes, vec![[0, 3, 2, 0], [3, 0, 0, 0]]);
        assert_eq!(mesh.bone_weights[0], [1.0, 0.0, 0.0, 0.0]);
        assert_eq!(mesh.bone_indices[0], [3, 0, 0, 0]);
        // Vertices 1 and 2 remain zeroed rather than receiving a phantom 4th bone weight of 1.0.
        assert_eq!(mesh.bone_weights[1], [0.0; 4]);
        assert_eq!(mesh.bone_weights[2], [0.0; 4]);

        // Truncated m_Data with bit_size > 0 fails cleanly instead of OOM/UB.
        let truncated = r#"
m_Name: Truncated
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 900000
    m_Range: 1
    m_Start: 0
    m_Data: "00"
    m_BitSize: 16
"#;
        assert!(read_mesh(&unbound_yaml::parse_value(truncated).unwrap()).is_err());

        // Vertex float count not divisible by 3 is rejected.
        let bad_verts = r#"
m_Name: BadVerts
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 4
    m_Range: 0
    m_Start: 0
    m_Data: ""
    m_BitSize: 0
"#;
        assert!(read_mesh(&unbound_yaml::parse_value(bad_verts).unwrap()).is_err());

        // Huge constant-vector m_NumItems with m_BitSize: 0 is rejected instead of OOM.
        let huge_const = r#"
m_Name: HugeConst
m_CompressedMesh:
  m_Vertices:
    m_NumItems: 1000000000
    m_Range: 0
    m_Start: 0
    m_Data: ""
    m_BitSize: 0
"#;
        assert!(read_mesh(&unbound_yaml::parse_value(huge_const).unwrap()).is_err());
    }
}
