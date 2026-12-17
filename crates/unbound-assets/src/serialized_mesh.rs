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
    /// uv0..uv3 (two components each; absent channels empty).
    pub uvs: Vec<Vec<[f32; 2]>>,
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

fn hex(v: &Value, key: &str) -> Result<Vec<u8>> {
    let h = v
        .get(key)
        .and_then(Value::as_str)
        .with_context(|| format!("no {key}"))?;
    (0..h.len() / 2)
        .map(|i| u8::from_str_radix(&h[2 * i..2 * i + 2], 16).context("bad hex"))
        .collect()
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
        Some(Value::Scalar(h)) => (0..h.len() / 2)
            .map(|i| u8::from_str_radix(&h[2 * i..2 * i + 2], 16).context("bad hex"))
            .collect(),
        _ => Ok(Vec::new()),
    }
}

fn unpack_int_vector(v: Option<&Value>) -> Result<Vec<u32>> {
    let Some(v) = v else {
        return Ok(Vec::new());
    };
    let num_items = int(v, "m_NumItems").max(0) as usize;
    if num_items == 0 {
        return Ok(Vec::new());
    }
    let bit_size = (int(v, "m_BitSize").clamp(0, 32)) as usize;
    let mut out = vec![0u32; num_items];
    if bit_size == 0 {
        return Ok(out);
    }
    let data = packed_bytes(v, "m_Data")?;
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
            let b = data.get(byte_pos).copied().unwrap_or(0) as u32;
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
    let bit_size = (int(v, "m_BitSize").clamp(0, 32)) as usize;
    let start = float(v, "m_Start") as f64;
    let range = float(v, "m_Range") as f64;
    if bit_size == 0 {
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
                int(c, "stream") as usize,
                int(c, "offset") as usize,
                int(c, "format"),
                int(c, "dimension") as usize & 0xf,
            )
        })
        .collect();
    // Streams: each holds its channels interleaved; a stream starts 16-byte aligned.
    let streams = channels.iter().map(|c| c.0 + 1).max().unwrap_or(0);
    let mut stride = vec![0usize; streams];
    for &(s, offset, format, dim) in &channels {
        if dim > 0 {
            stride[s] = stride[s].max(offset + format_size(format) * dim);
        }
    }
    let mut start = vec![0usize; streams];
    let mut at = 0usize;
    for s in 0..streams {
        start[s] = at;
        at += stride[s] * count;
        at = (at + 15) & !15;
    }
    let read = |channel: usize| -> Option<Vec<[f32; 4]>> {
        let &(s, offset, format, dim) = channels.get(channel)?;
        if dim == 0 {
            return None;
        }
        let size = format_size(format);
        let mut out = Vec::with_capacity(count);
        for v in 0..count {
            let base = start[s] + v * stride[s] + offset;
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
                let b = data.get(base + k * size..base + (k + 1) * size)?;
                *slot = component(format, b);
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
        // Booleans read as "true"/"false".
        readable: object.get("m_IsReadable").and_then(Value::as_str) == Some("true"),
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
    for uv in 4..8 {
        mesh.uvs.push(
            read(uv)
                .unwrap_or_default()
                .iter()
                .map(|v| [v[0], v[1]])
                .collect(),
        );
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
        if c_verts.len() >= 3 {
            mesh.positions = c_verts
                .chunks_exact(3)
                .map(|c| [c[0], c[1], c[2]])
                .collect();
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
                    let needed = v_count * dim;
                    if offset + needed > c_uvs.len() {
                        break;
                    }
                    if ch < mesh.uvs.len() {
                        mesh.uvs[ch] = (0..v_count)
                            .map(|v| {
                                let p = offset + v * dim;
                                [c_uvs[p], if dim > 1 { c_uvs[p + 1] } else { 0.0 }]
                            })
                            .collect();
                    }
                    offset += needed;
                }
            } else {
                if c_uvs.len() >= v_count * 2 {
                    mesh.uvs[0] = (0..v_count)
                        .map(|v| [c_uvs[v * 2], c_uvs[v * 2 + 1]])
                        .collect();
                }
                if c_uvs.len() >= v_count * 4 {
                    let base = v_count * 2;
                    mesh.uvs[1] = (0..v_count)
                        .map(|v| [c_uvs[base + v * 2], c_uvs[base + v * 2 + 1]])
                        .collect();
                }
            }
        }
        let c_normals = unpack_float_vector(cm.get("m_Normals"))?;
        if c_normals.len() >= 2 {
            let n_signs = unpack_int_vector(cm.get("m_NormalSigns"))?;
            mesh.normals = c_normals
                .chunks_exact(2)
                .enumerate()
                .map(|(i, xy)| {
                    reconstruct_unit_vec(xy[0], xy[1], n_signs.get(i).copied().unwrap_or(1))
                })
                .collect();
        }
        let c_tangents = unpack_float_vector(cm.get("m_Tangents"))?;
        if c_tangents.len() >= 2 {
            let t_signs = unpack_int_vector(cm.get("m_TangentSigns"))?;
            mesh.tangents = c_tangents
                .chunks_exact(2)
                .enumerate()
                .map(|(i, xy)| {
                    let z_sign = t_signs.get(i * 2).copied().unwrap_or(1);
                    let w_sign = t_signs.get(i * 2 + 1).copied().unwrap_or(1);
                    let [x, y, z] = reconstruct_unit_vec(xy[0], xy[1], z_sign);
                    [x, y, z, if w_sign == 0 { -1.0 } else { 1.0 }]
                })
                .collect();
        }
        let c_colors = unpack_float_vector(cm.get("m_FloatColors"))?;
        if c_colors.len() >= 4 {
            mesh.colors = c_colors
                .chunks_exact(4)
                .map(|c| [c[0], c[1], c[2], c[3]])
                .collect();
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
    for sub in object
        .get("m_SubMeshes")
        .and_then(Value::as_seq)
        .unwrap_or_default()
    {
        mesh.submeshes.push([
            (int(sub, "firstByte") as usize / index_size) as i32,
            int(sub, "indexCount") as i32,
            int(sub, "baseVertex") as i32,
            int(sub, "topology") as i32,
        ]);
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
    const VERSION: u32 = 3;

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
}
