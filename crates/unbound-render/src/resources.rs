//! GPU copies of the protocol's meshes and textures.
use crate::protocol::{owned, texture_format};
use bytemuck::{Pod, Zeroable};
use std::collections::{BTreeSet, HashMap};
use std::sync::{Mutex, RwLock};

/// Compact split vertex streams stored in 4 contiguous 16-byte-aligned sections inside a single
/// mesh vertex buffer so depth-only, shadow, and motion-vector passes fetch only the attributes
/// their shaders actually read (`12 B/vert` for position-only instead of `120 B/vert`).
pub const VERTEX_STREAM_POS: u8 = 1 << 0;
pub const VERTEX_STREAM_UV0: u8 = 1 << 1;
pub const VERTEX_STREAM_NT: u8 = 1 << 2;
pub const VERTEX_STREAM_CUV: u8 = 1 << 3;
pub const VERTEX_STREAM_EXTRA: u8 = 1 << 4;
pub const VERTEX_STREAM_BASE_ALL: u8 =
    VERTEX_STREAM_POS | VERTEX_STREAM_UV0 | VERTEX_STREAM_NT | VERTEX_STREAM_CUV;

pub use crate::protocol::{
    ColorUv123Vertex, ExtraVertex, NormalTangentVertex, PositionVertex, Uv0Vertex, VertexSections,
};

pub const POS_VERTEX_ATTRIBUTES: [wgpu::VertexAttribute; 1] = wgpu::vertex_attr_array![
    0 => Float32x3,
];
pub const UV0_VERTEX_ATTRIBUTES: [wgpu::VertexAttribute; 1] = wgpu::vertex_attr_array![
    4 => Float32x4,
];
pub const NT_VERTEX_ATTRIBUTES: [wgpu::VertexAttribute; 2] = wgpu::vertex_attr_array![
    1 => Float32x3,
    2 => Float32x4,
];
pub const COLOR_UV123_VERTEX_ATTRIBUTES: [wgpu::VertexAttribute; 4] = wgpu::vertex_attr_array![
    3 => Float32x4,
    5 => Float32x4,
    6 => Float32x4,
    7 => Float32x4,
];

pub fn pos_vertex_layout() -> wgpu::VertexBufferLayout<'static> {
    wgpu::VertexBufferLayout {
        array_stride: size_of::<PositionVertex>() as u64,
        step_mode: wgpu::VertexStepMode::Vertex,
        attributes: &POS_VERTEX_ATTRIBUTES,
    }
}

pub fn uv0_vertex_layout() -> wgpu::VertexBufferLayout<'static> {
    wgpu::VertexBufferLayout {
        array_stride: size_of::<Uv0Vertex>() as u64,
        step_mode: wgpu::VertexStepMode::Vertex,
        attributes: &UV0_VERTEX_ATTRIBUTES,
    }
}

pub fn nt_vertex_layout() -> wgpu::VertexBufferLayout<'static> {
    wgpu::VertexBufferLayout {
        array_stride: size_of::<NormalTangentVertex>() as u64,
        step_mode: wgpu::VertexStepMode::Vertex,
        attributes: &NT_VERTEX_ATTRIBUTES,
    }
}

pub fn color_uv123_vertex_layout() -> wgpu::VertexBufferLayout<'static> {
    wgpu::VertexBufferLayout {
        array_stride: size_of::<ColorUv123Vertex>() as u64,
        step_mode: wgpu::VertexStepMode::Vertex,
        attributes: &COLOR_UV123_VERTEX_ATTRIBUTES,
    }
}

/// The one vertex layout every mesh is uploaded with (`VertexIn` in unity.wgsl).
#[repr(C)]
#[derive(Debug, Clone, Copy, Pod, Zeroable)]
pub struct Vertex {
    pub position: [f32; 3],
    pub normal: [f32; 3],
    pub tangent: [f32; 4],
    pub color: [f32; 4],
    pub uv: [[f32; 4]; 4],
}

pub const EXTRA_VERTEX_ATTRIBUTES: [wgpu::VertexAttribute; 4] = wgpu::vertex_attr_array![
    8 => Float32x4,
    9 => Float32x4,
    10 => Float32x4,
    11 => Float32x4,
];

pub fn extra_vertex_layout() -> wgpu::VertexBufferLayout<'static> {
    wgpu::VertexBufferLayout {
        array_stride: size_of::<ExtraVertex>() as u64,
        step_mode: wgpu::VertexStepMode::Vertex,
        attributes: &EXTRA_VERTEX_ATTRIBUTES,
    }
}

/// A mesh's channels 4..7, interleaved; none when it has none of them.
pub fn build_extra(mesh: &owned::Mesh) -> Option<Vec<ExtraVertex>> {
    if mesh.uv[4..].iter().all(Vec::is_empty) {
        return None;
    }
    let n = mesh.positions.len();
    let mut extra = vec![ExtraVertex::zeroed(); n];
    for (i, v) in extra.iter_mut().enumerate() {
        for (k, out) in v.uv.iter_mut().enumerate() {
            if let Some(u) = mesh.uv[4 + k].get(i) {
                *out = [u.x, u.y, u.z, u.w];
            }
        }
    }
    Some(extra)
}

/// Unity's `MeshTopology`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Topology {
    Triangles,
    Lines,
    LineStrip,
    Points,
}

impl Topology {
    pub fn wgpu(self) -> wgpu::PrimitiveTopology {
        match self {
            Topology::Triangles => wgpu::PrimitiveTopology::TriangleList,
            Topology::Lines => wgpu::PrimitiveTopology::LineList,
            Topology::LineStrip => wgpu::PrimitiveTopology::LineStrip,
            Topology::Points => wgpu::PrimitiveTopology::PointList,
        }
    }
}

#[derive(Debug, Clone, Copy)]
pub struct SubMesh {
    pub start: u32,
    pub count: u32,
    /// Raw 4-vertex quad indices appended after the triangulated index stream for `MeshTopology.Quads`
    /// submeshes, used when a 4-control-point tessellation shader draws the submesh as patches.
    pub quad_start: u32,
    pub quad_count: u32,
    pub base_vertex: i32,
    pub topology: Topology,
}

pub struct GpuMesh {
    pub vertex: wgpu::Buffer,
    /// Section offsets of the 4 split SoA attribute streams inside `vertex`.
    pub sections: VertexSections,
    /// Channels 4..7 (`ExtraVertex`), when the mesh has them.
    pub extra: Option<wgpu::Buffer>,
    pub index: wgpu::Buffer,
    pub submeshes: Vec<SubMesh>,
    /// True when every vertex position is `(0, 0, 0)` (e.g. procedural stand-in meshes used by
    /// `CommandBuffer.DrawProcedural` / URP `Blitter`, which generate clip positions from
    /// `SV_VertexID`).
    pub all_positions_zero: bool,
}

/// Packs a mesh's vertices into 4 contiguous SoA attribute sections inside `out_bytes`
/// (`Position`, `Uv0`, `NormalTangent`, `ColorUv123`) and rewrites its submeshes' indices.
/// Packs `positions` into Section 0 (`PositionVertex`, 12 B/vert) of `out`.
pub fn write_positions_section(positions: &[crate::protocol::Vector3], out: &mut [u8]) {
    const _: () = assert!(size_of::<crate::protocol::Vector3>() == size_of::<PositionVertex>());
    const _: () = assert!(align_of::<crate::protocol::Vector3>() == align_of::<PositionVertex>());
    // SAFETY: `Vector3` is `#[repr(C)] { x: f32, y: f32, z: f32 }`, layout-identical to `PositionVertex`.
    let src_bytes: &[u8] = unsafe {
        std::slice::from_raw_parts(
            positions.as_ptr().cast::<u8>(),
            std::mem::size_of_val(positions),
        )
    };
    out[..src_bytes.len()].copy_from_slice(src_bytes);
}

/// Packs raw `normals` and `tangents` into Section 2 (`NormalTangentVertex`, 28 B/vert) of `out`.
pub fn write_normal_tangent_section_raw(
    n: usize,
    normals: &[[f32; 3]],
    tangents: &[[f32; 4]],
    out: &mut [u8],
) {
    let nt_dst: &mut [NormalTangentVertex] = bytemuck::cast_slice_mut(out);
    if normals.len() >= n && tangents.len() >= n {
        for ((dst, nm), tg) in nt_dst.iter_mut().zip(normals).zip(tangents) {
            dst.normal = *nm;
            dst.tangent = *tg;
        }
    } else {
        for (i, dst) in nt_dst.iter_mut().enumerate() {
            dst.normal = normals.get(i).copied().unwrap_or([0.0, 0.0, -1.0]);
            dst.tangent = tangents.get(i).copied().unwrap_or([1.0, 0.0, 0.0, 1.0]);
        }
    }
}

/// Packs `normals` and `tangents` into Section 2 (`NormalTangentVertex`, 28 B/vert) of `out`.
pub fn write_normal_tangent_section(
    n: usize,
    normals: &[crate::protocol::Vector3],
    tangents: &[crate::protocol::Vector4],
    out: &mut [u8],
) {
    const _: () = assert!(size_of::<crate::protocol::Vector3>() == size_of::<[f32; 3]>());
    const _: () = assert!(align_of::<crate::protocol::Vector3>() == align_of::<[f32; 3]>());
    const _: () = assert!(size_of::<crate::protocol::Vector4>() == size_of::<[f32; 4]>());
    const _: () = assert!(align_of::<crate::protocol::Vector4>() == align_of::<[f32; 4]>());
    // SAFETY: `Vector3`/`Vector4` are `#[repr(C)]` f32 tuples layout-identical to `[f32; 3]`/`[f32; 4]`.
    let raw_normals: &[[f32; 3]] =
        unsafe { std::slice::from_raw_parts(normals.as_ptr().cast::<[f32; 3]>(), normals.len()) };
    let raw_tangents: &[[f32; 4]] =
        unsafe { std::slice::from_raw_parts(tangents.as_ptr().cast::<[f32; 4]>(), tangents.len()) };
    write_normal_tangent_section_raw(n, raw_normals, raw_tangents, out);
}

/// Packs `mesh`'s 4 split SoA attribute sections (`Position`, `Uv0`, `NormalTangent`,
/// `ColorUv123`) directly into `out_bytes[..sections.total_bytes]`.
/// Callers can point `out_bytes` straight at a `mapped_at_creation` `wgpu::Buffer` slice to
/// avoid an intermediate scratch buffer and full-mesh copy.
pub fn write_mesh_soa_into(mesh: &owned::Mesh, sections: VertexSections, out_bytes: &mut [u8]) {
    let n = mesh.positions.len();
    let total = sections.total_bytes as usize;
    let out_bytes = &mut out_bytes[..total];

    let sources: [Option<usize>; 4] =
        std::array::from_fn(|channel| (0..=channel).rev().find(|&c| !mesh.uv[c].is_empty()));

    if n == 0 {
        out_bytes.fill(0);
        return;
    }

    // Section 0: Position (12 B/vert)
    let pos_bytes = n * size_of::<PositionVertex>();
    write_positions_section(&mesh.positions, &mut out_bytes[..pos_bytes]);
    let uv0_start = sections.uv0_offset as usize;
    out_bytes[pos_bytes..uv0_start].fill(0);

    // Section 1: UV0 (16 B/vert)
    let nt_start = sections.nt_offset as usize;
    if let Some(src_ch) = sources[0] {
        const _: () = assert!(size_of::<crate::protocol::Vector4>() == size_of::<Uv0Vertex>());
        const _: () = assert!(align_of::<crate::protocol::Vector4>() == align_of::<Uv0Vertex>());
        let src = &mesh.uv[src_ch];
        let uv0_end = uv0_start + n * size_of::<Uv0Vertex>();
        let copy_n = src.len().min(n);
        let copy_bytes = copy_n * size_of::<Uv0Vertex>();
        // SAFETY: `Vector4` is `#[repr(C)] { x, y, z, w: f32 }`, layout-identical to `Uv0Vertex`.
        let src_bytes: &[u8] =
            unsafe { std::slice::from_raw_parts(src.as_ptr().cast::<u8>(), copy_bytes) };
        out_bytes[uv0_start..uv0_start + copy_bytes].copy_from_slice(src_bytes);
        if copy_n < n {
            out_bytes[uv0_start + copy_bytes..uv0_end].fill(0);
        }
        out_bytes[uv0_end..nt_start].fill(0);
    } else {
        out_bytes[uv0_start..nt_start].fill(0);
    }

    // Section 2: Normal + Tangent (28 B/vert)
    let nt_end = nt_start + n * size_of::<NormalTangentVertex>();
    write_normal_tangent_section(
        n,
        &mesh.normals,
        &mesh.tangents,
        &mut out_bytes[nt_start..nt_end],
    );
    let cuv_start = sections.cuv_offset as usize;
    out_bytes[nt_end..cuv_start].fill(0);

    // Section 3: Color + UV1..3 (64 B/vert)
    let cuv_end = cuv_start + n * size_of::<ColorUv123Vertex>();
    let cuv_dst: &mut [ColorUv123Vertex] =
        bytemuck::cast_slice_mut(&mut out_bytes[cuv_start..cuv_end]);
    let has_colors = !mesh.colors.is_empty();
    let any_uv123 = sources[1].is_some() || sources[2].is_some() || sources[3].is_some();
    if !has_colors && !any_uv123 {
        let default_v = ColorUv123Vertex {
            color: [1.0; 4],
            uv123: [[0.0; 4]; 3],
        };
        cuv_dst.fill(default_v);
    } else if has_colors && !any_uv123 && mesh.colors.len() >= n {
        for (dst, c) in cuv_dst.iter_mut().zip(&mesh.colors) {
            dst.color = [c.x, c.y, c.z, c.w];
            dst.uv123 = [[0.0; 4]; 3];
        }
    } else {
        for (i, dst) in cuv_dst.iter_mut().enumerate() {
            dst.color = mesh
                .colors
                .get(i)
                .map_or([1.0; 4], |c| [c.x, c.y, c.z, c.w]);
            for (k, out) in dst.uv123.iter_mut().enumerate() {
                *out = sources[k + 1]
                    .and_then(|source| mesh.uv[source].get(i))
                    .map_or([0.0; 4], |v| [v.x, v.y, v.z, v.w]);
            }
        }
    }
    out_bytes[cuv_end..total].fill(0);
}

/// Streams `mesh`'s 4 split SoA attribute sections directly into a `mapped_at_creation`
/// `wgpu::WriteOnly` GPU buffer view:
/// - `positions` and `uv0` copy straight from `owned::Mesh` with zero intermediate buffer;
/// - `NormalTangent` and `ColorUv123` pack through small L1-resident stack strips so every write
///   into write-combined GPU memory is a sequential vectorized `memcpy` with zero heap allocation.
pub fn write_mesh_soa_to_mapped(
    mesh: &owned::Mesh,
    sections: VertexSections,
    mut dst: wgpu::WriteOnly<'_, [u8]>,
) {
    let n = mesh.positions.len();
    let total = sections.total_bytes as usize;
    if n == 0 {
        dst.slice(..total).fill(0);
        return;
    }

    let sources: [Option<usize>; 4] =
        std::array::from_fn(|channel| (0..=channel).rev().find(|&c| !mesh.uv[c].is_empty()));

    // Section 0: Position (12 B/vert) — zero-copy straight from `mesh.positions`.
    const _: () = assert!(size_of::<crate::protocol::Vector3>() == size_of::<PositionVertex>());
    const _: () = assert!(align_of::<crate::protocol::Vector3>() == align_of::<PositionVertex>());
    let pos_bytes = n * size_of::<PositionVertex>();
    // SAFETY: `Vector3` is `#[repr(C)] { x, y, z: f32 }`, layout-identical to `PositionVertex`.
    let pos_src: &[u8] =
        unsafe { std::slice::from_raw_parts(mesh.positions.as_ptr().cast::<u8>(), pos_bytes) };
    dst.slice(..pos_bytes).copy_from_slice(pos_src);
    let uv0_start = sections.uv0_offset as usize;
    if uv0_start > pos_bytes {
        dst.slice(pos_bytes..uv0_start).fill(0);
    }

    // Section 1: UV0 (16 B/vert) — zero-copy straight from `mesh.uv[src_ch]`.
    let nt_start = sections.nt_offset as usize;
    if let Some(src_ch) = sources[0] {
        const _: () = assert!(size_of::<crate::protocol::Vector4>() == size_of::<Uv0Vertex>());
        const _: () = assert!(align_of::<crate::protocol::Vector4>() == align_of::<Uv0Vertex>());
        let src = &mesh.uv[src_ch];
        let uv0_end = uv0_start + n * size_of::<Uv0Vertex>();
        let copy_n = src.len().min(n);
        let copy_bytes = copy_n * size_of::<Uv0Vertex>();
        // SAFETY: `Vector4` is `#[repr(C)] { x, y, z, w: f32 }`, layout-identical to `Uv0Vertex`.
        let uv_src: &[u8] =
            unsafe { std::slice::from_raw_parts(src.as_ptr().cast::<u8>(), copy_bytes) };
        dst.slice(uv0_start..uv0_start + copy_bytes)
            .copy_from_slice(uv_src);
        if uv0_start + copy_bytes < nt_start {
            dst.slice(uv0_start + copy_bytes..nt_start).fill(0);
        }
        let _ = uv0_end;
    } else if nt_start > uv0_start {
        dst.slice(uv0_start..nt_start).fill(0);
    }

    // Section 2: Normal + Tangent (28 B/vert) — packed in L1-resident strips.
    const NT_STRIP_VERTS: usize = 512; // 512 * 28 = 14 KiB
    let mut nt_strip = [NormalTangentVertex {
        normal: [0.0, 0.0, -1.0],
        tangent: [1.0, 0.0, 0.0, 1.0],
    }; NT_STRIP_VERTS];
    let mut off = nt_start;
    let mut v_idx = 0usize;
    let fast_nt = mesh.normals.len() >= n && mesh.tangents.len() >= n;
    while v_idx < n {
        let count = (n - v_idx).min(NT_STRIP_VERTS);
        let strip = &mut nt_strip[..count];
        if fast_nt {
            for ((out, nm), tg) in strip
                .iter_mut()
                .zip(&mesh.normals[v_idx..v_idx + count])
                .zip(&mesh.tangents[v_idx..v_idx + count])
            {
                out.normal = [nm.x, nm.y, nm.z];
                out.tangent = [tg.x, tg.y, tg.z, tg.w];
            }
        } else {
            for (k, out) in strip.iter_mut().enumerate() {
                let i = v_idx + k;
                out.normal = mesh
                    .normals
                    .get(i)
                    .map_or([0.0, 0.0, -1.0], |nm| [nm.x, nm.y, nm.z]);
                out.tangent = mesh
                    .tangents
                    .get(i)
                    .map_or([1.0, 0.0, 0.0, 1.0], |tg| [tg.x, tg.y, tg.z, tg.w]);
            }
        }
        let bytes: &[u8] = bytemuck::cast_slice(strip);
        dst.slice(off..off + bytes.len()).copy_from_slice(bytes);
        off += bytes.len();
        v_idx += count;
    }
    let cuv_start = sections.cuv_offset as usize;
    if cuv_start > off {
        dst.slice(off..cuv_start).fill(0);
    }

    // Section 3: Color + UV1..3 (64 B/vert) — packed in L1-resident strips.
    const CUV_STRIP_VERTS: usize = 256; // 256 * 64 = 16 KiB
    let default_cuv = ColorUv123Vertex {
        color: [1.0; 4],
        uv123: [[0.0; 4]; 3],
    };
    let mut cuv_strip = [default_cuv; CUV_STRIP_VERTS];
    let has_colors = !mesh.colors.is_empty();
    let any_uv123 = sources[1].is_some() || sources[2].is_some() || sources[3].is_some();
    off = cuv_start;
    v_idx = 0;
    if !has_colors && !any_uv123 {
        let strip_bytes: &[u8] = bytemuck::cast_slice(&cuv_strip);
        while v_idx < n {
            let count = (n - v_idx).min(CUV_STRIP_VERTS);
            let byte_len = count * size_of::<ColorUv123Vertex>();
            dst.slice(off..off + byte_len)
                .copy_from_slice(&strip_bytes[..byte_len]);
            off += byte_len;
            v_idx += count;
        }
    } else if has_colors && !any_uv123 && mesh.colors.len() >= n {
        while v_idx < n {
            let count = (n - v_idx).min(CUV_STRIP_VERTS);
            let strip = &mut cuv_strip[..count];
            for (out, c) in strip.iter_mut().zip(&mesh.colors[v_idx..v_idx + count]) {
                out.color = [c.x, c.y, c.z, c.w];
                out.uv123 = [[0.0; 4]; 3];
            }
            let bytes: &[u8] = bytemuck::cast_slice(strip);
            dst.slice(off..off + bytes.len()).copy_from_slice(bytes);
            off += bytes.len();
            v_idx += count;
        }
    } else {
        while v_idx < n {
            let count = (n - v_idx).min(CUV_STRIP_VERTS);
            let strip = &mut cuv_strip[..count];
            for (k, out) in strip.iter_mut().enumerate() {
                let i = v_idx + k;
                out.color = mesh
                    .colors
                    .get(i)
                    .map_or([1.0; 4], |c| [c.x, c.y, c.z, c.w]);
                for (u_idx, uv_out) in out.uv123.iter_mut().enumerate() {
                    *uv_out = sources[u_idx + 1]
                        .and_then(|source| mesh.uv[source].get(i))
                        .map_or([0.0; 4], |v| [v.x, v.y, v.z, v.w]);
                }
            }
            let bytes: &[u8] = bytemuck::cast_slice(strip);
            dst.slice(off..off + bytes.len()).copy_from_slice(bytes);
            off += bytes.len();
            v_idx += count;
        }
    }
    if total > off {
        dst.slice(off..total).fill(0);
    }
}

pub fn build_mesh_soa(
    mesh: &owned::Mesh,
    out_bytes: &mut Vec<u8>,
) -> (VertexSections, Vec<u32>, Vec<SubMesh>) {
    let n = mesh.positions.len();
    let sections = VertexSections::of(n as u32);
    let total = sections.total_bytes as usize;
    if out_bytes.len() < total {
        out_bytes.resize(total, 0);
    } else {
        out_bytes.truncate(total);
    }
    write_mesh_soa_into(mesh, sections, out_bytes);
    let (indices, submeshes) = build_mesh_indices_cow(mesh);
    (sections, indices.into_owned(), submeshes)
}

/// Builds submesh descriptors and returns the index stream, borrowing `mesh.indices` directly
/// without allocating or copying whenever all submeshes are contiguous non-quad slices from 0.
pub fn build_mesh_indices_cow(mesh: &owned::Mesh) -> (std::borrow::Cow<'_, [u32]>, Vec<SubMesh>) {
    let all;
    let packets: &[crate::protocol::SubMeshPacket] = if mesh.submeshes.is_empty() {
        all = [crate::protocol::SubMeshPacket {
            index_start: 0,
            index_count: mesh.indices.len() as i32,
            topology: 0,
            base_vertex: 0,
        }];
        &all
    } else {
        &mesh.submeshes
    };

    // Fast path: every submesh is non-quad and maps a contiguous prefix of `mesh.indices`.
    let mut cursor = 0usize;
    let mut contiguous = true;
    for sm in packets {
        if sm.topology == MESH_TOPOLOGY_QUADS {
            contiguous = false;
            break;
        }
        let start = sm.index_start.max(0) as usize;
        let end = (start + sm.index_count.max(0) as usize).min(mesh.indices.len());
        let clamped_start = start.min(end);
        let len = end - clamped_start;
        if len > 0 && clamped_start != cursor {
            contiguous = false;
            break;
        }
        cursor += len;
    }
    if contiguous {
        let mut submeshes = Vec::with_capacity(packets.len());
        let mut first = 0u32;
        for sm in packets {
            let start = sm.index_start.max(0) as usize;
            let end = (start + sm.index_count.max(0) as usize).min(mesh.indices.len());
            let count = (end - start.min(end)) as u32;
            let topology = match sm.topology {
                3 => Topology::Lines,
                4 => Topology::LineStrip,
                5 => Topology::Points,
                _ => Topology::Triangles,
            };
            submeshes.push(SubMesh {
                start: first,
                count,
                quad_start: 0,
                quad_count: 0,
                base_vertex: sm.base_vertex,
                topology,
            });
            first += count;
        }
        return (
            std::borrow::Cow::Borrowed(&mesh.indices[..cursor]),
            submeshes,
        );
    }

    let mut indices = Vec::with_capacity(mesh.indices.len());
    let mut submeshes = Vec::with_capacity(packets.len());
    let mut pending_quads: Vec<(usize, usize, usize)> = Vec::new();
    for (sub_index, sm) in packets.iter().enumerate() {
        let start = sm.index_start.max(0) as usize;
        let end = (start + sm.index_count.max(0) as usize).min(mesh.indices.len());
        let source = &mesh.indices[start.min(end)..end];
        let first = indices.len() as u32;
        // Unity's MeshTopology: 0 triangles, 2 quads, 3 lines, 4 line strip, 5 points.
        let topology = match sm.topology {
            3 => Topology::Lines,
            4 => Topology::LineStrip,
            5 => Topology::Points,
            _ => Topology::Triangles,
        };
        if sm.topology == MESH_TOPOLOGY_QUADS {
            let quads = source.as_chunks::<4>().0;
            for quad in quads {
                indices.extend_from_slice(&[quad[0], quad[1], quad[2], quad[0], quad[2], quad[3]]);
            }
            if !quads.is_empty() {
                pending_quads.push((sub_index, start.min(end), quads.len() * 4));
            }
        } else {
            indices.extend_from_slice(source);
        }
        submeshes.push(SubMesh {
            start: first,
            count: indices.len() as u32 - first,
            quad_start: 0,
            quad_count: 0,
            base_vertex: sm.base_vertex,
            topology,
        });
    }
    for (sub_index, src_start, len) in pending_quads {
        let q_start = indices.len() as u32;
        indices.extend_from_slice(&mesh.indices[src_start..src_start + len]);
        submeshes[sub_index].quad_start = q_start;
        submeshes[sub_index].quad_count = len as u32;
    }
    (std::borrow::Cow::Owned(indices), submeshes)
}

/// `MeshTopology.Quads`: drawn as two triangles per quad.
const MESH_TOPOLOGY_QUADS: i32 = 2;

/// Byte capacity for a GPU buffer upload: allocates the exact 4-byte-aligned size (minimum 16)
/// on initial creation so static assets do not pay power-of-two slack, and rounds up to the next
/// power of two only when growing an existing dynamic buffer.
pub(crate) fn buffer_alloc_size(data_len: usize, growing: bool) -> u64 {
    let size = (data_len as u64).max(16).next_multiple_of(4);
    if growing {
        size.next_power_of_two()
    } else {
        size
    }
}

/// Grows or reuses a buffer for `data`.
pub fn write_buffer(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    existing: Option<wgpu::Buffer>,
    data: &[u8],
    usage: wgpu::BufferUsages,
    label: &str,
) -> wgpu::Buffer {
    let size = buffer_alloc_size(data.len(), false);
    let buffer = match existing {
        Some(b) if b.size() >= size => b,
        other => device.create_buffer(&wgpu::BufferDescriptor {
            label: Some(label),
            size: buffer_alloc_size(data.len(), other.is_some()),
            usage: usage | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        }),
    };
    if !data.is_empty() {
        if data.len().is_multiple_of(4) {
            queue.write_buffer(&buffer, 0, data);
        } else {
            let mut padded = data.to_vec();
            padded.resize(data.len().next_multiple_of(4), 0);
            queue.write_buffer(&buffer, 0, &padded);
        }
    }
    buffer
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct SamplerKey {
    pub filter: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    /// Along W (a Texture3D's depth); the default samplers repeat there.
    pub wrap_w: i32,
    pub aniso: i32,
    /// A comparison function (Unity's CompareFunction; 0: none), or STORED_DEPTH.
    pub compare: i32,
    /// Native sampler LOD bias, as bits so cache identity includes its exact value.
    pub lod_bias_bits: u32,
    /// A measured external cube sampler reads level zero without restricting image queries.
    pub base_level_only: bool,
}

impl SamplerKey {
    /// The bilinear, clamped state of samplers that are no texture's (Unity's grab textures and
    /// render targets' defaults).
    pub const LINEAR_CLAMP: SamplerKey = SamplerKey {
        filter: 1,
        wrap_u: 1,
        wrap_v: 1,
        wrap_w: 0,
        aniso: 1,
        compare: 0,
        lod_bias_bits: 0,
        base_level_only: false,
    };

    /// The state an inline sampler's name spells: its filter, its wrap mode along each axis
    /// and its anisotropic level.
    pub fn inline(state: unbound_shaders::InlineSampler) -> SamplerKey {
        let [wrap_u, wrap_v, wrap_w] = state.wrap;
        SamplerKey {
            filter: state.filter,
            wrap_u,
            wrap_v,
            wrap_w,
            aniso: state.aniso,
            ..SamplerKey::LINEAR_CLAMP
        }
    }
}

/// Internal sampler mode: a shader declares a comparison while native texture state reads depth.
pub const STORED_DEPTH: i32 = -1;

/// PCI vendor ID of NVIDIA.
const NVIDIA_VENDOR_ID: u32 = 0x10de;

/// Whether the device reads stored depth through a declared comparison binding: the native
/// sampler opt-in vendor/wgpu-sampler accepts on NVIDIA OpenGL and Vulkan alone (its
/// `native-depth-state.patch`, whose Core validation this mirrors: change both together), where
/// it was measured. On Metal a comparison binding always compares, matching the Unity 6000.0.71f1
/// macOS Editor (`tests/projects/shadowsampling/Reference/unity-6000.0.71f1/metal.jsonl`); on
/// other unmeasured drivers it also compares instead of making a sampler the device refuses.
pub fn stored_depth_reads(info: &wgpu::AdapterInfo) -> bool {
    info.vendor == NVIDIA_VENDOR_ID
        && matches!(info.backend, wgpu::Backend::Gl | wgpu::Backend::Vulkan)
}

/// Whether comparing through a declared comparison binding when texture state disables comparison
/// is an unmeasured fallback that should warn once. NVIDIA OpenGL Core and Vulkan read stored
/// depth; Metal compares as the Unity 6000.0.71f1 macOS Editor does
/// (`tests/projects/shadowsampling/Reference/unity-6000.0.71f1/metal.jsonl`).
pub fn warns_stored_depth_fallback(info: &wgpu::AdapterInfo) -> bool {
    !stored_depth_reads(info) && info.backend != wgpu::Backend::Metal
}

/// What an unmeasured device without stored-depth reads ([`warns_stored_depth_fallback`]) does
/// instead, warned once.
pub fn stored_depth_warning() -> String {
    "a shader samples a depth texture through a comparison sampler while the texture turns \
     comparison off (RenderTexture.depthCompareMode / shadowSamplingMode): this device compares \
     instead of reading stored depth (stored-depth reads measured only on NVIDIA OpenGL Core and \
     Vulkan; Metal compares as in the macOS Editor)"
        .to_string()
}

/// Texture-owned state controls graphics comparisons; measured OpenGL compute state remains separate.
pub fn depth_comparison_mode(state: Option<bool>, inline: bool, texture_state: bool) -> i32 {
    if state == Some(false) && !inline && texture_state {
        STORED_DEPTH
    } else {
        4
    }
}

/// Shadow comparison function for a sampler key on the active graphics device.
/// On Unity 6000.0 reversed-Z Vulkan, comparison samplers (both graphics and compute) use strict
/// `Greater` rather than `GreaterEqual`, whereas OpenGL Core uses `LessEqual` and Metal reversed-Z
/// uses `GreaterEqual` (matches the Unity 6000.0.71f1 Editor on Linux OpenGL Core, Linux Vulkan,
/// and macOS arm64 Metal, tests/projects/lighting `shadow_compare_eq`). Unmeasured release
/// families keep `mirror_compare` (`GreaterEqual` when reversed-Z).
pub fn sampler_compare_function(
    compare: i32,
    reversed_z: bool,
    vulkan_strict_greater: bool,
) -> Option<wgpu::CompareFunction> {
    compare_function(if compare == STORED_DEPTH {
        4
    } else if reversed_z {
        if compare == 4 && vulkan_strict_greater {
            5
        } else {
            i32::from(super::device::mirror_compare(compare as u8))
        }
    } else {
        compare
    })
}

/// A sampler of the key's state. A comparison compares in the device's depth direction: Unity
/// mirrors the (shadow) compare function with a reversed depth buffer.
pub fn create_sampler(
    device: &wgpu::Device,
    key: SamplerKey,
    reversed_z: bool,
    vulkan_strict_greater: bool,
) -> wgpu::Sampler {
    let wrap = |w: i32| match w {
        1 => wgpu::AddressMode::ClampToEdge,
        2 | 3 => wgpu::AddressMode::MirrorRepeat,
        _ => wgpu::AddressMode::Repeat,
    };
    let (mag, mip) = match key.filter {
        0 => (wgpu::FilterMode::Nearest, wgpu::MipmapFilterMode::Nearest),
        1 => (wgpu::FilterMode::Linear, wgpu::MipmapFilterMode::Nearest),
        _ => (wgpu::FilterMode::Linear, wgpu::MipmapFilterMode::Linear),
    };
    let aniso = if key.filter >= 1 {
        key.aniso.clamp(1, 16) as u16
    } else {
        1
    };
    let native_nearest = aniso > 1
        && mip == wgpu::MipmapFilterMode::Nearest
        && device.native_sampler_anisotropic_nearest_mip();
    // Vulkan, desktop OpenGL, and Metal preserve Unity's bilinear nearest-mip choice with
    // anisotropy (matches Unity 6000.0.71f1, tests/projects/samplerbias and terraininstanced).
    // Keep the linear-mip fallback on backends where that native opt-in is unsupported.
    let mip = if aniso > 1 && !native_nearest {
        wgpu::MipmapFilterMode::Linear
    } else {
        mip
    };
    let mut descriptor = wgpu::SamplerDescriptor {
        label: Some("unbound texture sampler"),
        address_mode_u: wrap(key.wrap_u),
        address_mode_v: wrap(key.wrap_v),
        address_mode_w: wrap(key.wrap_w),
        mag_filter: mag,
        min_filter: mag,
        mipmap_filter: mip,
        anisotropy_clamp: aniso,
        compare: sampler_compare_function(key.compare, reversed_z, vulkan_strict_greater),
        ..Default::default()
    };
    if key.base_level_only {
        descriptor.lod_max_clamp = 0.0;
    }
    let bias = f32::from_bits(key.lod_bias_bits);
    let native_mirror_clamp = device.native_sampler_mirror_clamp() == Some(true);
    let mirror_once = [key.wrap_u, key.wrap_v, key.wrap_w].contains(&3);
    if mirror_once && !native_mirror_clamp {
        static WARNED: std::sync::Once = std::sync::Once::new();
        WARNED.call_once(|| {
            tracing::warn!(
                "Unbound: TextureWrapMode.MirrorOnce samples as Mirror: this graphics device offers no mirror-clamp-to-edge addressing"
            )
        });
    }
    let mirror_clamp =
        [key.wrap_u, key.wrap_v, key.wrap_w].map(|mode| mode == 3 && native_mirror_clamp);
    if bias == 0.0
        && !native_nearest
        && !mirror_clamp.contains(&true)
        && key.compare != STORED_DEPTH
    {
        device.create_sampler(&descriptor)
    } else {
        device
            .create_sampler_with_texture_comparison(
                &descriptor,
                bias,
                mirror_clamp,
                key.compare == STORED_DEPTH,
            )
            .expect("the texture's native sampler options require a supported graphics device")
    }
}

/// Unity's CompareFunction (0 disabled) as wgpu's.
pub fn compare_function(f: i32) -> Option<wgpu::CompareFunction> {
    Some(match f {
        1 => wgpu::CompareFunction::Never,
        2 => wgpu::CompareFunction::Less,
        3 => wgpu::CompareFunction::Equal,
        4 => wgpu::CompareFunction::LessEqual,
        5 => wgpu::CompareFunction::Greater,
        6 => wgpu::CompareFunction::NotEqual,
        7 => wgpu::CompareFunction::GreaterEqual,
        8 => wgpu::CompareFunction::Always,
        _ => return None,
    })
}

/// Whether a depth copy a draw samples outside a comparison holds the depth in red, green and
/// blue (alpha 1) rather than in red alone: what sampling a depth texture reads on the run's
/// graphics device (`GraphicsDevice::depth_sample_fills_color`). The copy's own channels give
/// it, since wgpu views have no channel swizzle.
pub fn depth_copy_fills_color() -> bool {
    unbound_graphics::current_device().depth_sample_fills_color()
}

/// Whether a depth copy has the four channels of a [`depth_copy_fills_color`] copy.
pub fn filled_depth_copy(format: wgpu::TextureFormat) -> bool {
    matches!(
        format,
        wgpu::TextureFormat::Rgba32Float
            | wgpu::TextureFormat::Rgba16Float
            | wgpu::TextureFormat::Rgba16Unorm
    )
}

/// The format of a depth-only render target's depth copy: filterable 32-bit floats where the
/// device filters them, else half floats; four channels when `filled`.
pub fn float_depth_copy_format(device: &wgpu::Device, filled: bool) -> wgpu::TextureFormat {
    use wgpu::TextureFormat as F;
    let full = device
        .features()
        .contains(wgpu::Features::FLOAT32_FILTERABLE);
    match (full, filled) {
        (true, false) => F::R32Float,
        (false, false) => F::R16Float,
        (true, true) => F::Rgba32Float,
        (false, true) => F::Rgba16Float,
    }
}

/// The normalized 16-bit format of a D16 depth copy (four channels when `filled`) and what the
/// device can do with it.
pub fn normalized_depth_copy_format(
    filled: bool,
) -> (wgpu::TextureFormat, Option<wgpu::TextureFormatFeatures>) {
    let caps = norm_format_caps();
    if filled {
        (wgpu::TextureFormat::Rgba16Unorm, caps.rgba16)
    } else {
        (wgpu::TextureFormat::R16Unorm, caps.r16)
    }
}

/// A filterable color copy of a depth buffer: normalized 16-bit storage for D16 where supported,
/// otherwise the device's float copy format; four channels when `filled`.
pub fn depth_copy_view(
    device: &wgpu::Device,
    width: u32,
    height: u32,
    depth_format: wgpu::TextureFormat,
    filled: bool,
) -> wgpu::TextureView {
    // Normalized 16-bit filtering retains the depth format's interpolation precision.
    // Measured on Unity 6000.0.71f1 OpenGL Core and Vulkan, NVIDIA: samplerstates D16Filter.*.
    let (normalized_format, normalized_caps) = normalized_depth_copy_format(filled);
    let normalized = depth_format == wgpu::TextureFormat::Depth16Unorm
        && normalized_caps.is_some_and(|caps| {
            caps.allowed_usages.contains(
                wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::TEXTURE_BINDING,
            ) && caps
                .flags
                .contains(wgpu::TextureFormatFeatureFlags::FILTERABLE)
        })
        && device
            .features()
            .contains(wgpu::Features::TEXTURE_FORMAT_16BIT_NORM);
    let format = if normalized {
        normalized_format
    } else {
        float_depth_copy_format(device, filled)
    };
    if depth_format == wgpu::TextureFormat::Depth16Unorm && !normalized {
        tracing::warn!(
            "D16 sampled depth uses a float copy: the device cannot filter a normalized 16-bit render target"
        );
    }
    device
        .create_texture(&wgpu::TextureDescriptor {
            label: Some("unbound render texture depth copy"),
            size: wgpu::Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::TEXTURE_BINDING,
            view_formats: &[],
        })
        .create_view(&wgpu::TextureViewDescriptor::default())
}

/// `UnityEngine.Rendering.TextureDimension.Tex2DArray` in the texture packet.
pub const TEX2D_ARRAY: i32 = 5;

/// A texture packet's depth storage. The managed compatibility profile chooses the requested
/// format; packet tags preserve depth-only and stencil storage.
/// Depth texture usage flags: single-sample depth targets allow whole-subresource copies
/// (`Graphics.CopyTexture` / `CommandBuffer.CopyTexture`, tests/projects/depthrt); multisampled
/// ones are read by the depth copy only.
pub(crate) fn depth_texture_usage(samples: u32) -> wgpu::TextureUsages {
    let base = wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::TEXTURE_BINDING;
    if samples == 1 {
        base | wgpu::TextureUsages::COPY_SRC | wgpu::TextureUsages::COPY_DST
    } else {
        base
    }
}

pub fn depth_format(device: &wgpu::Device, bits: i32) -> wgpu::TextureFormat {
    use crate::protocol::{DEPTH24_BITS, DEPTH32_STENCIL_BITS};
    match bits {
        16 => wgpu::TextureFormat::Depth16Unorm,
        DEPTH24_BITS => wgpu::TextureFormat::Depth24Plus,
        32 => wgpu::TextureFormat::Depth32Float,
        DEPTH32_STENCIL_BITS
            if device
                .features()
                .contains(wgpu::Features::DEPTH32FLOAT_STENCIL8) =>
        {
            wgpu::TextureFormat::Depth32FloatStencil8
        }
        DEPTH32_STENCIL_BITS => {
            static WARNED: std::sync::Once = std::sync::Once::new();
            WARNED.call_once(|| tracing::warn!("32-bit depth with stencil uses 24-bit storage: this device lacks DEPTH32FLOAT_STENCIL8"));
            wgpu::TextureFormat::Depth24PlusStencil8
        }
        _ => wgpu::TextureFormat::Depth24PlusStencil8,
    }
}

pub struct NativeDepthResolve {
    pub view: wgpu::TextureView,
    pub sample: wgpu::TextureView,
    pub group: Option<wgpu::BindGroup>,
}

pub struct GpuTexture {
    pub texture: wgpu::Texture,
    /// Raw view (gamma projects; data textures).
    pub view: wgpu::TextureView,
    /// sRGB view of color textures, sampled in linear projects.
    pub srgb_view: Option<wgpu::TextureView>,
    pub sampler_key: SamplerKey,
    pub depth: Option<wgpu::TextureView>,
    /// The depth buffer's depth, for shaders that sample it.
    pub depth_sample: Option<wgpu::TextureView>,
    /// A render target's depth in a filterable color texture, copied after the passes that draw into
    /// it: what sampling a depth-format target outside a depth slot reads (Unity's depth textures
    /// read as their depth), and what its depth element reads
    /// (`render_protocol::handle::DEPTH_ELEMENT`); made the first time a draw or dispatch samples
    /// Color copy of a depth texture when shaders sample it outside depth/comparison slots
    /// (`fill_depth_copy` / `depth_element_view`).
    pub depth_copy: Option<wgpu::TextureView>,
    /// True when the texture's hardware depth buffer has been written or cleared since the last
    /// `Op::DepthCopy` into `depth_copy`, so the next float reader must update `depth_copy` first.
    pub depth_copy_dirty: bool,
    /// A multisampled target's depth buffer, as the depth copy reads it.
    pub depth_msaa: Option<wgpu::TextureView>,
    /// A render target's depth buffer (its layers' views are made as they are drawn into).
    pub depth_texture: Option<wgpu::Texture>,
    /// A render target's multisampled color (raw and sRGB views) that passes resolve into the
    /// texture, and its sample count (1: none).
    pub msaa: Option<(wgpu::TextureView, Option<wgpu::TextureView>)>,
    pub samples: u32,
    pub bind_ms: bool,
    /// Texture-owned comparison state for measured render textures; absent for other releases.
    pub depth_compare: Option<bool>,
    /// A depth-only target ([`is_depth_only`]): it renders through its depth alone and `texture`
    /// is a 1x1 placeholder with no color texels to read or copy.
    pub depth_only: bool,
    /// Published single-sample depth for native plugins. Clears, shader reads and explicit
    /// self-resolves publish it. Vulkan also publishes stencil and ordinary attachment writes
    /// when the device supports depth/stencil resolves (tests/projects/nativegfx).
    pub native_depth: Option<NativeDepthResolve>,
    /// Images (6 for a cubemap) and whether the views are a cube's.
    pub layers: u32,
    pub cube: bool,
    /// A CubemapArray: its view is a cube array.
    pub cube_array: bool,
    /// A texture array (Texture2DArray, a render texture of that dimension), of one layer too.
    pub array: bool,
    /// A 3D texture (`layers` is its depth).
    pub volume: bool,
    /// Writable views, prepared once for each mip.
    pub storage_views: Vec<wgpu::TextureView>,
    /// One attachment view per volume mip, made with the resource and reused across draws.
    pub volume_targets: Vec<(wgpu::TextureView, Option<wgpu::TextureView>)>,
    /// Cached per-`(mip, layer, color_space)` color attachment views for non-volume render targets,
    /// avoiding repeated `create_view` calls and preserving stable Vulkan `ImageView` identities
    /// for persistent framebuffer caching.
    pub color_target_views: rustc_hash::FxHashMap<(u32, u32, i32), wgpu::TextureView>,
    /// Cached per-`(mip, layer)` depth attachment views for render targets.
    pub depth_target_views: rustc_hash::FxHashMap<(u32, u32), wgpu::TextureView>,
    pub width: u32,
    pub height: u32,
    /// A dynamically scaled render texture's size before scaling, which its `_TexelSize` gives.
    pub logical: Option<(u32, u32)>,
    /// Stored in the screen's channel order (a screen camera's stand-in).
    pub screen_order: bool,
    /// Unity's B8G8R8A8 color, kept red first (`owned::Texture::blue_first`; where the device
    /// stores it blue first, copies into and out of red-first textures trade red and blue).
    pub blue_first: bool,
    /// The channel bits drawn values keep (`owned::PACKED_*`; 0: none).
    pub packed: u8,
    /// Native 16-bit packed Metal pixel format when stored natively (`MetalPackedFormat::None`
    /// for ordinary formats or non-Metal devices).
    pub native_packed: wgpu::MetalPackedFormat,
    pub format: i32,
    pub mip_count: u32,
    /// The top mips the quality level's texture mipmap limit drops: `view` and `srgb_view` start
    /// at this mip, so shaders sample (and size) the texture as if those mips were never
    /// uploaded; copies still address the whole chain ([`GpuTexture::set_mip_base`]).
    pub mip_base: u32,
    pub render_target: bool,
    /// Kernels may write it (a storage binding).
    pub random_write: bool,
    pub auto_generate_mips: bool,
    pub defer_mips: bool,
    pub alpha_only: bool,
    /// Bumped on every change: bind groups that use the texture compare it.
    pub generation: u64,
    /// The main-texture bind group per color space.
    pub bind_groups: [Option<wgpu::BindGroup>; 2],
}

/// Creates a sampled texture view, applying `AlphaFromRed` swizzle for `Alpha8` textures stored in
/// 1-byte `R8Unorm` memory (restricting view usage to `TEXTURE_BINDING`).
pub(crate) fn create_sampled_view(
    texture: &wgpu::Texture,
    mut desc: wgpu::TextureViewDescriptor<'_>,
    alpha_only: bool,
) -> wgpu::TextureView {
    if alpha_only && texture.format() == wgpu::TextureFormat::R8Unorm {
        desc.usage = Some(wgpu::TextureUsages::TEXTURE_BINDING);
        texture
            .create_view_swizzled(&desc, wgpu::TextureViewSwizzle::AlphaFromRed)
            .unwrap_or_else(|| texture.create_view(&desc))
    } else {
        texture.create_view(&desc)
    }
}

impl GpuTexture {
    /// Makes the sampled views start at mip `base` (at most the last mip): the texture as the
    /// Editor uploads it under a mipmap limit. False when they already do.
    pub fn set_mip_base(&mut self, base: u32) -> bool {
        let base = base.min(self.mip_count.saturating_sub(1));
        if base == self.mip_base || self.depth_only {
            return false;
        }
        let dimension = if self.cube {
            Some(wgpu::TextureViewDimension::Cube)
        } else if self.cube_array {
            Some(wgpu::TextureViewDimension::CubeArray)
        } else {
            None
        };
        self.view = create_sampled_view(
            &self.texture,
            wgpu::TextureViewDescriptor {
                dimension,
                base_mip_level: base,
                ..Default::default()
            },
            self.alpha_only,
        );
        if self.srgb_view.is_some() {
            let format = self.texture.format().add_srgb_suffix();
            self.srgb_view = Some(self.texture.create_view(&wgpu::TextureViewDescriptor {
                format: Some(format),
                dimension,
                usage: view_usage(&self.texture, Some(format)),
                base_mip_level: base,
                ..Default::default()
            }));
        }
        self.mip_base = base;
        self.bind_groups = [None, None];
        true
    }

    /// The format of the render target's depth buffer, if it has one.
    pub fn depth_format(&self) -> Option<wgpu::TextureFormat> {
        self.depth_texture.as_ref().map(|t| t.format())
    }

    pub fn view_for(&self, color_space: i32) -> &wgpu::TextureView {
        if let Some(copy) = self.depth_copy.as_ref().filter(|_| self.format == 5) {
            return copy;
        }
        match (&self.srgb_view, color_space) {
            (Some(srgb), 1) => srgb,
            _ => &self.view,
        }
    }

    /// Color cube targets expose color through their native depth pointer; depth-only cubes
    /// expose their depth image (Unity 6000.0.71f1, tests/projects/nativegfx depthShape).
    pub fn depth_pointer_is_color(&self) -> bool {
        self.cube && self.format != 5
    }

    /// The format a camera renders into this texture with.
    pub fn target_format(&self, color_space: i32) -> wgpu::TextureFormat {
        match (self.srgb_view.is_some(), color_space) {
            (true, 1) => self.texture.format().add_srgb_suffix(),
            _ => self.texture.format(),
        }
    }
}

/// The usages of a view of `texture` in `format`: an sRGB view of a random-write texture (stored
/// linear, written by kernels) cannot be a storage binding, which wgpu refuses for sRGB.
pub fn view_usage(
    texture: &wgpu::Texture,
    format: Option<wgpu::TextureFormat>,
) -> Option<wgpu::TextureUsages> {
    format
        .filter(|f| f.is_srgb())
        .map(|_| texture.usage() - wgpu::TextureUsages::STORAGE_BINDING)
}

/// The RGB values of a packed 11/11/10 float texel (`Rg11b10Ufloat`).
pub fn rg11b10_to_f32(texel: u32) -> [f32; 3] {
    // Unsigned floats: 5 exponent bits (bias 15) over 6 (red, green) or 5 (blue) mantissa bits.
    fn unpack(bits: u32, mantissa_bits: u32) -> f32 {
        let exp = (bits >> mantissa_bits) as i32;
        let mantissa = (bits & ((1 << mantissa_bits) - 1)) as f32 / (1 << mantissa_bits) as f32;
        match exp {
            0 => mantissa * 2f32.powi(-14),
            31 if mantissa == 0.0 => f32::INFINITY,
            31 => f32::NAN,
            _ => (1.0 + mantissa) * 2f32.powi(exp - 15),
        }
    }
    [
        unpack(texel & 0x7ff, 6),
        unpack((texel >> 11) & 0x7ff, 6),
        unpack(texel >> 22, 5),
    ]
}

/// A half float's value.
pub fn f16_to_f32(h: u16) -> f32 {
    let sign = if h & 0x8000 != 0 { -1.0 } else { 1.0 };
    let exp = ((h >> 10) & 0x1f) as i32;
    let mantissa = (h & 0x3ff) as f32;
    match exp {
        0 => sign * mantissa * 2f32.powi(-24),
        0x1f if mantissa == 0.0 => sign * f32::INFINITY,
        0x1f => f32::NAN,
        _ => sign * (1.0 + mantissa / 1024.0) * 2f32.powi(exp - 15),
    }
}

/// A float as a half float, rounding half up. A mantissa that rounds up past its last step
/// carries into the exponent (0.49999997 is 0.5, the largest finite values round to infinity).
fn f32_to_f16(value: f32) -> u16 {
    let bits = value.to_bits();
    let sign = ((bits >> 16) & 0x8000) as u16;
    let exp = ((bits >> 23) & 0xff) as i32;
    let mantissa = bits & 0x7f_ffff;
    if exp == 0xff {
        return sign | 0x7c00 | if mantissa != 0 { 0x200 } else { 0 };
    }
    let e = exp - 127 + 15;
    if e >= 0x1f {
        return sign | 0x7c00;
    }
    if e <= 0 {
        if e < -10 {
            return sign;
        }
        let m = (mantissa | 0x80_0000) >> (1 - e);
        return sign | ((m + 0x1000) >> 13) as u16;
    }
    sign | (((e as u32) << 10) + ((mantissa + 0x1000) >> 13)) as u16
}

/// What the device does with the formats only some devices have: those of the normalized 16-bit
/// and packed 10-10-10-2 codes ([`texture_format::RG16_UNORM`] ..= [`texture_format::R16_UNORM`]). Each is the format's features
/// as wgpu checks them (the adapter's when the device has
/// `TEXTURE_ADAPTER_SPECIFIC_FORMAT_FEATURES`, else WebGPU's guaranteed ones), or none where the
/// device lacks the feature the format needs (`TEXTURE_FORMAT_16BIT_NORM`).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct NormFormatCaps {
    pub r16: Option<wgpu::TextureFormatFeatures>,
    pub rg16: Option<wgpu::TextureFormatFeatures>,
    pub rgba16: Option<wgpu::TextureFormatFeatures>,
    pub rgb10a2: Option<wgpu::TextureFormatFeatures>,
    pub r16snorm: Option<wgpu::TextureFormatFeatures>,
    pub rg16snorm: Option<wgpu::TextureFormatFeatures>,
    pub rgba16snorm: Option<wgpu::TextureFormatFeatures>,
    pub packed_integer_storage: bool,
    pub r8snorm: Option<wgpu::TextureFormatFeatures>,
    pub rg8snorm: Option<wgpu::TextureFormatFeatures>,
    pub rgba8snorm: Option<wgpu::TextureFormatFeatures>,
    pub r8: Option<wgpu::TextureFormatFeatures>,
    pub rg8: Option<wgpu::TextureFormatFeatures>,
    /// The [`INTEGER_FORMATS`] kernels may read and write (bit `i` for the `i`th).
    pub integer_storage: u32,
    /// The device samples, filters, copies, draws into and blends packed 11/11/10 floats
    /// (`Rg11b10Ufloat`), by the format's own features: with WebGPU's
    /// `RG11B10UFLOAT_RENDERABLE` feature, or on a backend that draws into them without it
    /// (wgpu's OpenGL backend).
    pub packed_float_target: bool,
    /// The backend supports native sampled texture view channel swizzles (`TextureViewSwizzle`),
    /// allowing `Alpha8` textures to be stored in 1-byte `R8Unorm` GPU memory.
    pub alpha_swizzle: bool,
    /// The device supports filtering 32-bit float textures (`FLOAT32_FILTERABLE`). When absent
    /// (e.g. mobile adapters without float32 filtering), float32 render targets downgrade to
    /// filterable 16-bit float formats so shaders binding them with filtering samplers never fail.
    pub float32_filterable: bool,
    /// Whether `wgpu::DownlevelFlags::VIEW_FORMATS` is supported by the adapter. When absent
    /// (e.g. Android GLES3 or downlevel mobile adapters), textures omit `view_formats` and
    /// alternate sRGB views to avoid wgpu validation errors.
    pub view_formats: bool,
    /// Whether `R16Float` / `Rg16Float` support `TextureUsages::STORAGE_BINDING` on this device.
    /// WebGPU/GLES3 do not guarantee storage binding on 1- and 2-channel 16-bit float formats.
    pub r16f_storage: bool,
    pub rg16f_storage: bool,
    /// Bitmask of MSAA sample counts (`1 | 2 | 4 | 8`) supported across color and depth render
    /// targets on this device (`0` when device capabilities have not been queried yet).
    pub msaa_sample_mask: u8,
}

/// The formats of the integer codes, in code order ([`texture_format::integer`]).
const INTEGER_FORMATS: [wgpu::TextureFormat; 18] = {
    use wgpu::TextureFormat as F;
    [
        F::R8Uint,
        F::R8Sint,
        F::R16Uint,
        F::R16Sint,
        F::R32Uint,
        F::R32Sint,
        F::Rg8Uint,
        F::Rg8Sint,
        F::Rg16Uint,
        F::Rg16Sint,
        F::Rg32Uint,
        F::Rg32Sint,
        F::Rgba8Uint,
        F::Rgba8Sint,
        F::Rgba16Uint,
        F::Rgba16Sint,
        F::Rgba32Uint,
        F::Rgba32Sint,
    ]
};

/// The format of an integer code; none for other codes.
pub fn integer_format(code: i32) -> Option<wgpu::TextureFormat> {
    if code == texture_format::RGB10A2_UINT {
        return Some(wgpu::TextureFormat::Rgb10a2Uint);
    }
    let i = usize::try_from(code.checked_sub(texture_format::INTEGER_FIRST)?).ok()?;
    INTEGER_FORMATS.get(i).copied()
}

/// The integer code of a format; none for other formats.
pub fn integer_code(format: wgpu::TextureFormat) -> Option<i32> {
    if format == wgpu::TextureFormat::Rgb10a2Uint {
        return Some(texture_format::RGB10A2_UINT);
    }
    let i = INTEGER_FORMATS.iter().position(|f| *f == format)?;
    Some(texture_format::INTEGER_FIRST + i as i32)
}

/// Whether a format's texels are integers (signed or unsigned).
pub fn is_integer(format: wgpu::TextureFormat) -> bool {
    matches!(
        format.sample_type(None, None),
        Some(wgpu::TextureSampleType::Sint | wgpu::TextureSampleType::Uint)
    )
}

/// A clear color for a one- or two-channel 8-bit normalized target: each channel at its nearest
/// step, halves down (0.5 stores 127 and 0.25 stores 64, as the Editor's R8G8_UNorm does,
/// tests/projects/renderapi `volumeReadback.*.RG16`, and as Unbound's RGBA8 targets do; this
/// device's R8 and RG8 clears round halves up). Other formats keep the color.
pub fn unorm8_clear(format: wgpu::TextureFormat, color: [f32; 4]) -> [f32; 4] {
    if !matches!(
        format,
        wgpu::TextureFormat::R8Unorm | wgpu::TextureFormat::Rg8Unorm
    ) {
        return color;
    }
    color.map(|v| (v.clamp(0.0, 1.0) * 255.0 - 0.5).ceil().max(0.0) / 255.0)
}

/// A channel level `level` of `bits` bits widened to 8 by repeating its bits below them (a 5-bit 8
/// is 66, a 6-bit 31 is 125, a 1-bit 1 is 255), as packed targets are read
/// (`PACKED_TEXELS_WGSL` does the same on the GPU).
pub fn widen_bits(level: u32, bits: u32) -> u32 {
    let mut widened = level << (8 - bits);
    let mut filled = bits;
    while filled < 8 {
        widened |= widened >> filled;
        filled *= 2;
    }
    widened & 0xff
}

/// A channel level `level` of `bits` bits as the nearest 8-bit value, `level * 255 / (2^bits - 1)`
/// rounded (a 5-bit 3 is 25 where repeating its bits gives 24): the 8-bit stand-in of a level the
/// device stores at its own bits and reads as exactly `level / (2^bits - 1)`
/// (`DeviceConventions::packed_writes_round`; `PACKED_TEXELS_WGSL` does the same on the GPU).
pub fn level_byte(level: u32, bits: u32) -> u32 {
    let levels = (1u32 << bits) - 1;
    (level * 255 + levels / 2) / levels
}

/// The channel bits of each packed kind (`owned::PACKED_*`): red, green, blue, alpha; 0 no
/// channel, which reads 1.
pub const PACKED_565_BITS: [u32; 4] = [5, 6, 5, 0];
pub const PACKED_5551_BITS: [u32; 4] = [5, 5, 5, 1];
pub const PACKED_4444_BITS: [u32; 4] = [4, 4, 4, 4];

/// The channel bits of a texture's packed kind (`GpuTexture::packed`), none for its own store.
pub fn packed_bits(packed: u8) -> Option<[u32; 4]> {
    match packed {
        owned::PACKED_565 => Some(PACKED_565_BITS),
        owned::PACKED_5551 => Some(PACKED_5551_BITS),
        owned::PACKED_4444 => Some(PACKED_4444_BITS),
        _ => None,
    }
}

/// The native Metal 16-bit packed pixel format of a render target's packed kind (`owned::PACKED_*`).
pub fn metal_packed_format(packed: u8) -> wgpu::MetalPackedFormat {
    match packed {
        owned::PACKED_565 => wgpu::MetalPackedFormat::B5g6r5Unorm,
        owned::PACKED_5551 => wgpu::MetalPackedFormat::A1bgr5Unorm,
        owned::PACKED_4444 => wgpu::MetalPackedFormat::Abgr4Unorm,
        _ => wgpu::MetalPackedFormat::None,
    }
}

/// Unpacks a little-endian 16-bit native Metal packed texel (`B5G6R5Unorm`, `A1BGR5Unorm`, or
/// `ABGR4Unorm`) into normalized RGBA floats `level / (2^bits - 1)` (missing alpha 1).
pub fn unpack_metal_packed_texel(packed: wgpu::MetalPackedFormat, bytes: &[u8]) -> [f32; 4] {
    let w = u16::from_le_bytes([bytes[0], bytes[1]]);
    match packed {
        wgpu::MetalPackedFormat::B5g6r5Unorm => [
            ((w >> 11) & 0x1f) as f32 / 31.0,
            ((w >> 5) & 0x3f) as f32 / 63.0,
            (w & 0x1f) as f32 / 31.0,
            1.0,
        ],
        wgpu::MetalPackedFormat::A1bgr5Unorm => [
            ((w >> 11) & 0x1f) as f32 / 31.0,
            ((w >> 6) & 0x1f) as f32 / 31.0,
            ((w >> 1) & 0x1f) as f32 / 31.0,
            (w & 0x1) as f32,
        ],
        wgpu::MetalPackedFormat::Abgr4Unorm => [
            ((w >> 12) & 0xf) as f32 / 15.0,
            ((w >> 8) & 0xf) as f32 / 15.0,
            ((w >> 4) & 0xf) as f32 / 15.0,
            (w & 0xf) as f32 / 15.0,
        ],
        wgpu::MetalPackedFormat::None => [0.0, 0.0, 0.0, 1.0],
    }
}

/// A clear color of a packed target on a device whose clears round to its channels' `bits`
/// (`DeviceConventions::packed_clears_round`; 0 bits: no channel, which reads 1), as the 8-bit
/// value its store then keeps: the level's bits repeated, or, where the device's writes round
/// (`rounds`), the level of the color at half precision as its nearest 8-bit value
/// ([`level_byte`]): the Metal Editor clears 0.7 to 11 of 15, which 0.7 at single precision
/// (10.4999998 of 15) would not round to (tests/projects/samplerstates `metal.jsonl`
/// Packed.ARGB4444.clear).
pub fn packed_clear(color: [f32; 4], bits: [u32; 4], rounds: bool) -> [f32; 4] {
    std::array::from_fn(|i| {
        let b = bits[i];
        if b == 0 {
            return 1.0;
        }
        let value = color[i].clamp(0.0, 1.0);
        let value = if rounds {
            f16_to_f32(f32_to_f16(value))
        } else {
            value
        };
        let level = (value * ((1u32 << b) - 1) as f32).round() as u32;
        let byte = if rounds {
            level_byte(level, b)
        } else {
            widen_bits(level, b)
        };
        byte as f32 / 255.0
    })
}

/// [`unorm8_clear`] of a pass's clear color (each attachment's own format).
pub fn unorm8_clear_color(format: wgpu::TextureFormat, color: wgpu::Color) -> wgpu::Color {
    if !matches!(
        format,
        wgpu::TextureFormat::R8Unorm | wgpu::TextureFormat::Rg8Unorm
    ) {
        return color;
    }
    let [r, g, b, a] = unorm8_clear(
        format,
        [color.r, color.g, color.b, color.a].map(|v| v as f32),
    )
    .map(f64::from);
    wgpu::Color { r, g, b, a }
}

/// A clear color as an integer target stores it: on OpenGL Core and Vulkan (`truncates_float`
/// false) each channel's float bits as a signed or unsigned integer, clamped to the channel's
/// range (3.0 clears R32_SInt to 0x40400000 and R8_SInt to 127, tests/projects/textureformats
/// `rt.*.clear.load`); on Metal 6000.0 (`truncates_float` true) each channel truncated from its
/// float value and clamped to the channel's range (3.0 clears to 3, -2.0 to -2, 1000.5 to 127 in
/// R8_SInt or 1000 in R16_SInt/R32_SInt). Other formats keep the color.
pub fn integer_clear(format: wgpu::TextureFormat, color: wgpu::Color) -> wgpu::Color {
    integer_clear_with_mode(format, color, false)
}

pub fn integer_clear_with_mode(
    format: wgpu::TextureFormat,
    color: wgpu::Color,
    truncates_float: bool,
) -> wgpu::Color {
    let signed = match format.sample_type(None, None) {
        Some(wgpu::TextureSampleType::Sint) => true,
        Some(wgpu::TextureSampleType::Uint) => false,
        _ => return color,
    };
    let channels = format.components() as u32;
    let bits = format.block_copy_size(None).unwrap_or(4) * 8 / channels.max(1);
    let store = |v: f64, bits: u32| {
        if truncates_float {
            if signed {
                let max = (1i64 << (bits - 1)) - 1;
                let min = -max - 1;
                let n = if v.is_nan() {
                    0
                } else if v >= max as f64 {
                    max
                } else if v <= min as f64 {
                    min
                } else {
                    v.trunc() as i64
                };
                return n.clamp(min, max) as f64;
            } else {
                let max = (1u64 << bits) - 1;
                let n = if v.is_nan() || v <= 0.0 {
                    0
                } else if v >= max as f64 {
                    max
                } else {
                    v.trunc() as u64
                };
                return n.min(max) as f64;
            }
        }
        let raw = (v as f32).to_bits();
        if signed {
            let max = (1i64 << (bits - 1)) - 1;
            (raw as i32 as i64).clamp(-max - 1, max) as f64
        } else {
            (raw as u64).min((1u64 << bits) - 1) as f64
        }
    };
    wgpu::Color {
        r: store(
            color.r,
            if format == wgpu::TextureFormat::Rgb10a2Uint {
                10
            } else {
                bits
            },
        ),
        g: store(
            color.g,
            if format == wgpu::TextureFormat::Rgb10a2Uint {
                10
            } else {
                bits
            },
        ),
        b: store(
            color.b,
            if format == wgpu::TextureFormat::Rgb10a2Uint {
                10
            } else {
                bits
            },
        ),
        a: store(
            color.a,
            if format == wgpu::TextureFormat::Rgb10a2Uint {
                2
            } else {
                bits
            },
        ),
    }
}

fn storage_read_write(f: wgpu::TextureFormatFeatures) -> bool {
    f.allowed_usages
        .contains(wgpu::TextureUsages::STORAGE_BINDING)
        && f.flags.contains(
            wgpu::TextureFormatFeatureFlags::STORAGE_WRITE_ONLY
                | wgpu::TextureFormatFeatureFlags::STORAGE_READ_WRITE,
        )
}

impl NormFormatCaps {
    /// Nothing known: every such texture falls back.
    pub const NONE: Self = Self {
        r16: None,
        rg16: None,
        rgba16: None,
        rgb10a2: None,
        r16snorm: None,
        rg16snorm: None,
        rgba16snorm: None,
        packed_integer_storage: false,
        r8snorm: None,
        rg8snorm: None,
        rgba8snorm: None,
        r8: None,
        rg8: None,
        integer_storage: 0,
        packed_float_target: false,
        alpha_swizzle: false,
        float32_filterable: false,
        view_formats: false,
        r16f_storage: false,
        rg16f_storage: false,
        msaa_sample_mask: 0,
    };

    /// Clamps a requested MSAA sample count (rounded up to the next power of two in `[1, 8]`)
    /// down to the highest supported power-of-two sample count for this device's render-target
    /// formats. Devices such as Apple Metal iOS GPUs support `[1, 4]` without `2`, so requesting
    /// `2` safely falls back to `1` and requesting `8` falls back to `4` across both color and
    /// depth attachments.
    pub fn resolve_msaa_samples(&self, requested: u32) -> u32 {
        let mut samples = requested.clamp(1, 8).next_power_of_two().min(8);
        if self.msaa_sample_mask == 0 {
            return samples;
        }
        while samples > 1 && (self.msaa_sample_mask & (samples as u8)) == 0 {
            samples >>= 1;
        }
        samples
    }

    /// The device's, from its adapter. The device asks for the adapter's features when it is
    /// made, so it has the 16-bit normalized formats exactly where the adapter does.
    pub fn query(adapter: &wgpu::Adapter, device_features: wgpu::Features) -> Self {
        Self::query_with_swizzle(adapter, device_features, false)
    }

    /// As [`Self::query`], recording whether the created device supports native texture view
    /// channel swizzles (`wgpu::Device::supports_texture_view_swizzle`).
    pub fn query_with_swizzle(
        adapter: &wgpu::Adapter,
        device_features: wgpu::Features,
        alpha_swizzle: bool,
    ) -> Self {
        let features = |format: wgpu::TextureFormat| {
            if device_features.contains(wgpu::Features::TEXTURE_ADAPTER_SPECIFIC_FORMAT_FEATURES) {
                adapter.get_texture_format_features(format)
            } else {
                format.guaranteed_format_features(device_features)
            }
        };
        let norm16 = device_features.contains(wgpu::Features::TEXTURE_FORMAT_16BIT_NORM);
        let packed_float_target = {
            use wgpu::{TextureFormatFeatureFlags as Flags, TextureUsages as U};
            let f = features(wgpu::TextureFormat::Rg11b10Ufloat);
            f.allowed_usages
                .contains(U::TEXTURE_BINDING | U::COPY_SRC | U::COPY_DST | U::RENDER_ATTACHMENT)
                && f.flags.contains(Flags::FILTERABLE | Flags::BLENDABLE)
        };
        let format_msaa_mask = |format: wgpu::TextureFormat| {
            let flags = features(format).flags;
            let mut mask = 1u8;
            for s in [2u32, 4, 8] {
                if flags.sample_count_supported(s) {
                    mask |= s as u8;
                }
            }
            mask
        };
        let mut msaa_sample_mask = format_msaa_mask(wgpu::TextureFormat::Rgba8Unorm)
            & format_msaa_mask(wgpu::TextureFormat::Bgra8Unorm)
            & format_msaa_mask(wgpu::TextureFormat::Rgba16Float)
            & format_msaa_mask(wgpu::TextureFormat::Depth24PlusStencil8)
            & format_msaa_mask(wgpu::TextureFormat::Depth32Float);
        if device_features.contains(wgpu::Features::DEPTH32FLOAT_STENCIL8) {
            msaa_sample_mask &= format_msaa_mask(wgpu::TextureFormat::Depth32FloatStencil8);
        }
        if packed_float_target {
            msaa_sample_mask &= format_msaa_mask(wgpu::TextureFormat::Rg11b10Ufloat);
        }
        Self {
            r16: norm16.then(|| features(wgpu::TextureFormat::R16Unorm)),
            rg16: norm16.then(|| features(wgpu::TextureFormat::Rg16Unorm)),
            rgba16: norm16.then(|| features(wgpu::TextureFormat::Rgba16Unorm)),
            rgb10a2: Some(features(wgpu::TextureFormat::Rgb10a2Unorm)),
            r16snorm: norm16.then(|| features(wgpu::TextureFormat::R16Snorm)),
            rg16snorm: norm16.then(|| features(wgpu::TextureFormat::Rg16Snorm)),
            rgba16snorm: norm16.then(|| features(wgpu::TextureFormat::Rgba16Snorm)),
            packed_integer_storage: storage_read_write(features(wgpu::TextureFormat::Rgb10a2Uint)),
            r8snorm: Some(features(wgpu::TextureFormat::R8Snorm)),
            rg8snorm: Some(features(wgpu::TextureFormat::Rg8Snorm)),
            rgba8snorm: Some(features(wgpu::TextureFormat::Rgba8Snorm)),
            r8: Some(features(wgpu::TextureFormat::R8Unorm)),
            rg8: Some(features(wgpu::TextureFormat::Rg8Unorm)),
            integer_storage: INTEGER_FORMATS
                .iter()
                .enumerate()
                .filter(|(_, f)| storage_read_write(features(**f)))
                .fold(0, |bits, (i, _)| bits | 1 << i),
            packed_float_target,
            alpha_swizzle,
            float32_filterable: device_features.contains(wgpu::Features::FLOAT32_FILTERABLE),
            view_formats: adapter
                .get_downlevel_capabilities()
                .flags
                .contains(wgpu::DownlevelFlags::VIEW_FORMATS),
            r16f_storage: features(wgpu::TextureFormat::R16Float)
                .allowed_usages
                .contains(wgpu::TextureUsages::STORAGE_BINDING),
            rg16f_storage: features(wgpu::TextureFormat::Rg16Float)
                .allowed_usages
                .contains(wgpu::TextureUsages::STORAGE_BINDING),
            msaa_sample_mask,
        }
    }
}

/// The renderer's device's [`NormFormatCaps`] (none until the renderer reads them).
static NORM_FORMAT_CAPS: RwLock<NormFormatCaps> = RwLock::new(NormFormatCaps::NONE);

/// Records the device's [`NormFormatCaps`], read when the renderer starts.
pub fn set_norm_format_caps(caps: NormFormatCaps) {
    *NORM_FORMAT_CAPS.write().unwrap_or_else(|e| e.into_inner()) = caps;
}

pub(super) fn norm_format_caps() -> NormFormatCaps {
    *NORM_FORMAT_CAPS.read().unwrap_or_else(|e| e.into_inner())
}

/// The format a normalized 16-bit, 10-10-10-2 or signed normalized 8-bit code is stored in, or
/// why this device cannot keep it. Every such texture must be one the device samples, filters, copies, draws into and
/// blends, whatever its own use, so render textures and textures of one format stay
/// copy-compatible (Graphics.CopyTexture). A multisampled target also needs the sample count
/// and resolving, and one kernels write (enableRandomWrite) storage access.
pub fn norm_format(
    code: i32,
    caps: &NormFormatCaps,
    render_target: bool,
    random_write: bool,
    samples: u32,
) -> Result<wgpu::TextureFormat, String> {
    use wgpu::{TextureFormat as F, TextureFormatFeatureFlags as Flags, TextureUsages as U};
    let (format, features) = match code {
        texture_format::RG16_UNORM => (F::Rg16Unorm, caps.rg16),
        texture_format::RGBA16_UNORM => (F::Rgba16Unorm, caps.rgba16),
        texture_format::RGB10A2_UNORM => (F::Rgb10a2Unorm, caps.rgb10a2),
        texture_format::R16_UNORM => (F::R16Unorm, caps.r16),
        texture_format::R16_SNORM => (F::R16Snorm, caps.r16snorm),
        texture_format::RG16_SNORM => (F::Rg16Snorm, caps.rg16snorm),
        texture_format::RGBA16_SNORM | texture_format::RGB16_SNORM => {
            (F::Rgba16Snorm, caps.rgba16snorm)
        }
        texture_format::R8_SNORM => (F::R8Snorm, caps.r8snorm),
        texture_format::RG8_SNORM => (F::Rg8Snorm, caps.rg8snorm),
        texture_format::RGBA8_SNORM => (F::Rgba8Snorm, caps.rgba8snorm),
        texture_format::R8_UNORM => (F::R8Unorm, caps.r8),
        texture_format::RG8_UNORM => (F::Rg8Unorm, caps.rg8),
        _ => {
            return Err(format!(
                "format code {code} is not a normalized 16-bit, 10-10-10-2, signed normalized 8-bit or one- or two-channel 8-bit code"
            ));
        }
    };
    let Some(features) = features else {
        return Err(match format {
            F::R8Unorm | F::Rg8Unorm => {
                format!("{format:?}: the device's formats are not known yet")
            }
            _ => format!(
                "{format:?} needs the TEXTURE_FORMAT_16BIT_NORM device feature, which this device does not have"
            ),
        });
    };
    let usages = U::TEXTURE_BINDING | U::COPY_SRC | U::COPY_DST | U::RENDER_ATTACHMENT;
    if !features.allowed_usages.contains(usages)
        || !features
            .flags
            .contains(Flags::FILTERABLE | Flags::BLENDABLE)
    {
        return Err(format!(
            "this device cannot sample, filter, copy, draw into and blend {format:?}"
        ));
    }
    if render_target
        && samples > 1
        && !(features.flags.sample_count_supported(samples)
            && features.flags.contains(Flags::MULTISAMPLE_RESOLVE))
    {
        return Err(format!(
            "this device cannot draw into {format:?} with {samples} samples"
        ));
    }
    // Kernels' 16-bit normalized storage also needs TEXTURE_FORMAT_16BIT_NORM (wgpu validates
    // their shaders with it), which a format without features above lacks.
    if random_write {
        if code == texture_format::RGB16_SNORM {
            return Err("three-channel signed targets do not support writable storage".into());
        }
        if !features.allowed_usages.contains(U::STORAGE_BINDING)
            || !features
                .flags
                .contains(Flags::STORAGE_WRITE_ONLY | Flags::STORAGE_READ_WRITE)
        {
            return Err(format!(
                "this device cannot let kernels read and write {format:?}"
            ));
        }
    }
    Ok(format)
}

/// Why a texture is not stored in its code's own format.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FormatFallback {
    /// A code outside the protocol's table (an error: no producer sends one).
    Unknown(String),
    /// A format this device cannot keep for the texture's use.
    Unsupported(String),
}

/// The format a packet's texture is stored in and its bytes per texel on the GPU.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TextureStorage {
    pub format: wgpu::TextureFormat,
    pub bytes_per_pixel: u32,
    /// Set when the texture is stored as linear RGBA8 instead of its code's format.
    pub fallback: Option<FormatFallback>,
}

/// The storage of a packet's format code. `samples` is a render target's MSAA sample count.
pub fn texture_storage(t: &owned::Texture, samples: u32, caps: &NormFormatCaps) -> TextureStorage {
    let compressed = block_format(t.format).filter(|_| !t.render_target);
    let stored = |format: wgpu::TextureFormat, bytes_per_pixel: u32| TextureStorage {
        format,
        bytes_per_pixel,
        fallback: None,
    };
    let rgba8 = |fallback: FormatFallback| TextureStorage {
        format: wgpu::TextureFormat::Rgba8Unorm,
        bytes_per_pixel: 4,
        fallback: Some(fallback),
    };
    if let Err(why) = texture_format::validate(t.format) {
        // As the default color target, so the handle still names a texture.
        return rgba8(FormatFallback::Unknown(why));
    }
    match t.format {
        2 => stored(wgpu::TextureFormat::Rgba16Float, 8),
        6 if !t.random_write && !caps.float32_filterable => {
            stored(wgpu::TextureFormat::R16Float, 2)
        }
        6 => stored(wgpu::TextureFormat::R32Float, 4),
        9 if !t.random_write && !caps.float32_filterable => {
            stored(wgpu::TextureFormat::Rgba16Float, 8)
        }
        9 => stored(wgpu::TextureFormat::Rgba32Float, 16),
        10 if !t.random_write && !caps.float32_filterable => {
            stored(wgpu::TextureFormat::Rg16Float, 4)
        }
        10 => stored(wgpu::TextureFormat::Rg32Float, 8),
        11 if t.random_write && !caps.r16f_storage => stored(wgpu::TextureFormat::R32Float, 4),
        11 => stored(wgpu::TextureFormat::R16Float, 2),
        12 if t.random_write && !caps.rg16f_storage => stored(wgpu::TextureFormat::Rgba16Float, 8),
        12 => stored(wgpu::TextureFormat::Rg16Float, 4),
        4 if caps.packed_float_target && !t.random_write => {
            stored(wgpu::TextureFormat::Rg11b10Ufloat, 4)
        }
        4 => stored(wgpu::TextureFormat::Rgba16Float, 8),
        texture_format::ALPHA8 if !t.render_target && !t.random_write && caps.alpha_swizzle => {
            match norm_format(texture_format::R8_UNORM, caps, false, false, 1) {
                Ok(format) => stored(format, 1),
                Err(why) => rgba8(FormatFallback::Unsupported(why)),
            }
        }
        texture_format::RG16_UNORM..=texture_format::R16_UNORM
        | texture_format::R8_SNORM..=texture_format::RGBA8_SNORM
        | texture_format::R16_SNORM..=texture_format::RGB16_SNORM
        | texture_format::R8_UNORM
        | texture_format::RG8_UNORM => {
            // Where the device cannot keep them, linear RGBA8: what they were before they had
            // codes of their own.
            match norm_format(t.format, caps, t.render_target, t.random_write, samples) {
                Ok(format) => stored(format, format.block_copy_size(None).unwrap_or(4)),
                Err(why) => rgba8(FormatFallback::Unsupported(why)),
            }
        }
        texture_format::RGB10A2_UINT => {
            if !t.random_write || caps.packed_integer_storage {
                stored(wgpu::TextureFormat::Rgb10a2Uint, 4)
            } else {
                // As the integer formats kernels cannot read and write on the device: four
                // unsigned 32-bit channels (Metal does not let kernels write this format).
                let wide = wgpu::TextureFormat::Rgba32Uint;
                TextureStorage {
                    format: wide,
                    bytes_per_pixel: 16,
                    fallback: Some(FormatFallback::Unsupported(format!(
                        "this device cannot let kernels read and write {:?}: kept as {wide:?} \
                         (values are not narrowed to 10/10/10/2 bits)",
                        wgpu::TextureFormat::Rgb10a2Uint
                    ))),
                }
            }
        }
        texture_format::INTEGER_FIRST..=texture_format::INTEGER_LAST => {
            let i = (t.format - texture_format::INTEGER_FIRST) as usize;
            let format = INTEGER_FORMATS[i];
            if !t.random_write || caps.integer_storage & 1 << i != 0 {
                stored(format, format.block_copy_size(None).unwrap_or(4))
            } else {
                // Four 32-bit channels of the same signedness, which kernels read and write on
                // every device Unbound runs on (Vulkan; Metal's read-write tier 2).
                let wide = INTEGER_FORMATS[16 + i % 2];
                TextureStorage {
                    format: wide,
                    bytes_per_pixel: 16,
                    fallback: Some(FormatFallback::Unsupported(format!(
                        "this device cannot let kernels read and write {format:?}: kept as {wide:?}"
                    ))),
                }
            }
        }
        _ if compressed.is_some() => stored(compressed.unwrap(), 0),
        _ => stored(wgpu::TextureFormat::Rgba8Unorm, 4),
    }
}

/// A block-compressed packet as RGBA8, decoded as a GPU samples it (BC3 colour always in
/// four-colour mode; colour codes sampled through an sRGB view in linear projects, the others
/// linear; BC6H clamped to 0..1).
#[cfg(feature = "desktop")]
fn decode_blocks(t: &owned::Texture) -> owned::Texture {
    use unbound_assets::texture::{BlockFormat, decode_level_as_gpu};
    let format = match t.format {
        c if texture_format::astc_unity(c).is_some() => {
            BlockFormat::from_unity_format(texture_format::astc_unity(c).unwrap()).unwrap()
        }
        texture_format::BC1_COLOR | texture_format::BC1_DATA => BlockFormat::Bc1,
        texture_format::BC3_COLOR | texture_format::BC3_DATA => BlockFormat::Bc3,
        texture_format::BC4 => BlockFormat::Bc4,
        texture_format::BC5 => BlockFormat::Bc5,
        texture_format::BC6H => BlockFormat::Bc6h,
        c if texture_format::etc_unity(c).is_some() => {
            BlockFormat::from_unity_format(texture_format::etc_unity(c).unwrap()).unwrap()
        }
        _ => BlockFormat::Bc7,
    };
    report_fallback(
        t.format,
        &FormatFallback::Unsupported(if format.is_astc() {
            "ASTC blocks decoded because the device lacks their format or the base extent is not a whole number of blocks".to_string()
        } else if format.is_etc() {
            "ETC blocks decoded because the device lacks ETC2 or the base extent is not a whole number of blocks".to_string()
        } else if format == BlockFormat::Bc6h {
            "the device has no BC formats: the blocks are decoded, HDR colour clamped to 0..1"
                .to_string()
        } else {
            "the device has no BC formats: the blocks are decoded".to_string()
        }),
    );
    let (width, height) = (t.width.max(1) as u32, t.height.max(1) as u32);
    let mut data = Vec::new();
    let mut offset = 0;
    // A cubemap's faces one after another, each its chain of levels; a volume's levels each
    // with its depth slices.
    'faces: for _ in 0..packet_images(t) {
        for level in 0..t.mip_count.max(1) as u32 {
            let (w, h) = ((width >> level).max(1), (height >> level).max(1));
            let depth = if t.dimension == 3 {
                (t.layers.max(1) as u32 >> level).max(1)
            } else {
                1
            };
            let len = format.level_size(w, h);
            for _ in 0..depth {
                let Some(blocks) = t.data.get(offset..offset + len) else {
                    break 'faces;
                };
                offset += len;
                if format.is_astc_hdr() {
                    data.extend(
                        unbound_assets::texture::decode_blocks_f32(blocks, w, h, format)
                            .into_iter()
                            .flat_map(f32::to_le_bytes),
                    );
                } else {
                    data.extend(decode_level_as_gpu(format, blocks, w, h));
                }
            }
        }
    }
    owned::Texture {
        format: if format.is_astc_hdr() {
            texture_format::RGBA_HALF
        } else if texture_format::block_color(t.format) {
            texture_format::SRGB_RGBA8
        } else {
            texture_format::LINEAR_RGBA8
        },
        data,
        ..t.clone()
    }
}

/// Lightweight mobile block-compressed texture fallback using `texture2ddecoder` +
/// `unbound-bundle` pure-Rust BC6H and ASTC HDR decoders (no `unbound-assets` C++ dependency).
/// Preserves HDR float values (`> 1.0`) for BC6H and ASTC_HDR in `texture_format::RGBA_HALF`
/// and fails loudly with explicit diagnostics on malformed blocks or unknown formats instead of
/// silently zero-filling.
#[allow(dead_code)]
pub(crate) fn decode_blocks_mobile(t: &owned::Texture) -> anyhow::Result<owned::Texture> {
    fn block_dims_bytes(code: i32) -> anyhow::Result<(u32, u32, usize)> {
        if let Some(u) = texture_format::astc_unity(code) {
            let (bw, bh) = match u {
                48 | 54 | 66 => (4, 4),
                49 | 55 | 67 => (5, 5),
                50 | 56 | 68 => (6, 6),
                51 | 57 | 69 => (8, 8),
                52 | 58 | 70 => (10, 10),
                53 | 59 | 71 => (12, 12),
                _ => anyhow::bail!("unsupported ASTC Unity format {u} (packet code {code})"),
            };
            return Ok((bw, bh, 16));
        }
        if let Some(u) = texture_format::etc_unity(code) {
            let bytes = match u {
                34 | 45 | 46 | 41 | 42 => 8,
                47 | 43 | 44 => 16,
                _ => anyhow::bail!("unsupported ETC Unity format {u} (packet code {code})"),
            };
            return Ok((4, 4, bytes));
        }
        match code {
            texture_format::BC1_COLOR | texture_format::BC1_DATA | texture_format::BC4 => {
                Ok((4, 4, 8))
            }
            texture_format::BC3_COLOR
            | texture_format::BC3_DATA
            | texture_format::BC5
            | texture_format::BC6H
            | texture_format::BC7_COLOR
            | texture_format::BC7_DATA => Ok((4, 4, 16)),
            other => anyhow::bail!("unsupported compressed texture packet format code {other}"),
        }
    }

    let is_astc_hdr = texture_format::astc_unity(t.format).is_some_and(|u| (66..=71).contains(&u));
    let is_hdr = t.format == texture_format::BC6H || is_astc_hdr;
    let (bw, bh, bpb) = block_dims_bytes(t.format)?;
    let (width, height) = (t.width.max(1) as u32, t.height.max(1) as u32);
    let mut data = Vec::new();
    let mut offset = 0usize;
    let images = packet_images(t);
    let mips = t.mip_count.max(1) as u32;

    for image in 0..images {
        for level in 0..mips {
            let (w, h) = ((width >> level).max(1), (height >> level).max(1));
            let depth = if t.dimension == 3 {
                (t.layers.max(1) as u32 >> level).max(1)
            } else {
                1
            };
            let len = (w.div_ceil(bw) as usize)
                .checked_mul(h.div_ceil(bh) as usize)
                .and_then(|n| n.checked_mul(bpb))
                .ok_or_else(|| {
                    anyhow::anyhow!(
                        "compressed texture size overflow for format {} ({w}x{h})",
                        t.format
                    )
                })?;
            for slice in 0..depth {
                let blocks = t.data.get(offset..offset + len).ok_or_else(|| {
                    anyhow::anyhow!(
                        "truncated compressed texture payload for format {} at image {image} mip {level} slice {slice} (need {len} bytes at offset {offset}, total {})",
                        t.format,
                        t.data.len()
                    )
                })?;
                offset += len;

                if t.format == texture_format::BC6H {
                    let f32s = unbound_bundle::bundle::decode_bc6h_to_rgba_f32(
                        blocks, w as usize, h as usize, false,
                    )?;
                    data.extend_from_slice(&f32s);
                    continue;
                }
                if is_astc_hdr {
                    let f32s = unbound_bundle::astc_hdr::decode_astc_hdr_to_rgba_f32(
                        blocks,
                        w as usize,
                        h as usize,
                        bw as usize,
                        bh as usize,
                    )?;
                    data.extend_from_slice(&f32s);
                    continue;
                }

                let mut bgra = vec![0u32; (w * h) as usize];
                let res = if texture_format::astc_unity(t.format).is_some() {
                    texture2ddecoder::decode_astc(
                        blocks,
                        w as usize,
                        h as usize,
                        bw as usize,
                        bh as usize,
                        &mut bgra,
                    )
                } else if let Some(u) = texture_format::etc_unity(t.format) {
                    match u {
                        34 => {
                            texture2ddecoder::decode_etc1(blocks, w as usize, h as usize, &mut bgra)
                        }
                        45 => texture2ddecoder::decode_etc2_rgb(
                            blocks, w as usize, h as usize, &mut bgra,
                        ),
                        46 => texture2ddecoder::decode_etc2_rgba1(
                            blocks, w as usize, h as usize, &mut bgra,
                        ),
                        47 => texture2ddecoder::decode_etc2_rgba8(
                            blocks, w as usize, h as usize, &mut bgra,
                        ),
                        41 => {
                            texture2ddecoder::decode_eacr(blocks, w as usize, h as usize, &mut bgra)
                        }
                        42 => texture2ddecoder::decode_eacr_signed(
                            blocks, w as usize, h as usize, &mut bgra,
                        ),
                        43 => texture2ddecoder::decode_eacrg(
                            blocks, w as usize, h as usize, &mut bgra,
                        ),
                        44 => texture2ddecoder::decode_eacrg_signed(
                            blocks, w as usize, h as usize, &mut bgra,
                        ),
                        other => anyhow::bail!("unsupported ETC Unity format {other}"),
                    }
                } else {
                    match t.format {
                        texture_format::BC1_COLOR | texture_format::BC1_DATA => {
                            texture2ddecoder::decode_bc1(blocks, w as usize, h as usize, &mut bgra)
                        }
                        texture_format::BC3_COLOR | texture_format::BC3_DATA => {
                            texture2ddecoder::decode_bc3(blocks, w as usize, h as usize, &mut bgra)
                        }
                        texture_format::BC4 => {
                            texture2ddecoder::decode_bc4(blocks, w as usize, h as usize, &mut bgra)
                        }
                        texture_format::BC5 => {
                            texture2ddecoder::decode_bc5(blocks, w as usize, h as usize, &mut bgra)
                        }
                        texture_format::BC7_COLOR | texture_format::BC7_DATA => {
                            texture2ddecoder::decode_bc7(blocks, w as usize, h as usize, &mut bgra)
                        }
                        other => anyhow::bail!("unsupported compressed texture format {other}"),
                    }
                };
                if let Err(err) = res {
                    anyhow::bail!(
                        "failed decoding compressed texture format {} ({w}x{h}) at image {image} mip {level} slice {slice}: {err}",
                        t.format
                    );
                }
                data.reserve((w * h * 4) as usize);
                for px in bgra {
                    let [b, g, r, a] = px.to_le_bytes();
                    data.extend_from_slice(&[r, g, b, a]);
                }
            }
        }
    }

    Ok(owned::Texture {
        format: if is_hdr {
            texture_format::RGBA_HALF
        } else if texture_format::block_color(t.format) {
            texture_format::SRGB_RGBA8
        } else {
            texture_format::LINEAR_RGBA8
        },
        data,
        ..t.clone()
    })
}

#[cfg(not(feature = "desktop"))]
fn decode_blocks(t: &owned::Texture) -> owned::Texture {
    match decode_blocks_mobile(t) {
        Ok(decoded) => decoded,
        Err(err) => {
            tracing::error!(
                "mobile block texture decode failed (format={}, {}x{}, mips={}, layers={}): {err:#}",
                t.format,
                t.width,
                t.height,
                t.mip_count,
                t.layers
            );
            report_fallback(
                t.format,
                &FormatFallback::Unsupported(format!(
                    "mobile block texture decode failed: {err:#}"
                )),
            );
            // Return an explicit 1x1 diagnostic magenta pixel instead of silently zero-filling.
            owned::Texture {
                width: 1,
                height: 1,
                mip_count: 1,
                layers: 1,
                dimension: 2,
                format: texture_format::LINEAR_RGBA8,
                data: vec![0xFF, 0x00, 0xFF, 0xFF],
                ..t.clone()
            }
        }
    }
}

/// The GPU format of a block-compressed packet code (linear; a colour code samples through
/// [`wgpu::TextureFormat::add_srgb_suffix`]).
pub fn block_format(code: i32) -> Option<wgpu::TextureFormat> {
    use wgpu::TextureFormat as F;
    Some(match code {
        texture_format::BC7_COLOR | texture_format::BC7_DATA => F::Bc7RgbaUnorm,
        texture_format::BC1_COLOR | texture_format::BC1_DATA => F::Bc1RgbaUnorm,
        texture_format::BC3_COLOR | texture_format::BC3_DATA => F::Bc3RgbaUnorm,
        texture_format::BC4 => F::Bc4RUnorm,
        texture_format::BC5 => F::Bc5RgUnorm,
        texture_format::BC6H => F::Bc6hRgbUfloat,
        c if texture_format::etc_unity(c).is_some() => {
            if texture_format::etc_unity(c) == Some(45) {
                F::Etc2Rgb8Unorm
            } else {
                F::Etc2Rgba8Unorm
            }
        }
        c if texture_format::astc_unity(c).is_some() => {
            let index = (c - texture_format::ASTC_COLOR_FIRST) % 6;
            let block = [
                wgpu::AstcBlock::B4x4,
                wgpu::AstcBlock::B5x5,
                wgpu::AstcBlock::B6x6,
                wgpu::AstcBlock::B8x8,
                wgpu::AstcBlock::B10x10,
                wgpu::AstcBlock::B12x12,
            ][index as usize];
            F::Astc {
                block,
                channel: if c >= texture_format::ASTC_HDR_FIRST {
                    wgpu::AstcChannel::Hdr
                } else {
                    wgpu::AstcChannel::Unorm
                },
            }
        }
        _ => return None,
    })
}

/// Whether native blocks can retain their logical dimensions on this device.
pub fn can_upload_blocks(code: i32, width: i32, height: i32, features: wgpu::Features) -> bool {
    block_format(code).is_some_and(|format| {
        let (bw, bh) = format.block_dimensions();
        width > 0
            && height > 0
            && width % bw as i32 == 0
            && height % bh as i32 == 0
            && features.contains(format.required_features())
    })
}

/// Whether the device keeps a volume of the block format: BC and ASTC blocks need their
/// sliced-3D features; ETC2 and EAC have no 3D form (a volume of them is decoded).
fn volume_blocks(code: i32, features: wgpu::Features) -> bool {
    block_format(code).is_some_and(|format| {
        use wgpu::TextureFormat as F;
        match format {
            F::Bc1RgbaUnorm
            | F::Bc1RgbaUnormSrgb
            | F::Bc2RgbaUnorm
            | F::Bc2RgbaUnormSrgb
            | F::Bc3RgbaUnorm
            | F::Bc3RgbaUnormSrgb
            | F::Bc4RUnorm
            | F::Bc4RSnorm
            | F::Bc5RgUnorm
            | F::Bc5RgSnorm
            | F::Bc6hRgbUfloat
            | F::Bc6hRgbFloat
            | F::Bc7RgbaUnorm
            | F::Bc7RgbaUnormSrgb => {
                features.contains(wgpu::Features::TEXTURE_COMPRESSION_BC_SLICED_3D)
            }
            F::Astc { .. } => features.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC_SLICED_3D),
            _ => false,
        }
    })
}

/// The images of a compressed packet: a cubemap's six faces (and a cube array's), else one.
fn packet_images(t: &owned::Texture) -> u32 {
    if t.dimension == 3 {
        1
    } else {
        t.layers.max(1) as u32
    }
}

/// Selects compressed storage only after the render device exists. Imported ETC packets
/// retain the prior BC7 fallback; runtime ETC packets use their decoded RGBA pixels instead.
fn resolve_block_packet(t: &owned::Texture, features: wgpu::Features) -> Option<owned::Texture> {
    let upload = |code: i32| {
        can_upload_blocks(code, t.width, t.height, features)
            && (t.dimension != 3 || volume_blocks(code, features))
    };
    if texture_format::etc_bc7_fallback(t.format) {
        let etc_bpb = match texture_format::etc_unity(t.format).unwrap_or(47) {
            34 | 45 | 46 | 41 | 42 => 8usize,
            _ => 16usize,
        };
        let size = |bpb: usize| {
            packet_images(t) as usize
                * (0..t.mip_count.max(1) as u32)
                    .map(|level| {
                        let w = (t.width.max(1) as u32 >> level).max(1);
                        let h = (t.height.max(1) as u32 >> level).max(1);
                        w.div_ceil(4) as usize * h.div_ceil(4) as usize * bpb
                    })
                    .sum::<usize>()
        };
        let native_size = size(etc_bpb);
        if upload(t.format) {
            let mut packet = t.clone();
            packet.format -= texture_format::ETC_BC7_OFFSET;
            packet.data.truncate(native_size);
            return Some(packet);
        }
        let bc7 = if texture_format::block_color(t.format) {
            texture_format::BC7_COLOR
        } else {
            texture_format::BC7_DATA
        };
        if let Some(fallback) = t.data.get(native_size..)
            && fallback.len() == size(16)
            && upload(bc7)
        {
            return Some(owned::Texture {
                format: bc7,
                data: fallback.to_vec(),
                ..t.clone()
            });
        }
    } else if upload(t.format) {
        return None;
    }
    Some(decode_blocks(t))
}

/// A whole compressed mip copies its physical blocks, including a partial edge. Regions
/// keep their requested extent and must align both origins and dimensions to the footprint.
pub fn copy_extent(
    format: wgpu::TextureFormat,
    whole_mip: bool,
    source: [u32; 2],
    destination: [u32; 2],
    size: [u32; 2],
) -> Option<wgpu::Extent3d> {
    let (bw, bh) = format.block_dimensions();
    if source[0] % bw != 0
        || destination[0] % bw != 0
        || source[1] % bh != 0
        || destination[1] % bh != 0
        || (!whole_mip && (size[0] % bw != 0 || size[1] % bh != 0))
    {
        return None;
    }
    Some(wgpu::Extent3d {
        width: size[0].div_ceil(bw) * bw,
        height: size[1].div_ceil(bh) * bh,
        depth_or_array_layers: 1,
    })
}

/// Logs a texture's format fallback, once per code and reason.
fn report_fallback(code: i32, fallback: &FormatFallback) {
    static REPORTED: Mutex<BTreeSet<(i32, String)>> = Mutex::new(BTreeSet::new());
    let (FormatFallback::Unknown(why) | FormatFallback::Unsupported(why)) = fallback;
    if !REPORTED
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .insert((code, why.clone()))
    {
        return;
    }
    match fallback {
        FormatFallback::Unknown(why) => tracing::error!(
            "texture upload rejected ({why}): the texture is made as linear RGBA8 instead"
        ),
        FormatFallback::Unsupported(why) if texture_format::astc_unity(code).is_some() => {
            tracing::warn!(
                "Unbound: ASTC texture decoded to {}: {why}",
                if code >= texture_format::ASTC_HDR_FIRST {
                    "RGBA16F"
                } else {
                    "RGBA8"
                }
            );
        }
        FormatFallback::Unsupported(why) if integer_format(code).is_some() => {
            tracing::warn!("Unbound: a render texture of format code {code}: {why}")
        }
        FormatFallback::Unsupported(why) => tracing::warn!(
            "Unbound: a texture of format code {code} is kept as linear RGBA8 (8 bits per channel, not its own precision): {why}"
        ),
    }
}

/// A float as an unsigned normalized integer of `max` steps: clamped to 0..=1, rounded to the
/// nearest step; NaN is 0.
fn unorm(v: f32, max: u32) -> u32 {
    if v.is_nan() {
        0
    } else {
        (v.clamp(0.0, 1.0) * max as f32).round() as u32
    }
}

/// Signed normalized: `v` clamped to [-1, 1] in steps of 1 / `max` (round to nearest).
fn snorm(v: f32, max: u32) -> i32 {
    if v.is_nan() {
        0
    } else {
        (v.clamp(-1.0, 1.0) * max as f32).round() as i32
    }
}

/// Upload data (four f32 per texel) of a normalized 16-bit, 10-10-10-2 or signed normalized
/// 8-bit code as `format` stores it: its own format, or RGBA8 where it falls back.
pub fn norm_texels(format: wgpu::TextureFormat, data: &[u8]) -> Vec<u8> {
    let texel = format.block_copy_size(None).unwrap_or(4) as usize;
    let mut out = Vec::with_capacity(data.len() / 16 * texel);
    for chunk in data.chunks_exact(16) {
        let c: [f32; 4] = std::array::from_fn(|i| {
            f32::from_le_bytes(chunk[i * 4..i * 4 + 4].try_into().unwrap())
        });
        match format {
            wgpu::TextureFormat::R16Unorm => {
                out.extend_from_slice(&(unorm(c[0], 0xffff) as u16).to_le_bytes());
            }
            wgpu::TextureFormat::Rg16Unorm => {
                for v in &c[..2] {
                    out.extend_from_slice(&(unorm(*v, 0xffff) as u16).to_le_bytes());
                }
            }
            wgpu::TextureFormat::Rgba16Unorm => {
                for v in c {
                    out.extend_from_slice(&(unorm(v, 0xffff) as u16).to_le_bytes());
                }
            }
            // Red in the low bits, alpha in the top two.
            wgpu::TextureFormat::Rgb10a2Unorm => {
                let packed = unorm(c[0], 0x3ff)
                    | unorm(c[1], 0x3ff) << 10
                    | unorm(c[2], 0x3ff) << 20
                    | unorm(c[3], 3) << 30;
                out.extend_from_slice(&packed.to_le_bytes());
            }
            wgpu::TextureFormat::R16Snorm
            | wgpu::TextureFormat::Rg16Snorm
            | wgpu::TextureFormat::Rgba16Snorm => {
                for v in &c[..texel / 2] {
                    out.extend_from_slice(&(snorm(*v, 0x7fff) as i16).to_le_bytes());
                }
            }
            wgpu::TextureFormat::R8Snorm
            | wgpu::TextureFormat::Rg8Snorm
            | wgpu::TextureFormat::Rgba8Snorm => {
                out.extend(c[..texel].iter().map(|v| snorm(*v, 0x7f) as i8 as u8));
            }
            _ => out.extend(c.map(|v| unorm(v, 0xff) as u8)),
        }
    }
    out
}

/// Raw 8-bit four-channel readback in logical RGBA order, preserving encoded sRGB bytes.
pub fn rgba8_texel_to_rgba(format: wgpu::TextureFormat, texel: &[u8]) -> Option<[u8; 4]> {
    let pixel: [u8; 4] = texel.get(..4)?.try_into().ok()?;
    match format {
        wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Rgba8UnormSrgb => Some(pixel),
        wgpu::TextureFormat::Bgra8Unorm | wgpu::TextureFormat::Bgra8UnormSrgb => {
            Some([pixel[2], pixel[1], pixel[0], pixel[3]])
        }
        _ => None,
    }
}

/// A texel of a normalized 16-bit, 10-10-10-2 or signed normalized 8-bit format as RGBA floats
/// (a one- or two-channel one reads (r, 0, 0, 1) or (r, g, 0, 1), as the float formats do); none
/// for other formats or a short texel.
pub fn norm_texel_to_f32(
    format: wgpu::TextureFormat,
    texel: &[u8],
    unorm16_reciprocal: bool,
) -> Option<[f32; 4]> {
    const UNORM16_MAX: f32 = u16::MAX as f32;
    const UNORM16_RECIPROCAL: f32 = 1.0 / UNORM16_MAX;
    let u16_at = |i: usize| {
        let code = f32::from(u16::from_le_bytes([texel[i * 2], texel[i * 2 + 1]]));
        if unorm16_reciprocal {
            code * UNORM16_RECIPROCAL
        } else {
            code / UNORM16_MAX
        }
    };
    let i16_at = |i: usize| {
        (f32::from(i16::from_le_bytes([texel[i * 2], texel[i * 2 + 1]])) / 32767.0).max(-1.0)
    };
    // -128 and -127 both read -1.
    let i8_at = |i: usize| (f32::from(texel[i] as i8) / 127.0).max(-1.0);
    Some(match format {
        wgpu::TextureFormat::R16Snorm if texel.len() >= 2 => [i16_at(0), 0.0, 0.0, 1.0],
        wgpu::TextureFormat::Rg16Snorm if texel.len() >= 4 => [i16_at(0), i16_at(1), 0.0, 1.0],
        wgpu::TextureFormat::Rgba16Snorm if texel.len() >= 8 => {
            [i16_at(0), i16_at(1), i16_at(2), i16_at(3)]
        }
        wgpu::TextureFormat::R8Snorm if !texel.is_empty() => [i8_at(0), 0.0, 0.0, 1.0],
        wgpu::TextureFormat::Rg8Snorm if texel.len() >= 2 => [i8_at(0), i8_at(1), 0.0, 1.0],
        wgpu::TextureFormat::Rgba8Snorm if texel.len() >= 4 => {
            [i8_at(0), i8_at(1), i8_at(2), i8_at(3)]
        }
        wgpu::TextureFormat::R16Unorm if texel.len() >= 2 => [u16_at(0), 0.0, 0.0, 1.0],
        wgpu::TextureFormat::Rg16Unorm if texel.len() >= 4 => [u16_at(0), u16_at(1), 0.0, 1.0],
        wgpu::TextureFormat::Rgba16Unorm if texel.len() >= 8 => {
            [u16_at(0), u16_at(1), u16_at(2), u16_at(3)]
        }
        wgpu::TextureFormat::Rgb10a2Unorm if texel.len() >= 4 => {
            let p = u32::from_le_bytes(texel[..4].try_into().unwrap());
            let ten = |shift: u32| ((p >> shift) & 0x3ff) as f32 / 1023.0;
            [ten(0), ten(10), ten(20), (p >> 30) as f32 / 3.0]
        }
        _ => return None,
    })
}

/// Multisample color storage is sampled only when bindTextureMS exposes the samples.
/// GL retains texture storage because native plugins access its texture name.
fn multisample_color_usage(_device: &wgpu::Device, _bind_ms: bool) -> wgpu::TextureUsages {
    // SAFETY: only the backend identity is inspected while the device is alive.
    #[cfg(target_os = "linux")]
    if !_bind_ms && unsafe { _device.as_hal::<wgpu::hal::api::Vulkan>() }.is_some() {
        return wgpu::TextureUsages::RENDER_ATTACHMENT;
    }
    // Copied whole (a framebuffer fetch's copy of a multisampled target, its samples kept).
    wgpu::TextureUsages::RENDER_ATTACHMENT
        | wgpu::TextureUsages::TEXTURE_BINDING
        | wgpu::TextureUsages::COPY_SRC
        | wgpu::TextureUsages::COPY_DST
}

/// A texture's storage in the screen's channel order when it is stored as the screen is (a
/// screen camera's stand-in; the executor keeps the flag only where the screen is blue first):
/// 8-bit colors blue first, other storages as they are.
fn screen_ordered(format: wgpu::TextureFormat, screen_order: bool) -> wgpu::TextureFormat {
    match format {
        wgpu::TextureFormat::Rgba8Unorm if screen_order => wgpu::TextureFormat::Bgra8Unorm,
        _ => format,
    }
}

/// Creates (or rewrites in place, when the shape is unchanged) a texture from a packet.
/// A depth-format (Unity `RenderTextureFormat.Depth` / `Shadowmap`) render target that draws
/// through its depth attachment alone: single-sample, one layer, not a volume. Its color image is a
/// 1x1 placeholder; layered and multisampled ones keep a color image of their size, as their views
/// and resolves need.
pub fn is_depth_only(
    t: &owned::Texture,
    render_target: bool,
    samples: u32,
    layers: u32,
    volume: bool,
) -> bool {
    t.format == 5 && render_target && t.depth_bits != 0 && samples == 1 && layers == 1 && !volume
}

pub fn upload_texture(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    existing: Option<GpuTexture>,
    t: &owned::Texture,
    generation: u64,
) -> GpuTexture {
    upload_texture_with_packed(device, queue, existing, t, generation, false, &mut |desc| {
        device.create_texture(desc)
    })
}

/// [`upload_texture`] whose texture and depth texture come from `allocate` (one whose memory
/// native plugins share, `executor::plugins`). Multisampled colors and depth copies are the
/// device's own.
pub fn upload_texture_with(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    existing: Option<GpuTexture>,
    t: &owned::Texture,
    generation: u64,
    allocate: &mut dyn FnMut(&wgpu::TextureDescriptor) -> wgpu::Texture,
) -> GpuTexture {
    upload_texture_with_packed(device, queue, existing, t, generation, false, allocate)
}

/// [`upload_texture_with`] with optional native 16-bit packed Metal target storage
/// (`DeviceConventions::native_metal_packed`).
pub fn upload_texture_with_packed(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    existing: Option<GpuTexture>,
    t: &owned::Texture,
    generation: u64,
    native_metal_packed: bool,
    allocate: &mut dyn FnMut(&wgpu::TextureDescriptor) -> wgpu::Texture,
) -> GpuTexture {
    let _tex_scope =
        (!t.data.is_empty() || existing.is_none()).then(crate::stage_profile::scope_texture);
    // A packet without pixels only changes the sampler state: a block-compressed import (whose
    // managed side knows it by its pixels' format) keeps its format and blocks.
    let keep_compressed;
    let resolved;
    let t = match &existing {
        Some(e)
            if t.data.is_empty()
                && texture_format::block_compressed(e.format)
                && !texture_format::block_compressed(t.format) =>
        {
            keep_compressed = owned::Texture {
                format: e.format,
                ..t.clone()
            };
            &keep_compressed
        }
        _ if block_format(t.format).is_some() && !t.render_target => {
            resolved = resolve_block_packet(t, device.features());
            resolved.as_ref().unwrap_or(t)
        }
        _ => t,
    };
    let width = t.width.max(1) as u32;
    let height = t.height.max(1) as u32;
    let render_target = t.render_target;
    let layers = t.layers.max(1) as u32;
    // A Texture3D: its layers are depth slices (mips shrink them too).
    let volume = t.dimension == 3;
    let mip_count = gpu_mip_count(width, height, layers, volume, t.mip_count);
    let caps = norm_format_caps();
    let samples = if render_target && !volume {
        caps.resolve_msaa_samples(t.samples)
    } else {
        1
    };
    // Integer targets cannot be resolved: they are drawn with one sample.
    let samples = if samples > 1 && integer_format(t.format).is_some() {
        report_fallback(
            t.format,
            &FormatFallback::Unsupported(format!(
                "integer targets cannot be resolved, so its {samples} samples are drawn as one"
            )),
        );
        1
    } else {
        samples
    };
    let cube = t.dimension == 4 && layers == 6 && width == height;
    // A CubemapArray: six faces per cube, sampled as a cube array.
    let cube_array = t.dimension == 6 && layers >= 6 && layers % 6 == 0 && width == height;
    // Float textures retain their component count and precision. Packed
    // 11/11/10 float targets (URP's HDR camera and bloom format) keep their own precision,
    // which shows in the rounding of every pass, where the device can draw into them (not
    // as storage textures).
    // Imported textures may come block-compressed (see `texture_storage`).
    let compressed = block_format(t.format).filter(|_| !render_target);
    assert!(
        t.format != texture_format::RGB16_SNORM || !t.random_write,
        "three-channel signed targets do not support writable storage"
    );
    let storage = texture_storage(t, samples, &caps);
    if let Some(fallback) = &storage.fallback {
        report_fallback(t.format, fallback);
    }
    let native_packed = if native_metal_packed && render_target && !t.random_write && t.packed != 0
    {
        metal_packed_format(t.packed)
    } else {
        wgpu::MetalPackedFormat::None
    };
    let (format, bytes_per_pixel) = if native_packed != wgpu::MetalPackedFormat::None {
        (wgpu::TextureFormat::Rg8Unorm, 2)
    } else {
        (
            screen_ordered(storage.format, t.screen_order),
            storage.bytes_per_pixel,
        )
    };
    let color = (t.format == 0 || texture_format::block_color(t.format))
        && native_packed == wgpu::MetalPackedFormat::None;
    let srgb_format = match compressed {
        Some(format) => format.add_srgb_suffix(),
        None if format == wgpu::TextureFormat::Bgra8Unorm => wgpu::TextureFormat::Bgra8UnormSrgb,
        None => wgpu::TextureFormat::Rgba8UnormSrgb,
    };
    let sampler_key = SamplerKey {
        filter: t.filter_mode,
        wrap_u: t.wrap_u,
        wrap_v: t.wrap_v,
        wrap_w: t.wrap_w,
        aniso: t.aniso_level,
        compare: 0,
        lod_bias_bits: 0,
        base_level_only: false,
    };
    let reuse = existing.filter(|e| {
        e.width == width
            && e.height == height
            && e.mip_count == mip_count
            && e.format == t.format
            && e.layers == layers
            && e.volume == volume
            && e.array == (t.dimension == TEX2D_ARRAY)
            && e.samples == samples
            && e.bind_ms == t.bind_ms
            && e.render_target == render_target
            && e.random_write == t.random_write
            && e.screen_order == t.screen_order
            && e.packed == t.packed
            && e.native_packed == native_packed
            && e.depth_format() == (t.depth_bits != 0).then(|| depth_format(device, t.depth_bits))
    });
    let mut gpu = match reuse {
        Some(mut e) => {
            e.sampler_key = sampler_key;
            e.depth_compare = t.depth_compare;
            e.logical = t.logical;
            e.blue_first = t.blue_first;
            e.bind_groups = [None, None];
            e
        }
        None => {
            // A single-sample depth-only render target (Shadowmap / Depth) draws through its depth
            // attachment alone; keep a 1x1 placeholder for `texture` instead of a full-size color
            // image, and create `depth_copy` lazily only when a shader reads it outside a depth slot.
            let depth_only = is_depth_only(t, render_target, samples, layers, volume);
            // Copies may read any texture (Graphics.CopyTexture).
            let mut usage = wgpu::TextureUsages::TEXTURE_BINDING
                | wgpu::TextureUsages::COPY_DST
                | wgpu::TextureUsages::COPY_SRC;
            if (render_target && !depth_only) || t.format == texture_format::RGB16_SNORM {
                usage |= wgpu::TextureUsages::RENDER_ATTACHMENT;
            }
            if t.random_write && !depth_only {
                usage |= wgpu::TextureUsages::STORAGE_BINDING;
            }
            let allow_srgb_view = color && !depth_only && caps.view_formats;
            let srgb_formats = [srgb_format];
            let view_formats: &[wgpu::TextureFormat] =
                if allow_srgb_view { &srgb_formats } else { &[] };
            let physical_format = if depth_only {
                wgpu::TextureFormat::Rgba8Unorm
            } else {
                format
            };
            let color_desc = wgpu::TextureDescriptor {
                label: Some(if depth_only {
                    "unbound depth-only placeholder"
                } else {
                    "unbound texture"
                }),
                size: wgpu::Extent3d {
                    width: if depth_only { 1 } else { width },
                    height: if depth_only { 1 } else { height },
                    depth_or_array_layers: if depth_only { 1 } else { layers },
                },
                mip_level_count: if depth_only { 1 } else { mip_count },
                sample_count: 1,
                dimension: if volume && !depth_only {
                    wgpu::TextureDimension::D3
                } else {
                    wgpu::TextureDimension::D2
                },
                format: physical_format,
                usage,
                view_formats,
            };
            let texture = if !depth_only && native_packed != wgpu::MetalPackedFormat::None {
                device
                    .create_texture_metal_packed(&color_desc, native_packed)
                    .unwrap_or_else(|| allocate(&color_desc))
            } else {
                allocate(&color_desc)
            };
            // A borrowed allocation can have a different physical channel order.
            let srgb_format = texture.format().add_srgb_suffix();
            let view_dimension = if depth_only {
                None
            } else if cube {
                Some(wgpu::TextureViewDimension::Cube)
            } else if cube_array {
                Some(wgpu::TextureViewDimension::CubeArray)
            } else {
                None
            };
            let view = create_sampled_view(
                &texture,
                wgpu::TextureViewDescriptor {
                    dimension: view_dimension,
                    ..Default::default()
                },
                !depth_only && t.format == texture_format::ALPHA8,
            );
            let srgb_view = allow_srgb_view.then(|| {
                texture.create_view(&wgpu::TextureViewDescriptor {
                    format: Some(srgb_format),
                    dimension: view_dimension,
                    usage: view_usage(&texture, Some(srgb_format)),
                    ..Default::default()
                })
            });
            let storage_views = if t.random_write && !depth_only {
                (0..mip_count)
                    .map(|mip| {
                        texture.create_view(&wgpu::TextureViewDescriptor {
                            format: Some(format.remove_srgb_suffix()),
                            usage: Some(wgpu::TextureUsages::STORAGE_BINDING),
                            base_mip_level: mip,
                            mip_level_count: Some(1),
                            ..Default::default()
                        })
                    })
                    .collect()
            } else {
                Vec::new()
            };
            let volume_targets = if volume && render_target && !depth_only {
                (0..mip_count)
                    .map(|mip| {
                        let descriptor = wgpu::TextureViewDescriptor {
                            dimension: Some(wgpu::TextureViewDimension::D3),
                            base_mip_level: mip,
                            mip_level_count: Some(1),
                            ..Default::default()
                        };
                        let raw = texture.create_view(&descriptor);
                        let srgb = allow_srgb_view.then(|| {
                            texture.create_view(&wgpu::TextureViewDescriptor {
                                format: Some(srgb_format),
                                usage: view_usage(&texture, Some(srgb_format)),
                                ..descriptor
                            })
                        });
                        (raw, srgb)
                    })
                    .collect()
            } else {
                Vec::new()
            };
            let depth_texture = (render_target && t.depth_bits != 0).then(|| {
                allocate(&wgpu::TextureDescriptor {
                    label: Some("unbound render texture depth"),
                    size: wgpu::Extent3d {
                        width,
                        height,
                        depth_or_array_layers: if volume { 1 } else { layers },
                    },
                    mip_level_count: if samples == 1 { mip_count } else { 1 },
                    sample_count: samples,
                    dimension: wgpu::TextureDimension::D2,
                    format: depth_format(device, t.depth_bits),
                    // Single-sample depth targets support whole-subresource depth copies
                    // (`Graphics.CopyTexture` / `CommandBuffer.CopyTexture`, tests/projects/depthrt);
                    // multisampled ones are read by the depth copy only.
                    usage: depth_texture_usage(samples),
                    view_formats: &[],
                })
            });
            // A layered target (cube, array) is drawn into a layer at a time: this is the first's.
            let depth = depth_texture.as_ref().map(|t| {
                t.create_view(&wgpu::TextureViewDescriptor {
                    dimension: Some(wgpu::TextureViewDimension::D2),
                    mip_level_count: Some(1),
                    array_layer_count: Some(1),
                    ..Default::default()
                })
            });
            let msaa = (samples > 1).then(|| {
                let msaa_desc = wgpu::TextureDescriptor {
                    label: Some("unbound render texture msaa"),
                    size: wgpu::Extent3d {
                        width,
                        height,
                        depth_or_array_layers: 1,
                    },
                    mip_level_count: 1,
                    sample_count: samples,
                    dimension: wgpu::TextureDimension::D2,
                    format,
                    // Vulkan needs sampled usage only when shaders access the samples.
                    // Keep GL storage as a texture for native plugin interop.
                    usage: multisample_color_usage(device, t.bind_ms),
                    view_formats,
                };
                let texture = if native_packed != wgpu::MetalPackedFormat::None {
                    device
                        .create_texture_metal_packed(&msaa_desc, native_packed)
                        .unwrap_or_else(|| device.create_texture(&msaa_desc))
                } else {
                    device.create_texture(&msaa_desc)
                };
                let raw = texture.create_view(&wgpu::TextureViewDescriptor::default());
                let srgb = allow_srgb_view.then(|| {
                    texture.create_view(&wgpu::TextureViewDescriptor {
                        format: Some(texture.format().add_srgb_suffix()),
                        ..Default::default()
                    })
                });
                (raw, srgb)
            });
            // The physical padding channel is opaque even before the first draw. Initialize
            // once at allocation; subsequent draws mask alpha and clears keep it opaque.
            if t.format == texture_format::RGB16_SNORM {
                let mut encoder = device.create_command_encoder(&Default::default());
                for mip in 0..mip_count {
                    let slices = if volume {
                        (layers >> mip).max(1)
                    } else {
                        layers
                    };
                    for layer in 0..slices {
                        let view = texture.create_view(&wgpu::TextureViewDescriptor {
                            dimension: Some(if volume {
                                wgpu::TextureViewDimension::D3
                            } else {
                                wgpu::TextureViewDimension::D2
                            }),
                            base_mip_level: mip,
                            mip_level_count: Some(1),
                            base_array_layer: if volume { 0 } else { layer },
                            array_layer_count: if volume { None } else { Some(1) },
                            ..Default::default()
                        });
                        let msaa_view = msaa
                            .as_ref()
                            .filter(|_| mip == 0 && layer == 0)
                            .map(|m| &m.0);
                        let attachment = wgpu::RenderPassColorAttachment {
                            view: msaa_view.unwrap_or(&view),
                            depth_slice: volume.then_some(layer),
                            resolve_target: msaa_view.map(|_| &view),
                            ops: wgpu::Operations {
                                load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                                store: wgpu::StoreOp::Store,
                            },
                        };
                        drop(encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                            color_attachments: &[Some(attachment)],
                            ..Default::default()
                        }));
                    }
                }
                queue.submit([encoder.finish()]);
            }
            // A multisampled depth buffer cannot be sampled as a texture.
            let depth_sample_dim = if cube {
                Some(wgpu::TextureViewDimension::Cube)
            } else if cube_array {
                Some(wgpu::TextureViewDimension::CubeArray)
            } else {
                None
            };
            let depth_sample = depth_texture.as_ref().filter(|_| samples == 1).map(|t| {
                t.create_view(&wgpu::TextureViewDescriptor {
                    aspect: wgpu::TextureAspect::DepthOnly,
                    dimension: depth_sample_dim,
                    ..Default::default()
                })
            });
            let depth_msaa = depth_texture.as_ref().filter(|_| samples > 1).map(|t| {
                t.create_view(&wgpu::TextureViewDescriptor {
                    aspect: wgpu::TextureAspect::DepthOnly,
                    dimension: Some(wgpu::TextureViewDimension::D2),
                    mip_level_count: Some(1),
                    array_layer_count: Some(1),
                    ..Default::default()
                })
            });
            // Created lazily by the executor (`fill_depth_copy` / `depth_element_view`) only when a
            // draw or dispatch samples the depth outside a depth/comparison slot.
            let depth_copy = None;
            let native_depth = (t.retain_resolve && !t.bind_ms && samples > 1 && layers == 1)
                .then(|| depth_texture.as_ref())
                .flatten()
                .map(|depth| {
                    let texture = device.create_texture(&wgpu::TextureDescriptor {
                        label: Some("unbound published native depth"),
                        size: depth.size(),
                        mip_level_count: 1,
                        sample_count: 1,
                        dimension: wgpu::TextureDimension::D2,
                        format: depth.format(),
                        usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                            | wgpu::TextureUsages::TEXTURE_BINDING
                            | wgpu::TextureUsages::COPY_SRC
                            | wgpu::TextureUsages::COPY_DST,
                        view_formats: &[],
                    });
                    NativeDepthResolve {
                        view: texture.create_view(&Default::default()),
                        sample: texture.create_view(&wgpu::TextureViewDescriptor {
                            aspect: wgpu::TextureAspect::DepthOnly,
                            ..Default::default()
                        }),
                        group: None,
                    }
                });
            GpuTexture {
                texture,
                view,
                srgb_view,
                sampler_key,
                depth,
                depth_sample,
                depth_copy,
                depth_copy_dirty: false,
                depth_msaa,
                depth_only,
                depth_texture,
                msaa,
                samples,
                bind_ms: t.bind_ms,
                depth_compare: t.depth_compare,
                native_depth,
                layers,
                cube,
                cube_array,
                array: t.dimension == TEX2D_ARRAY,
                volume,
                volume_targets,
                color_target_views: Default::default(),
                depth_target_views: Default::default(),
                storage_views,
                width,
                height,
                logical: t.logical,
                screen_order: t.screen_order,
                blue_first: t.blue_first,
                packed: t.packed,
                native_packed,
                format: t.format,
                mip_count,
                mip_base: 0,
                render_target,
                random_write: t.random_write,
                auto_generate_mips: t.auto_generate_mips,
                defer_mips: t.defer_mips,
                alpha_only: t.format == 3,
                generation,
                bind_groups: [None, None],
            }
        }
    };
    gpu.generation = generation;
    gpu.auto_generate_mips = t.auto_generate_mips;
    gpu.defer_mips = t.defer_mips;

    if let (false, Some(block)) = (t.data.is_empty(), compressed) {
        // Whole format-specific blocks, including padded small mip levels; a cubemap's faces
        // (an array's slices) one after another, each its chain of levels; a volume's levels
        // each with its depth slices.
        let (block_width, block_height) = block.block_dimensions();
        let block_bytes = block.block_copy_size(None).unwrap_or(16);
        let mut offset = 0usize;
        let images = if volume { 1 } else { layers };
        'faces: for layer in 0..images {
            for level in 0..mip_count {
                let bw = (width >> level).max(1).div_ceil(block_width);
                let bh = (height >> level).max(1).div_ceil(block_height);
                let depth = if volume { (layers >> level).max(1) } else { 1 };
                let len = (bw * bh * block_bytes * depth) as usize;
                if offset + len > t.data.len() {
                    tracing::warn!(
                        "compressed texture data is shorter than its {mip_count} mip levels"
                    );
                    break 'faces;
                }
                queue.write_texture(
                    wgpu::TexelCopyTextureInfo {
                        texture: &gpu.texture,
                        mip_level: level,
                        origin: wgpu::Origin3d {
                            x: 0,
                            y: 0,
                            z: layer,
                        },
                        aspect: wgpu::TextureAspect::All,
                    },
                    &t.data[offset..offset + len],
                    wgpu::TexelCopyBufferLayout {
                        offset: 0,
                        bytes_per_row: Some(bw * block_bytes),
                        rows_per_image: Some(bh),
                    },
                    wgpu::Extent3d {
                        width: bw * block_width,
                        height: bh * block_height,
                        depth_or_array_layers: depth,
                    },
                );
                offset += len;
            }
        }
    } else if !t.data.is_empty() {
        let source_bpp = match t.format {
            c if texture_format::float_data(c) => 16,
            c => texture_format::byte_texel(c),
        };
        let mut offset = 0usize;
        // A 3D texture's data is level by level, each level all its slices.
        let images = if volume { 1 } else { layers };
        'layers: for layer in 0..images {
            for level in 0..mip_count {
                let w = (width >> level).max(1);
                let h = (height >> level).max(1);
                let d = if volume { (layers >> level).max(1) } else { 1 };
                let len = (w * h * d) as usize * source_bpp;
                if offset + len > t.data.len() {
                    tracing::warn!(
                        "texture data is shorter than its {mip_count} mip levels ({} bytes)",
                        t.data.len()
                    );
                    break 'layers;
                }
                let src = &t.data[offset..offset + len];
                offset += len;
                let converted;
                let bytes: &[u8] = match t.format {
                    // Alpha8 keeps 1-byte R8Unorm storage (sampled as (0, 0, 0, a) via view
                    // swizzle); expand to RGBA8 only when falling back without R8/swizzle support.
                    texture_format::ALPHA8 if format == wgpu::TextureFormat::Rgba8Unorm => {
                        converted = src.iter().flat_map(|&a| [0, 0, 0, a]).collect::<Vec<u8>>();
                        &converted
                    }
                    // Kept as RGBA8 where the device has no R8/RG8 storage for this use.
                    texture_format::R8_UNORM | texture_format::RG8_UNORM
                        if format == wgpu::TextureFormat::Rgba8Unorm =>
                    {
                        let n = texture_format::byte_texel(t.format);
                        converted = src
                            .chunks_exact(n)
                            .flat_map(|p| [p[0], if n == 2 { p[1] } else { 0 }, 0, 255])
                            .collect::<Vec<u8>>();
                        &converted
                    }
                    // Normalized integers from floats, in the format the texture is stored in.
                    texture_format::RG16_UNORM..=texture_format::R16_UNORM
                    | texture_format::R8_SNORM..=texture_format::RGBA8_SNORM
                    | texture_format::R16_SNORM..=texture_format::RGB16_SNORM => {
                        let mut normalized = norm_texels(format, src);
                        if t.format == texture_format::RGB16_SNORM {
                            for p in normalized.chunks_exact_mut(8) {
                                p[6..8].copy_from_slice(&32767i16.to_le_bytes());
                            }
                        }
                        converted = normalized;
                        &converted
                    }
                    2 | 6 | 9..=12 => {
                        let channels = match format {
                            wgpu::TextureFormat::R16Float | wgpu::TextureFormat::R32Float => 1,
                            wgpu::TextureFormat::Rg16Float | wgpu::TextureFormat::Rg32Float => 2,
                            _ => 4,
                        };
                        let half = matches!(
                            format,
                            wgpu::TextureFormat::R16Float
                                | wgpu::TextureFormat::Rg16Float
                                | wgpu::TextureFormat::Rgba16Float
                        );
                        let mut data = Vec::with_capacity(
                            src.len() / 16 * channels * if half { 2 } else { 4 },
                        );
                        for pixel in src.chunks_exact(16) {
                            for c in pixel[..channels * 4].chunks_exact(4) {
                                if half {
                                    data.extend_from_slice(
                                        &f32_to_f16(f32::from_le_bytes(c.try_into().unwrap()))
                                            .to_le_bytes(),
                                    );
                                } else {
                                    data.extend_from_slice(c);
                                }
                            }
                        }
                        converted = data;
                        &converted
                    }
                    _ => src,
                };
                queue.write_texture(
                    wgpu::TexelCopyTextureInfo {
                        texture: &gpu.texture,
                        mip_level: level,
                        origin: wgpu::Origin3d {
                            x: 0,
                            y: 0,
                            z: if volume { 0 } else { layer },
                        },
                        aspect: wgpu::TextureAspect::All,
                    },
                    bytes,
                    wgpu::TexelCopyBufferLayout {
                        offset: 0,
                        bytes_per_row: Some(w * bytes_per_pixel),
                        rows_per_image: Some(h),
                    },
                    wgpu::Extent3d {
                        width: w,
                        height: h,
                        depth_or_array_layers: d,
                    },
                );
            }
        }
    }
    gpu
}

/// Unity's default textures by name (`white`, `black`, ...), as 1x1 textures: colors, sampled
/// through an sRGB view in linear projects, except `bump` and `linearGray`, which hold linear data
/// (tests/projects/defaulttextures).
pub fn default_textures(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
) -> HashMap<&'static str, GpuTexture> {
    let pixel = |rgba: [u8; 4], format: i32| owned::Texture {
        width: 1,
        height: 1,
        format,
        mip_count: 1,
        data: rgba.to_vec(),
        filter_mode: 1,
        wrap_u: 0,
        wrap_v: 0,
        wrap_w: 0,
        aniso_level: 1,
        render_target: false,
        random_write: false,
        auto_generate_mips: false,
        defer_mips: false,
        retain_resolve: false,
        bind_ms: false,
        depth_compare: None,
        samples: 1,
        depth_bits: 0,
        layers: 1,
        dimension: 2,
        logical: None,
        screen_order: false,
        blue_first: false,
        packed: 0,
    };
    use texture_format::{LINEAR_RGBA8, SRGB_RGBA8};
    let mut map = HashMap::new();
    for (name, rgba, format) in [
        ("white", [255, 255, 255, 255], SRGB_RGBA8),
        ("black", [0, 0, 0, 0], SRGB_RGBA8),
        ("unbound-unassigned", [128, 128, 128, 128], SRGB_RGBA8),
        // Measured: tests/projects/resources defaults.texels (gamma color space) and
        // tests/projects/defaulttextures (linear).
        ("gray", [127, 127, 127, 127], SRGB_RGBA8),
        ("grey", [127, 127, 127, 127], SRGB_RGBA8),
        ("linearGray", [127, 127, 127, 127], LINEAR_RGBA8),
        ("linearGrey", [127, 127, 127, 127], LINEAR_RGBA8),
        ("bump", [127, 127, 255, 255], LINEAR_RGBA8),
        ("red", [255, 0, 0, 0], SRGB_RGBA8),
    ] {
        map.insert(
            name,
            upload_texture(device, queue, None, &pixel(rgba, format), 0),
        );
    }
    map.insert(
        "unity_NHxRoughness",
        upload_texture(device, queue, None, &nh_roughness_lut(), 0),
    );
    map
}

/// Built-in 256×64 normalized Blinn-Phong specular lookup table (`unity_NHxRoughness`) sampled by
/// `BRDF3_Direct` in `UnityStandardBRDF.cginc` (matches Unity 6000.0.71f1,
/// `tests/projects/surfaceshaderoptions`).
fn nh_roughness_lut() -> owned::Texture {
    const WIDTH: usize = 256;
    const HEIGHT: usize = 64;
    // Matches `LUT_RANGE = 16.0` in UnityStandardBRDF.cginc, gamma-encoded with exponent 2.2.
    const LUT_LINEAR_SCALE: f32 = 445.72195;
    let mut data = Vec::with_capacity(WIDTH * HEIGHT * 4);
    for y in 0..HEIGHT {
        let roughness = y as f32 / (HEIGHT as f32 - 0.5);
        let denom = ((1.0 - roughness) * 0.968 + 0.03).log2();
        let m = 10.0 / denom;
        let spec_power = m * m * 0.25;
        let norm = (spec_power + 2.0) / (2.0 * std::f32::consts::PI);
        for x in 0..WIDTH {
            let nh = (x as f32 / (WIDTH as f32 - 1.0)).powf(0.25);
            let linear = (nh.powf(spec_power) * norm / LUT_LINEAR_SCALE).clamp(0.0, 1.0);
            let mut gamma = if linear <= 0.0 {
                0.0
            } else if linear <= 0.0031308 {
                linear * 12.92
            } else if linear < 1.0 {
                1.055 * linear.powf(1.0 / 2.4) - 0.055
            } else {
                1.0
            };
            if x == WIDTH - 1 && roughness < 0.05 {
                gamma *= roughness / 0.05;
            }
            let v = (gamma * 255.0 + 0.5).floor().clamp(0.0, 255.0) as u8;
            data.extend_from_slice(&[v, v, v, v]);
        }
    }
    owned::Texture {
        width: WIDTH as i32,
        height: HEIGHT as i32,
        format: texture_format::SRGB_RGBA8,
        mip_count: 1,
        data,
        filter_mode: 1,
        wrap_u: 1,
        wrap_v: 1,
        wrap_w: 1,
        aniso_level: 1,
        render_target: false,
        random_write: false,
        auto_generate_mips: false,
        defer_mips: false,
        retain_resolve: false,
        bind_ms: false,
        depth_compare: None,
        samples: 1,
        depth_bits: 0,
        layers: 1,
        dimension: 2,
        logical: None,
        screen_order: false,
        blue_first: false,
        packed: 0,
    }
}

/// The mip levels a texture gets on the GPU: the requested count, at most a full chain. A
/// volume's chain follows its largest side including the depth (a 4x4x16 Texture3D has 5
/// levels, as in Unity); an array's or cube's layers never add levels.
fn gpu_mip_count(width: u32, height: u32, layers: u32, volume: bool, requested: i32) -> u32 {
    let largest = if volume {
        width.max(height).max(layers)
    } else {
        width.max(height)
    };
    (requested.max(1) as u32).min(32 - largest.max(1).leading_zeros())
}

#[cfg(test)]
mod tests {
    /// Only single-sample, single-layer depth-format targets draw through their depth alone:
    /// shadow cubemaps, arrays, volumes and multisampled depth targets keep a color image of their
    /// size, which their views, bindings and resolves need.
    #[test]
    fn only_plain_depth_targets_drop_their_color_image() {
        let t = |format, depth_bits| crate::protocol::owned::Texture {
            format,
            depth_bits,
            ..Default::default()
        };
        let depth = t(5, 24);
        assert!(super::is_depth_only(&depth, true, 1, 1, false));
        assert!(
            !super::is_depth_only(&depth, false, 1, 1, false),
            "not a render target"
        );
        assert!(
            !super::is_depth_only(&depth, true, 4, 1, false),
            "multisampled"
        );
        assert!(
            !super::is_depth_only(&depth, true, 1, 6, false),
            "a cubemap"
        );
        assert!(!super::is_depth_only(&depth, true, 1, 4, false), "an array");
        assert!(!super::is_depth_only(&depth, true, 1, 1, true), "a volume");
        assert!(
            !super::is_depth_only(&t(5, 0), true, 1, 1, false),
            "no depth bits"
        );
        assert!(
            !super::is_depth_only(&t(4, 24), true, 1, 1, false),
            "a color format"
        );
    }

    #[test]
    fn float32_render_targets_downgrade_only_when_unfilterable_and_not_random_write() {
        let caps_no_f32 = super::NormFormatCaps {
            float32_filterable: false,
            view_formats: false,
            ..super::NormFormatCaps::NONE
        };
        let caps_f32 = super::NormFormatCaps {
            float32_filterable: true,
            view_formats: true,
            ..super::NormFormatCaps::NONE
        };
        let rt = |format, random_write| crate::protocol::owned::Texture {
            format,
            render_target: true,
            random_write,
            ..Default::default()
        };

        assert_eq!(
            super::texture_storage(&rt(6, false), 1, &caps_no_f32).format,
            wgpu::TextureFormat::R16Float
        );
        assert_eq!(
            super::texture_storage(&rt(10, false), 1, &caps_no_f32).format,
            wgpu::TextureFormat::Rg16Float
        );
        assert_eq!(
            super::texture_storage(&rt(9, false), 1, &caps_no_f32).format,
            wgpu::TextureFormat::Rgba16Float
        );
        // random_write storage textures keep their exact 32-bit float layout.
        assert_eq!(
            super::texture_storage(&rt(9, true), 1, &caps_no_f32).format,
            wgpu::TextureFormat::Rgba32Float
        );
        // Adapters supporting FLOAT32_FILTERABLE keep 32-bit float render targets.
        assert_eq!(
            super::texture_storage(&rt(6, false), 1, &caps_f32).format,
            wgpu::TextureFormat::R32Float
        );
        assert_eq!(
            super::texture_storage(&rt(9, false), 1, &caps_f32).format,
            wgpu::TextureFormat::Rgba32Float
        );
        // Sampled non-render-target float32 textures (e.g. UI Toolkit shader-info textures) also
        // downgrade to filterable 16-bit float when FLOAT32_FILTERABLE is unavailable.
        let sampled_rgba32f = crate::protocol::owned::Texture {
            format: 9,
            render_target: false,
            random_write: false,
            ..Default::default()
        };
        assert_eq!(
            super::texture_storage(&sampled_rgba32f, 1, &caps_no_f32).format,
            wgpu::TextureFormat::Rgba16Float
        );
        // R16Float / Rg16Float storage textures upgrade when the device lacks 16-bit float storage.
        assert_eq!(
            super::texture_storage(&rt(11, true), 1, &caps_no_f32).format,
            wgpu::TextureFormat::R32Float
        );
        assert_eq!(
            super::texture_storage(&rt(12, true), 1, &caps_no_f32).format,
            wgpu::TextureFormat::Rgba16Float
        );
    }

    use super::*;
    use crate::protocol::{SubMeshPacket, Vector3, Vector4};

    #[cfg(target_os = "linux")]
    #[test]
    fn vulkan_multisample_color_has_only_requested_shader_access() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::VULKAN,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) =
            crate::device::block_on(instance.enumerate_adapters(wgpu::Backends::VULKAN))
                .into_iter()
                .next()
        else {
            eprintln!("skipped: no Vulkan adapter");
            return;
        };
        let (device, _) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                required_features: adapter.features()
                    & wgpu::Features::TEXTURE_ADAPTER_SPECIFIC_FORMAT_FEATURES,
                required_limits: adapter.limits(),
                ..Default::default()
            }))
            .unwrap();
        for bound in [false, true] {
            for format in [
                wgpu::TextureFormat::Rgba8Unorm,
                wgpu::TextureFormat::Rgba16Float,
            ] {
                let texture = device.create_texture(&wgpu::TextureDescriptor {
                    label: None,
                    size: wgpu::Extent3d {
                        width: 7,
                        height: 3,
                        depth_or_array_layers: 1,
                    },
                    mip_level_count: 1,
                    sample_count: 4,
                    dimension: wgpu::TextureDimension::D2,
                    format,
                    usage: multisample_color_usage(&device, bound),
                    view_formats: &[],
                });
                let raw = unsafe { texture.as_hal::<wgpu::hal::api::Vulkan>() }.unwrap();
                assert_eq!(
                    raw.raw_usage().contains(ash::vk::ImageUsageFlags::SAMPLED),
                    bound
                );
                assert!(
                    raw.raw_usage()
                        .contains(ash::vk::ImageUsageFlags::COLOR_ATTACHMENT)
                );
                assert_eq!(
                    texture
                        .usage()
                        .contains(wgpu::TextureUsages::TEXTURE_BINDING),
                    bound
                );
            }
        }
    }

    #[test]
    fn volumes_deeper_than_wide_keep_every_level() {
        // tests/projects/texturearrays: a 4x4x16 Texture3D has 5 levels; a 4x4 array of 16
        // slices has 3.
        assert_eq!(gpu_mip_count(4, 4, 16, true, 5), 5);
        assert_eq!(gpu_mip_count(4, 4, 16, false, 5), 3);
        assert_eq!(gpu_mip_count(16, 8, 12, true, 5), 5);
        assert_eq!(gpu_mip_count(64, 64, 2, true, 99), 7);
        assert_eq!(gpu_mip_count(8, 8, 1, false, 0), 1);
    }

    #[test]
    fn half_floats() {
        assert_eq!(f32_to_f16(0.0), 0);
        assert_eq!(f32_to_f16(1.0), 0x3c00);
        assert_eq!(f32_to_f16(-2.0), 0xc000);
        assert_eq!(f32_to_f16(0.5), 0x3800);
        assert_eq!(f32_to_f16(65504.0), 0x7bff);
        assert_eq!(f32_to_f16(1e9), 0x7c00);
        // Rounding up past the mantissa's last step carries into the exponent (a baked lightmap
        // texel just below 0.5 read 0.25, tests/projects/urp lightmap_shadowmask).
        let below = |v: f32| f32::from_bits(v.to_bits() - 1);
        assert_eq!(f32_to_f16(below(0.5)), 0x3800);
        assert_eq!(f32_to_f16(below(2.0)), 0x4000);
        assert_eq!(f32_to_f16(-below(1.0)), 0xbc00);
        assert_eq!(f32_to_f16(65520.0), 0x7c00);
        assert_eq!(f32_to_f16(below(6.1035156e-5)), 0x0400);
        for bits in (0u16..0x7c00).step_by(7) {
            assert_eq!(f32_to_f16(f16_to_f32(bits)), bits, "{bits:#x}");
        }
    }

    #[test]
    fn missing_uv_channels_read_the_nearest_lower_one() {
        // The 6000.0 Editor's reads (UvProbe, OpenGLCore): with uv and uv3, TEXCOORD0..3 are
        // uv, uv, uv3, uv3; with uv3 only, 0, 0, uv3, uv3.
        let at = |c: f32| {
            vec![Vector4 {
                x: c,
                y: c,
                z: 0.0,
                w: 0.0,
            }]
        };
        let mut mesh = owned::Mesh {
            positions: vec![Vector3::default()],
            indices: vec![0],
            ..Default::default()
        };
        mesh.uv[0] = at(0.1);
        mesh.uv[2] = at(0.5);
        let x = |m: &owned::Mesh| {
            let mut bytes = Vec::new();
            let (sec, _, _) = build_mesh_soa(m, &mut bytes);
            let uv0: &[Uv0Vertex] = bytemuck::cast_slice(
                &bytes[sec.uv0_offset as usize..sec.uv0_offset as usize + size_of::<Uv0Vertex>()],
            );
            let cuv: &[ColorUv123Vertex] = bytemuck::cast_slice(
                &bytes[sec.cuv_offset as usize
                    ..sec.cuv_offset as usize + size_of::<ColorUv123Vertex>()],
            );
            [
                uv0[0].uv0[0],
                cuv[0].uv123[0][0],
                cuv[0].uv123[1][0],
                cuv[0].uv123[2][0],
            ]
        };
        assert_eq!(x(&mesh), [0.1, 0.1, 0.5, 0.5]);
        mesh.uv[0].clear();
        assert_eq!(x(&mesh), [0.0, 0.0, 0.5, 0.5]);
    }

    #[test]
    fn quads_become_triangles() {
        let mesh = owned::Mesh {
            positions: vec![Vector3::default(); 4],
            indices: vec![0, 1, 2, 3],
            submeshes: vec![SubMeshPacket {
                index_start: 0,
                index_count: 4,
                topology: 2,
                base_vertex: 0,
            }],
            ..Default::default()
        };
        let mut bytes = Vec::new();
        let (sec, indices, submeshes) = build_mesh_soa(&mesh, &mut bytes);
        assert_eq!(sec.vertices, 4);
        let cuv: &[ColorUv123Vertex] = bytemuck::cast_slice(
            &bytes[sec.cuv_offset as usize
                ..sec.cuv_offset as usize + 4 * size_of::<ColorUv123Vertex>()],
        );
        assert_eq!(cuv[0].color, [1.0; 4]);
        assert_eq!(indices[..6], [0, 1, 2, 0, 2, 3]);
        assert_eq!(submeshes[0].start, 0);
        assert_eq!(submeshes[0].count, 6);
        assert_eq!(submeshes[0].quad_start, 6);
        assert_eq!(submeshes[0].quad_count, 4);
        assert_eq!(indices[6..10], [0, 1, 2, 3]);
        assert_eq!(submeshes[0].topology, Topology::Triangles);
        assert_eq!(size_of::<Vertex>(), 120);
    }

    #[test]
    fn submesh_topologies_are_unitys_mesh_topology() {
        // MeshTopology: Triangles 0, Quads 2, Lines 3, LineStrip 4, Points 5.
        let sub = |topology| SubMeshPacket {
            index_start: 0,
            index_count: 4,
            topology,
            base_vertex: 0,
        };
        let mesh = owned::Mesh {
            positions: vec![Vector3::default(); 4],
            indices: vec![0, 1, 2, 3],
            submeshes: [0, 3, 4, 5].map(sub).to_vec(),
            ..Default::default()
        };
        let mut bytes = Vec::new();
        let (_, indices, submeshes) = build_mesh_soa(&mesh, &mut bytes);
        let topologies: Vec<_> = submeshes.iter().map(|s| s.topology).collect();
        assert_eq!(
            topologies,
            [
                Topology::Triangles,
                Topology::Lines,
                Topology::LineStrip,
                Topology::Points
            ]
        );
        // Only quads rewrite their indices.
        assert_eq!(indices.len(), 16);
    }

    /// Every usage and flag: a device that does everything with the format.
    fn full() -> Option<wgpu::TextureFormatFeatures> {
        Some(wgpu::TextureFormatFeatures {
            allowed_usages: wgpu::TextureUsages::all(),
            flags: wgpu::TextureFormatFeatureFlags::all(),
        })
    }

    fn full_caps() -> NormFormatCaps {
        NormFormatCaps {
            r16: full(),
            rg16: full(),
            rgba16: full(),
            rgb10a2: full(),
            r8snorm: full(),
            rg8snorm: full(),
            rgba8snorm: full(),
            r8: full(),
            rg8: full(),
            integer_storage: (1 << 18) - 1,
            packed_float_target: true,
            r16snorm: full(),
            rg16snorm: full(),
            rgba16snorm: full(),
            packed_integer_storage: true,
            alpha_swizzle: true,
            float32_filterable: true,
            view_formats: true,
            r16f_storage: true,
            rg16f_storage: true,
            msaa_sample_mask: 1 | 2 | 4 | 8,
        }
    }

    #[test]
    fn resolve_msaa_samples_clamps_to_supported_device_counts() {
        let ios_sim = NormFormatCaps {
            msaa_sample_mask: 1 | 4,
            ..NormFormatCaps::NONE
        };
        assert_eq!(ios_sim.resolve_msaa_samples(1), 1);
        assert_eq!(ios_sim.resolve_msaa_samples(2), 1);
        assert_eq!(ios_sim.resolve_msaa_samples(3), 4);
        assert_eq!(ios_sim.resolve_msaa_samples(4), 4);
        assert_eq!(ios_sim.resolve_msaa_samples(8), 4);

        let no_msaa = NormFormatCaps {
            msaa_sample_mask: 1,
            ..NormFormatCaps::NONE
        };
        assert_eq!(no_msaa.resolve_msaa_samples(2), 1);
        assert_eq!(no_msaa.resolve_msaa_samples(4), 1);
        assert_eq!(no_msaa.resolve_msaa_samples(8), 1);

        let up_to_4 = NormFormatCaps {
            msaa_sample_mask: 1 | 2 | 4,
            ..NormFormatCaps::NONE
        };
        assert_eq!(up_to_4.resolve_msaa_samples(2), 2);
        assert_eq!(up_to_4.resolve_msaa_samples(4), 4);
        assert_eq!(up_to_4.resolve_msaa_samples(8), 4);

        assert_eq!(NormFormatCaps::NONE.resolve_msaa_samples(2), 2);
        assert_eq!(NormFormatCaps::NONE.resolve_msaa_samples(8), 8);
    }

    /// A screen camera's stand-in is stored blue first as the screen is; other storages, and
    /// textures not so marked, keep theirs.
    /// The measured packed levels (tests/projects/samplerstates Packed.*): draws keep the top
    /// bits of the 8-bit value, a Vulkan clear rounds.
    #[test]
    fn packed_levels_widen_by_repeating_their_bits() {
        assert_eq!(widen_bits(8, 5), 66);
        assert_eq!(widen_bits(31, 6), 125);
        assert_eq!(widen_bits(12, 6), 48);
        assert_eq!(widen_bits(6, 5), 49);
        assert_eq!(widen_bits(1, 1), 255);
        assert_eq!(widen_bits(0, 1), 0);
        assert_eq!(widen_bits(15, 4), 255);
        let clear = packed_clear([0.25, 0.5, 0.3, 0.7], PACKED_565_BITS, false);
        assert_eq!(
            clear.map(|v| (v * 255.0).round() as u32),
            [66, 130, 74, 255]
        );
        let clear = packed_clear([0.25, 0.5, 0.3, 0.7], PACKED_5551_BITS, false);
        assert_eq!(
            clear.map(|v| (v * 255.0).round() as u32),
            [66, 132, 74, 255]
        );
    }

    /// Where the device's writes round (Metal), each channel is the nearest of its levels, read
    /// as `level / (2^bits - 1)` (tests/projects/samplerstates `metal.jsonl` Packed.*: 0.25, 0.5,
    /// 0.3, 0.7 cleared read 8/31, 16/31, 9/31, 1 in a 1-5-5-5 target, 4/15, 8/15, 5/15, 11/15 in a
    /// 4-4-4-4 one); the 8-bit store keeps the nearest byte. 4-bit levels are exact bytes (255 is
    /// 17 * 15), 5- and 6-bit ones are not, and rounding differs from repeating the bits.
    #[test]
    fn rounded_levels_keep_the_nearest_byte() {
        for bits in [1, 4, 5, 6] {
            let levels = (1u32 << bits) - 1;
            for level in 0..=levels {
                let exact = level as f64 * 255.0 / levels as f64;
                assert!(
                    (level_byte(level, bits) as f64 - exact).abs() <= 0.5,
                    "{level}/{levels}"
                );
            }
        }
        for level in 0..=15 {
            assert_eq!(level_byte(level, 4), level * 17);
            assert_eq!(level_byte(level, 4), widen_bits(level, 4));
        }
        assert_eq!(level_byte(3, 5), 25);
        assert_eq!(widen_bits(3, 5), 24);
        assert_eq!(level_byte(11, 6), 45);
        let clear = packed_clear([0.25, 0.5, 0.3, 0.7], PACKED_5551_BITS, true);
        assert_eq!(
            clear.map(|v| (v * 255.0).round() as u32),
            [66, 132, 74, 255]
        );
        let clear = packed_clear([0.25, 0.5, 0.3, 0.7], PACKED_4444_BITS, true);
        assert_eq!(
            clear.map(|v| (v * 255.0).round() as u32),
            [68, 136, 85, 187]
        );
        assert_eq!(packed_bits(owned::PACKED_4444), Some(PACKED_4444_BITS));
        assert_eq!(packed_bits(0), None);
    }

    #[test]
    fn screen_ordered_textures_are_stored_blue_first() {
        use wgpu::TextureFormat as F;
        assert_eq!(screen_ordered(F::Rgba8Unorm, true), F::Bgra8Unorm);
        assert_eq!(screen_ordered(F::Rgba8Unorm, false), F::Rgba8Unorm);
        assert_eq!(screen_ordered(F::Rgba16Float, true), F::Rgba16Float);
        let mut stand_in = packet(0, true, false);
        stand_in.screen_order = true;
        let storage = texture_storage(&stand_in, 1, &norm_format_caps());
        assert_eq!(
            screen_ordered(storage.format, stand_in.screen_order),
            F::Bgra8Unorm
        );
    }

    fn packet(format: i32, render_target: bool, random_write: bool) -> owned::Texture {
        owned::Texture {
            width: 4,
            height: 4,
            format,
            mip_count: 1,
            render_target,
            random_write,
            samples: 1,
            layers: 1,
            dimension: 2,
            ..Default::default()
        }
    }

    fn stored(
        code: i32,
        rt: bool,
        rw: bool,
        samples: u32,
        caps: &NormFormatCaps,
    ) -> TextureStorage {
        texture_storage(&packet(code, rt, rw), samples, caps)
    }

    #[test]
    fn norm_codes_keep_their_precision() {
        use wgpu::TextureFormat as F;
        let caps = full_caps();
        for rt in [false, true] {
            for (code, format, bytes) in [
                (13, F::Rg16Unorm, 4),
                (14, F::Rgba16Unorm, 8),
                (15, F::Rgb10a2Unorm, 4),
                (16, F::R16Unorm, 2),
                (35, F::R8Snorm, 1),
                (36, F::Rg8Snorm, 2),
                (37, F::Rgba8Snorm, 4),
            ] {
                assert_eq!(
                    stored(code, rt, false, if rt { 4 } else { 1 }, &caps),
                    TextureStorage {
                        format,
                        bytes_per_pixel: bytes,
                        fallback: None
                    },
                    "code {code}, render target {rt}"
                );
            }
        }
        // The codes before them are stored as they were.
        for (code, format) in [
            (0, F::Rgba8Unorm),
            (1, F::Rgba8Unorm),
            (2, F::Rgba16Float),
            (4, F::Rg11b10Ufloat),
            (6, F::R32Float),
            (9, F::Rgba32Float),
            (10, F::Rg32Float),
            (11, F::R16Float),
            (12, F::Rg16Float),
        ] {
            let s = stored(code, true, false, 1, &caps);
            assert_eq!((s.format, s.fallback), (format, None), "code {code}");
        }
        // Packed 11/11/10 floats where the device draws into them, by the format's features;
        // else, and for a texture kernels write, half floats.
        let unpacked = NormFormatCaps {
            packed_float_target: false,
            ..caps
        };
        assert_eq!(stored(4, true, false, 1, &unpacked).format, F::Rgba16Float);
        assert_eq!(stored(4, true, true, 1, &caps).format, F::Rgba16Float);
    }

    #[test]
    fn imported_etc_selects_device_storage_and_keeps_the_retained_fallback() {
        for colour in [true, false] {
            let bc7 = [0x40u8].into_iter().chain([0; 15]).collect::<Vec<_>>();
            let mut data = vec![0; 8];
            data.extend_from_slice(&bc7);
            let packet = owned::Texture {
                format: texture_format::ETC_BC7_FIRST + i32::from(!colour),
                width: 4,
                height: 4,
                mip_count: 1,
                data,
                ..Default::default()
            };
            let native = resolve_block_packet(
                &packet,
                wgpu::Features::TEXTURE_COMPRESSION_ETC2 | wgpu::Features::TEXTURE_COMPRESSION_BC,
            )
            .unwrap();
            assert_eq!(
                native.format,
                if colour {
                    texture_format::ETC_RGB_COLOR
                } else {
                    texture_format::ETC_RGB_DATA
                }
            );
            assert_eq!(native.data, [0; 8]);
            let fallback =
                resolve_block_packet(&packet, wgpu::Features::TEXTURE_COMPRESSION_BC).unwrap();
            assert_eq!(
                fallback.format,
                if colour {
                    texture_format::BC7_COLOR
                } else {
                    texture_format::BC7_DATA
                }
            );
            assert_eq!(fallback.data, bc7);
            let decoded = resolve_block_packet(&packet, wgpu::Features::empty()).unwrap();
            assert_eq!(decoded.data, [2, 2, 2, 255].repeat(16));
            let odd = owned::Texture {
                width: 3,
                height: 2,
                ..packet
            };
            assert_eq!(
                resolve_block_packet(
                    &odd,
                    wgpu::Features::TEXTURE_COMPRESSION_ETC2
                        | wgpu::Features::TEXTURE_COMPRESSION_BC
                )
                .unwrap()
                .data,
                [2, 2, 2, 255].repeat(6)
            );
        }
    }

    #[test]
    fn etc_packet_fallback_decodes_valid_blocks_at_logical_dimensions() {
        for code in texture_format::ETC_RGB_COLOR..=texture_format::ETC_LAST {
            let alpha = texture_format::etc_unity(code) == Some(47);
            let mut block = vec![0; if alpha { 16 } else { 8 }];
            if alpha {
                block[0] = 64;
            }
            let packet = owned::Texture {
                format: code,
                width: 3,
                height: 2,
                mip_count: 1,
                data: block,
                ..Default::default()
            };
            let decoded = decode_blocks(&packet);
            assert_eq!(
                decoded.format,
                if texture_format::block_color(code) {
                    texture_format::SRGB_RGBA8
                } else {
                    texture_format::LINEAR_RGBA8
                }
            );
            assert_eq!(
                decoded.data,
                [2, 2, 2, if alpha { 64 } else { 255 }].repeat(6)
            );
        }
    }

    #[test]
    fn etc_upload_requires_etc2_and_retains_its_actual_block_size() {
        for code in texture_format::ETC_RGB_COLOR..=texture_format::ETC_LAST {
            let format = block_format(code).unwrap();
            assert_eq!(format.block_dimensions(), (4, 4));
            assert_eq!(
                format.block_copy_size(None),
                Some(if texture_format::etc_unity(code) == Some(45) {
                    8
                } else {
                    16
                })
            );
            assert!(can_upload_blocks(
                code,
                20,
                12,
                wgpu::Features::TEXTURE_COMPRESSION_ETC2
            ));
            assert!(!can_upload_blocks(
                code,
                20,
                12,
                wgpu::Features::TEXTURE_COMPRESSION_BC
            ));
            assert!(!can_upload_blocks(
                code,
                7,
                5,
                wgpu::Features::TEXTURE_COMPRESSION_ETC2
            ));
            let physical = copy_extent(format, true, [0, 0], [0, 0], [3, 1]).unwrap();
            assert_eq!((physical.width, physical.height), (4, 4));
        }
    }

    #[test]
    fn astc_upload_checks_the_actual_footprint_and_channel_feature() {
        use wgpu::Features as F;
        for code in texture_format::ASTC_COLOR_FIRST..=texture_format::ASTC_LAST {
            let format = block_format(code).unwrap();
            let (bw, bh) = format.block_dimensions();
            let feature = if code >= texture_format::ASTC_HDR_FIRST {
                F::TEXTURE_COMPRESSION_ASTC_HDR
            } else {
                F::TEXTURE_COMPRESSION_ASTC
            };
            assert!(can_upload_blocks(
                code,
                bw as i32 * 3,
                bh as i32 * 2,
                feature
            ));
            assert!(!can_upload_blocks(
                code,
                bw as i32 * 3 + 1,
                bh as i32 * 2,
                feature
            ));
            assert!(!can_upload_blocks(
                code,
                bw as i32 * 3,
                bh as i32 * 2,
                F::TEXTURE_COMPRESSION_BC
            ));
            assert!(!can_upload_blocks(code, 0, bh as i32, feature));
        }
    }

    #[test]
    fn compressed_copy_extents_distinguish_whole_mips_from_regions() {
        for code in texture_format::ASTC_COLOR_FIRST..=texture_format::ASTC_LAST {
            let format = block_format(code).unwrap();
            let (bw, bh) = format.block_dimensions();
            let small = copy_extent(format, true, [0, 0], [0, 0], [3, 2]).unwrap();
            assert_eq!((small.width, small.height), (bw, bh));
            assert!(copy_extent(format, false, [0, 0], [0, 0], [3, 2]).is_none());
            let region = copy_extent(format, false, [bw, bh], [0, 0], [bw * 2, bh]).unwrap();
            assert_eq!((region.width, region.height), (bw * 2, bh));
            assert!(copy_extent(format, false, [bw - 1, bh], [0, 0], [bw, bh]).is_none());
            assert!(copy_extent(format, false, [0, 0], [1, 0], [bw, bh]).is_none());
        }
        let bc = copy_extent(
            wgpu::TextureFormat::Bc1RgbaUnorm,
            true,
            [0, 0],
            [0, 0],
            [1, 1],
        )
        .unwrap();
        assert_eq!((bc.width, bc.height), (4, 4));
        let rgba = copy_extent(
            wgpu::TextureFormat::Rgba8Unorm,
            false,
            [1, 2],
            [3, 4],
            [3, 2],
        )
        .unwrap();
        assert_eq!((rgba.width, rgba.height), (3, 2));
    }

    #[test]
    fn astc_hdr_fallback_preserves_partial_extent_and_radiance() {
        // texturecompression write.astchdr.loaded: one constant HDR block.
        let t = owned::Texture {
            width: 3,
            height: 2,
            format: texture_format::ASTC_HDR_FIRST + 2,
            mip_count: 1,
            data: vec![
                0xfc, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x3e, 0x80, 0x40, 0x00, 0x43,
                0x00, 0x38,
            ],
            ..owned::Texture::default()
        };
        let decoded = decode_blocks(&t);
        assert_eq!(
            (decoded.width, decoded.height, decoded.format),
            (3, 2, texture_format::RGBA_HALF)
        );
        let pixels: Vec<f32> = decoded
            .data
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
            .collect();
        assert_eq!(pixels, [1.5, 2.25, 3.5, 0.5].repeat(6));
    }

    #[test]
    fn mobile_decode_blocks_preserves_bc6h_and_astc_hdr_and_rejects_malformed() {
        // 1) ASTC_HDR void-extent block (radiance > 1.0) decodes to RGBA_HALF (4×f32/texel).
        let astc_hdr = owned::Texture {
            width: 3,
            height: 2,
            format: texture_format::ASTC_HDR_FIRST + 2, // ASTC_HDR_6x6
            mip_count: 1,
            data: vec![
                0xfc, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x3e, 0x80, 0x40, 0x00, 0x43,
                0x00, 0x38,
            ],
            ..owned::Texture::default()
        };
        let dec_astc = decode_blocks_mobile(&astc_hdr).expect("ASTC_HDR decode");
        assert_eq!(dec_astc.format, texture_format::RGBA_HALF);
        let astc_px: Vec<f32> = dec_astc
            .data
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
            .collect();
        assert_eq!(astc_px, [1.5, 2.25, 3.5, 0.5].repeat(6));

        // 2) BC6H unsigned HDR block (Mode 11 = 0b00011, 1-subset 10-bit endpoints) encoding
        //    ~(4.0, 2.0, 0.5) must decode to RGBA_HALF preserving HDR values > 1.0 (not misrouted to BC7!).
        let bc6h_bits: u128 = 0x03u128
            | (561u128 << 5)   // R0 ≈ 4.0
            | (528u128 << 15)  // G0 ≈ 2.0
            | (462u128 << 25)  // B0 ≈ 0.5
            | (561u128 << 35)  // R1 ≈ 4.0
            | (528u128 << 45)  // G1 ≈ 2.0
            | (462u128 << 55); // B1 ≈ 0.5
        let bc6h_blocks = bc6h_bits.to_le_bytes().to_vec();
        let bc6h_tex = owned::Texture {
            width: 4,
            height: 4,
            format: texture_format::BC6H,
            mip_count: 1,
            data: bc6h_blocks.clone(),
            ..owned::Texture::default()
        };
        let dec_bc6h = decode_blocks_mobile(&bc6h_tex).expect("BC6H decode");
        assert_eq!(dec_bc6h.format, texture_format::RGBA_HALF);
        let r = f32::from_le_bytes(dec_bc6h.data[0..4].try_into().unwrap());
        let g = f32::from_le_bytes(dec_bc6h.data[4..8].try_into().unwrap());
        let b = f32::from_le_bytes(dec_bc6h.data[8..12].try_into().unwrap());
        let a = f32::from_le_bytes(dec_bc6h.data[12..16].try_into().unwrap());
        assert!(
            (r - 4.0).abs() < 0.15 && (g - 2.0).abs() < 0.1 && (b - 0.5).abs() < 0.05,
            "BC6H HDR decode mismatch: ({r}, {g}, {b}, {a})"
        );
        assert_eq!(a, 1.0);

        // Signed BC6H control via shared unbound-bundle decoder (must decode negative/signed endpoints).
        let signed_bc6h_bits: u128 = 0x03u128
            | (0x380u128 << 5)  // negative signed 10-bit R0
            | (0x100u128 << 15) // positive signed 10-bit G0
            | (0x080u128 << 25) // positive signed 10-bit B0
            | (0x380u128 << 35)
            | (0x100u128 << 45)
            | (0x080u128 << 55);
        let signed_f32 = unbound_bundle::bundle::decode_bc6h_to_rgba_f32(
            &signed_bc6h_bits.to_le_bytes(),
            4,
            4,
            true,
        )
        .expect("signed BC6H decode");
        let sr = f32::from_le_bytes(signed_f32[0..4].try_into().unwrap());
        assert!(sr < 0.0, "signed BC6H red={sr} should be negative");

        #[cfg(feature = "desktop")]
        {
            // Compare pure-Rust ASTC HDR decoder against astcenc decompression across 4x4, 6x6,
            // 8x8, 10x10, and 12x12 footprints on rich multi-partition HDR+alpha gradients.
            let cases = [
                (
                    unbound_assets::texture::BlockFormat::AstcHdr4x4,
                    texture_format::ASTC_HDR_FIRST,
                    8u32,
                    8u32,
                ),
                (
                    unbound_assets::texture::BlockFormat::AstcHdr6x6,
                    texture_format::ASTC_HDR_FIRST + 2,
                    12u32,
                    12u32,
                ),
                (
                    unbound_assets::texture::BlockFormat::AstcHdr8x8,
                    texture_format::ASTC_HDR_FIRST + 3,
                    16u32,
                    16u32,
                ),
                (
                    unbound_assets::texture::BlockFormat::AstcHdr10x10,
                    texture_format::ASTC_HDR_FIRST + 4,
                    10u32,
                    10u32,
                ),
                (
                    unbound_assets::texture::BlockFormat::AstcHdr12x12,
                    texture_format::ASTC_HDR_FIRST + 5,
                    12u32,
                    12u32,
                ),
            ];
            for (bf, proto_fmt, w, h) in cases {
                let mut src_hdr = Vec::with_capacity((w * h * 4) as usize);
                for y in 0..h {
                    for x in 0..w {
                        let u = x as f32 / (w - 1).max(1) as f32;
                        let v = y as f32 / (h - 1).max(1) as f32;
                        // Two-quadrant high-contrast HDR + varying alpha exercises multi-partition,
                        // dual-plane, and trit/quint BISE modes in astcenc.
                        let (r, g, b, a) = if (x + y) % 5 < 2 {
                            (0.25 + u * 6.0, 2.5 * v, 0.1 + 0.8 * u * v, 0.25 + 0.75 * v)
                        } else {
                            (
                                4.5 * (1.0 - u),
                                0.2 + 3.0 * u,
                                1.8 * (1.0 - v),
                                1.0 - 0.5 * u,
                            )
                        };
                        src_hdr.extend_from_slice(&[r, g, b, a]);
                    }
                }
                let src_bytes: Vec<u8> = src_hdr.iter().flat_map(|f| f.to_le_bytes()).collect();
                let astc_blocks = unbound_assets::texture::compress_level(bf, &src_bytes, w, h);
                let tex = owned::Texture {
                    width: w as i32,
                    height: h as i32,
                    format: proto_fmt,
                    mip_count: 1,
                    data: astc_blocks,
                    ..owned::Texture::default()
                };
                let mobile = decode_blocks_mobile(&tex)
                    .unwrap_or_else(|e| panic!("mobile decode failed for {bf:?}: {e:#}"));
                let desktop = decode_blocks(&tex);
                assert_eq!(mobile.format, texture_format::RGBA_HALF);
                assert_eq!(mobile.data.len(), desktop.data.len());
                for (i, (mb, db)) in mobile
                    .data
                    .chunks_exact(4)
                    .zip(desktop.data.chunks_exact(4))
                    .enumerate()
                {
                    let mv = f32::from_le_bytes(mb.try_into().unwrap());
                    let dv = f32::from_le_bytes(db.try_into().unwrap());
                    let tol = 1e-2f32.max(dv.abs() * 1e-2);
                    assert!(
                        (mv - dv).abs() <= tol,
                        "ASTC HDR {bf:?} mismatch at channel {i}: mobile={mv} vs astcenc={dv}"
                    );
                }
            }
        }

        // 3) BC7 LDR block (mode 6 constant color) decodes to SRGB_RGBA8 cleanly.
        let bc7_block: Vec<u8> = vec![
            0x40, 0xFE, 0xFF, 0x80, 0x40, 0x20, 0x10, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00,
        ];
        let bc7_tex = owned::Texture {
            width: 4,
            height: 4,
            format: texture_format::BC7_COLOR,
            mip_count: 1,
            data: bc7_block,
            ..owned::Texture::default()
        };
        let dec_bc7 = decode_blocks_mobile(&bc7_tex).expect("BC7 decode");
        assert_eq!(dec_bc7.format, texture_format::SRGB_RGBA8);
        assert_eq!(dec_bc7.data.len(), 4 * 4 * 4);

        // 4) Malformed/truncated blocks and unknown format codes must fail loudly (never silent black).
        let truncated_bc6h = owned::Texture {
            width: 4,
            height: 4,
            format: texture_format::BC6H,
            mip_count: 1,
            data: vec![0u8; 4],
            ..owned::Texture::default()
        };
        assert!(decode_blocks_mobile(&truncated_bc6h).is_err());

        let bad_astc_hdr = owned::Texture {
            width: 4,
            height: 4,
            format: texture_format::ASTC_HDR_FIRST,
            mip_count: 1,
            data: vec![0u8; 16], // reserved R=0 block mode
            ..owned::Texture::default()
        };
        assert!(decode_blocks_mobile(&bad_astc_hdr).is_err());

        let unknown_fmt = owned::Texture {
            width: 4,
            height: 4,
            format: 999,
            mip_count: 1,
            data: vec![0u8; 16],
            ..owned::Texture::default()
        };
        assert!(decode_blocks_mobile(&unknown_fmt).is_err());
    }

    /// Block-compressed imports keep their format (render targets never are), and a device
    /// without BC formats gets what the blocks decode to.
    #[test]
    fn block_codes_are_stored_compressed_or_decoded() {
        use wgpu::TextureFormat as F;
        for (code, format) in [
            (texture_format::BC1_COLOR, F::Bc1RgbaUnorm),
            (texture_format::BC3_DATA, F::Bc3RgbaUnorm),
            (texture_format::BC4, F::Bc4RUnorm),
            (texture_format::BC5, F::Bc5RgUnorm),
            (texture_format::BC6H, F::Bc6hRgbUfloat),
            (texture_format::BC7_COLOR, F::Bc7RgbaUnorm),
        ] {
            let s = stored(code, false, false, 1, &full_caps());
            assert_eq!((s.format, s.fallback), (format, None), "code {code}");
        }
        // One BC1 block: c0 = white, c1 = black, every texel index 1 (c1), as a 2x2 level.
        let t = owned::Texture {
            width: 2,
            height: 2,
            format: texture_format::BC1_COLOR,
            mip_count: 1,
            data: vec![0xff, 0xff, 0, 0, 0x55, 0x55, 0x55, 0x55],
            ..owned::Texture::default()
        };
        let decoded = decode_blocks(&t);
        assert_eq!(decoded.format, texture_format::SRGB_RGBA8);
        assert_eq!(decoded.data, [0, 0, 0, 255].repeat(4));
        let bc4 = decode_blocks(&owned::Texture {
            format: texture_format::BC4,
            ..t
        });
        assert_eq!(bc4.format, texture_format::LINEAR_RGBA8);
    }

    /// A compressed cubemap's faces decode one after another, each its chain of levels; a
    /// volume's packet is one image.
    #[test]
    fn compressed_cube_faces_decode_in_turn() {
        // One BC1 block per face: c0 = white, c1 = black; even faces index c0, odd ones c1.
        let white = [0xff, 0xff, 0, 0, 0, 0, 0, 0];
        let black = [0xff, 0xff, 0, 0, 0x55, 0x55, 0x55, 0x55];
        let data: Vec<u8> = (0..6)
            .flat_map(|face| if face % 2 == 0 { white } else { black })
            .collect();
        let t = owned::Texture {
            width: 4,
            height: 4,
            format: texture_format::BC1_COLOR,
            mip_count: 1,
            layers: 6,
            dimension: 4,
            data,
            ..owned::Texture::default()
        };
        assert_eq!(packet_images(&t), 6);
        let decoded = decode_blocks(&t);
        assert_eq!(decoded.data.len(), 6 * 16 * 4);
        for face in 0..6 {
            let texel = &decoded.data[face * 64..face * 64 + 4];
            let expected = if face % 2 == 0 {
                [255, 255, 255, 255]
            } else {
                [0, 0, 0, 255]
            };
            assert_eq!(texel, expected, "face {face}");
        }
        assert_eq!(packet_images(&owned::Texture { dimension: 3, ..t }), 1);
    }

    /// A compressed volume's levels each decode all their depth slices (two 4x4 slices then one
    /// 2x2 slice here), and its blocks stay compressed only where the device has their 3D form.
    #[test]
    fn compressed_volumes_decode_every_depth_slice() {
        let white = [0xff, 0xff, 0, 0, 0, 0, 0, 0];
        let black = [0xff, 0xff, 0, 0, 0x55, 0x55, 0x55, 0x55];
        let data: Vec<u8> = [white, black, white].concat();
        let t = owned::Texture {
            width: 4,
            height: 4,
            format: texture_format::BC1_COLOR,
            mip_count: 2,
            layers: 2,
            dimension: 3,
            data,
            ..owned::Texture::default()
        };
        let decoded = decode_blocks(&t);
        assert_eq!(decoded.data.len(), (16 + 16 + 4) * 4);
        assert_eq!(&decoded.data[0..4], [255, 255, 255, 255]);
        assert_eq!(&decoded.data[64..68], [0, 0, 0, 255]);
        assert_eq!(&decoded.data[128..132], [255, 255, 255, 255]);
        use wgpu::Features as F;
        let bc = F::TEXTURE_COMPRESSION_BC;
        assert!(resolve_block_packet(&t, bc | F::TEXTURE_COMPRESSION_BC_SLICED_3D).is_none());
        let fallback = resolve_block_packet(&t, bc).unwrap();
        assert_eq!(fallback.format, texture_format::SRGB_RGBA8);
        // A 2D texture needs no 3D form; an array neither.
        for dimension in [2, 5] {
            assert!(
                resolve_block_packet(
                    &owned::Texture {
                        dimension,
                        ..t.clone()
                    },
                    bc
                )
                .is_none()
            );
        }
        assert!(!volume_blocks(texture_format::ETC_RGB_DATA, F::all()));
    }

    /// One- and two-channel 8-bit uploads keep their channels.
    #[test]
    fn one_and_two_channel_codes_keep_their_channels() {
        for (code, format, bytes) in [
            (texture_format::R8_UNORM, wgpu::TextureFormat::R8Unorm, 1),
            (texture_format::RG8_UNORM, wgpu::TextureFormat::Rg8Unorm, 2),
        ] {
            let s = stored(code, false, false, 1, &full_caps());
            assert_eq!((s.format, s.bytes_per_pixel), (format, bytes));
            assert!(s.fallback.is_none());
            assert_eq!(texture_format::byte_texel(code), bytes as usize);
            // Render textures of the format share it (copies between them and textures).
            assert_eq!(stored(code, true, false, 4, &full_caps()).format, format);
            let none = NormFormatCaps {
                r8: None,
                rg8: None,
                ..full_caps()
            };
            let s = stored(code, false, false, 1, &none);
            assert_eq!(
                (s.format, s.bytes_per_pixel),
                (wgpu::TextureFormat::Rgba8Unorm, 4)
            );
            assert!(matches!(s.fallback, Some(FormatFallback::Unsupported(_))));
        }
    }

    #[test]
    fn alpha8_uses_single_channel_r8_when_swizzle_and_r8_supported() {
        let caps = full_caps();
        let s = stored(texture_format::ALPHA8, false, false, 1, &caps);
        assert_eq!(
            (s.format, s.bytes_per_pixel),
            (wgpu::TextureFormat::R8Unorm, 1)
        );
        assert!(s.fallback.is_none());

        let no_swizzle = NormFormatCaps {
            alpha_swizzle: false,
            ..caps
        };
        let fallback_swizzle = stored(texture_format::ALPHA8, false, false, 1, &no_swizzle);
        assert_eq!(
            (fallback_swizzle.format, fallback_swizzle.bytes_per_pixel),
            (wgpu::TextureFormat::Rgba8Unorm, 4)
        );

        let no_r8 = NormFormatCaps { r8: None, ..caps };
        let fallback_r8 = stored(texture_format::ALPHA8, false, false, 1, &no_r8);
        assert_eq!(
            (fallback_r8.format, fallback_r8.bytes_per_pixel),
            (wgpu::TextureFormat::Rgba8Unorm, 4)
        );
        assert!(matches!(
            fallback_r8.fallback,
            Some(FormatFallback::Unsupported(_))
        ));
    }

    #[test]
    fn unknown_codes_are_rejected() {
        for code in [-1, texture_format::RGB16_SNORM + 1, 99, i32::MAX] {
            let s = stored(code, true, false, 1, &full_caps());
            assert_eq!(s.format, wgpu::TextureFormat::Rgba8Unorm);
            assert!(
                matches!(s.fallback, Some(FormatFallback::Unknown(_))),
                "code {code}: {:?}",
                s.fallback
            );
        }
        assert!(norm_format(12, &full_caps(), true, false, 1).is_err());
    }

    #[test]
    fn stored_depth_reads_only_where_the_sampler_opt_in_is_accepted() {
        let info = |vendor, backend| wgpu::AdapterInfo {
            name: String::new(),
            vendor,
            device: 0,
            device_type: wgpu::DeviceType::DiscreteGpu,
            device_pci_bus_id: String::new(),
            driver: String::new(),
            driver_info: String::new(),
            backend,
            subgroup_min_size: 0,
            subgroup_max_size: 0,
            transient_saves_memory: None,
            limit_bucket: None,
        };
        // NVIDIA OpenGL and Vulkan (measured); not Metal (compares as the macOS Editor does),
        // nor other vendors' drivers.
        let nv_gl = info(NVIDIA_VENDOR_ID, wgpu::Backend::Gl);
        let nv_vk = info(NVIDIA_VENDOR_ID, wgpu::Backend::Vulkan);
        let metal = info(0x106b, wgpu::Backend::Metal);
        let amd_vk = info(0x1002, wgpu::Backend::Vulkan);
        assert!(stored_depth_reads(&nv_gl));
        assert!(stored_depth_reads(&nv_vk));
        assert!(!stored_depth_reads(&metal));
        assert!(!stored_depth_reads(&amd_vk));
        // Only unmeasured non-Metal devices without stored-depth reads warn on fallback.
        assert!(!warns_stored_depth_fallback(&nv_gl));
        assert!(!warns_stored_depth_fallback(&nv_vk));
        assert!(!warns_stored_depth_fallback(&metal));
        assert!(warns_stored_depth_fallback(&amd_vk));
        // Where the device cannot read stored depth, a texture that turns comparison off still
        // compares (mode 4) instead of asking for the native state.
        assert_eq!(depth_comparison_mode(Some(false), false, false), 4);
        assert_eq!(
            depth_comparison_mode(Some(false), false, true),
            STORED_DEPTH
        );
    }

    #[test]
    fn vulkan_shadow_sampler_uses_strict_greater_when_measured() {
        // OpenGL Core (non-reversed Z): LessEqual.
        assert_eq!(
            sampler_compare_function(4, false, false),
            Some(wgpu::CompareFunction::LessEqual)
        );
        // Unity 6000.0 Vulkan (reversed Z): strict Greater.
        assert_eq!(
            sampler_compare_function(4, true, true),
            Some(wgpu::CompareFunction::Greater)
        );
        // Unity 6000.0 Metal (reversed Z) and unmeasured release families: GreaterEqual.
        assert_eq!(
            sampler_compare_function(4, true, false),
            Some(wgpu::CompareFunction::GreaterEqual)
        );
        assert_eq!(sampler_compare_function(0, true, true), None);
        assert_eq!(
            sampler_compare_function(STORED_DEPTH, true, true),
            Some(wgpu::CompareFunction::LessEqual)
        );
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn metal_sampler_permits_anisotropic_nearest_mip_without_lod_bias() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::METAL,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) =
            crate::device::block_on(instance.enumerate_adapters(wgpu::Backends::METAL))
                .into_iter()
                .next()
        else {
            return;
        };
        let (device, _queue) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                label: Some("metal sampler nearest-mip test"),
                required_features: wgpu::Features::empty(),
                required_limits: adapter.limits(),
                ..Default::default()
            }))
            .expect("Metal device");

        assert!(device.native_sampler_anisotropic_nearest_mip());
        assert_eq!(device.native_sampler_lod_bias_limit(), None);

        // Bilinear (filter=1, nearest mip) with forced anisotropy (aniso=9) succeeds cleanly.
        let guard = device.push_error_scope(wgpu::ErrorFilter::Validation);
        let key = SamplerKey {
            filter: 1,
            wrap_u: 0,
            wrap_v: 0,
            wrap_w: 0,
            compare: 0,
            aniso: 9,
            base_level_only: false,
            lod_bias_bits: 0,
        };
        let _sampler = create_sampler(&device, key, true, false);
        assert!(
            crate::device::block_on(guard.pop()).is_none(),
            "Metal should allow Nearest mipmap filter with anisotropy_clamp > 1 at zero LOD bias"
        );

        // Nonzero LOD bias on Metal must still fail validation.
        let guard = device.push_error_scope(wgpu::ErrorFilter::Validation);
        let desc = wgpu::SamplerDescriptor {
            mag_filter: wgpu::FilterMode::Linear,
            min_filter: wgpu::FilterMode::Linear,
            mipmap_filter: wgpu::MipmapFilterMode::Nearest,
            anisotropy_clamp: 9,
            ..Default::default()
        };
        let _biased = device.create_sampler_with_texture_comparison(&desc, 1.0, [false; 3], false);
        assert!(
            crate::device::block_on(guard.pop()).is_some(),
            "Metal must still reject nonzero sampler LOD bias"
        );
    }

    #[test]
    fn packed_unsigned_targets_kernels_cannot_write_are_kept_wide() {
        let code = texture_format::RGB10A2_UINT;
        let caps = NormFormatCaps {
            packed_integer_storage: false,
            ..full_caps()
        };
        // A target kernels write, on a device that cannot let them (Metal): four unsigned
        // 32-bit channels, warned, where it panicked before.
        let wide = stored(code, true, true, 1, &caps);
        assert_eq!(wide.format, wgpu::TextureFormat::Rgba32Uint);
        assert_eq!(wide.bytes_per_pixel, 16);
        assert!(
            matches!(&wide.fallback, Some(FormatFallback::Unsupported(why)) if why.contains("Rgb10a2Uint")),
            "{:?}",
            wide.fallback
        );
        // Without random writes, or where kernels may write it, the format itself.
        for (rw, caps) in [(false, caps), (true, full_caps())] {
            let own = stored(code, true, rw, 1, &caps);
            assert_eq!(
                (own.format, own.bytes_per_pixel),
                (wgpu::TextureFormat::Rgb10a2Uint, 4)
            );
            assert!(own.fallback.is_none());
        }
    }

    #[test]
    fn norm16_without_the_device_feature_falls_back_to_rgba8() {
        let caps = NormFormatCaps {
            r16: None,
            rg16: None,
            rgba16: None,
            rgb10a2: full(),
            r8snorm: full(),
            rg8snorm: full(),
            rgba8snorm: full(),
            r8: full(),
            rg8: full(),
            integer_storage: 0,
            packed_float_target: false,
            ..NormFormatCaps::NONE
        };
        for code in [13, 14, 16] {
            let s = stored(code, true, false, 1, &caps);
            assert_eq!(s.format, wgpu::TextureFormat::Rgba8Unorm, "code {code}");
            assert_eq!(s.bytes_per_pixel, 4);
            assert!(
                matches!(&s.fallback, Some(FormatFallback::Unsupported(why)) if why.contains("TEXTURE_FORMAT_16BIT_NORM")),
                "code {code}: {:?}",
                s.fallback
            );
        }
        assert_eq!(
            stored(15, true, false, 1, &caps).format,
            wgpu::TextureFormat::Rgb10a2Unorm
        );
        // Before the renderer reads the device, every one of them falls back.
        for code in [13, 14, 15, 16, 35, 36, 37] {
            assert!(
                stored(code, false, false, 1, &NormFormatCaps::NONE)
                    .fallback
                    .is_some()
            );
        }
    }

    /// WebGPU's guaranteed features (no adapter-specific ones) do not let 16-bit normalized
    /// formats be drawn into: plain textures fall back too, so copies between them and render
    /// textures of the format keep working.
    #[test]
    fn norm_formats_follow_the_devices_format_features() {
        use wgpu::{Features, TextureFormat as F};
        let guaranteed = |f: F, features: Features| Some(f.guaranteed_format_features(features));
        let caps = NormFormatCaps {
            r16: guaranteed(F::R16Unorm, Features::TEXTURE_FORMAT_16BIT_NORM),
            rg16: guaranteed(F::Rg16Unorm, Features::TEXTURE_FORMAT_16BIT_NORM),
            rgba16: guaranteed(F::Rgba16Unorm, Features::TEXTURE_FORMAT_16BIT_NORM),
            rgb10a2: guaranteed(F::Rgb10a2Unorm, Features::empty()),
            r8snorm: guaranteed(F::R8Snorm, Features::empty()),
            rg8snorm: guaranteed(F::Rg8Snorm, Features::empty()),
            rgba8snorm: guaranteed(F::Rgba8Snorm, Features::empty()),
            r8: full(),
            rg8: full(),
            integer_storage: 0,
            packed_float_target: false,
            ..NormFormatCaps::NONE
        };
        for code in [13, 14, 16] {
            for rt in [false, true] {
                assert_eq!(stored(code, rt, false, 1, &caps).format, F::Rgba8Unorm);
            }
        }
        // 10-10-10-2 is drawn into, blended and resolved at 4 samples everywhere, but not at 2
        // or as storage unless the adapter says so.
        assert_eq!(stored(15, true, false, 4, &caps).format, F::Rgb10a2Unorm);
        assert_eq!(stored(15, true, false, 2, &caps).format, F::Rgba8Unorm);
        assert_eq!(stored(15, true, true, 1, &caps).format, F::Rgba8Unorm);
    }

    /// Kernels write every one of the formats where the device lets them read and write it.
    #[test]
    fn kernels_write_the_formats_the_device_stores_for_them() {
        use wgpu::TextureFormat as F;
        let caps = full_caps();
        for (code, format, bytes) in [
            (13, F::Rg16Unorm, 4),
            (14, F::Rgba16Unorm, 8),
            (15, F::Rgb10a2Unorm, 4),
            (16, F::R16Unorm, 2),
        ] {
            assert_eq!(
                stored(code, true, true, 1, &caps),
                TextureStorage {
                    format,
                    bytes_per_pixel: bytes,
                    fallback: None
                },
                "code {code}"
            );
        }
    }

    /// Where the device cannot let kernels read and write a format (no storage binding, or
    /// read-only/write-only access only), its RW render textures fall back, loudly; the same
    /// format without kernel writes is kept.
    #[test]
    fn kernel_writes_follow_the_devices_storage_features() {
        use wgpu::{TextureFormatFeatureFlags as Flags, TextureUsages as U};
        let without = |usages: U, flags: Flags| {
            Some(wgpu::TextureFormatFeatures {
                allowed_usages: U::all() - usages,
                flags: Flags::all() - flags,
            })
        };
        for features in [
            without(U::STORAGE_BINDING, Flags::empty()),
            without(U::empty(), Flags::STORAGE_READ_WRITE),
            without(U::empty(), Flags::STORAGE_WRITE_ONLY),
        ] {
            let caps = NormFormatCaps {
                r16: features,
                rg16: features,
                rgba16: features,
                rgb10a2: features,
                r8snorm: features,
                rg8snorm: features,
                rgba8snorm: features,
                r8: full(),
                rg8: full(),
                integer_storage: 0,
                packed_float_target: false,
                ..NormFormatCaps::NONE
            };
            for code in [13, 14, 15, 16] {
                let s = stored(code, true, true, 1, &caps);
                assert_eq!(s.format, wgpu::TextureFormat::Rgba8Unorm, "code {code}");
                assert!(
                    matches!(&s.fallback, Some(FormatFallback::Unsupported(why)) if why.contains("kernels read and write")),
                    "code {code}: {:?}",
                    s.fallback
                );
                assert_eq!(stored(code, true, false, 1, &caps).fallback, None);
            }
        }
        // Without TEXTURE_FORMAT_16BIT_NORM, kernels cannot write the 16-bit formats either.
        let caps = NormFormatCaps {
            r16: None,
            rg16: None,
            rgba16: None,
            rgb10a2: full(),
            r8snorm: full(),
            rg8snorm: full(),
            rgba8snorm: full(),
            r8: full(),
            rg8: full(),
            integer_storage: 0,
            packed_float_target: false,
            ..NormFormatCaps::NONE
        };
        for code in [13, 14, 16] {
            assert!(
                matches!(&stored(code, true, true, 1, &caps).fallback, Some(FormatFallback::Unsupported(why)) if why.contains("TEXTURE_FORMAT_16BIT_NORM")),
                "code {code}"
            );
        }
        // WebGPU's guaranteed features give the 16-bit formats read-only/write-only storage but
        // no drawing into them: they fall back, kernel writes or not.
        let guaranteed = |f: wgpu::TextureFormat| {
            Some(f.guaranteed_format_features(wgpu::Features::TEXTURE_FORMAT_16BIT_NORM))
        };
        let caps = NormFormatCaps {
            r16: guaranteed(wgpu::TextureFormat::R16Unorm),
            rg16: guaranteed(wgpu::TextureFormat::Rg16Unorm),
            rgba16: guaranteed(wgpu::TextureFormat::Rgba16Unorm),
            rgb10a2: full(),
            r8snorm: full(),
            rg8snorm: full(),
            rgba8snorm: full(),
            r8: full(),
            rg8: full(),
            integer_storage: 0,
            packed_float_target: false,
            ..NormFormatCaps::NONE
        };
        for code in [13, 14, 16] {
            assert_eq!(
                stored(code, true, true, 1, &caps).format,
                wgpu::TextureFormat::Rgba8Unorm
            );
        }
    }

    fn floats(texels: &[[f32; 4]]) -> Vec<u8> {
        texels
            .iter()
            .flatten()
            .flat_map(|v| v.to_le_bytes())
            .collect()
    }

    #[test]
    fn snorm_texels_keep_their_sign() {
        use wgpu::TextureFormat as F;
        let floats = |v: [f32; 4]| v.iter().flat_map(|f| f.to_le_bytes()).collect::<Vec<u8>>();
        // Clamped to [-1, 1], nearest of 255 steps; NaN stores 0.
        let data = floats([-1.5, -0.5, 0.25, f32::NAN]);
        assert_eq!(norm_texels(F::Rgba8Snorm, &data), [0x81, 0xc0, 0x20, 0]);
        assert_eq!(norm_texels(F::Rg8Snorm, &data), [0x81, 0xc0]);
        assert_eq!(norm_texels(F::R8Snorm, &data), [0x81]);
        // Read back: -128 reads -1 as -127 does; one-channel formats read (r, 0, 0, 1).
        assert_eq!(
            norm_texel_to_f32(F::Rgba8Snorm, &[0x80, 0x81, 0x7f, 0], false),
            Some([-1.0, -1.0, 1.0, 0.0])
        );
        assert_eq!(
            norm_texel_to_f32(F::R8Snorm, &[0xc0], false),
            Some([-64.0 / 127.0, 0.0, 0.0, 1.0])
        );
        assert_eq!(norm_texel_to_f32(F::Rg8Snorm, &[0x7f], false), None);
    }

    #[test]
    fn unorm16_float_readback_rounds_the_reciprocal_before_multiplying() {
        use wgpu::TextureFormat as F;
        let pixel = [0u16, 1028, 32768, u16::MAX].map(u16::to_le_bytes).concat();
        let rgba = norm_texel_to_f32(F::Rgba16Unorm, &pixel, true).unwrap();
        assert_eq!(
            rgba.map(f32::to_bits),
            [0, 0x3c808080, 0x3f000080, 0x3f800000]
        );
        let legacy = norm_texel_to_f32(F::Rgba16Unorm, &pixel, false).unwrap();
        assert_eq!(legacy[1].to_bits(), 0x3c808081);
    }

    #[test]
    fn norm_texels_round_to_the_nearest_step() {
        use wgpu::TextureFormat as F;
        let data = floats(&[[0.0, 0.5, 1.0, 1.0], [-1.0, 2.0, f32::NAN, 0.25]]);
        let u16s = |bytes: Vec<u8>| -> Vec<u16> {
            bytes
                .chunks_exact(2)
                .map(|b| u16::from_le_bytes([b[0], b[1]]))
                .collect()
        };
        assert_eq!(
            u16s(norm_texels(F::Rgba16Unorm, &data)),
            [0, 32768, 65535, 65535, 0, 65535, 0, 16384]
        );
        assert_eq!(u16s(norm_texels(F::Rg16Unorm, &data)), [0, 32768, 0, 65535]);
        assert_eq!(u16s(norm_texels(F::R16Unorm, &data)), [0, 0]);
        let packed: Vec<u32> = norm_texels(F::Rgb10a2Unorm, &data)
            .chunks_exact(4)
            .map(|b| u32::from_le_bytes(b.try_into().unwrap()))
            .collect();
        assert_eq!(
            packed,
            [512 << 10 | 1023 << 20 | 3 << 30, 1023 << 10 | 1 << 30]
        );
        // The RGBA8 fallback: the precision these formats had before.
        assert_eq!(
            norm_texels(F::Rgba8Unorm, &data),
            [0, 128, 255, 255, 0, 255, 0, 64]
        );
    }

    #[test]
    fn raw_color_readback_preserves_alpha_and_channel_order() {
        use wgpu::TextureFormat as F;
        for format in [F::Rgba8Unorm, F::Rgba8UnormSrgb] {
            assert_eq!(
                rgba8_texel_to_rgba(format, &[7, 31, 199, 223]),
                Some([7, 31, 199, 223])
            );
        }
        for format in [F::Bgra8Unorm, F::Bgra8UnormSrgb] {
            assert_eq!(
                rgba8_texel_to_rgba(format, &[7, 31, 199, 223]),
                Some([199, 31, 7, 223])
            );
            assert_eq!(rgba8_texel_to_rgba(format, &[1, 2, 3]), None);
        }
        assert_eq!(rgba8_texel_to_rgba(F::R8Unorm, &[1, 2, 3, 4]), None);
    }

    #[test]
    fn norm_texels_read_back_as_floats() {
        use wgpu::TextureFormat as F;
        let read = |format: F, texel: &[[f32; 4]]| {
            norm_texel_to_f32(format, &norm_texels(format, &floats(texel)), false).unwrap()
        };
        assert_eq!(
            read(F::Rg16Unorm, &[[1.0, 0.0, 0.7, 0.2]]),
            [1.0, 0.0, 0.0, 1.0]
        );
        assert_eq!(
            read(F::R16Unorm, &[[0.5, 0.7, 0.7, 0.2]]),
            [32768.0 / 65535.0, 0.0, 0.0, 1.0]
        );
        assert_eq!(
            read(F::Rgba16Unorm, &[[1.0, 0.0, 1.0, 0.0]]),
            [1.0, 0.0, 1.0, 0.0]
        );
        // A 16-bit step, finer than 8 bits can hold.
        let v = read(F::Rgba16Unorm, &[[1.0 / 65535.0; 4]])[0];
        assert_eq!(v, 1.0 / 65535.0);
        assert_eq!(
            read(F::Rgb10a2Unorm, &[[1.0, 0.0, 1.0, 1.0]]),
            [1.0, 0.0, 1.0, 1.0]
        );
        assert_eq!(
            read(F::Rgb10a2Unorm, &[[0.0, 0.0, 0.0, 2.0 / 3.0]])[3],
            2.0 / 3.0
        );
        assert_eq!(norm_texel_to_f32(F::Rgba8Unorm, &[0; 4], false), None);
        assert_eq!(norm_texel_to_f32(F::Rgba16Unorm, &[0; 4], false), None);
    }

    #[test]
    fn integer_codes_are_stored_in_their_own_format() {
        use wgpu::TextureFormat as F;
        for (channels, bits, signed, format) in [
            (1, 8, false, F::R8Uint),
            (1, 8, true, F::R8Sint),
            (1, 32, true, F::R32Sint),
            (2, 16, true, F::Rg16Sint),
            (4, 16, false, F::Rgba16Uint),
            (4, 32, false, F::Rgba32Uint),
            (4, 32, true, F::Rgba32Sint),
        ] {
            let code = texture_format::integer(channels, bits, signed);
            assert_eq!(integer_format(code), Some(format));
            assert_eq!(integer_code(format), Some(code));
            assert!(is_integer(format));
            let s = stored(code, true, true, 1, &full_caps());
            assert_eq!((s.format, s.fallback), (format, None), "code {code}");
            assert_eq!(s.bytes_per_pixel, format.block_copy_size(None).unwrap());
        }
        assert_eq!(
            texture_format::integer(4, 32, true),
            texture_format::INTEGER_LAST
        );
        assert!(!is_integer(F::Rgba8Unorm) && integer_code(F::Rgba8Unorm).is_none());
        // Kernels write a format the device cannot store into as four 32-bit channels.
        let code = texture_format::integer(1, 8, true);
        let s = stored(code, true, true, 1, &NormFormatCaps::NONE);
        assert_eq!(s.format, F::Rgba32Sint);
        assert!(matches!(s.fallback, Some(FormatFallback::Unsupported(_))));
        assert_eq!(
            stored(code, true, false, 1, &NormFormatCaps::NONE).format,
            F::R8Sint
        );
    }

    #[test]
    fn signed_16_storage_preserves_endpoints_and_nonfinite_inputs() {
        use wgpu::TextureFormat as F;
        for (code, format, channels) in [
            (74, F::R16Snorm, 1),
            (75, F::Rg16Snorm, 2),
            (76, F::Rgba16Snorm, 4),
            (77, F::Rgba16Snorm, 4),
        ] {
            let s = stored(code, true, false, 1, &full_caps());
            assert_eq!(
                (s.format, s.bytes_per_pixel, s.fallback),
                (format, channels * 2, None)
            );
        }
        assert!(norm_format(77, &full_caps(), true, true, 1).is_err());
        let data = floats(&[
            [-1.25, -1.0, f32::NAN, 1.25],
            [f32::NEG_INFINITY, -0.25, f32::INFINITY, 0.0],
        ]);
        let bytes = norm_texels(F::Rgba16Snorm, &data);
        let words: Vec<i16> = bytes
            .chunks_exact(2)
            .map(|v| i16::from_le_bytes(v.try_into().unwrap()))
            .collect();
        assert_eq!(words, [-32767, -32767, 0, 32767, -32767, -8192, 32767, 0]);
        assert_eq!(
            norm_texel_to_f32(F::R16Snorm, &(-32768i16).to_le_bytes(), false),
            Some([-1.0, 0.0, 0.0, 1.0])
        );
        assert_eq!(norm_texel_to_f32(F::Rg16Snorm, &[0], false), None);
    }

    #[test]
    fn packed_unsigned_keeps_unequal_component_widths() {
        use wgpu::TextureFormat as F;
        assert_eq!(integer_format(73), Some(F::Rgb10a2Uint));
        assert_eq!(integer_code(F::Rgb10a2Uint), Some(73));
        assert_eq!(integer_format(35), None);
        assert_eq!(
            stored(73, true, true, 1, &full_caps()).format,
            F::Rgb10a2Uint
        );
        let c = integer_clear(
            F::Rgb10a2Uint,
            wgpu::Color {
                r: 1.0,
                g: -1.0,
                b: 0.0,
                a: 1.0,
            },
        );
        assert_eq!([c.r, c.g, c.b, c.a], [1023.0, 1023.0, 0.0, 3.0]);
        let c = integer_clear(
            F::Rgb10a2Uint,
            wgpu::Color {
                r: f32::from_bits(42) as f64,
                g: 0.0,
                b: 0.0,
                a: f32::from_bits(2) as f64,
            },
        );
        assert_eq!([c.r, c.a], [42.0, 2.0]);
    }

    #[test]
    fn integer_clears_store_the_floats_bits_clamped() {
        use wgpu::TextureFormat as F;
        let color = wgpu::Color {
            r: 3.0,
            g: -2.0,
            b: 1000.5,
            a: 0.5,
        };
        let c = integer_clear(F::R32Sint, color);
        assert_eq!(
            (c.r, c.g),
            (0x4040_0000 as f64, (0xc000_0000u32 as i32) as f64)
        );
        assert_eq!(integer_clear(F::R8Sint, color).r, 127.0);
        assert_eq!(integer_clear(F::Rg16Sint, color).g, -32768.0);
        let c = integer_clear(F::Rgba32Uint, color);
        assert_eq!((c.g, c.b), (0xc000_0000u32 as f64, 0x447a_2000 as f64));
        assert_eq!(integer_clear(F::Rgba8Uint, color).a, 255.0);
        assert_eq!(integer_clear(F::Rgba8Unorm, color), color);
        let half = [0.25, 0.5, 2.0, -1.0];
        assert_eq!(unorm8_clear(F::Rgba8Unorm, half), half);
        let c = unorm8_clear_color(
            F::R8Unorm,
            wgpu::Color {
                r: 0.5,
                g: 0.25,
                b: 0.0,
                a: 1.0,
            },
        );
        assert_eq!((c.r * 255.0).round(), 127.0);
        assert_eq!((c.g * 255.0).round(), 64.0);
        assert_eq!(
            unorm8_clear(F::Rg8Unorm, half),
            [64.0 / 255.0, 127.0 / 255.0, 1.0, 0.0]
        );
    }

    #[test]
    fn metal_packed_texels_unpack_and_integer_clears_truncate() {
        use wgpu::MetalPackedFormat as P;
        use wgpu::TextureFormat as F;

        assert_eq!(metal_packed_format(owned::PACKED_565), P::B5g6r5Unorm);
        assert_eq!(metal_packed_format(owned::PACKED_5551), P::A1bgr5Unorm);
        assert_eq!(metal_packed_format(owned::PACKED_4444), P::Abgr4Unorm);
        assert_eq!(metal_packed_format(0), P::None);

        // B5G6R5: R[15:11]=8, G[10:5]=32, B[4:0]=9 -> 0x4409 (little-endian [0x09, 0x44]).
        let rgb565 = unpack_metal_packed_texel(P::B5g6r5Unorm, &[0x09, 0x44]);
        assert_eq!(rgb565, [8.0 / 31.0, 32.0 / 63.0, 9.0 / 31.0, 1.0]);

        // A1BGR5: R[15:11]=8, G[10:6]=16, B[5:1]=9, A[0]=1 -> (8<<11)|(16<<6)|(9<<1)|1 = 0x4413.
        let argb1555 = unpack_metal_packed_texel(P::A1bgr5Unorm, &0x4413u16.to_le_bytes());
        assert_eq!(argb1555, [8.0 / 31.0, 16.0 / 31.0, 9.0 / 31.0, 1.0]);

        // ABGR4: R[15:12]=4, G[11:8]=8, B[7:4]=5, A[3:0]=11 -> 0x485B (little-endian [0x5B, 0x48]).
        let argb4444 = unpack_metal_packed_texel(P::Abgr4Unorm, &[0x5B, 0x48]);
        assert_eq!(argb4444, [4.0 / 15.0, 8.0 / 15.0, 5.0 / 15.0, 11.0 / 15.0]);

        // Metal integer clear truncates floats and clamps to channel bit width.
        let color = wgpu::Color {
            r: 3.0,
            g: -2.9,
            b: 1000.5,
            a: 0.5,
        };
        let r8 = integer_clear_with_mode(F::Rgba8Sint, color, true);
        assert_eq!((r8.r, r8.g, r8.b, r8.a), (3.0, -2.0, 127.0, 0.0));
        let r16 = integer_clear_with_mode(F::Rgba16Sint, color, true);
        assert_eq!((r16.r, r16.g, r16.b, r16.a), (3.0, -2.0, 1000.0, 0.0));
        let r32 = integer_clear_with_mode(F::Rgba32Sint, color, true);
        assert_eq!((r32.r, r32.g, r32.b, r32.a), (3.0, -2.0, 1000.0, 0.0));
        let u8c = integer_clear_with_mode(F::Rgba8Uint, color, true);
        assert_eq!((u8c.r, u8c.g, u8c.b, u8c.a), (3.0, 0.0, 255.0, 0.0));
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn metal_packed_wgpu_validation_rejects_mismatched_copies_resolves_and_pipelines() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::METAL,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) =
            crate::device::block_on(instance.enumerate_adapters(wgpu::Backends::METAL))
                .into_iter()
                .next()
        else {
            eprintln!("skipped: no Metal adapter");
            return;
        };
        let (device, queue) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                required_limits: adapter.limits(),
                ..Default::default()
            }))
            .unwrap();

        let desc = |sample_count| wgpu::TextureDescriptor {
            label: Some("packed validation test"),
            size: wgpu::Extent3d {
                width: 4,
                height: 4,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rg8Unorm,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                | wgpu::TextureUsages::COPY_SRC
                | wgpu::TextureUsages::COPY_DST,
            view_formats: &[],
        };
        let plain = device.create_texture(&desc(1));
        let p565_a = device
            .create_texture_metal_packed(&desc(1), wgpu::MetalPackedFormat::B5g6r5Unorm)
            .expect("B5g6r5Unorm supported on Apple Silicon Metal");
        let p565_b = device
            .create_texture_metal_packed(&desc(1), wgpu::MetalPackedFormat::B5g6r5Unorm)
            .unwrap();
        let p4444 = device
            .create_texture_metal_packed(&desc(1), wgpu::MetalPackedFormat::Abgr4Unorm)
            .unwrap();
        let p565_ms = device
            .create_texture_metal_packed(&desc(4), wgpu::MetalPackedFormat::B5g6r5Unorm)
            .unwrap();

        let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("packed validation shader"),
            source: wgpu::ShaderSource::Wgsl(
                "@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> { \
                 return vec4<f32>(0.0, 0.0, 0.0, 1.0); } \
                 @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(1.0); }"
                    .into(),
            ),
        });
        let make_pipeline = |packed: wgpu::MetalPackedFormat, count: u32| {
            let targets = [Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rg8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })];
            let pdesc = wgpu::RenderPipelineDescriptor {
                label: Some("packed validation pipeline"),
                layout: None,
                vertex: wgpu::VertexState {
                    module: &shader,
                    entry_point: Some("vs"),
                    compilation_options: Default::default(),
                    buffers: &[],
                },
                fragment: Some(wgpu::FragmentState {
                    module: &shader,
                    entry_point: Some("fs"),
                    compilation_options: Default::default(),
                    targets: &targets,
                }),
                primitive: Default::default(),
                depth_stencil: None,
                multisample: wgpu::MultisampleState {
                    count,
                    ..Default::default()
                },
                multiview_mask: None,
                cache: None,
            };
            if packed == wgpu::MetalPackedFormat::None {
                device.create_render_pipeline(&pdesc)
            } else {
                device
                    .create_render_pipeline_metal_packed(&pdesc, &[packed])
                    .unwrap()
            }
        };
        let pipe_plain = make_pipeline(wgpu::MetalPackedFormat::None, 1);
        let pipe_565 = make_pipeline(wgpu::MetalPackedFormat::B5g6r5Unorm, 1);
        let pipe_565_ms = make_pipeline(wgpu::MetalPackedFormat::B5g6r5Unorm, 4);

        // 1. Mismatched copy_texture_to_texture (packed vs plain, packed vs other packed) fails validation.
        for (src, dst) in [(&p565_a, &plain), (&p565_a, &p4444)] {
            let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
            let mut enc = device.create_command_encoder(&Default::default());
            enc.copy_texture_to_texture(src.as_image_copy(), dst.as_image_copy(), src.size());
            let _ = enc.finish();
            assert!(
                crate::device::block_on(scope.pop()).is_some(),
                "expected validation error for mismatched packed copy"
            );
        }

        // 2. Mismatched MSAA resolve (packed MSAA -> plain 1x) fails validation.
        {
            let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
            let ms_view = p565_ms.create_view(&Default::default());
            let plain_view = plain.create_view(&Default::default());
            let mut enc = device.create_command_encoder(&Default::default());
            {
                let _rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
                    label: None,
                    color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                        view: &ms_view,
                        depth_slice: None,
                        resolve_target: Some(&plain_view),
                        ops: wgpu::Operations {
                            load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                            store: wgpu::StoreOp::Discard,
                        },
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                    multiview_mask: None,
                });
            }
            let _ = enc.finish();
            assert!(
                crate::device::block_on(scope.pop()).is_some(),
                "expected validation error for mismatched packed MSAA resolve"
            );
        }

        // 3. Mismatched pipeline (plain pipeline on packed attachment) fails validation.
        {
            let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
            let view = p565_a.create_view(&Default::default());
            let mut enc = device.create_command_encoder(&Default::default());
            {
                let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
                    label: None,
                    color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                        view: &view,
                        depth_slice: None,
                        resolve_target: None,
                        ops: wgpu::Operations {
                            load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                            store: wgpu::StoreOp::Store,
                        },
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                    multiview_mask: None,
                });
                rp.set_pipeline(&pipe_plain);
                rp.draw(0..3, 0..1);
            }
            let _ = enc.finish();
            assert!(
                crate::device::block_on(scope.pop()).is_some(),
                "expected validation error for mismatched packed pipeline"
            );
        }

        // 4. Matching packed pipeline, matching MSAA resolve, and matching copy succeed cleanly.
        {
            let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
            let view_a = p565_a.create_view(&Default::default());
            let view_ms = p565_ms.create_view(&Default::default());
            let mut enc = device.create_command_encoder(&Default::default());
            {
                let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
                    label: None,
                    color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                        view: &view_a,
                        depth_slice: None,
                        resolve_target: None,
                        ops: wgpu::Operations {
                            load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                            store: wgpu::StoreOp::Store,
                        },
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                    multiview_mask: None,
                });
                rp.set_pipeline(&pipe_565);
                rp.draw(0..3, 0..1);
            }
            {
                let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
                    label: None,
                    color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                        view: &view_ms,
                        depth_slice: None,
                        resolve_target: Some(&view_a),
                        ops: wgpu::Operations {
                            load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                            store: wgpu::StoreOp::Discard,
                        },
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                    multiview_mask: None,
                });
                rp.set_pipeline(&pipe_565_ms);
                rp.draw(0..3, 0..1);
            }
            enc.copy_texture_to_texture(
                p565_a.as_image_copy(),
                p565_b.as_image_copy(),
                p565_a.size(),
            );
            queue.submit([enc.finish()]);
            let _ = device.poll(wgpu::PollType::wait_indefinitely());
            assert!(
                crate::device::block_on(scope.pop()).is_none(),
                "expected valid matching packed draw, MSAA resolve, and copy to succeed"
            );
        }
    }

    #[test]
    fn build_mesh_soa_packs_aligned_sections_defaults_and_uv_aliasing() {
        use super::{
            ColorUv123Vertex, NormalTangentVertex, PositionVertex, Uv0Vertex, VertexSections,
            build_mesh_soa,
        };
        use crate::protocol::{SubMeshPacket, Vector3, Vector4, owned};

        let v3 = |x, y, z| Vector3 { x, y, z };
        let v4 = |x, y, z, w| Vector4 { x, y, z, w };

        // Empty mesh produces a zeroed 16-byte minimum buffer with zeroed section offsets.
        let empty = owned::Mesh {
            positions: Vec::new(),
            normals: Vec::new(),
            tangents: Vec::new(),
            colors: Vec::new(),
            uv: Default::default(),
            indices: Vec::new(),
            submeshes: Vec::new(),
        };
        let mut buf = vec![0xAA; 32];
        let (sec, idx, subs) = build_mesh_soa(&empty, &mut buf);
        assert_eq!(sec, VertexSections::of(0));
        assert_eq!(buf, vec![0u8; 16]);
        assert!(idx.is_empty());
        assert_eq!(subs.len(), 1);
        assert_eq!(subs[0].count, 0);

        // Non-power-of-two vertex count (3) checks 16-byte section alignment, defaults, and UV0->UV1..3 aliasing.
        let mut uv: [Vec<Vector4>; 8] = Default::default();
        uv[0] = vec![
            v4(0.1, 0.2, 0.3, 0.4),
            v4(0.5, 0.6, 0.7, 0.8),
            v4(0.9, 1.0, 1.1, 1.2),
        ];
        uv[2] = vec![
            v4(2.0, 2.1, 2.2, 2.3),
            v4(2.4, 2.5, 2.6, 2.7),
            v4(2.8, 2.9, 3.0, 3.1),
        ];
        let mesh = owned::Mesh {
            positions: vec![v3(1.0, 2.0, 3.0), v3(4.0, 5.0, 6.0), v3(7.0, 8.0, 9.0)],
            normals: vec![v3(0.0, 1.0, 0.0)], // partial: vertices 1..2 use default [0, 0, -1]
            tangents: Vec::new(),             // empty: all use default [1, 0, 0, 1]
            colors: Vec::new(),               // empty: all use default [1, 1, 1, 1]
            uv,
            indices: vec![0, 1, 2],
            submeshes: vec![SubMeshPacket {
                index_start: 0,
                index_count: 3,
                topology: 0,
                base_vertex: 0,
            }],
        };
        let (sec, idx, subs) = build_mesh_soa(&mesh, &mut buf);
        assert_eq!(sec.vertices, 3);
        assert_eq!(sec.uv0_offset % 16, 0);
        assert_eq!(sec.nt_offset % 16, 0);
        assert_eq!(sec.cuv_offset % 16, 0);
        assert_eq!(buf.len() as u64, sec.total_bytes);
        assert_eq!(idx, vec![0, 1, 2]);
        assert_eq!(subs.len(), 1);

        let pos: &[PositionVertex] = bytemuck::cast_slice(&buf[..3 * size_of::<PositionVertex>()]);
        assert_eq!(pos[0].position, [1.0, 2.0, 3.0]);
        assert_eq!(pos[2].position, [7.0, 8.0, 9.0]);

        let uv0_s = sec.uv0_offset as usize;
        let uv0: &[Uv0Vertex] =
            bytemuck::cast_slice(&buf[uv0_s..uv0_s + 3 * size_of::<Uv0Vertex>()]);
        assert_eq!(uv0[1].uv0, [0.5, 0.6, 0.7, 0.8]);

        let nt_s = sec.nt_offset as usize;
        let nt: &[NormalTangentVertex] =
            bytemuck::cast_slice(&buf[nt_s..nt_s + 3 * size_of::<NormalTangentVertex>()]);
        assert_eq!(nt[0].normal, [0.0, 1.0, 0.0]);
        assert_eq!(nt[1].normal, [0.0, 0.0, -1.0]);
        assert_eq!(nt[2].tangent, [1.0, 0.0, 0.0, 1.0]);

        let cuv_s = sec.cuv_offset as usize;
        let cuv: &[ColorUv123Vertex] =
            bytemuck::cast_slice(&buf[cuv_s..cuv_s + 3 * size_of::<ColorUv123Vertex>()]);
        assert_eq!(cuv[0].color, [1.0; 4]);
        // UV1 aliases UV0; UV2 uses UV2; UV3 aliases UV2.
        assert_eq!(cuv[0].uv123[0], [0.1, 0.2, 0.3, 0.4]);
        assert_eq!(cuv[0].uv123[1], [2.0, 2.1, 2.2, 2.3]);
        assert_eq!(cuv[0].uv123[2], [2.0, 2.1, 2.2, 2.3]);
    }

    #[test]
    fn pack_particle_mesh_soa_matches_build_mesh_soa_byte_for_byte_and_dirty_scratch() {
        use super::{build_extra, build_mesh_soa};
        use crate::protocol::{SubMeshPacket, Vector3, Vector4, owned};

        const INV_255: f32 = 1.0 / 255.0;
        let positions = [[1.0_f32, 2.0, 3.0], [4.0, 5.0, 6.0], [7.0, 8.0, 9.0]];
        let normals = [[0.0_f32, 1.0, 0.0], [1.0, 0.0, 0.0], [0.0, 0.0, 1.0]];
        let tangents = [
            [1.0_f32, 0.0, 0.0, 1.0],
            [0.0, 1.0, 0.0, -1.0],
            [0.0, 0.0, 1.0, 1.0],
        ];
        let colors_u8 = [[255u8, 128, 64, 255], [0, 255, 0, 128], [10, 20, 30, 40]];
        let uv0 = [
            [0.1_f32, 0.2, 0.3, 0.4],
            [0.5, 0.6, 0.7, 0.8],
            [0.9, 1.0, 1.1, 1.2],
        ];
        let uv2 = [
            [2.0_f32, 2.1, 2.2, 2.3],
            [3.0, 3.1, 3.2, 3.3],
            [4.0, 4.1, 4.2, 4.3],
        ];
        let uv5 = [
            [5.0_f32, 5.1, 5.2, 5.3],
            [6.0, 6.1, 6.2, 6.3],
            [7.0, 7.1, 7.2, 7.3],
        ];
        let indices = [0i32, 1, 2];

        for &(with_normals, with_tangents, with_colors, with_uv2, with_uv5) in &[
            (true, true, true, false, false),
            (true, false, true, false, false),
            (false, false, false, false, false),
            (true, true, true, true, true),
        ] {
            let mut uv_owned: [Vec<Vector4>; 8] = Default::default();
            uv_owned[0] = uv0
                .iter()
                .map(|u| Vector4 {
                    x: u[0],
                    y: u[1],
                    z: u[2],
                    w: u[3],
                })
                .collect();
            if with_uv2 {
                uv_owned[2] = uv2
                    .iter()
                    .map(|u| Vector4 {
                        x: u[0],
                        y: u[1],
                        z: u[2],
                        w: u[3],
                    })
                    .collect();
            }
            if with_uv5 {
                uv_owned[5] = uv5
                    .iter()
                    .map(|u| Vector4 {
                        x: u[0],
                        y: u[1],
                        z: u[2],
                        w: u[3],
                    })
                    .collect();
            }
            let mesh = owned::Mesh {
                positions: positions
                    .iter()
                    .map(|p| Vector3 {
                        x: p[0],
                        y: p[1],
                        z: p[2],
                    })
                    .collect(),
                normals: if with_normals {
                    normals
                        .iter()
                        .map(|n| Vector3 {
                            x: n[0],
                            y: n[1],
                            z: n[2],
                        })
                        .collect()
                } else {
                    Vec::new()
                },
                tangents: if with_tangents {
                    tangents
                        .iter()
                        .map(|t| Vector4 {
                            x: t[0],
                            y: t[1],
                            z: t[2],
                            w: t[3],
                        })
                        .collect()
                } else {
                    Vec::new()
                },
                colors: if with_colors {
                    colors_u8
                        .iter()
                        .map(|c| Vector4 {
                            x: c[0] as f32 * INV_255,
                            y: c[1] as f32 * INV_255,
                            z: c[2] as f32 * INV_255,
                            w: c[3] as f32 * INV_255,
                        })
                        .collect()
                } else {
                    Vec::new()
                },
                uv: uv_owned,
                indices: indices.iter().map(|&i| i as u32).collect(),
                submeshes: vec![SubMeshPacket {
                    index_start: 0,
                    index_count: 3,
                    topology: 0,
                    base_vertex: 0,
                }],
            };

            // Verify dirty reused scratch buffer produces exact same bytes as fresh buffer.
            let mut dirty_buf = vec![0xAAu8; 4096];
            let (sec_ref, idx_ref, _) = build_mesh_soa(&mesh, &mut dirty_buf);
            let extra_ref = build_extra(&mesh);

            let empty: &[[f32; 4]] = &[];
            let uvs: [&[[f32; 4]]; 8] = [
                &uv0,
                empty,
                if with_uv2 { &uv2 } else { empty },
                empty,
                empty,
                if with_uv5 { &uv5 } else { empty },
                empty,
                empty,
            ];
            let mut prepacked = owned::pack_particle_mesh_soa(
                &positions,
                if with_normals { &normals } else { &[] },
                if with_tangents { &tangents } else { &[] },
                if with_colors { &colors_u8 } else { &[] },
                uvs,
                &indices,
                indices.len(),
            );
            assert_eq!(prepacked.sections, sec_ref);
            assert_eq!(prepacked.vertex_bytes, dirty_buf);
            assert_eq!(prepacked.indices, idx_ref);
            assert!(!prepacked.all_positions_zero);
            match (&prepacked.extra_vertices, &extra_ref) {
                (None, None) => {}
                (Some(a), Some(b)) => assert_eq!(
                    bytemuck::cast_slice::<_, u8>(a),
                    bytemuck::cast_slice::<_, u8>(b)
                ),
                _ => panic!("extra_vertices presence mismatch"),
            }
            // Poison and recycle pooled buffers so subsequent iterations exercise dirty-pool reuse.
            prepacked.vertex_bytes.fill(0x55);
            prepacked.indices.fill(0xDEAD_BEEF);
            owned::recycle_prepacked_mesh(prepacked);
        }
    }

    #[test]
    fn nh_roughness_lut_matches_brdf3_table_shape_and_bounds() {
        let tex = nh_roughness_lut();
        assert_eq!((tex.width, tex.height), (256, 64));
        assert_eq!(tex.format, texture_format::SRGB_RGBA8);
        assert_eq!((tex.filter_mode, tex.wrap_u, tex.wrap_v), (1, 1, 1));
        assert_eq!(tex.data.len(), 256 * 64 * 4);
        let at = |x: usize, y: usize| tex.data[(y * 256 + x) * 4];
        // Zero highlight at R.L == 0.
        assert_eq!(at(0, 63), 0);
        assert_eq!(at(0, 10), 0);
        // Zero roughness right edge is attenuated to avoid a sharp spike at roughness == 0.
        assert_eq!(at(255, 0), 0);
        // High roughness (Smoothness == 0) has a small non-zero specular value, not 0.5/1.0.
        assert_eq!(at(255, 63), 4);
        // Smooth surfaces peak higher than fully rough surfaces at R.L == 1.
        assert!(at(255, 10) > at(255, 63));
    }

    #[test]
    fn buffer_alloc_size_exact_on_initial_upload_and_pow2_on_growth() {
        assert_eq!(buffer_alloc_size(0, false), 16);
        assert_eq!(buffer_alloc_size(17, false), 20);
        // Non-power-of-two static mesh buffer (~4.48 MiB) must not double to 8 MiB on first upload.
        let static_mesh_bytes = 4_700_000;
        assert_eq!(buffer_alloc_size(static_mesh_bytes, false), 4_700_000);
        // Growing an existing dynamic buffer still amortizes reallocations via next_power_of_two.
        assert_eq!(
            buffer_alloc_size(static_mesh_bytes, true),
            (static_mesh_bytes as u64).next_power_of_two()
        );
    }
}
