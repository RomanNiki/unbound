//! Native SIMD + parallel CPU skinning, blend-shape delta accumulation, bone-matrix assembly,
//! and affine mesh baking kernels for `SkinnedMeshRenderer`.
//!
//! Matches Unity 6000.0.71f1 skinning semantics (`tests/projects/renderapi`, `builtinfx`, `urp`,
//! `blendshapes`, `blendshapebuffers`, `meshskinweights`, `skinnedbounds`, `vfx`, `cloth`,
//! `particlemeshshape`, `animoptimize`):
//! - Direct `TransformWorld` bone-matrix reads with lazy `ensure_world` propagation.
//! - L1-cache-tiled blend-shape + linear-blend skinning (1/2/4-bone `BoneWeight` and variable
//!   `BoneWeight1` influences) with tight AABB reduction in the same pass.
//! - Runtime-dispatched AVX2 SIMD on x86_64 (without FMA contraction for deterministic rounding),
//!   explicit AArch64 NEON 128-bit FMA SIMD (`mod neon`) on arm64, and 4-wide portable
//!   column-vector math on other targets.
//! - Chunked parallel fan-out over `unbound-jobs` above `PARALLEL_VERTEX_THRESHOLD` and
//!   single-dispatch multi-mesh `skin_batch` to avoid thread-pool wakeup overhead on small meshes.

use std::collections::{HashMap, HashSet};
use std::sync::{Mutex, OnceLock};

use crate::ffi::ffi_guard;
use crate::hierarchy::{self, NODE_FLAG_ALIVE, NODE_FLAG_WORLD_DIRTY, TransformHierarchyHeader};

/// Version of [`SkinningApi`]; both Rust and managed sides verify this before installing.
pub const SKINNING_API_VERSION: u32 = 2;

/// Vertex chunk size sized to keep positions + normals + tangents (~20 KiB) resident in L1d cache.
const CHUNK_VERTS: usize = 512;

/// Minimum vertex count before a single mesh fans out onto the `unbound-jobs` Rayon pool.
/// Small/typical character meshes (< 4,096 verts) run single-threaded AVX2/SIMD in tens of
/// microseconds without thread-pool wakeup overhead; larger meshes (>= 4,096 verts) fan out across
/// `unbound-jobs` in 512-vertex L1-resident chunks.
pub const PARALLEL_VERTEX_THRESHOLD: usize = 4096;

/// Minimum total vertex count across multiple jobs before `skin_batch` fans out onto Rayon.
const BATCH_PARALLEL_VERTEX_THRESHOLD: usize = 2048;

/// Flags for [`NativeSkinJob::flags`].
pub const SKIN_FLAG_IS_SKINNED: u32 = 1 << 0;
pub const SKIN_FLAG_VARIABLE_WEIGHTS: u32 = 1 << 1;
pub const SKIN_FLAG_SAME_NORMAL_MAT: u32 = 1 << 2;
pub const SKIN_FLAG_COMPUTE_BOUNDS: u32 = 1 << 3;
pub const SKIN_FLAG_FORCE_SINGLE_THREAD: u32 = 1 << 4;
pub const SKIN_FLAG_CLAMP_BLEND_WEIGHTS: u32 = 1 << 5;

/// Flags for [`NativeSkinSourceDesc::flags`].
pub const SKIN_SOURCE_FLAG_VARIABLE_WEIGHTS: u32 = 1 << 0;

/// Fixed 4-bone influence matching `UnityEngine.BoneWeight` (32 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeBoneWeight {
    pub weight0: f32,
    pub weight1: f32,
    pub weight2: f32,
    pub weight3: f32,
    pub bone_index0: i32,
    pub bone_index1: i32,
    pub bone_index2: i32,
    pub bone_index3: i32,
}

/// Variable bone influence matching `UnityEngine.BoneWeight1` (8 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeBoneWeight1 {
    pub weight: f32,
    pub bone_index: i32,
}

/// Direct bone reference into `TransformWorld` (`header == null` denotes a missing/destroyed bone).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeBoneTransform {
    pub header: *mut TransformHierarchyHeader,
    pub slot: u32,
    pub _pad: u32,
}

/// One resolved active blend-shape contribution (single frame or linear interpolation of two).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeBlendShapeTerm {
    pub verts_a: *const [f32; 3],
    pub verts_a_len: u32,
    pub _pad0: u32,
    pub verts_b: *const [f32; 3],
    pub verts_b_len: u32,
    pub _pad1: u32,
    pub norms_a: *const [f32; 3],
    pub norms_a_len: u32,
    pub _pad2: u32,
    pub norms_b: *const [f32; 3],
    pub norms_b_len: u32,
    pub _pad3: u32,
    pub tans_a: *const [f32; 3],
    pub tans_a_len: u32,
    pub _pad4: u32,
    pub tans_b: *const [f32; 3],
    pub tans_b_len: u32,
    pub _pad5: u32,
    pub weight_a: f32,
    pub weight_b: f32,
}

/// Min/max AABB output from skinning, blend-shape evaluation, or vertex transformation.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeSkinBounds {
    pub min: [f32; 3],
    pub max: [f32; 3],
}

/// Complete self-contained deformation job (blend shapes and/or bone skinning) for one mesh.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeSkinJob {
    pub vertex_count: u32,
    pub flags: u32,
    pub max_bones: u32,
    pub bone_count: u32,

    pub src_positions: *const [f32; 3],
    pub dst_positions: *mut [f32; 3],
    pub src_normals: *const [f32; 3],
    pub dst_normals: *mut [f32; 3],
    pub src_tangents: *const [f32; 4],
    pub dst_tangents: *mut [f32; 4],

    pub fixed_weights: *const NativeBoneWeight,

    pub var_counts: *const u8,
    pub var_counts_len: u32,
    pub var_influences_len: u32,
    pub var_offsets: *const i32,
    pub var_influences: *const NativeBoneWeight1,

    pub matrices: *const [f32; 16],
    pub normal_matrices: *const [f32; 16],
    pub fallback: [f32; 16],
    pub normal_fallback: [f32; 16],

    pub blend_terms: *const NativeBlendShapeTerm,
    pub blend_term_count: u32,
    pub _pad: u32,

    pub out_bounds: *mut NativeSkinBounds,
}

// SAFETY: Every pointer inside `NativeSkinJob` is pinned by the caller for the synchronous
// duration of `skin_mesh` / `skin_batch`, and disjoint chunks/jobs write disjoint output slices.
unsafe impl Send for NativeSkinJob {}
unsafe impl Sync for NativeSkinJob {}

/// One blend-shape frame uploaded into a retained native skin source mesh.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeSkinSourceBlendFrame {
    pub weight: f32,
    pub verts_len: u32,
    pub norms_len: u32,
    pub tans_len: u32,
    pub verts: *const [f32; 3],
    pub norms: *const [f32; 3],
    pub tans: *const [f32; 3],
}

/// Immutable/versioned bind-pose mesh description uploaded once per source mesh.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeSkinSourceDesc {
    pub vertex_count: u32,
    pub flags: u32,
    pub positions: *const [f32; 3],
    pub normals: *const [f32; 3],
    pub tangents: *const [f32; 4],
    pub fixed_weights: *const NativeBoneWeight,
    pub fixed_weights_len: u32,
    pub var_counts_len: u32,
    pub var_counts: *const u8,
    pub var_offsets: *const i32,
    pub var_offsets_len: u32,
    pub var_influences_len: u32,
    pub var_influences: *const NativeBoneWeight1,
    pub blend_shape_frame_counts: *const u32,
    pub blend_shape_count: u32,
    pub blend_frame_total: u32,
    pub blend_frames: *const NativeSkinSourceBlendFrame,
}

/// Retained deformation job referencing native source & output buffers with zero managed array pins.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeRetainedSkinJob {
    pub source_id: u64,
    pub output_id: u64,
    pub flags: u32,
    pub max_bones: u32,
    pub bone_count: u32,
    pub blend_weight_count: u32,
    pub matrices: *const [f32; 16],
    pub normal_matrices: *const [f32; 16],
    pub blend_weights: *const f32,
    pub fallback: [f32; 16],
    pub normal_fallback: [f32; 16],
    pub out_bounds: *mut NativeSkinBounds,
}

/// Summary of a native deformed output buffer returned by readback.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeSkinOutputInfo {
    pub vertex_count: u32,
    pub has_normals: u32,
    pub has_tangents: u32,
    pub _pad: u32,
    pub bounds: NativeSkinBounds,
}

/// C API table for native skinning (`WorldApi.skinning_api`).
#[repr(C)]
pub struct SkinningApi {
    pub version: u32,
    pub bone_weight_size: u32,
    pub bone_weight1_size: u32,
    pub bone_transform_size: u32,
    pub blend_term_size: u32,
    pub skin_job_size: u32,
    pub bounds_size: u32,
    pub retained_job_size: u32,
    pub source_desc_size: u32,
    pub source_blend_frame_size: u32,
    pub output_info_size: u32,
    pub _pad: u32,

    /// Assembles bone skin matrices directly from `TransformWorld` headers/slots + bindposes.
    /// Returns 1 if any matrix differed bit-for-bit (or `check_changed == 0`), else 0.
    pub assemble_bone_matrices_from_transforms: extern "C" fn(
        bones: *const NativeBoneTransform,
        bindposes: *const [f32; 16],
        bone_count: u32,
        renderer_to_world: *const [f32; 16],
        to_root: *const [f32; 16],
        normal_to_root: *const [f32; 16],
        measured_transform: i32,
        out_matrices: *mut [f32; 16],
        out_normal_matrices: *mut [f32; 16],
        check_changed: i32,
    ) -> i32,

    /// Assembles bone skin matrices from an `AnimatorSkeleton` global matrix array + bindposes.
    /// Returns 1 if any matrix differed bit-for-bit (or `check_changed == 0`), else 0.
    pub assemble_bone_matrices_from_skeleton: extern "C" fn(
        skeleton_matrices: *const [f32; 16],
        skeleton_count: u32,
        skin_nodes: *const i32,
        bindposes: *const [f32; 16],
        bone_count: u32,
        to_world: *const [f32; 16],
        renderer_to_world: *const [f32; 16],
        to_root: *const [f32; 16],
        normal_to_root: *const [f32; 16],
        out_matrices: *mut [f32; 16],
        out_normal_matrices: *mut [f32; 16],
        check_changed: i32,
    ) -> i32,

    /// Executes a single fused blend-shape + skinning + AABB job.
    pub skin_mesh: extern "C" fn(job: *const NativeSkinJob),

    /// Executes a batch of independent `NativeSkinJob`s in one parallel dispatch.
    pub skin_batch: extern "C" fn(jobs: *const NativeSkinJob, job_count: u32),

    /// Applies resolved blend-shape terms in-place onto existing vertex/normal/tangent buffers.
    pub apply_blend_shapes: extern "C" fn(
        vertex_count: u32,
        dst_positions: *mut [f32; 3],
        dst_normals: *mut [f32; 3],
        dst_tangents: *mut [f32; 4],
        terms: *const NativeBlendShapeTerm,
        term_count: u32,
        force_single_thread: i32,
    ),

    /// Applies an affine 4x4 matrix to positions (`MulPoint3x4`), optional normals (`MulVec`),
    /// and optional tangents (`MulVec`, preserving `w`), used by `SkinnedMeshRenderer.BakeMesh`.
    pub transform_vertices: extern "C" fn(
        vertex_count: u32,
        matrix: *const [f32; 16],
        src_positions: *const [f32; 3],
        dst_positions: *mut [f32; 3],
        src_normals: *const [f32; 3],
        dst_normals: *mut [f32; 3],
        src_tangents: *const [f32; 4],
        dst_tangents: *mut [f32; 4],
        out_bounds: *mut NativeSkinBounds,
        force_single_thread: i32,
    ),

    /// Creates or updates a retained bind-pose source mesh in native memory.
    pub source_upsert: extern "C" fn(id: u64, desc: *const NativeSkinSourceDesc) -> u64,

    /// Destroys a retained source mesh handle.
    pub source_destroy: extern "C" fn(id: u64),

    /// Allocates a reusable native deformed output buffer handle.
    pub output_create: extern "C" fn() -> u64,

    /// Destroys a reusable native deformed output buffer handle.
    pub output_destroy: extern "C" fn(id: u64),

    /// Skins one retained job directly from `source_id` into `output_id` (returns 1 on success).
    pub skin_mesh_retained: extern "C" fn(job: *const NativeRetainedSkinJob) -> i32,

    /// Skins a batch of retained jobs in one parallel dispatch (returns 1 on success).
    pub skin_batch_retained:
        extern "C" fn(jobs: *const NativeRetainedSkinJob, job_count: u32) -> i32,

    /// Copies a native deformed output buffer into caller-provided arrays on lazy CPU readback.
    pub output_readback: extern "C" fn(
        output_id: u64,
        dst_positions: *mut [f32; 3],
        dst_normals: *mut [f32; 3],
        dst_tangents: *mut [f32; 4],
        vertex_capacity: u32,
        out_info: *mut NativeSkinOutputInfo,
    ) -> i32,

    /// Drops all retained skin source and output buffers (clean teardown/reset).
    pub reset_retained: extern "C" fn(),
}

static SKINNING_API: SkinningApi = SkinningApi {
    version: SKINNING_API_VERSION,
    bone_weight_size: size_of::<NativeBoneWeight>() as u32,
    bone_weight1_size: size_of::<NativeBoneWeight1>() as u32,
    bone_transform_size: size_of::<NativeBoneTransform>() as u32,
    blend_term_size: size_of::<NativeBlendShapeTerm>() as u32,
    skin_job_size: size_of::<NativeSkinJob>() as u32,
    bounds_size: size_of::<NativeSkinBounds>() as u32,
    retained_job_size: size_of::<NativeRetainedSkinJob>() as u32,
    source_desc_size: size_of::<NativeSkinSourceDesc>() as u32,
    source_blend_frame_size: size_of::<NativeSkinSourceBlendFrame>() as u32,
    output_info_size: size_of::<NativeSkinOutputInfo>() as u32,
    _pad: 0,
    assemble_bone_matrices_from_transforms: ffi_assemble_bone_matrices_from_transforms,
    assemble_bone_matrices_from_skeleton: ffi_assemble_bone_matrices_from_skeleton,
    skin_mesh: ffi_skin_mesh,
    skin_batch: ffi_skin_batch,
    apply_blend_shapes: ffi_apply_blend_shapes,
    transform_vertices: ffi_transform_vertices,
    source_upsert: ffi_source_upsert,
    source_destroy: ffi_source_destroy,
    output_create: ffi_output_create,
    output_destroy: ffi_output_destroy,
    skin_mesh_retained: ffi_skin_mesh_retained,
    skin_batch_retained: ffi_skin_batch_retained,
    output_readback: ffi_output_readback,
    reset_retained: ffi_reset_retained,
};

pub fn api() -> &'static SkinningApi {
    &SKINNING_API
}

// ---------------------------------------------------------------------------
// Matrix & AABB Helpers (exact Unity Matrix4x4 / Bounds arithmetic)
// ---------------------------------------------------------------------------

/// Column-major 4x4 matrix product matching `UnityEngine.Matrix4x4.operator *` bit-for-bit.
#[inline]
pub fn mat4_mul(lhs: &[f32; 16], rhs: &[f32; 16]) -> [f32; 16] {
    let mut res = [0.0f32; 16];
    let mut c = 0;
    while c < 4 {
        let base = c * 4;
        let r0 = rhs[base];
        let r1 = rhs[base + 1];
        let r2 = rhs[base + 2];
        let r3 = rhs[base + 3];
        res[base] = lhs[0] * r0 + lhs[4] * r1 + lhs[8] * r2 + lhs[12] * r3;
        res[base + 1] = lhs[1] * r0 + lhs[5] * r1 + lhs[9] * r2 + lhs[13] * r3;
        res[base + 2] = lhs[2] * r0 + lhs[6] * r1 + lhs[10] * r2 + lhs[14] * r3;
        res[base + 3] = lhs[3] * r0 + lhs[7] * r1 + lhs[11] * r2 + lhs[15] * r3;
        c += 1;
    }
    res
}

#[inline]
fn mat4_bit_equals(a: &[f32; 16], b: &[f32; 16]) -> bool {
    let mut diff = 0u32;
    let mut i = 0;
    while i < 16 {
        diff |= a[i].to_bits() ^ b[i].to_bits();
        i += 1;
    }
    diff == 0
}

#[inline]
fn merge_bounds(a: NativeSkinBounds, b: NativeSkinBounds) -> NativeSkinBounds {
    NativeSkinBounds {
        min: [
            if a.min[0] < b.min[0] {
                a.min[0]
            } else {
                b.min[0]
            },
            if a.min[1] < b.min[1] {
                a.min[1]
            } else {
                b.min[1]
            },
            if a.min[2] < b.min[2] {
                a.min[2]
            } else {
                b.min[2]
            },
        ],
        max: [
            if a.max[0] > b.max[0] {
                a.max[0]
            } else {
                b.max[0]
            },
            if a.max[1] > b.max[1] {
                a.max[1]
            } else {
                b.max[1]
            },
            if a.max[2] > b.max[2] {
                a.max[2]
            } else {
                b.max[2]
            },
        ],
    }
}

#[inline]
fn compute_bounds_range(positions: *const [f32; 3], start: usize, end: usize) -> NativeSkinBounds {
    if start >= end {
        return NativeSkinBounds::default();
    }
    // SAFETY: caller guarantees `positions` is readable over `start..end`.
    unsafe {
        let p0 = *positions.add(start);
        let mut min_x = p0[0];
        let mut min_y = p0[1];
        let mut min_z = p0[2];
        let mut max_x = p0[0];
        let mut max_y = p0[1];
        let mut max_z = p0[2];
        for i in (start + 1)..end {
            let p = *positions.add(i);
            if !(min_x < p[0]) {
                min_x = p[0];
            }
            if !(min_y < p[1]) {
                min_y = p[1];
            }
            if !(min_z < p[2]) {
                min_z = p[2];
            }
            if !(max_x > p[0]) {
                max_x = p[0];
            }
            if !(max_y > p[1]) {
                max_y = p[1];
            }
            if !(max_z > p[2]) {
                max_z = p[2];
            }
        }
        NativeSkinBounds {
            min: [min_x, min_y, min_z],
            max: [max_x, max_y, max_z],
        }
    }
}

// ---------------------------------------------------------------------------
// Bone Matrix Assembly
// ---------------------------------------------------------------------------

/// Assembles bone skin matrices directly from `TransformWorld` headers/slots.
///
/// # Safety
/// All non-null pointers must be valid for their declared lengths; caller must synchronize
/// transform jobs beforehand.
pub unsafe fn assemble_bone_matrices_from_transforms(
    bones: *const NativeBoneTransform,
    bindposes: *const [f32; 16],
    bone_count: u32,
    renderer_to_world: *const [f32; 16],
    to_root: *const [f32; 16],
    normal_to_root: *const [f32; 16],
    measured_transform: bool,
    out_matrices: *mut [f32; 16],
    out_normal_matrices: *mut [f32; 16],
    check_changed: bool,
) -> bool {
    let n = bone_count as usize;
    if n == 0
        || bones.is_null()
        || bindposes.is_null()
        || renderer_to_world.is_null()
        || out_matrices.is_null()
    {
        return !check_changed;
    }
    let r2w = unsafe { *renderer_to_world };
    let rooted = !to_root.is_null() && !normal_to_root.is_null() && !out_normal_matrices.is_null();
    let tr = if rooted {
        unsafe { *to_root }
    } else {
        [0.0; 16]
    };
    let ntr = if rooted {
        unsafe { *normal_to_root }
    } else {
        [0.0; 16]
    };

    let mut changed = !check_changed;
    for b in 0..n {
        let bone = unsafe { *bones.add(b) };
        let bone_l2w = if !bone.header.is_null() {
            let h = unsafe { &mut *bone.header };
            let slot = bone.slot as usize;
            if slot < h.count as usize {
                let nf = unsafe { *h.node_flags.add(slot) };
                if (nf & NODE_FLAG_ALIVE) != 0 {
                    if (nf & NODE_FLAG_WORLD_DIRTY) != 0 {
                        unsafe { hierarchy::ensure_world(h, bone.slot, measured_transform) };
                    }
                    unsafe { *h.local_to_world.add(slot) }
                } else {
                    r2w
                }
            } else {
                r2w
            }
        } else {
            r2w
        };
        let bp = unsafe { &*bindposes.add(b) };
        let world = mat4_mul(&bone_l2w, bp);
        let next = if rooted { mat4_mul(&tr, &world) } else { world };
        let dst = unsafe { &mut *out_matrices.add(b) };
        if !changed && !mat4_bit_equals(dst, &next) {
            changed = true;
        }
        *dst = next;
        if rooted {
            let next_norm = mat4_mul(&ntr, &world);
            let dst_n = unsafe { &mut *out_normal_matrices.add(b) };
            if !changed && !mat4_bit_equals(dst_n, &next_norm) {
                changed = true;
            }
            *dst_n = next_norm;
        }
    }
    changed
}

/// Assembles bone skin matrices from an `AnimatorSkeleton` global matrix array.
///
/// # Safety
/// All non-null pointers must be valid for their declared lengths.
pub unsafe fn assemble_bone_matrices_from_skeleton(
    skeleton_matrices: *const [f32; 16],
    skeleton_count: u32,
    skin_nodes: *const i32,
    bindposes: *const [f32; 16],
    bone_count: u32,
    to_world: *const [f32; 16],
    renderer_to_world: *const [f32; 16],
    to_root: *const [f32; 16],
    normal_to_root: *const [f32; 16],
    out_matrices: *mut [f32; 16],
    out_normal_matrices: *mut [f32; 16],
    check_changed: bool,
) -> bool {
    let n = bone_count as usize;
    if n == 0
        || skin_nodes.is_null()
        || bindposes.is_null()
        || to_world.is_null()
        || renderer_to_world.is_null()
        || out_matrices.is_null()
    {
        return !check_changed;
    }
    let tw = unsafe { *to_world };
    let r2w = unsafe { *renderer_to_world };
    let skel_len = if skeleton_matrices.is_null() {
        0
    } else {
        skeleton_count as usize
    };
    let rooted = !to_root.is_null() && !normal_to_root.is_null() && !out_normal_matrices.is_null();
    let tr = if rooted {
        unsafe { *to_root }
    } else {
        [0.0; 16]
    };
    let ntr = if rooted {
        unsafe { *normal_to_root }
    } else {
        [0.0; 16]
    };

    let mut changed = !check_changed;
    for b in 0..n {
        let node = unsafe { *skin_nodes.add(b) };
        let bone_l2w = if node >= 0 && (node as usize) < skel_len {
            let g = unsafe { &*skeleton_matrices.add(node as usize) };
            mat4_mul(&tw, g)
        } else {
            r2w
        };
        let bp = unsafe { &*bindposes.add(b) };
        let world = mat4_mul(&bone_l2w, bp);
        let next = if rooted { mat4_mul(&tr, &world) } else { world };
        let dst = unsafe { &mut *out_matrices.add(b) };
        if !changed && !mat4_bit_equals(dst, &next) {
            changed = true;
        }
        *dst = next;
        if rooted {
            let next_norm = mat4_mul(&ntr, &world);
            let dst_n = unsafe { &mut *out_normal_matrices.add(b) };
            if !changed && !mat4_bit_equals(dst_n, &next_norm) {
                changed = true;
            }
            *dst_n = next_norm;
        }
    }
    changed
}

// ---------------------------------------------------------------------------
// Blend-Shape Accumulation (Chunked, AVX2 + Portable)
// ---------------------------------------------------------------------------

#[inline]
unsafe fn add_scaled_vec3_scalar(
    dst: *mut [f32; 3],
    src: *const [f32; 3],
    start: usize,
    end: usize,
    w: f32,
) {
    let mut i = start;
    while i < end {
        let d = unsafe { *src.add(i) };
        let o = unsafe { &mut *dst.add(i) };
        o[0] += d[0] * w;
        o[1] += d[1] * w;
        o[2] += d[2] * w;
        i += 1;
    }
}

#[inline]
unsafe fn add_scaled2_vec3_scalar(
    dst: *mut [f32; 3],
    src_a: *const [f32; 3],
    wa: f32,
    src_b: *const [f32; 3],
    wb: f32,
    start: usize,
    end: usize,
) {
    let mut i = start;
    while i < end {
        let da = unsafe { *src_a.add(i) };
        let db = unsafe { *src_b.add(i) };
        let o = unsafe { &mut *dst.add(i) };
        o[0] += da[0] * wa + db[0] * wb;
        o[1] += da[1] * wa + db[1] * wb;
        o[2] += da[2] * wa + db[2] * wb;
        i += 1;
    }
}

#[inline]
unsafe fn add_scaled_tan_scalar(
    dst: *mut [f32; 4],
    src: *const [f32; 3],
    start: usize,
    end: usize,
    w: f32,
) {
    let mut i = start;
    while i < end {
        let d = unsafe { *src.add(i) };
        let o = unsafe { &mut *dst.add(i) };
        o[0] += d[0] * w;
        o[1] += d[1] * w;
        o[2] += d[2] * w;
        i += 1;
    }
}

#[inline]
unsafe fn add_scaled2_tan_scalar(
    dst: *mut [f32; 4],
    src_a: *const [f32; 3],
    wa: f32,
    src_b: *const [f32; 3],
    wb: f32,
    start: usize,
    end: usize,
) {
    let mut i = start;
    while i < end {
        let da = unsafe { *src_a.add(i) };
        let db = unsafe { *src_b.add(i) };
        let o = unsafe { &mut *dst.add(i) };
        o[0] += da[0] * wa + db[0] * wb;
        o[1] += da[1] * wa + db[1] * wb;
        o[2] += da[2] * wa + db[2] * wb;
        i += 1;
    }
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[target_feature(enable = "avx2")]
unsafe fn add_scaled_vec3_avx2(
    dst: *mut [f32; 3],
    src: *const [f32; 3],
    start: usize,
    end: usize,
    w: f32,
) {
    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    let count = end - start;
    let total_floats = count * 3;
    let dp = unsafe { (dst.add(start)) as *mut f32 };
    let sp = unsafe { (src.add(start)) as *const f32 };
    let vw = _mm256_set1_ps(w);
    let mut f = 0usize;
    while f + 16 <= total_floats {
        unsafe {
            let s0 = _mm256_loadu_ps(sp.add(f));
            let d0 = _mm256_loadu_ps(dp.add(f));
            let s1 = _mm256_loadu_ps(sp.add(f + 8));
            let d1 = _mm256_loadu_ps(dp.add(f + 8));
            _mm256_storeu_ps(dp.add(f), _mm256_add_ps(d0, _mm256_mul_ps(s0, vw)));
            _mm256_storeu_ps(dp.add(f + 8), _mm256_add_ps(d1, _mm256_mul_ps(s1, vw)));
        }
        f += 16;
    }
    while f + 8 <= total_floats {
        unsafe {
            let s0 = _mm256_loadu_ps(sp.add(f));
            let d0 = _mm256_loadu_ps(dp.add(f));
            _mm256_storeu_ps(dp.add(f), _mm256_add_ps(d0, _mm256_mul_ps(s0, vw)));
        }
        f += 8;
    }
    while f < total_floats {
        unsafe {
            *dp.add(f) += *sp.add(f) * w;
        }
        f += 1;
    }
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[target_feature(enable = "avx2")]
unsafe fn add_scaled2_vec3_avx2(
    dst: *mut [f32; 3],
    src_a: *const [f32; 3],
    wa: f32,
    src_b: *const [f32; 3],
    wb: f32,
    start: usize,
    end: usize,
) {
    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    let count = end - start;
    let total_floats = count * 3;
    let dp = unsafe { (dst.add(start)) as *mut f32 };
    let sa = unsafe { (src_a.add(start)) as *const f32 };
    let sb = unsafe { (src_b.add(start)) as *const f32 };
    let vwa = _mm256_set1_ps(wa);
    let vwb = _mm256_set1_ps(wb);
    let mut f = 0usize;
    while f + 8 <= total_floats {
        unsafe {
            let a0 = _mm256_loadu_ps(sa.add(f));
            let b0 = _mm256_loadu_ps(sb.add(f));
            let d0 = _mm256_loadu_ps(dp.add(f));
            let delta = _mm256_add_ps(_mm256_mul_ps(a0, vwa), _mm256_mul_ps(b0, vwb));
            _mm256_storeu_ps(dp.add(f), _mm256_add_ps(d0, delta));
        }
        f += 8;
    }
    while f < total_floats {
        unsafe {
            *dp.add(f) += *sa.add(f) * wa + *sb.add(f) * wb;
        }
        f += 1;
    }
}

unsafe fn apply_blend_terms_range(
    start: usize,
    end: usize,
    dst_positions: *mut [f32; 3],
    dst_normals: *mut [f32; 3],
    dst_tangents: *mut [f32; 4],
    terms: &[NativeBlendShapeTerm],
    use_avx2: bool,
) {
    let has_normals = !dst_normals.is_null();
    let has_tangents = !dst_tangents.is_null();

    for term in terms {
        let wa = term.weight_a;
        let wb = term.weight_b;

        // Positions
        if !term.verts_a.is_null() {
            if !term.verts_b.is_null() {
                let lim = end
                    .min(term.verts_a_len as usize)
                    .min(term.verts_b_len as usize);
                if start < lim {
                    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                    if use_avx2 {
                        unsafe {
                            add_scaled2_vec3_avx2(
                                dst_positions,
                                term.verts_a,
                                wa,
                                term.verts_b,
                                wb,
                                start,
                                lim,
                            );
                        }
                    } else {
                        unsafe {
                            add_scaled2_vec3_scalar(
                                dst_positions,
                                term.verts_a,
                                wa,
                                term.verts_b,
                                wb,
                                start,
                                lim,
                            );
                        }
                    }
                    #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
                    {
                        let _ = use_avx2;
                        unsafe {
                            add_scaled2_vec3_scalar(
                                dst_positions,
                                term.verts_a,
                                wa,
                                term.verts_b,
                                wb,
                                start,
                                lim,
                            );
                        }
                    }
                }
            } else {
                let lim = end.min(term.verts_a_len as usize);
                if start < lim {
                    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                    if use_avx2 {
                        unsafe {
                            add_scaled_vec3_avx2(dst_positions, term.verts_a, start, lim, wa)
                        };
                    } else {
                        unsafe {
                            add_scaled_vec3_scalar(dst_positions, term.verts_a, start, lim, wa)
                        };
                    }
                    #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
                    unsafe {
                        add_scaled_vec3_scalar(dst_positions, term.verts_a, start, lim, wa);
                    }
                }
            }
        }

        // Normals
        if has_normals {
            if !term.norms_a.is_null() && !term.norms_b.is_null() {
                let lim = end
                    .min(term.norms_a_len as usize)
                    .min(term.norms_b_len as usize);
                if start < lim {
                    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                    if use_avx2 {
                        unsafe {
                            add_scaled2_vec3_avx2(
                                dst_normals,
                                term.norms_a,
                                wa,
                                term.norms_b,
                                wb,
                                start,
                                lim,
                            );
                        }
                    } else {
                        unsafe {
                            add_scaled2_vec3_scalar(
                                dst_normals,
                                term.norms_a,
                                wa,
                                term.norms_b,
                                wb,
                                start,
                                lim,
                            );
                        }
                    }
                    #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
                    unsafe {
                        add_scaled2_vec3_scalar(
                            dst_normals,
                            term.norms_a,
                            wa,
                            term.norms_b,
                            wb,
                            start,
                            lim,
                        );
                    }
                }
            } else if !term.norms_a.is_null() {
                let lim = end.min(term.norms_a_len as usize);
                if start < lim {
                    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                    if use_avx2 {
                        unsafe { add_scaled_vec3_avx2(dst_normals, term.norms_a, start, lim, wa) };
                    } else {
                        unsafe {
                            add_scaled_vec3_scalar(dst_normals, term.norms_a, start, lim, wa)
                        };
                    }
                    #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
                    unsafe {
                        add_scaled_vec3_scalar(dst_normals, term.norms_a, start, lim, wa);
                    }
                }
            } else if !term.norms_b.is_null() {
                let lim = end.min(term.norms_b_len as usize);
                if start < lim {
                    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                    if use_avx2 {
                        unsafe { add_scaled_vec3_avx2(dst_normals, term.norms_b, start, lim, wb) };
                    } else {
                        unsafe {
                            add_scaled_vec3_scalar(dst_normals, term.norms_b, start, lim, wb)
                        };
                    }
                    #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
                    unsafe {
                        add_scaled_vec3_scalar(dst_normals, term.norms_b, start, lim, wb);
                    }
                }
            }
        }

        // Tangents (w preserved)
        if has_tangents {
            if !term.tans_a.is_null() && !term.tans_b.is_null() {
                let lim = end
                    .min(term.tans_a_len as usize)
                    .min(term.tans_b_len as usize);
                if start < lim {
                    unsafe {
                        add_scaled2_tan_scalar(
                            dst_tangents,
                            term.tans_a,
                            wa,
                            term.tans_b,
                            wb,
                            start,
                            lim,
                        );
                    }
                }
            } else if !term.tans_a.is_null() {
                let lim = end.min(term.tans_a_len as usize);
                if start < lim {
                    unsafe { add_scaled_tan_scalar(dst_tangents, term.tans_a, start, lim, wa) };
                }
            } else if !term.tans_b.is_null() {
                let lim = end.min(term.tans_b_len as usize);
                if start < lim {
                    unsafe { add_scaled_tan_scalar(dst_tangents, term.tans_b, start, lim, wb) };
                }
            }
        }
    }
}

// ---------------------------------------------------------------------------
// Portable / NEON Column-Vector Skinning Kernels
// ---------------------------------------------------------------------------

#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
#[inline(always)]
fn col_add_scaled(acc: [f32; 4], col: &[f32; 4], w: f32) -> [f32; 4] {
    [
        acc[0] + col[0] * w,
        acc[1] + col[1] * w,
        acc[2] + col[2] * w,
        acc[3] + col[3] * w,
    ]
}

#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
#[inline(always)]
fn col_scale(col: &[f32; 4], w: f32) -> [f32; 4] {
    [col[0] * w, col[1] * w, col[2] * w, col[3] * w]
}

#[inline(always)]
fn mat_cols(m: &[f32; 16]) -> ([f32; 4], [f32; 4], [f32; 4], [f32; 4]) {
    (
        [m[0], m[1], m[2], m[3]],
        [m[4], m[5], m[6], m[7]],
        [m[8], m[9], m[10], m[11]],
        [m[12], m[13], m[14], m[15]],
    )
}

#[inline(always)]
fn mul_point3x4_cols(
    c0: [f32; 4],
    c1: [f32; 4],
    c2: [f32; 4],
    c3: [f32; 4],
    v: [f32; 3],
) -> [f32; 3] {
    [
        c0[0] * v[0] + c1[0] * v[1] + c2[0] * v[2] + c3[0],
        c0[1] * v[0] + c1[1] * v[1] + c2[1] * v[2] + c3[1],
        c0[2] * v[0] + c1[2] * v[1] + c2[2] * v[2] + c3[2],
    ]
}

#[inline(always)]
fn mul_vec_cols(c0: [f32; 4], c1: [f32; 4], c2: [f32; 4], v: [f32; 3]) -> [f32; 3] {
    [
        c0[0] * v[0] + c1[0] * v[1] + c2[0] * v[2],
        c0[1] * v[0] + c1[1] * v[1] + c2[1] * v[2],
        c0[2] * v[0] + c1[2] * v[1] + c2[2] * v[2],
    ]
}

#[inline(always)]
unsafe fn transform_single_portable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
    m: &[f32; 16],
    nm: &[f32; 16],
    v: [f32; 3],
    src_n: *const [f32; 3],
    dst_n: *mut [f32; 3],
    src_t: *const [f32; 4],
    dst_t: *mut [f32; 4],
    i: usize,
) -> [f32; 3] {
    let (c0, c1, c2, c3) = mat_cols(m);
    let p = mul_point3x4_cols(c0, c1, c2, c3, v);
    if HAS_N {
        let sn = unsafe { *src_n.add(i) };
        let n = if SAME_NM {
            mul_vec_cols(c0, c1, c2, sn)
        } else {
            let (nc0, nc1, nc2, _) = mat_cols(nm);
            mul_vec_cols(nc0, nc1, nc2, sn)
        };
        unsafe { *dst_n.add(i) = n };
    }
    if HAS_T {
        let st = unsafe { *src_t.add(i) };
        let t = mul_vec_cols(c0, c1, c2, [st[0], st[1], st[2]]);
        unsafe { *dst_t.add(i) = [t[0], t[1], t[2], st[3]] };
    }
    p
}

#[inline(always)]
fn expand_bounds_scalar(first: bool, p: [f32; 3], min: &mut [f32; 3], max: &mut [f32; 3]) {
    if first {
        *min = p;
        *max = p;
    } else {
        if !(min[0] < p[0]) {
            min[0] = p[0];
        }
        if !(min[1] < p[1]) {
            min[1] = p[1];
        }
        if !(min[2] < p[2]) {
            min[2] = p[2];
        }
        if !(max[0] > p[0]) {
            max[0] = p[0];
        }
        if !(max[1] > p[1]) {
            max[1] = p[1];
        }
        if !(max[2] > p[2]) {
            max[2] = p[2];
        }
    }
}

#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
unsafe fn skin_fixed1_portable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
    job: &NativeSkinJob,
    in_pos: *const [f32; 3],
    in_norm: *const [f32; 3],
    in_tan: *const [f32; 4],
    start: usize,
    end: usize,
) -> NativeSkinBounds {
    let mut min = [0.0f32; 3];
    let mut max = [0.0f32; 3];
    let bone_count = job.bone_count;
    let weights = job.fixed_weights;
    let mats = job.matrices;
    let nmats = if SAME_NM {
        job.matrices
    } else {
        job.normal_matrices
    };
    let fb = &job.fallback;
    let nfb = if SAME_NM {
        &job.fallback
    } else {
        &job.normal_fallback
    };
    let dst_pos = job.dst_positions;
    let dst_norm = job.dst_normals;
    let dst_tan = job.dst_tangents;

    for i in start..end {
        let v = unsafe { *in_pos.add(i) };
        let w = unsafe { *weights.add(i) };
        let i0 = w.bone_index0 as u32;
        let p = if w.weight0 > 0.0 && i0 < bone_count {
            let m = unsafe { &*mats.add(i0 as usize) };
            let nm = unsafe { &*nmats.add(i0 as usize) };
            unsafe {
                transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                    m, nm, v, in_norm, dst_norm, in_tan, dst_tan, i,
                )
            }
        } else {
            unsafe {
                transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                    fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                )
            }
        };
        unsafe { *dst_pos.add(i) = p };
        expand_bounds_scalar(i == start, p, &mut min, &mut max);
    }
    NativeSkinBounds { min, max }
}

#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
unsafe fn skin_fixed2_portable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
    job: &NativeSkinJob,
    in_pos: *const [f32; 3],
    in_norm: *const [f32; 3],
    in_tan: *const [f32; 4],
    start: usize,
    end: usize,
) -> NativeSkinBounds {
    let mut min = [0.0f32; 3];
    let mut max = [0.0f32; 3];
    let bone_count = job.bone_count;
    let weights = job.fixed_weights;
    let mats = job.matrices;
    let nmats = if SAME_NM {
        job.matrices
    } else {
        job.normal_matrices
    };
    let fb = &job.fallback;
    let nfb = if SAME_NM {
        &job.fallback
    } else {
        &job.normal_fallback
    };
    let dst_pos = job.dst_positions;
    let dst_norm = job.dst_normals;
    let dst_tan = job.dst_tangents;

    for i in start..end {
        let v = unsafe { *in_pos.add(i) };
        let w = unsafe { *weights.add(i) };
        let w0 = w.weight0;
        let w1 = w.weight1;
        let i0 = w.bone_index0 as u32;
        let i1 = w.bone_index1 as u32;
        let p = if w0 == 1.0 && i0 < bone_count && w1 <= 0.0 {
            let m = unsafe { &*mats.add(i0 as usize) };
            let nm = unsafe { &*nmats.add(i0 as usize) };
            unsafe {
                transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                    m, nm, v, in_norm, dst_norm, in_tan, dst_tan, i,
                )
            }
        } else {
            let mut c0 = [0.0f32; 4];
            let mut c1 = [0.0f32; 4];
            let mut c2 = [0.0f32; 4];
            let mut c3 = [0.0f32; 4];
            let mut nc0 = [0.0f32; 4];
            let mut nc1 = [0.0f32; 4];
            let mut nc2 = [0.0f32; 4];
            let mut total = 0.0f32;
            if w0 > 0.0 && i0 < bone_count {
                let (m0, m1, m2, m3) = mat_cols(unsafe { &*mats.add(i0 as usize) });
                c0 = col_scale(&m0, w0);
                c1 = col_scale(&m1, w0);
                c2 = col_scale(&m2, w0);
                c3 = col_scale(&m3, w0);
                if HAS_N && !SAME_NM {
                    let (nm0, nm1, nm2, _) = mat_cols(unsafe { &*nmats.add(i0 as usize) });
                    nc0 = col_scale(&nm0, w0);
                    nc1 = col_scale(&nm1, w0);
                    nc2 = col_scale(&nm2, w0);
                }
                total += w0;
            }
            if w1 > 0.0 && i1 < bone_count {
                let (m0, m1, m2, m3) = mat_cols(unsafe { &*mats.add(i1 as usize) });
                c0 = col_add_scaled(c0, &m0, w1);
                c1 = col_add_scaled(c1, &m1, w1);
                c2 = col_add_scaled(c2, &m2, w1);
                c3 = col_add_scaled(c3, &m3, w1);
                if HAS_N && !SAME_NM {
                    let (nm0, nm1, nm2, _) = mat_cols(unsafe { &*nmats.add(i1 as usize) });
                    nc0 = col_add_scaled(nc0, &nm0, w1);
                    nc1 = col_add_scaled(nc1, &nm1, w1);
                    nc2 = col_add_scaled(nc2, &nm2, w1);
                }
                total += w1;
            }
            if total <= 0.0 {
                unsafe {
                    transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                        fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                    )
                }
            } else {
                let mut p = mul_point3x4_cols(c0, c1, c2, c3, v);
                let inv_norm = total < 0.999;
                if inv_norm {
                    p[0] /= total;
                    p[1] /= total;
                    p[2] /= total;
                }
                if HAS_N {
                    let sn = unsafe { *in_norm.add(i) };
                    let mut n = if SAME_NM {
                        mul_vec_cols(c0, c1, c2, sn)
                    } else {
                        mul_vec_cols(nc0, nc1, nc2, sn)
                    };
                    if inv_norm {
                        n[0] /= total;
                        n[1] /= total;
                        n[2] /= total;
                    }
                    unsafe { *dst_norm.add(i) = n };
                }
                if HAS_T {
                    let st = unsafe { *in_tan.add(i) };
                    let mut t = mul_vec_cols(c0, c1, c2, [st[0], st[1], st[2]]);
                    if inv_norm {
                        t[0] /= total;
                        t[1] /= total;
                        t[2] /= total;
                    }
                    unsafe { *dst_tan.add(i) = [t[0], t[1], t[2], st[3]] };
                }
                p
            }
        };
        unsafe { *dst_pos.add(i) = p };
        expand_bounds_scalar(i == start, p, &mut min, &mut max);
    }
    NativeSkinBounds { min, max }
}

#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
unsafe fn skin_fixed4_portable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
    job: &NativeSkinJob,
    in_pos: *const [f32; 3],
    in_norm: *const [f32; 3],
    in_tan: *const [f32; 4],
    start: usize,
    end: usize,
) -> NativeSkinBounds {
    let mut min = [0.0f32; 3];
    let mut max = [0.0f32; 3];
    let bone_count = job.bone_count;
    let weights = job.fixed_weights;
    let mats = job.matrices;
    let nmats = if SAME_NM {
        job.matrices
    } else {
        job.normal_matrices
    };
    let fb = &job.fallback;
    let nfb = if SAME_NM {
        &job.fallback
    } else {
        &job.normal_fallback
    };
    let dst_pos = job.dst_positions;
    let dst_norm = job.dst_normals;
    let dst_tan = job.dst_tangents;

    for i in start..end {
        let v = unsafe { *in_pos.add(i) };
        let w = unsafe { *weights.add(i) };
        let w0 = w.weight0;
        let w1 = w.weight1;
        let w2 = w.weight2;
        let w3 = w.weight3;
        let i0 = w.bone_index0 as u32;
        let p = if w0 == 1.0 && i0 < bone_count && w1 <= 0.0 && w2 <= 0.0 && w3 <= 0.0 {
            let m = unsafe { &*mats.add(i0 as usize) };
            let nm = unsafe { &*nmats.add(i0 as usize) };
            unsafe {
                transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                    m, nm, v, in_norm, dst_norm, in_tan, dst_tan, i,
                )
            }
        } else {
            let mut c0 = [0.0f32; 4];
            let mut c1 = [0.0f32; 4];
            let mut c2 = [0.0f32; 4];
            let mut c3 = [0.0f32; 4];
            let mut nc0 = [0.0f32; 4];
            let mut nc1 = [0.0f32; 4];
            let mut nc2 = [0.0f32; 4];
            let mut total = 0.0f32;

            let mut accum = |wk: f32, idx: u32| {
                let (m0, m1, m2, m3) = mat_cols(unsafe { &*mats.add(idx as usize) });
                c0 = col_add_scaled(c0, &m0, wk);
                c1 = col_add_scaled(c1, &m1, wk);
                c2 = col_add_scaled(c2, &m2, wk);
                c3 = col_add_scaled(c3, &m3, wk);
                if HAS_N && !SAME_NM {
                    let (nm0, nm1, nm2, _) = mat_cols(unsafe { &*nmats.add(idx as usize) });
                    nc0 = col_add_scaled(nc0, &nm0, wk);
                    nc1 = col_add_scaled(nc1, &nm1, wk);
                    nc2 = col_add_scaled(nc2, &nm2, wk);
                }
                total += wk;
            };

            if w0 > 0.0 && i0 < bone_count {
                accum(w0, i0);
            }
            if w1 > 0.0 {
                let i1 = w.bone_index1 as u32;
                if i1 < bone_count {
                    accum(w1, i1);
                }
            }
            if w2 > 0.0 {
                let i2 = w.bone_index2 as u32;
                if i2 < bone_count {
                    accum(w2, i2);
                }
            }
            if w3 > 0.0 {
                let i3 = w.bone_index3 as u32;
                if i3 < bone_count {
                    accum(w3, i3);
                }
            }

            if total <= 0.0 {
                unsafe {
                    transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                        fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                    )
                }
            } else {
                let mut p = mul_point3x4_cols(c0, c1, c2, c3, v);
                let inv_norm = total < 0.999;
                if inv_norm {
                    p[0] /= total;
                    p[1] /= total;
                    p[2] /= total;
                }
                if HAS_N {
                    let sn = unsafe { *in_norm.add(i) };
                    let mut n = if SAME_NM {
                        mul_vec_cols(c0, c1, c2, sn)
                    } else {
                        mul_vec_cols(nc0, nc1, nc2, sn)
                    };
                    if inv_norm {
                        n[0] /= total;
                        n[1] /= total;
                        n[2] /= total;
                    }
                    unsafe { *dst_norm.add(i) = n };
                }
                if HAS_T {
                    let st = unsafe { *in_tan.add(i) };
                    let mut t = mul_vec_cols(c0, c1, c2, [st[0], st[1], st[2]]);
                    if inv_norm {
                        t[0] /= total;
                        t[1] /= total;
                        t[2] /= total;
                    }
                    unsafe { *dst_tan.add(i) = [t[0], t[1], t[2], st[3]] };
                }
                p
            }
        };
        unsafe { *dst_pos.add(i) = p };
        expand_bounds_scalar(i == start, p, &mut min, &mut max);
    }
    NativeSkinBounds { min, max }
}

#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
unsafe fn skin_variable_portable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
    job: &NativeSkinJob,
    in_pos: *const [f32; 3],
    in_norm: *const [f32; 3],
    in_tan: *const [f32; 4],
    start: usize,
    end: usize,
) -> NativeSkinBounds {
    let mut min = [0.0f32; 3];
    let mut max = [0.0f32; 3];
    let bone_count = job.bone_count;
    let max_bones = job.max_bones as usize;
    let counts = job.var_counts;
    let counts_len = job.var_counts_len as usize;
    let offsets = job.var_offsets;
    let influences = job.var_influences;
    let influences_len = if influences.is_null() {
        0
    } else {
        job.var_influences_len as usize
    };
    let mats = job.matrices;
    let nmats = if SAME_NM {
        job.matrices
    } else {
        job.normal_matrices
    };
    let fb = &job.fallback;
    let nfb = if SAME_NM {
        &job.fallback
    } else {
        &job.normal_fallback
    };
    let dst_pos = job.dst_positions;
    let dst_norm = job.dst_normals;
    let dst_tan = job.dst_tangents;

    for i in start..end {
        let v = unsafe { *in_pos.add(i) };
        let inf_count = if i < counts_len && !counts.is_null() {
            unsafe { *counts.add(i) as usize }
        } else {
            0
        };
        let mut limit = max_bones.min(inf_count);
        let row_offset = if limit > 0 && !offsets.is_null() {
            let off = unsafe { *offsets.add(i) };
            if off >= 0 && (off as usize) < influences_len {
                let uoff = off as usize;
                limit = limit.min(influences_len - uoff);
                uoff
            } else {
                limit = 0;
                0
            }
        } else {
            limit = 0;
            0
        };

        let mut c0 = [0.0f32; 4];
        let mut c1 = [0.0f32; 4];
        let mut c2 = [0.0f32; 4];
        let mut c3 = [0.0f32; 4];
        let mut nc0 = [0.0f32; 4];
        let mut nc1 = [0.0f32; 4];
        let mut nc2 = [0.0f32; 4];
        let mut total = 0.0f32;

        for k in 0..limit {
            let bw = unsafe { *influences.add(row_offset + k) };
            let mut weight = bw.weight;
            let idx = bw.bone_index as u32;
            if weight <= 0.0 || idx >= bone_count {
                continue;
            }
            if max_bones == 1 {
                weight = 1.0;
            }
            let (m0, m1, m2, m3) = mat_cols(unsafe { &*mats.add(idx as usize) });
            c0 = col_add_scaled(c0, &m0, weight);
            c1 = col_add_scaled(c1, &m1, weight);
            c2 = col_add_scaled(c2, &m2, weight);
            c3 = col_add_scaled(c3, &m3, weight);
            if HAS_N && !SAME_NM {
                let (nm0, nm1, nm2, _) = mat_cols(unsafe { &*nmats.add(idx as usize) });
                nc0 = col_add_scaled(nc0, &nm0, weight);
                nc1 = col_add_scaled(nc1, &nm1, weight);
                nc2 = col_add_scaled(nc2, &nm2, weight);
            }
            total += weight;
        }

        let p = if total <= 0.0 {
            unsafe {
                transform_single_portable::<HAS_N, HAS_T, SAME_NM>(
                    fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                )
            }
        } else {
            let mut p = mul_point3x4_cols(c0, c1, c2, c3, v);
            let inv_norm = total < 0.999;
            if inv_norm {
                p[0] /= total;
                p[1] /= total;
                p[2] /= total;
            }
            if HAS_N {
                let sn = unsafe { *in_norm.add(i) };
                let mut n = if SAME_NM {
                    mul_vec_cols(c0, c1, c2, sn)
                } else {
                    mul_vec_cols(nc0, nc1, nc2, sn)
                };
                if inv_norm {
                    n[0] /= total;
                    n[1] /= total;
                    n[2] /= total;
                }
                unsafe { *dst_norm.add(i) = n };
            }
            if HAS_T {
                let st = unsafe { *in_tan.add(i) };
                let mut t = mul_vec_cols(c0, c1, c2, [st[0], st[1], st[2]]);
                if inv_norm {
                    t[0] /= total;
                    t[1] /= total;
                    t[2] /= total;
                }
                unsafe { *dst_tan.add(i) = [t[0], t[1], t[2], st[3]] };
            }
            p
        };

        unsafe { *dst_pos.add(i) = p };
        expand_bounds_scalar(i == start, p, &mut min, &mut max);
    }
    NativeSkinBounds { min, max }
}

// ---------------------------------------------------------------------------
// AVX2 256-bit Matrix-Blending + VEX 128-bit Transform Kernels (x86 / x86_64)
// ---------------------------------------------------------------------------

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
mod avx2 {
    use super::*;
    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    #[inline(always)]
    unsafe fn store_vec3(dst: *mut [f32; 3], v: __m128) {
        let mut tmp = [0.0f32; 4];
        unsafe { _mm_storeu_ps(tmp.as_mut_ptr(), v) };
        unsafe { *dst = [tmp[0], tmp[1], tmp[2]] };
    }

    #[inline(always)]
    unsafe fn store_tan(dst: *mut [f32; 4], v: __m128, w: f32) {
        let mut tmp = [0.0f32; 4];
        unsafe { _mm_storeu_ps(tmp.as_mut_ptr(), v) };
        unsafe { *dst = [tmp[0], tmp[1], tmp[2], w] };
    }

    #[target_feature(enable = "avx2")]
    #[inline]
    unsafe fn transform_cols<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        c0: __m128,
        c1: __m128,
        c2: __m128,
        c3: __m128,
        nc0: __m128,
        nc1: __m128,
        nc2: __m128,
        v: [f32; 3],
        in_norm: *const [f32; 3],
        dst_norm: *mut [f32; 3],
        in_tan: *const [f32; 4],
        dst_tan: *mut [f32; 4],
        i: usize,
        div_total: Option<__m128>,
    ) -> __m128 {
        let vx = _mm_set1_ps(v[0]);
        let vy = _mm_set1_ps(v[1]);
        let vz = _mm_set1_ps(v[2]);
        let mut p = _mm_add_ps(
            _mm_add_ps(
                _mm_add_ps(_mm_mul_ps(c0, vx), _mm_mul_ps(c1, vy)),
                _mm_mul_ps(c2, vz),
            ),
            c3,
        );
        if let Some(vt) = div_total {
            p = _mm_div_ps(p, vt);
        }
        if HAS_N {
            let sn = unsafe { *in_norm.add(i) };
            let nx = _mm_set1_ps(sn[0]);
            let ny = _mm_set1_ps(sn[1]);
            let nz = _mm_set1_ps(sn[2]);
            let mut n = if SAME_NM {
                _mm_add_ps(
                    _mm_add_ps(_mm_mul_ps(c0, nx), _mm_mul_ps(c1, ny)),
                    _mm_mul_ps(c2, nz),
                )
            } else {
                _mm_add_ps(
                    _mm_add_ps(_mm_mul_ps(nc0, nx), _mm_mul_ps(nc1, ny)),
                    _mm_mul_ps(nc2, nz),
                )
            };
            if let Some(vt) = div_total {
                n = _mm_div_ps(n, vt);
            }
            unsafe { store_vec3(dst_norm.add(i), n) };
        }
        if HAS_T {
            let st = unsafe { *in_tan.add(i) };
            let tx = _mm_set1_ps(st[0]);
            let ty = _mm_set1_ps(st[1]);
            let tz = _mm_set1_ps(st[2]);
            let mut t = _mm_add_ps(
                _mm_add_ps(_mm_mul_ps(c0, tx), _mm_mul_ps(c1, ty)),
                _mm_mul_ps(c2, tz),
            );
            if let Some(vt) = div_total {
                t = _mm_div_ps(t, vt);
            }
            unsafe { store_tan(dst_tan.add(i), t, st[3]) };
        }
        p
    }

    #[target_feature(enable = "avx2")]
    #[inline]
    unsafe fn transform_single_mat<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        m: *const [f32; 16],
        nm: *const [f32; 16],
        v: [f32; 3],
        in_norm: *const [f32; 3],
        dst_norm: *mut [f32; 3],
        in_tan: *const [f32; 4],
        dst_tan: *mut [f32; 4],
        i: usize,
    ) -> __m128 {
        let mp = m as *const f32;
        let c0 = unsafe { _mm_loadu_ps(mp) };
        let c1 = unsafe { _mm_loadu_ps(mp.add(4)) };
        let c2 = unsafe { _mm_loadu_ps(mp.add(8)) };
        let c3 = unsafe { _mm_loadu_ps(mp.add(12)) };
        let (nc0, nc1, nc2) = if HAS_N && !SAME_NM {
            let np = nm as *const f32;
            unsafe {
                (
                    _mm_loadu_ps(np),
                    _mm_loadu_ps(np.add(4)),
                    _mm_loadu_ps(np.add(8)),
                )
            }
        } else {
            (c0, c1, c2)
        };
        unsafe {
            transform_cols::<HAS_N, HAS_T, SAME_NM>(
                c0, c1, c2, c3, nc0, nc1, nc2, v, in_norm, dst_norm, in_tan, dst_tan, i, None,
            )
        }
    }

    #[target_feature(enable = "avx2")]
    #[inline]
    unsafe fn extract_bounds(min_v: __m128, max_v: __m128) -> NativeSkinBounds {
        let mut lo = [0.0f32; 4];
        let mut hi = [0.0f32; 4];
        unsafe {
            _mm_storeu_ps(lo.as_mut_ptr(), min_v);
            _mm_storeu_ps(hi.as_mut_ptr(), max_v);
        }
        NativeSkinBounds {
            min: [lo[0], lo[1], lo[2]],
            max: [hi[0], hi[1], hi[2]],
        }
    }

    #[target_feature(enable = "avx2")]
    pub unsafe fn skin_fixed1<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let weights = job.fixed_weights;
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let mut min_v = _mm_setzero_ps();
        let mut max_v = _mm_setzero_ps();

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let w = unsafe { *weights.add(i) };
            let i0 = w.bone_index0 as u32;
            let p = if w.weight0 > 0.0 && i0 < bone_count {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        mats.add(i0 as usize),
                        nmats.add(i0 as usize),
                        v,
                        in_norm,
                        dst_norm,
                        in_tan,
                        dst_tan,
                        i,
                    )
                }
            } else {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                    )
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            if i == start {
                min_v = p;
                max_v = p;
            } else {
                // SSE MINPS/MAXPS: `(a < b) ? a : b` and `(a > b) ? a : b` (matches C# NaN order).
                min_v = _mm_min_ps(min_v, p);
                max_v = _mm_max_ps(max_v, p);
            }
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    #[target_feature(enable = "avx2")]
    pub unsafe fn skin_fixed2<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let weights = job.fixed_weights;
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let mut min_v = _mm_setzero_ps();
        let mut max_v = _mm_setzero_ps();

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let w = unsafe { *weights.add(i) };
            let w0 = w.weight0;
            let w1 = w.weight1;
            let i0 = w.bone_index0 as u32;
            let i1 = w.bone_index1 as u32;
            let p = if w0 == 1.0 && i0 < bone_count && w1 <= 0.0 {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        mats.add(i0 as usize),
                        nmats.add(i0 as usize),
                        v,
                        in_norm,
                        dst_norm,
                        in_tan,
                        dst_tan,
                        i,
                    )
                }
            } else {
                let mut b01 = _mm256_setzero_ps();
                let mut b23 = _mm256_setzero_ps();
                let mut nb01 = _mm256_setzero_ps();
                let mut nb2 = _mm_setzero_ps();
                let mut total = 0.0f32;

                if w0 > 0.0 && i0 < bone_count {
                    let mp = unsafe { mats.add(i0 as usize) as *const f32 };
                    let vw = _mm256_set1_ps(w0);
                    b01 = _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw);
                    b23 = _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw);
                    if HAS_N && !SAME_NM {
                        let np = unsafe { nmats.add(i0 as usize) as *const f32 };
                        nb01 = _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw);
                        nb2 = _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(w0));
                    }
                    total += w0;
                }
                if w1 > 0.0 && i1 < bone_count {
                    let mp = unsafe { mats.add(i1 as usize) as *const f32 };
                    let vw = _mm256_set1_ps(w1);
                    b01 = _mm256_add_ps(b01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw));
                    b23 = _mm256_add_ps(
                        b23,
                        _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw),
                    );
                    if HAS_N && !SAME_NM {
                        let np = unsafe { nmats.add(i1 as usize) as *const f32 };
                        nb01 =
                            _mm256_add_ps(nb01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw));
                        nb2 = _mm_add_ps(
                            nb2,
                            _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(w1)),
                        );
                    }
                    total += w1;
                }

                if total <= 0.0 {
                    unsafe {
                        transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                            fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                        )
                    }
                } else {
                    let c0 = _mm256_castps256_ps128(b01);
                    let c1 = _mm256_extractf128_ps::<1>(b01);
                    let c2 = _mm256_castps256_ps128(b23);
                    let c3 = _mm256_extractf128_ps::<1>(b23);
                    let nc0 = _mm256_castps256_ps128(nb01);
                    let nc1 = _mm256_extractf128_ps::<1>(nb01);
                    let div_total = if total < 0.999 {
                        Some(_mm_set1_ps(total))
                    } else {
                        None
                    };
                    unsafe {
                        transform_cols::<HAS_N, HAS_T, SAME_NM>(
                            c0, c1, c2, c3, nc0, nc1, nb2, v, in_norm, dst_norm, in_tan, dst_tan,
                            i, div_total,
                        )
                    }
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            if i == start {
                min_v = p;
                max_v = p;
            } else {
                min_v = _mm_min_ps(min_v, p);
                max_v = _mm_max_ps(max_v, p);
            }
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    #[target_feature(enable = "avx2")]
    pub unsafe fn skin_fixed4<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let weights = job.fixed_weights;
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let mut min_v = _mm_setzero_ps();
        let mut max_v = _mm_setzero_ps();

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let w = unsafe { *weights.add(i) };
            let w0 = w.weight0;
            let w1 = w.weight1;
            let w2 = w.weight2;
            let w3 = w.weight3;
            let i0 = w.bone_index0 as u32;
            let p = if w0 == 1.0 && i0 < bone_count && w1 <= 0.0 && w2 <= 0.0 && w3 <= 0.0 {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        mats.add(i0 as usize),
                        nmats.add(i0 as usize),
                        v,
                        in_norm,
                        dst_norm,
                        in_tan,
                        dst_tan,
                        i,
                    )
                }
            } else {
                let mut b01 = _mm256_setzero_ps();
                let mut b23 = _mm256_setzero_ps();
                let mut nb01 = _mm256_setzero_ps();
                let mut nb2 = _mm_setzero_ps();
                let mut total = 0.0f32;

                if w0 > 0.0 && i0 < bone_count {
                    let mp = unsafe { mats.add(i0 as usize) as *const f32 };
                    let vw = _mm256_set1_ps(w0);
                    b01 = _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw);
                    b23 = _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw);
                    if HAS_N && !SAME_NM {
                        let np = unsafe { nmats.add(i0 as usize) as *const f32 };
                        nb01 = _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw);
                        nb2 = _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(w0));
                    }
                    total += w0;
                }
                if w1 > 0.0 {
                    let i1 = w.bone_index1 as u32;
                    if i1 < bone_count {
                        let mp = unsafe { mats.add(i1 as usize) as *const f32 };
                        let vw = _mm256_set1_ps(w1);
                        b01 = _mm256_add_ps(b01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw));
                        b23 = _mm256_add_ps(
                            b23,
                            _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw),
                        );
                        if HAS_N && !SAME_NM {
                            let np = unsafe { nmats.add(i1 as usize) as *const f32 };
                            nb01 = _mm256_add_ps(
                                nb01,
                                _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw),
                            );
                            nb2 = _mm_add_ps(
                                nb2,
                                _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(w1)),
                            );
                        }
                        total += w1;
                    }
                }
                if w2 > 0.0 {
                    let i2 = w.bone_index2 as u32;
                    if i2 < bone_count {
                        let mp = unsafe { mats.add(i2 as usize) as *const f32 };
                        let vw = _mm256_set1_ps(w2);
                        b01 = _mm256_add_ps(b01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw));
                        b23 = _mm256_add_ps(
                            b23,
                            _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw),
                        );
                        if HAS_N && !SAME_NM {
                            let np = unsafe { nmats.add(i2 as usize) as *const f32 };
                            nb01 = _mm256_add_ps(
                                nb01,
                                _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw),
                            );
                            nb2 = _mm_add_ps(
                                nb2,
                                _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(w2)),
                            );
                        }
                        total += w2;
                    }
                }
                if w3 > 0.0 {
                    let i3 = w.bone_index3 as u32;
                    if i3 < bone_count {
                        let mp = unsafe { mats.add(i3 as usize) as *const f32 };
                        let vw = _mm256_set1_ps(w3);
                        b01 = _mm256_add_ps(b01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw));
                        b23 = _mm256_add_ps(
                            b23,
                            _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw),
                        );
                        if HAS_N && !SAME_NM {
                            let np = unsafe { nmats.add(i3 as usize) as *const f32 };
                            nb01 = _mm256_add_ps(
                                nb01,
                                _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw),
                            );
                            nb2 = _mm_add_ps(
                                nb2,
                                _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(w3)),
                            );
                        }
                        total += w3;
                    }
                }

                if total <= 0.0 {
                    unsafe {
                        transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                            fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                        )
                    }
                } else {
                    let c0 = _mm256_castps256_ps128(b01);
                    let c1 = _mm256_extractf128_ps::<1>(b01);
                    let c2 = _mm256_castps256_ps128(b23);
                    let c3 = _mm256_extractf128_ps::<1>(b23);
                    let nc0 = _mm256_castps256_ps128(nb01);
                    let nc1 = _mm256_extractf128_ps::<1>(nb01);
                    let div_total = if total < 0.999 {
                        Some(_mm_set1_ps(total))
                    } else {
                        None
                    };
                    unsafe {
                        transform_cols::<HAS_N, HAS_T, SAME_NM>(
                            c0, c1, c2, c3, nc0, nc1, nb2, v, in_norm, dst_norm, in_tan, dst_tan,
                            i, div_total,
                        )
                    }
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            if i == start {
                min_v = p;
                max_v = p;
            } else {
                min_v = _mm_min_ps(min_v, p);
                max_v = _mm_max_ps(max_v, p);
            }
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    #[target_feature(enable = "avx2")]
    pub unsafe fn skin_variable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let max_bones = job.max_bones as usize;
        let counts = job.var_counts;
        let counts_len = job.var_counts_len as usize;
        let offsets = job.var_offsets;
        let influences = job.var_influences;
        let influences_len = if influences.is_null() {
            0
        } else {
            job.var_influences_len as usize
        };
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let mut min_v = _mm_setzero_ps();
        let mut max_v = _mm_setzero_ps();

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let inf_count = if i < counts_len && !counts.is_null() {
                unsafe { *counts.add(i) as usize }
            } else {
                0
            };
            let mut limit = max_bones.min(inf_count);
            let row_offset = if limit > 0 && !offsets.is_null() {
                let off = unsafe { *offsets.add(i) };
                if off >= 0 && (off as usize) < influences_len {
                    let uoff = off as usize;
                    limit = limit.min(influences_len - uoff);
                    uoff
                } else {
                    limit = 0;
                    0
                }
            } else {
                limit = 0;
                0
            };

            let mut b01 = _mm256_setzero_ps();
            let mut b23 = _mm256_setzero_ps();
            let mut nb01 = _mm256_setzero_ps();
            let mut nb2 = _mm_setzero_ps();
            let mut total = 0.0f32;

            for k in 0..limit {
                let bw = unsafe { *influences.add(row_offset + k) };
                let mut weight = bw.weight;
                let idx = bw.bone_index as u32;
                if weight <= 0.0 || idx >= bone_count {
                    continue;
                }
                if max_bones == 1 {
                    weight = 1.0;
                }
                let mp = unsafe { mats.add(idx as usize) as *const f32 };
                let vw = _mm256_set1_ps(weight);
                b01 = _mm256_add_ps(b01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp) }, vw));
                b23 = _mm256_add_ps(
                    b23,
                    _mm256_mul_ps(unsafe { _mm256_loadu_ps(mp.add(8)) }, vw),
                );
                if HAS_N && !SAME_NM {
                    let np = unsafe { nmats.add(idx as usize) as *const f32 };
                    nb01 = _mm256_add_ps(nb01, _mm256_mul_ps(unsafe { _mm256_loadu_ps(np) }, vw));
                    nb2 = _mm_add_ps(
                        nb2,
                        _mm_mul_ps(unsafe { _mm_loadu_ps(np.add(8)) }, _mm_set1_ps(weight)),
                    );
                }
                total += weight;
            }

            let p = if total <= 0.0 {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                    )
                }
            } else {
                let c0 = _mm256_castps256_ps128(b01);
                let c1 = _mm256_extractf128_ps::<1>(b01);
                let c2 = _mm256_castps256_ps128(b23);
                let c3 = _mm256_extractf128_ps::<1>(b23);
                let nc0 = _mm256_castps256_ps128(nb01);
                let nc1 = _mm256_extractf128_ps::<1>(nb01);
                let div_total = if total < 0.999 {
                    Some(_mm_set1_ps(total))
                } else {
                    None
                };
                unsafe {
                    transform_cols::<HAS_N, HAS_T, SAME_NM>(
                        c0, c1, c2, c3, nc0, nc1, nb2, v, in_norm, dst_norm, in_tan, dst_tan, i,
                        div_total,
                    )
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            if i == start {
                min_v = p;
                max_v = p;
            } else {
                min_v = _mm_min_ps(min_v, p);
                max_v = _mm_max_ps(max_v, p);
            }
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    #[target_feature(enable = "avx2")]
    pub unsafe fn transform_range<const HAS_N: bool, const HAS_T: bool>(
        matrix: *const [f32; 16],
        src_pos: *const [f32; 3],
        dst_pos: *mut [f32; 3],
        src_norm: *const [f32; 3],
        dst_norm: *mut [f32; 3],
        src_tan: *const [f32; 4],
        dst_tan: *mut [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let mp = matrix as *const f32;
        let c0 = unsafe { _mm_loadu_ps(mp) };
        let c1 = unsafe { _mm_loadu_ps(mp.add(4)) };
        let c2 = unsafe { _mm_loadu_ps(mp.add(8)) };
        let c3 = unsafe { _mm_loadu_ps(mp.add(12)) };

        let mut min_v = _mm_setzero_ps();
        let mut max_v = _mm_setzero_ps();

        for i in start..end {
            let v = unsafe { *src_pos.add(i) };
            let p = unsafe {
                transform_cols::<HAS_N, HAS_T, true>(
                    c0, c1, c2, c3, c0, c1, c2, v, src_norm, dst_norm, src_tan, dst_tan, i, None,
                )
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            if i == start {
                min_v = p;
                max_v = p;
            } else {
                min_v = _mm_min_ps(min_v, p);
                max_v = _mm_max_ps(max_v, p);
            }
        }
        unsafe { extract_bounds(min_v, max_v) }
    }
}

// ---------------------------------------------------------------------------
// AArch64 NEON 128-bit FMA Matrix-Blending & Transform Kernels
// ---------------------------------------------------------------------------

#[cfg(target_arch = "aarch64")]
mod neon {
    use super::*;
    use std::arch::aarch64::*;

    #[inline(always)]
    unsafe fn store_vec3(dst: *mut [f32; 3], v: float32x4_t) {
        let ptr = dst as *mut f32;
        // Write exact 12 bytes (lanes 0..2 + lane 2) so the final vertex never overwrites past dst.
        unsafe {
            vst1_f32(ptr, vget_low_f32(v));
            *ptr.add(2) = vgetq_lane_f32::<2>(v);
        }
    }

    #[inline(always)]
    unsafe fn store_tan(dst: *mut [f32; 4], v: float32x4_t, w: f32) {
        unsafe {
            let out = vsetq_lane_f32::<3>(w, v);
            vst1q_f32(dst as *mut f32, out);
        }
    }

    #[inline(always)]
    unsafe fn extract_bounds(min_v: float32x4_t, max_v: float32x4_t) -> NativeSkinBounds {
        let mut lo = [0.0f32; 4];
        let mut hi = [0.0f32; 4];
        unsafe {
            vst1q_f32(lo.as_mut_ptr(), min_v);
            vst1q_f32(hi.as_mut_ptr(), max_v);
        }
        NativeSkinBounds {
            min: [lo[0], lo[1], lo[2]],
            max: [hi[0], hi[1], hi[2]],
        }
    }

    #[inline(always)]
    fn expand_bounds(
        first: bool,
        p: float32x4_t,
        min_v: &mut float32x4_t,
        max_v: &mut float32x4_t,
    ) {
        if first {
            *min_v = p;
            *max_v = p;
        } else {
            // Exact `(a < b) ? a : b` and `(a > b) ? a : b` matching C# Mathf / SSE MINPS/MAXPS
            // NaN order (`vminq_f32` and `vminnmq_f32` differ on asymmetric NaN operands).
            unsafe {
                *min_v = vbslq_f32(vcltq_f32(*min_v, p), *min_v, p);
                *max_v = vbslq_f32(vcgtq_f32(*max_v, p), *max_v, p);
            }
        }
    }

    #[inline(always)]
    #[allow(clippy::too_many_arguments)]
    unsafe fn accum_bone<const HAS_N: bool, const SAME_NM: bool>(
        mats: *const [f32; 16],
        nmats: *const [f32; 16],
        idx: usize,
        weight: f32,
        c0: &mut float32x4_t,
        c1: &mut float32x4_t,
        c2: &mut float32x4_t,
        c3: &mut float32x4_t,
        nc0: &mut float32x4_t,
        nc1: &mut float32x4_t,
        nc2: &mut float32x4_t,
    ) {
        let mp = unsafe { mats.add(idx) as *const f32 };
        unsafe {
            *c0 = vfmaq_n_f32(*c0, vld1q_f32(mp), weight);
            *c1 = vfmaq_n_f32(*c1, vld1q_f32(mp.add(4)), weight);
            *c2 = vfmaq_n_f32(*c2, vld1q_f32(mp.add(8)), weight);
            *c3 = vfmaq_n_f32(*c3, vld1q_f32(mp.add(12)), weight);
            if HAS_N && !SAME_NM {
                let np = nmats.add(idx) as *const f32;
                *nc0 = vfmaq_n_f32(*nc0, vld1q_f32(np), weight);
                *nc1 = vfmaq_n_f32(*nc1, vld1q_f32(np.add(4)), weight);
                *nc2 = vfmaq_n_f32(*nc2, vld1q_f32(np.add(8)), weight);
            }
        }
    }

    #[inline(always)]
    #[allow(clippy::too_many_arguments)]
    unsafe fn transform_cols<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        c0: float32x4_t,
        c1: float32x4_t,
        c2: float32x4_t,
        c3: float32x4_t,
        nc0: float32x4_t,
        nc1: float32x4_t,
        nc2: float32x4_t,
        v: [f32; 3],
        in_norm: *const [f32; 3],
        dst_norm: *mut [f32; 3],
        in_tan: *const [f32; 4],
        dst_tan: *mut [f32; 4],
        i: usize,
        div_total: Option<float32x4_t>,
    ) -> float32x4_t {
        let mut p = unsafe {
            let p = vfmaq_n_f32(c3, c0, v[0]);
            let p = vfmaq_n_f32(p, c1, v[1]);
            vfmaq_n_f32(p, c2, v[2])
        };
        if let Some(vt) = div_total {
            p = unsafe { vdivq_f32(p, vt) };
        }
        if HAS_N {
            let sn = unsafe { *in_norm.add(i) };
            let mut n = unsafe {
                if SAME_NM {
                    let n = vmulq_n_f32(c0, sn[0]);
                    let n = vfmaq_n_f32(n, c1, sn[1]);
                    vfmaq_n_f32(n, c2, sn[2])
                } else {
                    let n = vmulq_n_f32(nc0, sn[0]);
                    let n = vfmaq_n_f32(n, nc1, sn[1]);
                    vfmaq_n_f32(n, nc2, sn[2])
                }
            };
            if let Some(vt) = div_total {
                n = unsafe { vdivq_f32(n, vt) };
            }
            unsafe { store_vec3(dst_norm.add(i), n) };
        }
        if HAS_T {
            let st = unsafe { *in_tan.add(i) };
            let mut t = unsafe {
                let t = vmulq_n_f32(c0, st[0]);
                let t = vfmaq_n_f32(t, c1, st[1]);
                vfmaq_n_f32(t, c2, st[2])
            };
            if let Some(vt) = div_total {
                t = unsafe { vdivq_f32(t, vt) };
            }
            unsafe { store_tan(dst_tan.add(i), t, st[3]) };
        }
        p
    }

    #[inline(always)]
    #[allow(clippy::too_many_arguments)]
    unsafe fn transform_single_mat<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        m: *const [f32; 16],
        nm: *const [f32; 16],
        v: [f32; 3],
        in_norm: *const [f32; 3],
        dst_norm: *mut [f32; 3],
        in_tan: *const [f32; 4],
        dst_tan: *mut [f32; 4],
        i: usize,
    ) -> float32x4_t {
        let mp = m as *const f32;
        let (c0, c1, c2, c3) = unsafe {
            (
                vld1q_f32(mp),
                vld1q_f32(mp.add(4)),
                vld1q_f32(mp.add(8)),
                vld1q_f32(mp.add(12)),
            )
        };
        let (nc0, nc1, nc2) = if HAS_N && !SAME_NM {
            let np = nm as *const f32;
            unsafe { (vld1q_f32(np), vld1q_f32(np.add(4)), vld1q_f32(np.add(8))) }
        } else {
            (c0, c1, c2)
        };
        unsafe {
            transform_cols::<HAS_N, HAS_T, SAME_NM>(
                c0, c1, c2, c3, nc0, nc1, nc2, v, in_norm, dst_norm, in_tan, dst_tan, i, None,
            )
        }
    }

    pub unsafe fn skin_fixed1<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let weights = job.fixed_weights;
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let zero = unsafe { vdupq_n_f32(0.0) };
        let mut min_v = zero;
        let mut max_v = zero;

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let w = unsafe { *weights.add(i) };
            let i0 = w.bone_index0 as u32;
            let p = if w.weight0 > 0.0 && i0 < bone_count {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        mats.add(i0 as usize),
                        nmats.add(i0 as usize),
                        v,
                        in_norm,
                        dst_norm,
                        in_tan,
                        dst_tan,
                        i,
                    )
                }
            } else {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                    )
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            expand_bounds(i == start, p, &mut min_v, &mut max_v);
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    pub unsafe fn skin_fixed2<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let weights = job.fixed_weights;
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let zero = unsafe { vdupq_n_f32(0.0) };
        let mut min_v = zero;
        let mut max_v = zero;

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let w = unsafe { *weights.add(i) };
            let w0 = w.weight0;
            let w1 = w.weight1;
            let i0 = w.bone_index0 as u32;
            let i1 = w.bone_index1 as u32;
            let p = if w0 == 1.0 && i0 < bone_count && w1 <= 0.0 {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        mats.add(i0 as usize),
                        nmats.add(i0 as usize),
                        v,
                        in_norm,
                        dst_norm,
                        in_tan,
                        dst_tan,
                        i,
                    )
                }
            } else {
                let mut c0 = zero;
                let mut c1 = zero;
                let mut c2 = zero;
                let mut c3 = zero;
                let mut nc0 = zero;
                let mut nc1 = zero;
                let mut nc2 = zero;
                let mut total = 0.0f32;

                if w0 > 0.0 && i0 < bone_count {
                    let mp = unsafe { mats.add(i0 as usize) as *const f32 };
                    unsafe {
                        c0 = vmulq_n_f32(vld1q_f32(mp), w0);
                        c1 = vmulq_n_f32(vld1q_f32(mp.add(4)), w0);
                        c2 = vmulq_n_f32(vld1q_f32(mp.add(8)), w0);
                        c3 = vmulq_n_f32(vld1q_f32(mp.add(12)), w0);
                        if HAS_N && !SAME_NM {
                            let np = nmats.add(i0 as usize) as *const f32;
                            nc0 = vmulq_n_f32(vld1q_f32(np), w0);
                            nc1 = vmulq_n_f32(vld1q_f32(np.add(4)), w0);
                            nc2 = vmulq_n_f32(vld1q_f32(np.add(8)), w0);
                        }
                    }
                    total += w0;
                }
                if w1 > 0.0 && i1 < bone_count {
                    unsafe {
                        accum_bone::<HAS_N, SAME_NM>(
                            mats,
                            nmats,
                            i1 as usize,
                            w1,
                            &mut c0,
                            &mut c1,
                            &mut c2,
                            &mut c3,
                            &mut nc0,
                            &mut nc1,
                            &mut nc2,
                        );
                    }
                    total += w1;
                }

                if total <= 0.0 {
                    unsafe {
                        transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                            fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                        )
                    }
                } else {
                    let div_total = if total < 0.999 {
                        Some(unsafe { vdupq_n_f32(total) })
                    } else {
                        None
                    };
                    unsafe {
                        transform_cols::<HAS_N, HAS_T, SAME_NM>(
                            c0, c1, c2, c3, nc0, nc1, nc2, v, in_norm, dst_norm, in_tan, dst_tan,
                            i, div_total,
                        )
                    }
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            expand_bounds(i == start, p, &mut min_v, &mut max_v);
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    pub unsafe fn skin_fixed4<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let weights = job.fixed_weights;
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let zero = unsafe { vdupq_n_f32(0.0) };
        let mut min_v = zero;
        let mut max_v = zero;

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let w = unsafe { *weights.add(i) };
            let w0 = w.weight0;
            let w1 = w.weight1;
            let w2 = w.weight2;
            let w3 = w.weight3;
            let i0 = w.bone_index0 as u32;
            let p = if w0 == 1.0 && i0 < bone_count && w1 <= 0.0 && w2 <= 0.0 && w3 <= 0.0 {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        mats.add(i0 as usize),
                        nmats.add(i0 as usize),
                        v,
                        in_norm,
                        dst_norm,
                        in_tan,
                        dst_tan,
                        i,
                    )
                }
            } else {
                let mut c0 = zero;
                let mut c1 = zero;
                let mut c2 = zero;
                let mut c3 = zero;
                let mut nc0 = zero;
                let mut nc1 = zero;
                let mut nc2 = zero;
                let mut total = 0.0f32;

                if w0 > 0.0 && i0 < bone_count {
                    let mp = unsafe { mats.add(i0 as usize) as *const f32 };
                    unsafe {
                        c0 = vmulq_n_f32(vld1q_f32(mp), w0);
                        c1 = vmulq_n_f32(vld1q_f32(mp.add(4)), w0);
                        c2 = vmulq_n_f32(vld1q_f32(mp.add(8)), w0);
                        c3 = vmulq_n_f32(vld1q_f32(mp.add(12)), w0);
                        if HAS_N && !SAME_NM {
                            let np = nmats.add(i0 as usize) as *const f32;
                            nc0 = vmulq_n_f32(vld1q_f32(np), w0);
                            nc1 = vmulq_n_f32(vld1q_f32(np.add(4)), w0);
                            nc2 = vmulq_n_f32(vld1q_f32(np.add(8)), w0);
                        }
                    }
                    total += w0;
                }
                if w1 > 0.0 {
                    let i1 = w.bone_index1 as u32;
                    if i1 < bone_count {
                        unsafe {
                            accum_bone::<HAS_N, SAME_NM>(
                                mats,
                                nmats,
                                i1 as usize,
                                w1,
                                &mut c0,
                                &mut c1,
                                &mut c2,
                                &mut c3,
                                &mut nc0,
                                &mut nc1,
                                &mut nc2,
                            );
                        }
                        total += w1;
                    }
                }
                if w2 > 0.0 {
                    let i2 = w.bone_index2 as u32;
                    if i2 < bone_count {
                        unsafe {
                            accum_bone::<HAS_N, SAME_NM>(
                                mats,
                                nmats,
                                i2 as usize,
                                w2,
                                &mut c0,
                                &mut c1,
                                &mut c2,
                                &mut c3,
                                &mut nc0,
                                &mut nc1,
                                &mut nc2,
                            );
                        }
                        total += w2;
                    }
                }
                if w3 > 0.0 {
                    let i3 = w.bone_index3 as u32;
                    if i3 < bone_count {
                        unsafe {
                            accum_bone::<HAS_N, SAME_NM>(
                                mats,
                                nmats,
                                i3 as usize,
                                w3,
                                &mut c0,
                                &mut c1,
                                &mut c2,
                                &mut c3,
                                &mut nc0,
                                &mut nc1,
                                &mut nc2,
                            );
                        }
                        total += w3;
                    }
                }

                if total <= 0.0 {
                    unsafe {
                        transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                            fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                        )
                    }
                } else {
                    let div_total = if total < 0.999 {
                        Some(unsafe { vdupq_n_f32(total) })
                    } else {
                        None
                    };
                    unsafe {
                        transform_cols::<HAS_N, HAS_T, SAME_NM>(
                            c0, c1, c2, c3, nc0, nc1, nc2, v, in_norm, dst_norm, in_tan, dst_tan,
                            i, div_total,
                        )
                    }
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            expand_bounds(i == start, p, &mut min_v, &mut max_v);
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    pub unsafe fn skin_variable<const HAS_N: bool, const HAS_T: bool, const SAME_NM: bool>(
        job: &NativeSkinJob,
        in_pos: *const [f32; 3],
        in_norm: *const [f32; 3],
        in_tan: *const [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let bone_count = job.bone_count;
        let max_bones = job.max_bones as usize;
        let counts = job.var_counts;
        let counts_len = job.var_counts_len as usize;
        let offsets = job.var_offsets;
        let influences = job.var_influences;
        let influences_len = if influences.is_null() {
            0
        } else {
            job.var_influences_len as usize
        };
        let mats = job.matrices;
        let nmats = if SAME_NM {
            job.matrices
        } else {
            job.normal_matrices
        };
        let fb = &job.fallback as *const [f32; 16];
        let nfb = if SAME_NM {
            fb
        } else {
            &job.normal_fallback as *const [f32; 16]
        };
        let dst_pos = job.dst_positions;
        let dst_norm = job.dst_normals;
        let dst_tan = job.dst_tangents;

        let zero = unsafe { vdupq_n_f32(0.0) };
        let mut min_v = zero;
        let mut max_v = zero;

        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let inf_count = if i < counts_len && !counts.is_null() {
                unsafe { *counts.add(i) as usize }
            } else {
                0
            };
            let mut limit = max_bones.min(inf_count);
            let row_offset = if limit > 0 && !offsets.is_null() {
                let off = unsafe { *offsets.add(i) };
                if off >= 0 && (off as usize) < influences_len {
                    let uoff = off as usize;
                    limit = limit.min(influences_len - uoff);
                    uoff
                } else {
                    limit = 0;
                    0
                }
            } else {
                limit = 0;
                0
            };

            let mut c0 = zero;
            let mut c1 = zero;
            let mut c2 = zero;
            let mut c3 = zero;
            let mut nc0 = zero;
            let mut nc1 = zero;
            let mut nc2 = zero;
            let mut total = 0.0f32;

            for k in 0..limit {
                let bw = unsafe { *influences.add(row_offset + k) };
                let mut weight = bw.weight;
                let idx = bw.bone_index as u32;
                if weight <= 0.0 || idx >= bone_count {
                    continue;
                }
                if max_bones == 1 {
                    weight = 1.0;
                }
                unsafe {
                    accum_bone::<HAS_N, SAME_NM>(
                        mats,
                        nmats,
                        idx as usize,
                        weight,
                        &mut c0,
                        &mut c1,
                        &mut c2,
                        &mut c3,
                        &mut nc0,
                        &mut nc1,
                        &mut nc2,
                    );
                }
                total += weight;
            }

            let p = if total <= 0.0 {
                unsafe {
                    transform_single_mat::<HAS_N, HAS_T, SAME_NM>(
                        fb, nfb, v, in_norm, dst_norm, in_tan, dst_tan, i,
                    )
                }
            } else {
                let div_total = if total < 0.999 {
                    Some(unsafe { vdupq_n_f32(total) })
                } else {
                    None
                };
                unsafe {
                    transform_cols::<HAS_N, HAS_T, SAME_NM>(
                        c0, c1, c2, c3, nc0, nc1, nc2, v, in_norm, dst_norm, in_tan, dst_tan, i,
                        div_total,
                    )
                }
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            expand_bounds(i == start, p, &mut min_v, &mut max_v);
        }
        unsafe { extract_bounds(min_v, max_v) }
    }

    #[allow(clippy::too_many_arguments)]
    pub unsafe fn transform_range<const HAS_N: bool, const HAS_T: bool>(
        matrix: *const [f32; 16],
        src_pos: *const [f32; 3],
        dst_pos: *mut [f32; 3],
        src_norm: *const [f32; 3],
        dst_norm: *mut [f32; 3],
        src_tan: *const [f32; 4],
        dst_tan: *mut [f32; 4],
        start: usize,
        end: usize,
    ) -> NativeSkinBounds {
        let mp = matrix as *const f32;
        let (c0, c1, c2, c3) = unsafe {
            (
                vld1q_f32(mp),
                vld1q_f32(mp.add(4)),
                vld1q_f32(mp.add(8)),
                vld1q_f32(mp.add(12)),
            )
        };

        let zero = unsafe { vdupq_n_f32(0.0) };
        let mut min_v = zero;
        let mut max_v = zero;

        for i in start..end {
            let v = unsafe { *src_pos.add(i) };
            let p = unsafe {
                transform_cols::<HAS_N, HAS_T, true>(
                    c0, c1, c2, c3, c0, c1, c2, v, src_norm, dst_norm, src_tan, dst_tan, i, None,
                )
            };
            unsafe { store_vec3(dst_pos.add(i), p) };
            expand_bounds(i == start, p, &mut min_v, &mut max_v);
        }
        unsafe { extract_bounds(min_v, max_v) }
    }
}

// ---------------------------------------------------------------------------
// Dispatch Helpers
// ---------------------------------------------------------------------------

#[inline]
fn cpu_has_avx2() -> bool {
    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
    {
        std::arch::is_x86_feature_detected!("avx2")
    }
    #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
    {
        false
    }
}

macro_rules! dispatch_skin_kernel {
    ($($fn_avx2:ident)::+, $($fn_neon:ident)::+, $fn_port:ident, $use_avx2:expr, $has_n:expr, $has_t:expr, $same_nm:expr, $($arg:expr),+) => {
        match ($has_n, $has_t, $same_nm) {
            (true, true, true) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if $use_avx2 { unsafe { $($fn_avx2)::+::<true, true, true>($($arg),+) } }
                else { unsafe { $fn_port::<true, true, true>($($arg),+) } }
                #[cfg(target_arch = "aarch64")]
                {
                    let _ = $use_avx2;
                    unsafe { $($fn_neon)::+::<true, true, true>($($arg),+) }
                }
                #[cfg(not(any(target_arch = "x86", target_arch = "x86_64", target_arch = "aarch64")))]
                unsafe { $fn_port::<true, true, true>($($arg),+) }
            }
            (true, true, false) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if $use_avx2 { unsafe { $($fn_avx2)::+::<true, true, false>($($arg),+) } }
                else { unsafe { $fn_port::<true, true, false>($($arg),+) } }
                #[cfg(target_arch = "aarch64")]
                {
                    let _ = $use_avx2;
                    unsafe { $($fn_neon)::+::<true, true, false>($($arg),+) }
                }
                #[cfg(not(any(target_arch = "x86", target_arch = "x86_64", target_arch = "aarch64")))]
                unsafe { $fn_port::<true, true, false>($($arg),+) }
            }
            (true, false, true) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if $use_avx2 { unsafe { $($fn_avx2)::+::<true, false, true>($($arg),+) } }
                else { unsafe { $fn_port::<true, false, true>($($arg),+) } }
                #[cfg(target_arch = "aarch64")]
                {
                    let _ = $use_avx2;
                    unsafe { $($fn_neon)::+::<true, false, true>($($arg),+) }
                }
                #[cfg(not(any(target_arch = "x86", target_arch = "x86_64", target_arch = "aarch64")))]
                unsafe { $fn_port::<true, false, true>($($arg),+) }
            }
            (true, false, false) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if $use_avx2 { unsafe { $($fn_avx2)::+::<true, false, false>($($arg),+) } }
                else { unsafe { $fn_port::<true, false, false>($($arg),+) } }
                #[cfg(target_arch = "aarch64")]
                {
                    let _ = $use_avx2;
                    unsafe { $($fn_neon)::+::<true, false, false>($($arg),+) }
                }
                #[cfg(not(any(target_arch = "x86", target_arch = "x86_64", target_arch = "aarch64")))]
                unsafe { $fn_port::<true, false, false>($($arg),+) }
            }
            (false, true, _) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if $use_avx2 { unsafe { $($fn_avx2)::+::<false, true, true>($($arg),+) } }
                else { unsafe { $fn_port::<false, true, true>($($arg),+) } }
                #[cfg(target_arch = "aarch64")]
                {
                    let _ = $use_avx2;
                    unsafe { $($fn_neon)::+::<false, true, true>($($arg),+) }
                }
                #[cfg(not(any(target_arch = "x86", target_arch = "x86_64", target_arch = "aarch64")))]
                unsafe { $fn_port::<false, true, true>($($arg),+) }
            }
            (false, false, _) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if $use_avx2 { unsafe { $($fn_avx2)::+::<false, false, true>($($arg),+) } }
                else { unsafe { $fn_port::<false, false, true>($($arg),+) } }
                #[cfg(target_arch = "aarch64")]
                {
                    let _ = $use_avx2;
                    unsafe { $($fn_neon)::+::<false, false, true>($($arg),+) }
                }
                #[cfg(not(any(target_arch = "x86", target_arch = "x86_64", target_arch = "aarch64")))]
                unsafe { $fn_port::<false, false, true>($($arg),+) }
            }
        }
    };
}

unsafe fn execute_chunk(
    job: &NativeSkinJob,
    start: usize,
    end: usize,
    use_avx2: bool,
) -> NativeSkinBounds {
    let has_n = !job.src_normals.is_null() && !job.dst_normals.is_null();
    let has_t = !job.src_tangents.is_null() && !job.dst_tangents.is_null();
    let is_skinned = (job.flags & SKIN_FLAG_IS_SKINNED) != 0;
    let has_shapes = job.blend_term_count > 0 && !job.blend_terms.is_null();

    let (in_pos, in_norm, in_tan) = if has_shapes || !is_skinned {
        // Copy chunk from source to destination (when not in-place) so blend shapes run hot in L1.
        let len = end - start;
        if job.src_positions as *const _ != job.dst_positions as *const _ {
            unsafe {
                std::ptr::copy_nonoverlapping(
                    job.src_positions.add(start),
                    job.dst_positions.add(start),
                    len,
                );
            }
        }
        if has_n && job.src_normals as *const _ != job.dst_normals as *const _ {
            unsafe {
                std::ptr::copy_nonoverlapping(
                    job.src_normals.add(start),
                    job.dst_normals.add(start),
                    len,
                );
            }
        }
        if has_t && job.src_tangents as *const _ != job.dst_tangents as *const _ {
            unsafe {
                std::ptr::copy_nonoverlapping(
                    job.src_tangents.add(start),
                    job.dst_tangents.add(start),
                    len,
                );
            }
        }
        if has_shapes {
            let terms = unsafe {
                std::slice::from_raw_parts(job.blend_terms, job.blend_term_count as usize)
            };
            unsafe {
                apply_blend_terms_range(
                    start,
                    end,
                    job.dst_positions,
                    if has_n {
                        job.dst_normals
                    } else {
                        std::ptr::null_mut()
                    },
                    if has_t {
                        job.dst_tangents
                    } else {
                        std::ptr::null_mut()
                    },
                    terms,
                    use_avx2,
                );
            }
        }
        (
            job.dst_positions as *const [f32; 3],
            if has_n {
                job.dst_normals as *const [f32; 3]
            } else {
                std::ptr::null()
            },
            if has_t {
                job.dst_tangents as *const [f32; 4]
            } else {
                std::ptr::null()
            },
        )
    } else {
        (
            job.src_positions,
            if has_n {
                job.src_normals
            } else {
                std::ptr::null()
            },
            if has_t {
                job.src_tangents
            } else {
                std::ptr::null()
            },
        )
    };

    if !is_skinned {
        return if (job.flags & SKIN_FLAG_COMPUTE_BOUNDS) != 0 {
            compute_bounds_range(job.dst_positions, start, end)
        } else {
            NativeSkinBounds::default()
        };
    }

    let variable = (job.flags & SKIN_FLAG_VARIABLE_WEIGHTS) != 0;
    let same_nm = (job.flags & SKIN_FLAG_SAME_NORMAL_MAT) != 0;

    // Defensive guard: if required bone matrix pointers are null, clamp effective bone_count to 0
    // so every vertex uses `fallback` / `normal_fallback` cleanly without null dereference while
    // preserving distinct `normal_fallback` when `!same_nm`.
    let mut sanitized = *job;
    if sanitized.matrices.is_null() || (!same_nm && sanitized.normal_matrices.is_null()) {
        sanitized.bone_count = 0;
    }

    if variable {
        dispatch_skin_kernel!(
            avx2::skin_variable,
            neon::skin_variable,
            skin_variable_portable,
            use_avx2,
            has_n,
            has_t,
            same_nm,
            &sanitized,
            in_pos,
            in_norm,
            in_tan,
            start,
            end
        )
    } else if sanitized.fixed_weights.is_null() {
        // Defensive fallback when fixed weights pointer is null: transform every vertex by fallback.
        let mut min = [0.0f32; 3];
        let mut max = [0.0f32; 3];
        let fb = &sanitized.fallback;
        let nfb = if same_nm {
            &sanitized.fallback
        } else {
            &sanitized.normal_fallback
        };
        for i in start..end {
            let v = unsafe { *in_pos.add(i) };
            let p = match (has_n, has_t, same_nm) {
                (true, true, true) => unsafe {
                    transform_single_portable::<true, true, true>(
                        fb,
                        nfb,
                        v,
                        in_norm,
                        sanitized.dst_normals,
                        in_tan,
                        sanitized.dst_tangents,
                        i,
                    )
                },
                (true, true, false) => unsafe {
                    transform_single_portable::<true, true, false>(
                        fb,
                        nfb,
                        v,
                        in_norm,
                        sanitized.dst_normals,
                        in_tan,
                        sanitized.dst_tangents,
                        i,
                    )
                },
                (true, false, true) => unsafe {
                    transform_single_portable::<true, false, true>(
                        fb,
                        nfb,
                        v,
                        in_norm,
                        sanitized.dst_normals,
                        in_tan,
                        sanitized.dst_tangents,
                        i,
                    )
                },
                (true, false, false) => unsafe {
                    transform_single_portable::<true, false, false>(
                        fb,
                        nfb,
                        v,
                        in_norm,
                        sanitized.dst_normals,
                        in_tan,
                        sanitized.dst_tangents,
                        i,
                    )
                },
                (false, true, _) => unsafe {
                    transform_single_portable::<false, true, true>(
                        fb,
                        nfb,
                        v,
                        in_norm,
                        sanitized.dst_normals,
                        in_tan,
                        sanitized.dst_tangents,
                        i,
                    )
                },
                (false, false, _) => unsafe {
                    transform_single_portable::<false, false, true>(
                        fb,
                        nfb,
                        v,
                        in_norm,
                        sanitized.dst_normals,
                        in_tan,
                        sanitized.dst_tangents,
                        i,
                    )
                },
            };
            unsafe { *sanitized.dst_positions.add(i) = p };
            expand_bounds_scalar(i == start, p, &mut min, &mut max);
        }
        NativeSkinBounds { min, max }
    } else if sanitized.max_bones <= 1 {
        dispatch_skin_kernel!(
            avx2::skin_fixed1,
            neon::skin_fixed1,
            skin_fixed1_portable,
            use_avx2,
            has_n,
            has_t,
            same_nm,
            &sanitized,
            in_pos,
            in_norm,
            in_tan,
            start,
            end
        )
    } else if sanitized.max_bones == 2 {
        dispatch_skin_kernel!(
            avx2::skin_fixed2,
            neon::skin_fixed2,
            skin_fixed2_portable,
            use_avx2,
            has_n,
            has_t,
            same_nm,
            &sanitized,
            in_pos,
            in_norm,
            in_tan,
            start,
            end
        )
    } else {
        dispatch_skin_kernel!(
            avx2::skin_fixed4,
            neon::skin_fixed4,
            skin_fixed4_portable,
            use_avx2,
            has_n,
            has_t,
            same_nm,
            &sanitized,
            in_pos,
            in_norm,
            in_tan,
            start,
            end
        )
    }
}

/// Executes a single `NativeSkinJob`, optionally already inside a Rayon thread pool.
unsafe fn execute_job(job: &NativeSkinJob, in_pool: bool, use_avx2: bool) {
    let count = job.vertex_count as usize;
    if count == 0 || job.src_positions.is_null() || job.dst_positions.is_null() {
        if !job.out_bounds.is_null() && (job.flags & SKIN_FLAG_COMPUTE_BOUNDS) != 0 {
            unsafe { *job.out_bounds = NativeSkinBounds::default() };
        }
        return;
    }

    let force_single = (job.flags & SKIN_FLAG_FORCE_SINGLE_THREAD) != 0;
    let num_chunks = count.div_ceil(CHUNK_VERTS);

    let final_bounds =
        if force_single || count < PARALLEL_VERTEX_THRESHOLD || num_chunks <= 1 || in_pool {
            let mut acc = NativeSkinBounds::default();
            for c in 0..num_chunks {
                let start = c * CHUNK_VERTS;
                let end = (start + CHUNK_VERTS).min(count);
                let b = unsafe { execute_chunk(job, start, end, use_avx2) };
                acc = if c == 0 { b } else { merge_bounds(acc, b) };
            }
            acc
        } else {
            const STACK_CHUNKS: usize = 128;
            #[derive(Clone, Copy)]
            struct BoundsPtr(*mut NativeSkinBounds);
            impl BoundsPtr {
                #[inline(always)]
                fn get(self) -> *mut NativeSkinBounds {
                    self.0
                }
            }
            unsafe impl Send for BoundsPtr {}
            unsafe impl Sync for BoundsPtr {}
            if num_chunks <= STACK_CHUNKS {
                let mut stack_bounds = [NativeSkinBounds::default(); STACK_CHUNKS];
                let ptr = BoundsPtr(stack_bounds.as_mut_ptr());
                unbound_jobs::parallel_for(num_chunks, |c| {
                    let start = c * CHUNK_VERTS;
                    let end = (start + CHUNK_VERTS).min(count);
                    let b = unsafe { execute_chunk(job, start, end, use_avx2) };
                    unsafe { *ptr.get().add(c) = b };
                });
                let mut acc = stack_bounds[0];
                for b in &stack_bounds[1..num_chunks] {
                    acc = merge_bounds(acc, *b);
                }
                acc
            } else {
                let mut chunk_bounds = vec![NativeSkinBounds::default(); num_chunks];
                let ptr = BoundsPtr(chunk_bounds.as_mut_ptr());
                unbound_jobs::parallel_for(num_chunks, |c| {
                    let start = c * CHUNK_VERTS;
                    let end = (start + CHUNK_VERTS).min(count);
                    let b = unsafe { execute_chunk(job, start, end, use_avx2) };
                    unsafe { *ptr.get().add(c) = b };
                });
                let mut acc = chunk_bounds[0];
                for b in &chunk_bounds[1..] {
                    acc = merge_bounds(acc, *b);
                }
                acc
            }
        };

    if !job.out_bounds.is_null() && (job.flags & SKIN_FLAG_COMPUTE_BOUNDS) != 0 {
        unsafe { *job.out_bounds = final_bounds };
    }
}

/// Executes a single mesh deformation job.
///
/// # Safety
/// All buffers referenced by `job` must remain valid and non-aliasing (except `src == dst`
/// in-place buffers) for the duration of the call.
pub unsafe fn skin_mesh(job: &NativeSkinJob) {
    let use_avx2 = cpu_has_avx2();
    unsafe { execute_job(job, false, use_avx2) };
}

/// Executes a batch of independent mesh deformation jobs in one parallel pool dispatch.
///
/// # Safety
/// All jobs must write to mutually disjoint destination buffers.
pub unsafe fn skin_batch(jobs: &[NativeSkinJob]) {
    if jobs.is_empty() {
        return;
    }
    if jobs.len() == 1 {
        unsafe { skin_mesh(&jobs[0]) };
        return;
    }
    let use_avx2 = cpu_has_avx2();
    let mut total_verts = 0usize;
    let mut any_force_single = false;
    for j in jobs {
        total_verts = total_verts.saturating_add(j.vertex_count as usize);
        if (j.flags & SKIN_FLAG_FORCE_SINGLE_THREAD) != 0 {
            any_force_single = true;
        }
    }
    if any_force_single || total_verts < BATCH_PARALLEL_VERTEX_THRESHOLD {
        for j in jobs {
            unsafe { execute_job(j, false, use_avx2) };
        }
    } else {
        unbound_jobs::parallel_for(jobs.len(), |i| {
            unsafe { execute_job(&jobs[i], true, use_avx2) };
        });
    }
}

/// Standalone affine vertex transform (`BakeMesh` fast path).
#[cfg_attr(target_arch = "aarch64", allow(dead_code))]
unsafe fn transform_range_portable<const HAS_N: bool, const HAS_T: bool>(
    matrix: &[f32; 16],
    src_pos: *const [f32; 3],
    dst_pos: *mut [f32; 3],
    src_norm: *const [f32; 3],
    dst_norm: *mut [f32; 3],
    src_tan: *const [f32; 4],
    dst_tan: *mut [f32; 4],
    start: usize,
    end: usize,
) -> NativeSkinBounds {
    let (c0, c1, c2, c3) = mat_cols(matrix);
    let mut min = [0.0f32; 3];
    let mut max = [0.0f32; 3];
    for i in start..end {
        let v = unsafe { *src_pos.add(i) };
        let p = mul_point3x4_cols(c0, c1, c2, c3, v);
        unsafe { *dst_pos.add(i) = p };
        if HAS_N {
            let sn = unsafe { *src_norm.add(i) };
            unsafe { *dst_norm.add(i) = mul_vec_cols(c0, c1, c2, sn) };
        }
        if HAS_T {
            let st = unsafe { *src_tan.add(i) };
            let t = mul_vec_cols(c0, c1, c2, [st[0], st[1], st[2]]);
            unsafe { *dst_tan.add(i) = [t[0], t[1], t[2], st[3]] };
        }
        expand_bounds_scalar(i == start, p, &mut min, &mut max);
    }
    NativeSkinBounds { min, max }
}

/// Applies an affine 4x4 matrix to vertex positions (`MulPoint3x4`), optional normals (`MulVec`),
/// and optional tangents (`MulVec`, preserving `w`), optionally returning tight AABB bounds.
///
/// # Safety
/// All non-null pointers must be valid for `vertex_count` elements.
#[allow(clippy::too_many_arguments)]
pub unsafe fn transform_vertices(
    vertex_count: u32,
    matrix: &[f32; 16],
    src_positions: *const [f32; 3],
    dst_positions: *mut [f32; 3],
    src_normals: *const [f32; 3],
    dst_normals: *mut [f32; 3],
    src_tangents: *const [f32; 4],
    dst_tangents: *mut [f32; 4],
    out_bounds: *mut NativeSkinBounds,
    force_single_thread: bool,
) {
    let count = vertex_count as usize;
    if count == 0 || src_positions.is_null() || dst_positions.is_null() {
        if !out_bounds.is_null() {
            unsafe { *out_bounds = NativeSkinBounds::default() };
        }
        return;
    }

    let has_n = !src_normals.is_null() && !dst_normals.is_null();
    let has_t = !src_tangents.is_null() && !dst_tangents.is_null();
    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
    let use_avx2 = cpu_has_avx2();
    let mat = *matrix;

    // Wrapper to send raw pointers across Rayon closures cleanly.
    #[derive(Clone, Copy)]
    struct TransformPtrs {
        sp: *const [f32; 3],
        dp: *mut [f32; 3],
        sn: *const [f32; 3],
        dn: *mut [f32; 3],
        st: *const [f32; 4],
        dt: *mut [f32; 4],
    }
    unsafe impl Send for TransformPtrs {}
    unsafe impl Sync for TransformPtrs {}

    let ptrs = TransformPtrs {
        sp: src_positions,
        dp: dst_positions,
        sn: src_normals,
        dn: dst_normals,
        st: src_tangents,
        dt: dst_tangents,
    };

    let run_range = |start: usize, end: usize| -> NativeSkinBounds {
        let p = ptrs;
        match (has_n, has_t) {
            (true, true) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if use_avx2 {
                    return unsafe {
                        avx2::transform_range::<true, true>(
                            &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                        )
                    };
                }
                #[cfg(target_arch = "aarch64")]
                return unsafe {
                    neon::transform_range::<true, true>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                };
                #[cfg(not(target_arch = "aarch64"))]
                unsafe {
                    transform_range_portable::<true, true>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                }
            }
            (true, false) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if use_avx2 {
                    return unsafe {
                        avx2::transform_range::<true, false>(
                            &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                        )
                    };
                }
                #[cfg(target_arch = "aarch64")]
                return unsafe {
                    neon::transform_range::<true, false>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                };
                #[cfg(not(target_arch = "aarch64"))]
                unsafe {
                    transform_range_portable::<true, false>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                }
            }
            (false, true) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if use_avx2 {
                    return unsafe {
                        avx2::transform_range::<false, true>(
                            &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                        )
                    };
                }
                #[cfg(target_arch = "aarch64")]
                return unsafe {
                    neon::transform_range::<false, true>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                };
                #[cfg(not(target_arch = "aarch64"))]
                unsafe {
                    transform_range_portable::<false, true>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                }
            }
            (false, false) => {
                #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
                if use_avx2 {
                    return unsafe {
                        avx2::transform_range::<false, false>(
                            &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                        )
                    };
                }
                #[cfg(target_arch = "aarch64")]
                return unsafe {
                    neon::transform_range::<false, false>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                };
                #[cfg(not(target_arch = "aarch64"))]
                unsafe {
                    transform_range_portable::<false, false>(
                        &mat, p.sp, p.dp, p.sn, p.dn, p.st, p.dt, start, end,
                    )
                }
            }
        }
    };

    let num_chunks = count.div_ceil(CHUNK_VERTS);
    let bounds = if force_single_thread || count < PARALLEL_VERTEX_THRESHOLD || num_chunks <= 1 {
        let mut acc = NativeSkinBounds::default();
        for c in 0..num_chunks {
            let start = c * CHUNK_VERTS;
            let end = (start + CHUNK_VERTS).min(count);
            let b = run_range(start, end);
            acc = if c == 0 { b } else { merge_bounds(acc, b) };
        }
        acc
    } else {
        const STACK_CHUNKS: usize = 128;
        #[derive(Clone, Copy)]
        struct BoundsPtr(*mut NativeSkinBounds);
        impl BoundsPtr {
            #[inline(always)]
            fn get(self) -> *mut NativeSkinBounds {
                self.0
            }
        }
        unsafe impl Send for BoundsPtr {}
        unsafe impl Sync for BoundsPtr {}
        if num_chunks <= STACK_CHUNKS {
            let mut stack_bounds = [NativeSkinBounds::default(); STACK_CHUNKS];
            let ptr = BoundsPtr(stack_bounds.as_mut_ptr());
            unbound_jobs::parallel_for(num_chunks, |c| {
                let start = c * CHUNK_VERTS;
                let end = (start + CHUNK_VERTS).min(count);
                let b = run_range(start, end);
                unsafe { *ptr.get().add(c) = b };
            });
            let mut acc = stack_bounds[0];
            for b in &stack_bounds[1..num_chunks] {
                acc = merge_bounds(acc, *b);
            }
            acc
        } else {
            let mut chunk_bounds = vec![NativeSkinBounds::default(); num_chunks];
            let ptr = BoundsPtr(chunk_bounds.as_mut_ptr());
            unbound_jobs::parallel_for(num_chunks, |c| {
                let start = c * CHUNK_VERTS;
                let end = (start + CHUNK_VERTS).min(count);
                let b = run_range(start, end);
                unsafe { *ptr.get().add(c) = b };
            });
            let mut acc = chunk_bounds[0];
            for b in &chunk_bounds[1..] {
                acc = merge_bounds(acc, *b);
            }
            acc
        }
    };

    if !out_bounds.is_null() {
        unsafe { *out_bounds = bounds };
    }
}

// ---------------------------------------------------------------------------
// Retained Native Source & Deformed Output Store
// ---------------------------------------------------------------------------

struct RetainedBlendShapeFrame {
    weight: f32,
    verts: Vec<[f32; 3]>,
    norms: Vec<[f32; 3]>,
    tans: Vec<[f32; 3]>,
}

struct RetainedBlendShape {
    frames: Vec<RetainedBlendShapeFrame>,
}

struct NativeSkinSource {
    positions: Vec<[f32; 3]>,
    normals: Vec<[f32; 3]>,
    tangents: Vec<[f32; 4]>,
    fixed_weights: Vec<NativeBoneWeight>,
    var_counts: Vec<u8>,
    var_offsets: Vec<i32>,
    var_influences: Vec<NativeBoneWeight1>,
    has_variable_weights: bool,
    blend_shapes: Vec<RetainedBlendShape>,
}

struct NativeSkinOutput {
    positions: Vec<[f32; 3]>,
    normals: Vec<[f32; 3]>,
    tangents: Vec<[f32; 4]>,
    bounds: NativeSkinBounds,
}

impl NativeSkinOutput {
    fn new() -> Self {
        Self {
            positions: Vec::new(),
            normals: Vec::new(),
            tangents: Vec::new(),
            bounds: NativeSkinBounds::default(),
        }
    }

    fn prepare_for_source(&mut self, src: &NativeSkinSource) {
        let vc = src.positions.len();
        self.positions.resize(vc, [0.0; 3]);
        if src.normals.len() == vc && vc > 0 {
            self.normals.resize(vc, [0.0; 3]);
        } else {
            self.normals.clear();
        }
        if src.tangents.len() == vc && vc > 0 {
            self.tangents.resize(vc, [0.0; 4]);
        } else {
            self.tangents.clear();
        }
        self.bounds = NativeSkinBounds::default();
    }
}

struct SkinStore {
    next_source_id: u64,
    next_output_id: u64,
    sources: HashMap<u64, NativeSkinSource>,
    outputs: HashMap<u64, NativeSkinOutput>,
    // Reusable scratch vectors for zero-allocation steady-state batch skinning.
    scratch_jobs: Vec<NativeSkinJob>,
    scratch_terms: Vec<NativeBlendShapeTerm>,
    scratch_term_ranges: Vec<(usize, usize)>,
    scratch_bounds: Vec<NativeSkinBounds>,
    scratch_output_ids: Vec<u64>,
    scratch_output_seen: HashSet<u64>,
    scratch_out_ptrs: Vec<*mut NativeSkinBounds>,
}

// SAFETY: `scratch_out_ptrs` is cleared before releasing the `Mutex` guard and never read across calls.
unsafe impl Send for SkinStore {}

impl SkinStore {
    fn new() -> Self {
        Self {
            next_source_id: 1,
            next_output_id: 1,
            sources: HashMap::new(),
            outputs: HashMap::new(),
            scratch_jobs: Vec::new(),
            scratch_terms: Vec::new(),
            scratch_term_ranges: Vec::new(),
            scratch_bounds: Vec::new(),
            scratch_output_ids: Vec::new(),
            scratch_output_seen: HashSet::new(),
            scratch_out_ptrs: Vec::new(),
        }
    }
}

static SKIN_STORE: OnceLock<Mutex<SkinStore>> = OnceLock::new();

fn skin_store() -> &'static Mutex<SkinStore> {
    SKIN_STORE.get_or_init(|| Mutex::new(SkinStore::new()))
}

#[inline]
fn unity_max(a: f32, b: f32) -> f32 {
    if a > b { a } else { b }
}

#[inline]
fn unity_min(a: f32, b: f32) -> f32 {
    if a < b { a } else { b }
}

#[inline]
fn unity_clamp01(v: f32) -> f32 {
    if v < 0.0 {
        0.0
    } else if v > 1.0 {
        1.0
    } else {
        v
    }
}

/// Resolves active blend-shape terms directly from a retained [`NativeSkinSource`] into `out_terms`,
/// matching `Mesh.ResolveBlendShapeTerms` bit-for-bit.
fn resolve_retained_blend_terms(
    src: &NativeSkinSource,
    weights: &[f32],
    clamp_weights: bool,
    need_normals: bool,
    need_tangents: bool,
    out_terms: &mut Vec<NativeBlendShapeTerm>,
) -> usize {
    let vertex_count = src.positions.len();
    let shape_count = src.blend_shapes.len().min(weights.len());
    if shape_count == 0 || vertex_count == 0 {
        return 0;
    }
    let start_len = out_terms.len();
    for s in 0..shape_count {
        let raw_w = weights[s];
        let w = if clamp_weights {
            unity_max(raw_w, 0.0)
        } else {
            raw_w
        };
        let frames = &src.blend_shapes[s].frames;
        if frames.is_empty() || frames[0].verts.len() != vertex_count {
            continue;
        }
        let first = &frames[0];
        let last = &frames[frames.len() - 1];
        let multi_from_negative = frames.len() > 1 && first.weight < 0.0;
        if w == 0.0 && !multi_from_negative {
            continue;
        }
        let make_single = |f: &RetainedBlendShapeFrame, wt: f32| NativeBlendShapeTerm {
            verts_a: f.verts.as_ptr(),
            verts_a_len: f.verts.len() as u32,
            _pad0: 0,
            verts_b: std::ptr::null(),
            verts_b_len: 0,
            _pad1: 0,
            norms_a: if need_normals && !f.norms.is_empty() {
                f.norms.as_ptr()
            } else {
                std::ptr::null()
            },
            norms_a_len: if need_normals {
                f.norms.len() as u32
            } else {
                0
            },
            _pad2: 0,
            norms_b: std::ptr::null(),
            norms_b_len: 0,
            _pad3: 0,
            tans_a: if need_tangents && !f.tans.is_empty() {
                f.tans.as_ptr()
            } else {
                std::ptr::null()
            },
            tans_a_len: if need_tangents {
                f.tans.len() as u32
            } else {
                0
            },
            _pad4: 0,
            tans_b: std::ptr::null(),
            tans_b_len: 0,
            _pad5: 0,
            weight_a: wt,
            weight_b: 0.0,
        };
        if frames.len() == 1 || w <= first.weight {
            if first.weight != 0.0 {
                let mut t = w / first.weight;
                if clamp_weights {
                    t = unity_clamp01(t);
                }
                out_terms.push(make_single(first, t));
            }
            continue;
        }
        if w >= last.weight {
            let before = frames[frames.len() - 2].weight;
            let mut t = (w - before) / (last.weight - before);
            if clamp_weights {
                t = unity_min(t, 1.0);
            }
            out_terms.push(make_single(last, t));
            continue;
        }
        let mut j = 0usize;
        while j + 1 < frames.len() && frames[j + 1].weight < w {
            j += 1;
        }
        if j + 1 >= frames.len() {
            continue;
        }
        let fa = &frames[j];
        let fb = &frames[j + 1];
        let u = (w - fa.weight) / (fb.weight - fa.weight);
        out_terms.push(NativeBlendShapeTerm {
            verts_a: fa.verts.as_ptr(),
            verts_a_len: fa.verts.len() as u32,
            _pad0: 0,
            verts_b: fb.verts.as_ptr(),
            verts_b_len: fb.verts.len() as u32,
            _pad1: 0,
            norms_a: if need_normals && !fa.norms.is_empty() {
                fa.norms.as_ptr()
            } else {
                std::ptr::null()
            },
            norms_a_len: if need_normals {
                fa.norms.len() as u32
            } else {
                0
            },
            _pad2: 0,
            norms_b: if need_normals && !fb.norms.is_empty() {
                fb.norms.as_ptr()
            } else {
                std::ptr::null()
            },
            norms_b_len: if need_normals {
                fb.norms.len() as u32
            } else {
                0
            },
            _pad3: 0,
            tans_a: if need_tangents && !fa.tans.is_empty() {
                fa.tans.as_ptr()
            } else {
                std::ptr::null()
            },
            tans_a_len: if need_tangents {
                fa.tans.len() as u32
            } else {
                0
            },
            _pad4: 0,
            tans_b: if need_tangents && !fb.tans.is_empty() {
                fb.tans.as_ptr()
            } else {
                std::ptr::null()
            },
            tans_b_len: if need_tangents {
                fb.tans.len() as u32
            } else {
                0
            },
            _pad5: 0,
            weight_a: 1.0 - u,
            weight_b: u,
        });
    }
    out_terms.len() - start_len
}

unsafe fn copy_slice<T: Copy>(ptr: *const T, len: usize, dst: &mut Vec<T>) {
    dst.clear();
    if !ptr.is_null() && len > 0 {
        dst.extend_from_slice(unsafe { std::slice::from_raw_parts(ptr, len) });
    }
}

unsafe fn upsert_source_inner(id: u64, desc: &NativeSkinSourceDesc) -> u64 {
    let mut store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
    let target_id = if id != 0 && store.sources.contains_key(&id) {
        id
    } else {
        let new_id = store.next_source_id;
        store.next_source_id = store.next_source_id.wrapping_add(1).max(1);
        new_id
    };
    let src = store
        .sources
        .entry(target_id)
        .or_insert_with(|| NativeSkinSource {
            positions: Vec::new(),
            normals: Vec::new(),
            tangents: Vec::new(),
            fixed_weights: Vec::new(),
            var_counts: Vec::new(),
            var_offsets: Vec::new(),
            var_influences: Vec::new(),
            has_variable_weights: false,
            blend_shapes: Vec::new(),
        });

    let vc = desc.vertex_count as usize;
    unsafe {
        copy_slice(desc.positions, vc, &mut src.positions);
        copy_slice(desc.normals, vc, &mut src.normals);
        copy_slice(desc.tangents, vc, &mut src.tangents);
        src.has_variable_weights = (desc.flags & SKIN_SOURCE_FLAG_VARIABLE_WEIGHTS) != 0;
        if src.has_variable_weights {
            src.fixed_weights.clear();
            copy_slice(
                desc.var_counts,
                desc.var_counts_len as usize,
                &mut src.var_counts,
            );
            copy_slice(
                desc.var_offsets,
                desc.var_offsets_len as usize,
                &mut src.var_offsets,
            );
            copy_slice(
                desc.var_influences,
                desc.var_influences_len as usize,
                &mut src.var_influences,
            );
        } else {
            src.var_counts.clear();
            src.var_offsets.clear();
            src.var_influences.clear();
            copy_slice(
                desc.fixed_weights,
                desc.fixed_weights_len as usize,
                &mut src.fixed_weights,
            );
        }

        src.blend_shapes.clear();
        let shape_count = desc.blend_shape_count as usize;
        let frame_total = desc.blend_frame_total as usize;
        if shape_count > 0
            && !desc.blend_shape_frame_counts.is_null()
            && !desc.blend_frames.is_null()
        {
            let counts = std::slice::from_raw_parts(desc.blend_shape_frame_counts, shape_count);
            let all_frames = std::slice::from_raw_parts(desc.blend_frames, frame_total);
            let mut cursor = 0usize;
            src.blend_shapes.reserve(shape_count);
            for &fc in counts {
                let fc = fc as usize;
                let mut frames = Vec::with_capacity(fc);
                for _ in 0..fc {
                    if cursor >= all_frames.len() {
                        break;
                    }
                    let f = &all_frames[cursor];
                    cursor += 1;
                    let mut verts = Vec::new();
                    let mut norms = Vec::new();
                    let mut tans = Vec::new();
                    copy_slice(f.verts, f.verts_len as usize, &mut verts);
                    copy_slice(f.norms, f.norms_len as usize, &mut norms);
                    copy_slice(f.tans, f.tans_len as usize, &mut tans);
                    frames.push(RetainedBlendShapeFrame {
                        weight: f.weight,
                        verts,
                        norms,
                        tans,
                    });
                }
                src.blend_shapes.push(RetainedBlendShape { frames });
            }
        }
    }
    target_id
}

fn build_retained_native_job(
    rj: &NativeRetainedSkinJob,
    src: &NativeSkinSource,
    dst: &mut NativeSkinOutput,
    term_count: usize,
    out_bounds: *mut NativeSkinBounds,
) -> NativeSkinJob {
    dst.prepare_for_source(src);
    let vc = src.positions.len();
    let has_normals = dst.normals.len() == vc && vc > 0;
    let has_tangents = dst.tangents.len() == vc && vc > 0;

    let is_skinned = (rj.flags & SKIN_FLAG_IS_SKINNED) != 0;
    let variable = is_skinned && src.has_variable_weights;
    let var_len = if variable {
        src.var_counts.len().min(src.var_offsets.len())
    } else {
        0
    };
    let mut flags = (rj.flags & !SKIN_FLAG_VARIABLE_WEIGHTS) | SKIN_FLAG_COMPUTE_BOUNDS;
    if variable {
        flags |= SKIN_FLAG_VARIABLE_WEIGHTS;
    }

    NativeSkinJob {
        vertex_count: vc as u32,
        flags,
        max_bones: rj.max_bones,
        bone_count: rj.bone_count,
        src_positions: if vc > 0 {
            src.positions.as_ptr()
        } else {
            std::ptr::null()
        },
        dst_positions: if vc > 0 {
            dst.positions.as_mut_ptr()
        } else {
            std::ptr::null_mut()
        },
        src_normals: if has_normals {
            src.normals.as_ptr()
        } else {
            std::ptr::null()
        },
        dst_normals: if has_normals {
            dst.normals.as_mut_ptr()
        } else {
            std::ptr::null_mut()
        },
        src_tangents: if has_tangents {
            src.tangents.as_ptr()
        } else {
            std::ptr::null()
        },
        dst_tangents: if has_tangents {
            dst.tangents.as_mut_ptr()
        } else {
            std::ptr::null_mut()
        },
        fixed_weights: if is_skinned && !variable && src.fixed_weights.len() >= vc {
            src.fixed_weights.as_ptr()
        } else {
            std::ptr::null()
        },
        var_counts: if var_len > 0 {
            src.var_counts.as_ptr()
        } else {
            std::ptr::null()
        },
        var_counts_len: var_len as u32,
        var_influences_len: if var_len > 0 {
            src.var_influences.len() as u32
        } else {
            0
        },
        var_offsets: if var_len > 0 {
            src.var_offsets.as_ptr()
        } else {
            std::ptr::null()
        },
        var_influences: if var_len > 0 && !src.var_influences.is_empty() {
            src.var_influences.as_ptr()
        } else {
            std::ptr::null()
        },
        matrices: rj.matrices,
        normal_matrices: rj.normal_matrices,
        fallback: rj.fallback,
        normal_fallback: rj.normal_fallback,
        blend_terms: std::ptr::null(),
        blend_term_count: term_count as u32,
        _pad: 0,
        out_bounds,
    }
}

unsafe fn execute_retained_batch(jobs: &[NativeRetainedSkinJob]) -> bool {
    if jobs.is_empty() {
        return true;
    }
    let mut store_guard = skin_store().lock().unwrap_or_else(|e| e.into_inner());
    let store = &mut *store_guard;

    // Validate all handles and detect duplicate outputs in O(n) BEFORE capturing any output pointers.
    store.scratch_output_seen.clear();
    let mut duplicate_output = false;
    for rj in jobs {
        if !store.sources.contains_key(&rj.source_id) || !store.outputs.contains_key(&rj.output_id)
        {
            return false;
        }
        if !store.scratch_output_seen.insert(rj.output_id) {
            duplicate_output = true;
        }
    }

    if duplicate_output {
        // Prepare and execute each job one at a time so reallocating a shared output for a
        // later job can never dangle pointers cached by an earlier job.
        for rj in jobs {
            store.scratch_terms.clear();
            let Some(src) = store.sources.get(&rj.source_id) else {
                return false;
            };
            let Some(dst) = store.outputs.get_mut(&rj.output_id) else {
                return false;
            };
            let vc = src.positions.len();
            let has_normals = src.normals.len() == vc && vc > 0;
            let has_tangents = src.tangents.len() == vc && vc > 0;
            let weights_slice = if !rj.blend_weights.is_null() && rj.blend_weight_count > 0 {
                unsafe {
                    std::slice::from_raw_parts(rj.blend_weights, rj.blend_weight_count as usize)
                }
            } else {
                &[]
            };
            let term_count = resolve_retained_blend_terms(
                src,
                weights_slice,
                (rj.flags & SKIN_FLAG_CLAMP_BLEND_WEIGHTS) != 0,
                has_normals,
                has_tangents,
                &mut store.scratch_terms,
            );
            let mut bounds = NativeSkinBounds::default();
            let mut job = build_retained_native_job(rj, src, dst, term_count, &mut bounds);
            if term_count > 0 {
                job.blend_terms = store.scratch_terms.as_ptr();
            }
            unsafe { skin_mesh(&job) };
            dst.bounds = bounds;
            if !rj.out_bounds.is_null() {
                unsafe { *rj.out_bounds = bounds };
            }
        }
        return true;
    }

    store.scratch_jobs.clear();
    store.scratch_terms.clear();
    store.scratch_term_ranges.clear();
    store.scratch_bounds.clear();
    store.scratch_output_ids.clear();
    store.scratch_out_ptrs.clear();

    let n = jobs.len();
    store.scratch_jobs.reserve(n);
    store.scratch_term_ranges.reserve(n);
    store.scratch_bounds.resize(n, NativeSkinBounds::default());
    store.scratch_output_ids.reserve(n);
    store.scratch_out_ptrs.reserve(n);

    for (idx, rj) in jobs.iter().enumerate() {
        let Some(src) = store.sources.get(&rj.source_id) else {
            store.scratch_out_ptrs.clear();
            return false;
        };
        let Some(dst) = store.outputs.get_mut(&rj.output_id) else {
            store.scratch_out_ptrs.clear();
            return false;
        };
        store.scratch_output_ids.push(rj.output_id);
        store.scratch_out_ptrs.push(rj.out_bounds);

        let vc = src.positions.len();
        let has_normals = src.normals.len() == vc && vc > 0;
        let has_tangents = src.tangents.len() == vc && vc > 0;

        let weights_slice = if !rj.blend_weights.is_null() && rj.blend_weight_count > 0 {
            unsafe { std::slice::from_raw_parts(rj.blend_weights, rj.blend_weight_count as usize) }
        } else {
            &[]
        };
        let term_start = store.scratch_terms.len();
        let term_count = resolve_retained_blend_terms(
            src,
            weights_slice,
            (rj.flags & SKIN_FLAG_CLAMP_BLEND_WEIGHTS) != 0,
            has_normals,
            has_tangents,
            &mut store.scratch_terms,
        );
        store.scratch_term_ranges.push((term_start, term_count));

        let out_bounds_ptr = unsafe { store.scratch_bounds.as_mut_ptr().add(idx) };
        let job = build_retained_native_job(rj, src, dst, term_count, out_bounds_ptr);
        store.scratch_jobs.push(job);
    }

    // Patch `blend_terms` pointers after `scratch_terms` has finished growing.
    let terms_base = store.scratch_terms.as_ptr();
    for (idx, &(term_start, term_count)) in store.scratch_term_ranges.iter().enumerate() {
        if term_count > 0 {
            store.scratch_jobs[idx].blend_terms = unsafe { terms_base.add(term_start) };
        }
    }

    unsafe { skin_batch(&store.scratch_jobs) };

    for idx in 0..n {
        let bounds = store.scratch_bounds[idx];
        let out_id = store.scratch_output_ids[idx];
        if let Some(dst) = store.outputs.get_mut(&out_id) {
            dst.bounds = bounds;
        }
        let out_ptr = store.scratch_out_ptrs[idx];
        if !out_ptr.is_null() {
            unsafe { *out_ptr = bounds };
        }
    }
    store.scratch_out_ptrs.clear();
    true
}

/// Grants `unbound-runtime` zero-copy read access to a retained deformed output buffer so
/// `upload_mesh_deformed_native` can forward it straight to the render backend without managed copies.
pub fn with_deformed_output<R>(
    output_id: u64,
    f: impl FnOnce(&[[f32; 3]], &[[f32; 3]], &[[f32; 4]]) -> R,
) -> Option<R> {
    if output_id == 0 {
        return None;
    }
    let store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
    let output = store.outputs.get(&output_id)?;
    Some(f(&output.positions, &output.normals, &output.tangents))
}

/// Drops all retained native skinning sources and outputs (called on engine/test reset).
pub fn reset_retained_store() {
    let mut store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
    store.sources.clear();
    store.outputs.clear();
    store.scratch_jobs.clear();
    store.scratch_terms.clear();
    store.scratch_term_ranges.clear();
    store.scratch_bounds.clear();
    store.scratch_output_ids.clear();
    store.scratch_out_ptrs.clear();
}

// ---------------------------------------------------------------------------
// FFI Entry Points
// ---------------------------------------------------------------------------

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_assemble_bone_matrices_from_transforms(
    bones: *const NativeBoneTransform,
    bindposes: *const [f32; 16],
    bone_count: u32,
    renderer_to_world: *const [f32; 16],
    to_root: *const [f32; 16],
    normal_to_root: *const [f32; 16],
    measured_transform: i32,
    out_matrices: *mut [f32; 16],
    out_normal_matrices: *mut [f32; 16],
    check_changed: i32,
) -> i32 {
    ffi_guard!("skin_assemble_bone_matrices_from_transforms", 1, {
        unsafe {
            if assemble_bone_matrices_from_transforms(
                bones,
                bindposes,
                bone_count,
                renderer_to_world,
                to_root,
                normal_to_root,
                measured_transform != 0,
                out_matrices,
                out_normal_matrices,
                check_changed != 0,
            ) {
                1
            } else {
                0
            }
        }
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_assemble_bone_matrices_from_skeleton(
    skeleton_matrices: *const [f32; 16],
    skeleton_count: u32,
    skin_nodes: *const i32,
    bindposes: *const [f32; 16],
    bone_count: u32,
    to_world: *const [f32; 16],
    renderer_to_world: *const [f32; 16],
    to_root: *const [f32; 16],
    normal_to_root: *const [f32; 16],
    out_matrices: *mut [f32; 16],
    out_normal_matrices: *mut [f32; 16],
    check_changed: i32,
) -> i32 {
    ffi_guard!("skin_assemble_bone_matrices_from_skeleton", 1, {
        unsafe {
            if assemble_bone_matrices_from_skeleton(
                skeleton_matrices,
                skeleton_count,
                skin_nodes,
                bindposes,
                bone_count,
                to_world,
                renderer_to_world,
                to_root,
                normal_to_root,
                out_matrices,
                out_normal_matrices,
                check_changed != 0,
            ) {
                1
            } else {
                0
            }
        }
    })
}

extern "C" fn ffi_skin_mesh(job: *const NativeSkinJob) {
    ffi_guard!("skin_mesh", (), {
        if job.is_null() {
            return;
        }
        unsafe { skin_mesh(&*job) };
    })
}

extern "C" fn ffi_skin_batch(jobs: *const NativeSkinJob, job_count: u32) {
    ffi_guard!("skin_batch", (), {
        if jobs.is_null() || job_count == 0 {
            return;
        }
        let slice = unsafe { std::slice::from_raw_parts(jobs, job_count as usize) };
        unsafe { skin_batch(slice) };
    })
}

extern "C" fn ffi_apply_blend_shapes(
    vertex_count: u32,
    dst_positions: *mut [f32; 3],
    dst_normals: *mut [f32; 3],
    dst_tangents: *mut [f32; 4],
    terms: *const NativeBlendShapeTerm,
    term_count: u32,
    force_single_thread: i32,
) {
    ffi_guard!("skin_apply_blend_shapes", (), {
        let count = vertex_count as usize;
        if count == 0 || dst_positions.is_null() || terms.is_null() || term_count == 0 {
            return;
        }
        let term_slice = unsafe { std::slice::from_raw_parts(terms, term_count as usize) };
        let use_avx2 = cpu_has_avx2();
        let num_chunks = count.div_ceil(CHUNK_VERTS);
        if force_single_thread != 0 || count < PARALLEL_VERTEX_THRESHOLD || num_chunks <= 1 {
            unsafe {
                apply_blend_terms_range(
                    0,
                    count,
                    dst_positions,
                    dst_normals,
                    dst_tangents,
                    term_slice,
                    use_avx2,
                );
            }
        } else {
            #[derive(Clone, Copy)]
            struct BlendPtrs {
                dp: *mut [f32; 3],
                dn: *mut [f32; 3],
                dt: *mut [f32; 4],
                terms: *const NativeBlendShapeTerm,
                term_count: usize,
            }
            unsafe impl Send for BlendPtrs {}
            unsafe impl Sync for BlendPtrs {}
            let ptrs = BlendPtrs {
                dp: dst_positions,
                dn: dst_normals,
                dt: dst_tangents,
                terms,
                term_count: term_count as usize,
            };
            unbound_jobs::parallel_for(num_chunks, |c| {
                let p = ptrs;
                let start = c * CHUNK_VERTS;
                let end = (start + CHUNK_VERTS).min(count);
                let ts = unsafe { std::slice::from_raw_parts(p.terms, p.term_count) };
                unsafe { apply_blend_terms_range(start, end, p.dp, p.dn, p.dt, ts, use_avx2) };
            });
        }
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_transform_vertices(
    vertex_count: u32,
    matrix: *const [f32; 16],
    src_positions: *const [f32; 3],
    dst_positions: *mut [f32; 3],
    src_normals: *const [f32; 3],
    dst_normals: *mut [f32; 3],
    src_tangents: *const [f32; 4],
    dst_tangents: *mut [f32; 4],
    out_bounds: *mut NativeSkinBounds,
    force_single_thread: i32,
) {
    ffi_guard!("skin_transform_vertices", (), {
        if matrix.is_null() {
            return;
        }
        unsafe {
            transform_vertices(
                vertex_count,
                &*matrix,
                src_positions,
                dst_positions,
                src_normals,
                dst_normals,
                src_tangents,
                dst_tangents,
                out_bounds,
                force_single_thread != 0,
            );
        }
    })
}

extern "C" fn ffi_source_upsert(id: u64, desc: *const NativeSkinSourceDesc) -> u64 {
    ffi_guard!("skin_source_upsert", 0, {
        if desc.is_null() {
            return 0;
        }
        unsafe { upsert_source_inner(id, &*desc) }
    })
}

extern "C" fn ffi_source_destroy(id: u64) {
    ffi_guard!("skin_source_destroy", (), {
        if id == 0 {
            return;
        }
        let mut store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
        store.sources.remove(&id);
    })
}

extern "C" fn ffi_output_create() -> u64 {
    ffi_guard!("skin_output_create", 0, {
        let mut store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
        let id = store.next_output_id;
        store.next_output_id = store.next_output_id.wrapping_add(1).max(1);
        store.outputs.insert(id, NativeSkinOutput::new());
        id
    })
}

extern "C" fn ffi_output_destroy(id: u64) {
    ffi_guard!("skin_output_destroy", (), {
        if id == 0 {
            return;
        }
        let mut store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
        store.outputs.remove(&id);
    })
}

extern "C" fn ffi_skin_mesh_retained(job: *const NativeRetainedSkinJob) -> i32 {
    ffi_guard!("skin_mesh_retained", 0, {
        if job.is_null() {
            return 0;
        }
        let slice = unsafe { std::slice::from_ref(&*job) };
        if unsafe { execute_retained_batch(slice) } {
            1
        } else {
            0
        }
    })
}

extern "C" fn ffi_skin_batch_retained(jobs: *const NativeRetainedSkinJob, job_count: u32) -> i32 {
    ffi_guard!("skin_batch_retained", 0, {
        if job_count == 0 {
            return 1;
        }
        if jobs.is_null() {
            return 0;
        }
        let slice = unsafe { std::slice::from_raw_parts(jobs, job_count as usize) };
        if unsafe { execute_retained_batch(slice) } {
            1
        } else {
            0
        }
    })
}

extern "C" fn ffi_output_readback(
    output_id: u64,
    dst_positions: *mut [f32; 3],
    dst_normals: *mut [f32; 3],
    dst_tangents: *mut [f32; 4],
    vertex_capacity: u32,
    out_info: *mut NativeSkinOutputInfo,
) -> i32 {
    ffi_guard!("skin_output_readback", 0, {
        if output_id == 0 {
            return 0;
        }
        let store = skin_store().lock().unwrap_or_else(|e| e.into_inner());
        let Some(output) = store.outputs.get(&output_id) else {
            return 0;
        };
        let vc = output.positions.len();
        let has_normals = output.normals.len() == vc && vc > 0;
        let has_tangents = output.tangents.len() == vc && vc > 0;
        if !out_info.is_null() {
            unsafe {
                *out_info = NativeSkinOutputInfo {
                    vertex_count: vc as u32,
                    has_normals: u32::from(has_normals),
                    has_tangents: u32::from(has_tangents),
                    _pad: 0,
                    bounds: output.bounds,
                };
            }
        }
        let cap = vertex_capacity as usize;
        if vc > 0 {
            if cap < vc {
                return 0;
            }
            if !dst_positions.is_null() {
                unsafe {
                    std::ptr::copy_nonoverlapping(output.positions.as_ptr(), dst_positions, vc);
                }
            }
            if has_normals && !dst_normals.is_null() {
                unsafe {
                    std::ptr::copy_nonoverlapping(output.normals.as_ptr(), dst_normals, vc);
                }
            }
            if has_tangents && !dst_tangents.is_null() {
                unsafe {
                    std::ptr::copy_nonoverlapping(output.tangents.as_ptr(), dst_tangents, vc);
                }
            }
        }
        1
    })
}

extern "C" fn ffi_reset_retained() {
    ffi_guard!("skin_reset_retained", (), {
        reset_retained_store();
    })
}

#[cfg(test)]
mod retained_safety_tests {
    use super::*;

    fn identity_mat() -> [f32; 16] {
        [
            1.0, 0.0, 0.0, 0.0, //
            0.0, 1.0, 0.0, 0.0, //
            0.0, 0.0, 1.0, 0.0, //
            0.0, 0.0, 0.0, 1.0,
        ]
    }

    #[test]
    fn unity_min_max_match_csharp_mathf_on_nan() {
        assert_eq!(unity_max(f32::NAN, 0.0), 0.0);
        assert_eq!(unity_min(f32::NAN, 1.0), 1.0);
        assert_eq!(unity_max(2.0, 1.0), 2.0);
        assert_eq!(unity_min(0.25, 1.0), 0.25);
    }

    #[test]
    fn retained_batch_duplicate_output_with_growing_source_and_clamped_nan_blend_weight_is_safe() {
        let small_pos = [[1.0_f32, 0.0, 0.0], [2.0, 0.0, 0.0]];
        let large_pos = vec![[3.0_f32, 1.0, 0.0]; 64];
        let delta_pos = vec![[10.0_f32, 0.0, 0.0]; 64];
        let frame_counts = [1u32];
        let frames = [NativeSkinSourceBlendFrame {
            weight: 100.0,
            verts_len: delta_pos.len() as u32,
            norms_len: 0,
            tans_len: 0,
            verts: delta_pos.as_ptr(),
            norms: std::ptr::null(),
            tans: std::ptr::null(),
        }];

        let src_small_desc = NativeSkinSourceDesc {
            vertex_count: small_pos.len() as u32,
            flags: 0,
            positions: small_pos.as_ptr(),
            normals: std::ptr::null(),
            tangents: std::ptr::null(),
            fixed_weights: std::ptr::null(),
            fixed_weights_len: 0,
            var_counts: std::ptr::null(),
            var_counts_len: 0,
            var_offsets: std::ptr::null(),
            var_offsets_len: 0,
            var_influences: std::ptr::null(),
            var_influences_len: 0,
            blend_shape_count: 0,
            blend_shape_frame_counts: std::ptr::null(),
            blend_frames: std::ptr::null(),
            blend_frame_total: 0,
        };
        let src_large_desc = NativeSkinSourceDesc {
            vertex_count: large_pos.len() as u32,
            flags: 0,
            positions: large_pos.as_ptr(),
            normals: std::ptr::null(),
            tangents: std::ptr::null(),
            fixed_weights: std::ptr::null(),
            fixed_weights_len: 0,
            var_counts: std::ptr::null(),
            var_counts_len: 0,
            var_offsets: std::ptr::null(),
            var_offsets_len: 0,
            var_influences: std::ptr::null(),
            var_influences_len: 0,
            blend_shape_count: 1,
            blend_shape_frame_counts: frame_counts.as_ptr(),
            blend_frames: frames.as_ptr(),
            blend_frame_total: 1,
        };

        let src_small = ffi_source_upsert(0, &src_small_desc);
        let src_large = ffi_source_upsert(0, &src_large_desc);
        let out_id = ffi_output_create();
        assert_ne!(src_small, 0);
        assert_ne!(src_large, 0);
        assert_ne!(out_id, 0);

        let fallback = identity_mat();
        let nan_weight = [f32::NAN];
        let mut b0 = NativeSkinBounds::default();
        let mut b1 = NativeSkinBounds::default();

        // Two jobs sharing the exact same `output_id` where job 1 grows the output buffer
        // beyond job 0's capacity, AND passes a clamped NaN blend weight.
        let batch = [
            NativeRetainedSkinJob {
                source_id: src_small,
                output_id: out_id,
                flags: SKIN_FLAG_SAME_NORMAL_MAT,
                max_bones: 4,
                bone_count: 0,
                blend_weight_count: 0,
                matrices: std::ptr::null(),
                normal_matrices: std::ptr::null(),
                fallback,
                normal_fallback: fallback,
                blend_weights: std::ptr::null(),
                out_bounds: &mut b0,
            },
            NativeRetainedSkinJob {
                source_id: src_large,
                output_id: out_id,
                flags: SKIN_FLAG_SAME_NORMAL_MAT | SKIN_FLAG_CLAMP_BLEND_WEIGHTS,
                max_bones: 4,
                bone_count: 0,
                blend_weight_count: 1,
                matrices: std::ptr::null(),
                normal_matrices: std::ptr::null(),
                fallback,
                normal_fallback: fallback,
                blend_weights: nan_weight.as_ptr(),
                out_bounds: &mut b1,
            },
        ];

        assert_eq!(ffi_skin_batch_retained(batch.as_ptr(), 2), 1);
        assert!((b0.min[0] - 1.0).abs() < 1e-5);
        assert!((b0.max[0] - 2.0).abs() < 1e-5);
        // Clamped NaN blend weight must yield finite base positions [3, 1, 0], NOT NaN!
        assert!((b1.min[0] - 3.0).abs() < 1e-5);
        assert!((b1.max[0] - 3.0).abs() < 1e-5);

        ffi_output_destroy(out_id);
        ffi_source_destroy(src_small);
        ffi_source_destroy(src_large);
    }

    #[cfg(target_arch = "aarch64")]
    #[test]
    fn neon_skin_fixed4_matches_portable_across_counts_and_edge_cases() {
        fn make_mat(seed: usize, scale: f32) -> [f32; 16] {
            let a = (seed as f32) * 0.37 + 0.2;
            let (s, c) = a.sin_cos();
            let tx = ((seed % 7) as f32 - 3.0) * 1.25;
            let ty = (((seed * 3) % 5) as f32 - 2.0) * 0.75;
            let tz = (((seed * 5) % 9) as f32 - 4.0) * 0.5;
            [
                c * scale,
                s * scale,
                0.0,
                0.0,
                -s * scale,
                c * scale,
                0.0,
                0.0,
                0.0,
                0.0,
                scale,
                0.0,
                tx,
                ty,
                tz,
                1.0,
            ]
        }

        fn assert_close(a: f32, b: f32, label: &str) {
            if a.is_nan() && b.is_nan() {
                return;
            }
            assert!(
                (a - b).abs() <= 1e-5,
                "{label}: neon={a} vs portable={b} (diff={})",
                (a - b).abs()
            );
        }

        let mats: Vec<[f32; 16]> = (0..16)
            .map(|i| make_mat(i, 1.0 + 0.05 * i as f32))
            .collect();
        let nmats: Vec<[f32; 16]> = (0..16)
            .map(|i| make_mat(i + 100, 1.0 / (1.0 + 0.05 * i as f32)))
            .collect();
        let fallback = make_mat(77, 1.0);
        let normal_fallback = make_mat(88, 0.9);

        for count in [0usize, 1, 3, 4, 7, 16, 1025] {
            let mut src_pos = Vec::with_capacity(count);
            let mut src_norm = Vec::with_capacity(count);
            let mut src_tan = Vec::with_capacity(count);
            let mut weights = Vec::with_capacity(count);

            for i in 0..count {
                let fi = i as f32;
                let pos = if count > 1 && i == count / 2 {
                    // Exercise `(NaN, finite) -> finite` bounds semantics.
                    [f32::NAN, -fi * 0.1, fi * 0.05]
                } else if count > 2 && i == count - 1 {
                    // Exercise `(finite, NaN) -> NaN` bounds semantics on a trailing vertex.
                    [(fi * 0.13).sin() * 3.0, f32::NAN, fi * 0.01 - 1.5]
                } else {
                    [
                        (fi * 0.13).sin() * 3.0,
                        (fi * 0.29).cos() * 2.0,
                        fi * 0.01 - 1.5,
                    ]
                };
                src_pos.push(pos);
                src_norm.push([(fi * 0.17).cos(), (fi * 0.17).sin(), 0.25]);
                src_tan.push([
                    (fi * 0.23).sin(),
                    0.0,
                    (fi * 0.23).cos(),
                    if i % 2 == 0 { 1.0 } else { -1.0 },
                ]);

                let w = match i % 8 {
                    // Single-bone fast path (w0 == 1.0, others <= 0.0).
                    0 => NativeBoneWeight {
                        weight0: 1.0,
                        weight1: 0.0,
                        weight2: -0.1,
                        weight3: 0.0,
                        bone_index0: (i % 16) as i32,
                        bone_index1: 0,
                        bone_index2: 0,
                        bone_index3: 0,
                    },
                    // 4-bone normalized blend.
                    1 => NativeBoneWeight {
                        weight0: 0.4,
                        weight1: 0.3,
                        weight2: 0.2,
                        weight3: 0.1,
                        bone_index0: (i % 16) as i32,
                        bone_index1: ((i + 3) % 16) as i32,
                        bone_index2: ((i + 7) % 16) as i32,
                        bone_index3: ((i + 11) % 16) as i32,
                    },
                    // Sub-unit total (< 0.999) exercising division normalization.
                    2 => NativeBoneWeight {
                        weight0: 0.25,
                        weight1: 0.35,
                        weight2: 0.0,
                        weight3: 0.0,
                        bone_index0: ((i + 1) % 16) as i32,
                        bone_index1: ((i + 5) % 16) as i32,
                        bone_index2: 0,
                        bone_index3: 0,
                    },
                    // Zero / negative / NaN weights -> fallback matrix.
                    3 => NativeBoneWeight {
                        weight0: 0.0,
                        weight1: -0.5,
                        weight2: f32::NAN,
                        weight3: 0.0,
                        bone_index0: 0,
                        bone_index1: 1,
                        bone_index2: 2,
                        bone_index3: 3,
                    },
                    // Out-of-bounds / negative bone indices mixed with valid bone.
                    4 => NativeBoneWeight {
                        weight0: 0.5,
                        weight1: 0.3,
                        weight2: 0.2,
                        weight3: 0.1,
                        bone_index0: 99,
                        bone_index1: -1,
                        bone_index2: ((i + 2) % 16) as i32,
                        bone_index3: ((i + 4) % 16) as i32,
                    },
                    // w0 == NaN with valid w1/w3.
                    5 => NativeBoneWeight {
                        weight0: f32::NAN,
                        weight1: 0.6,
                        weight2: 0.0,
                        weight3: 0.4,
                        bone_index0: 0,
                        bone_index1: ((i + 6) % 16) as i32,
                        bone_index2: 0,
                        bone_index3: ((i + 9) % 16) as i32,
                    },
                    // 2-bone blend.
                    6 => NativeBoneWeight {
                        weight0: 0.75,
                        weight1: 0.25,
                        weight2: 0.0,
                        weight3: 0.0,
                        bone_index0: ((i + 2) % 16) as i32,
                        bone_index1: ((i + 13) % 16) as i32,
                        bone_index2: 0,
                        bone_index3: 0,
                    },
                    // 3-bone blend with zero w0.
                    _ => NativeBoneWeight {
                        weight0: 0.0,
                        weight1: 0.5,
                        weight2: 0.3,
                        weight3: 0.2,
                        bone_index0: 0,
                        bone_index1: ((i + 1) % 16) as i32,
                        bone_index2: ((i + 4) % 16) as i32,
                        bone_index3: ((i + 8) % 16) as i32,
                    },
                };
                weights.push(w);
            }

            for same_nm in [true, false] {
                let mut port_pos = vec![[0.0f32; 3]; count];
                let mut port_norm = vec![[0.0f32; 3]; count];
                let mut port_tan = vec![[0.0f32; 4]; count];
                let mut neon_pos = vec![[0.0f32; 3]; count];
                let mut neon_norm = vec![[0.0f32; 3]; count];
                let mut neon_tan = vec![[0.0f32; 4]; count];

                let make_job =
                    |dp: *mut [f32; 3], dn: *mut [f32; 3], dt: *mut [f32; 4]| NativeSkinJob {
                        vertex_count: count as u32,
                        flags: SKIN_FLAG_IS_SKINNED
                            | SKIN_FLAG_COMPUTE_BOUNDS
                            | if same_nm {
                                SKIN_FLAG_SAME_NORMAL_MAT
                            } else {
                                0
                            },
                        max_bones: 4,
                        bone_count: mats.len() as u32,
                        src_positions: src_pos.as_ptr(),
                        dst_positions: dp,
                        src_normals: src_norm.as_ptr(),
                        dst_normals: dn,
                        src_tangents: src_tan.as_ptr(),
                        dst_tangents: dt,
                        fixed_weights: weights.as_ptr(),
                        var_counts: std::ptr::null(),
                        var_counts_len: 0,
                        var_influences_len: 0,
                        var_offsets: std::ptr::null(),
                        var_influences: std::ptr::null(),
                        matrices: mats.as_ptr(),
                        normal_matrices: nmats.as_ptr(),
                        fallback,
                        normal_fallback,
                        blend_terms: std::ptr::null(),
                        blend_term_count: 0,
                        _pad: 0,
                        out_bounds: std::ptr::null_mut(),
                    };

                let port_job = make_job(
                    port_pos.as_mut_ptr(),
                    port_norm.as_mut_ptr(),
                    port_tan.as_mut_ptr(),
                );
                let neon_job = make_job(
                    neon_pos.as_mut_ptr(),
                    neon_norm.as_mut_ptr(),
                    neon_tan.as_mut_ptr(),
                );

                let (port_bounds, neon_bounds) = if same_nm {
                    unsafe {
                        (
                            skin_fixed4_portable::<true, true, true>(
                                &port_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                            neon::skin_fixed4::<true, true, true>(
                                &neon_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                        )
                    }
                } else {
                    unsafe {
                        (
                            skin_fixed4_portable::<true, true, false>(
                                &port_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                            neon::skin_fixed4::<true, true, false>(
                                &neon_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                        )
                    }
                };

                for c in 0..3 {
                    assert_close(neon_bounds.min[c], port_bounds.min[c], "bounds.min");
                    assert_close(neon_bounds.max[c], port_bounds.max[c], "bounds.max");
                }
                for i in 0..count {
                    for c in 0..3 {
                        assert_close(neon_pos[i][c], port_pos[i][c], "pos");
                        assert_close(neon_norm[i][c], port_norm[i][c], "norm");
                    }
                    for c in 0..4 {
                        assert_close(neon_tan[i][c], port_tan[i][c], "tan");
                    }
                }

                // Also verify skin_fixed1, skin_fixed2, skin_variable, and transform_range.
                let (p1, n1) = if same_nm {
                    unsafe {
                        (
                            skin_fixed1_portable::<true, true, true>(
                                &port_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                            neon::skin_fixed1::<true, true, true>(
                                &neon_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                        )
                    }
                } else {
                    unsafe {
                        (
                            skin_fixed1_portable::<true, true, false>(
                                &port_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                            neon::skin_fixed1::<true, true, false>(
                                &neon_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                        )
                    }
                };
                for c in 0..3 {
                    assert_close(n1.min[c], p1.min[c], "fixed1.min");
                    assert_close(n1.max[c], p1.max[c], "fixed1.max");
                }
                for i in 0..count {
                    for c in 0..3 {
                        assert_close(neon_pos[i][c], port_pos[i][c], "fixed1.pos");
                        assert_close(neon_norm[i][c], port_norm[i][c], "fixed1.norm");
                    }
                    for c in 0..4 {
                        assert_close(neon_tan[i][c], port_tan[i][c], "fixed1.tan");
                    }
                }

                let (p2, n2) = if same_nm {
                    unsafe {
                        (
                            skin_fixed2_portable::<true, true, true>(
                                &port_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                            neon::skin_fixed2::<true, true, true>(
                                &neon_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                        )
                    }
                } else {
                    unsafe {
                        (
                            skin_fixed2_portable::<true, true, false>(
                                &port_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                            neon::skin_fixed2::<true, true, false>(
                                &neon_job,
                                src_pos.as_ptr(),
                                src_norm.as_ptr(),
                                src_tan.as_ptr(),
                                0,
                                count,
                            ),
                        )
                    }
                };
                for c in 0..3 {
                    assert_close(n2.min[c], p2.min[c], "fixed2.min");
                    assert_close(n2.max[c], p2.max[c], "fixed2.max");
                }
                for i in 0..count {
                    for c in 0..3 {
                        assert_close(neon_pos[i][c], port_pos[i][c], "fixed2.pos");
                        assert_close(neon_norm[i][c], port_norm[i][c], "fixed2.norm");
                    }
                    for c in 0..4 {
                        assert_close(neon_tan[i][c], port_tan[i][c], "fixed2.tan");
                    }
                }

                if same_nm {
                    let (pt, nt) = unsafe {
                        (
                            transform_range_portable::<true, true>(
                                &mats[0],
                                src_pos.as_ptr(),
                                port_pos.as_mut_ptr(),
                                src_norm.as_ptr(),
                                port_norm.as_mut_ptr(),
                                src_tan.as_ptr(),
                                port_tan.as_mut_ptr(),
                                0,
                                count,
                            ),
                            neon::transform_range::<true, true>(
                                &mats[0],
                                src_pos.as_ptr(),
                                neon_pos.as_mut_ptr(),
                                src_norm.as_ptr(),
                                neon_norm.as_mut_ptr(),
                                src_tan.as_ptr(),
                                neon_tan.as_mut_ptr(),
                                0,
                                count,
                            ),
                        )
                    };
                    for c in 0..3 {
                        assert_close(nt.min[c], pt.min[c], "transform.min");
                        assert_close(nt.max[c], pt.max[c], "transform.max");
                    }
                    for i in 0..count {
                        for c in 0..3 {
                            assert_close(neon_pos[i][c], port_pos[i][c], "transform.pos");
                            assert_close(neon_norm[i][c], port_norm[i][c], "transform.norm");
                        }
                        for c in 0..4 {
                            assert_close(neon_tan[i][c], port_tan[i][c], "transform.tan");
                        }
                    }
                }
            }
        }

        // Verify skin_variable across 0..5 influences, max_bones=1 override, negative offsets, and NaN weights.
        let count = 33usize;
        let src_pos: Vec<[f32; 3]> = (0..count)
            .map(|i| {
                [
                    (i as f32 * 0.19).sin(),
                    (i as f32 * 0.31).cos(),
                    i as f32 * 0.05,
                ]
            })
            .collect();
        let src_norm: Vec<[f32; 3]> = vec![[0.0, 1.0, 0.0]; count];
        let src_tan: Vec<[f32; 4]> = vec![[1.0, 0.0, 0.0, -1.0]; count];
        let mut var_counts = Vec::with_capacity(count);
        let mut var_offsets = Vec::with_capacity(count);
        let mut var_influences = Vec::new();
        for i in 0..count {
            let k = (i % 6) as u8;
            var_counts.push(k);
            var_offsets.push(if i == 7 {
                -1
            } else {
                var_influences.len() as i32
            });
            for j in 0..k as usize {
                var_influences.push(NativeBoneWeight1 {
                    weight: if i == 11 && j == 0 { f32::NAN } else { 0.25 },
                    bone_index: ((i + j * 3) % 18) as i32,
                });
            }
        }
        for max_bones in [1u32, 4] {
            let mut port_pos = vec![[0.0f32; 3]; count];
            let mut port_norm = vec![[0.0f32; 3]; count];
            let mut port_tan = vec![[0.0f32; 4]; count];
            let mut neon_pos = vec![[0.0f32; 3]; count];
            let mut neon_norm = vec![[0.0f32; 3]; count];
            let mut neon_tan = vec![[0.0f32; 4]; count];
            let make_vjob =
                |dp: *mut [f32; 3], dn: *mut [f32; 3], dt: *mut [f32; 4]| NativeSkinJob {
                    vertex_count: count as u32,
                    flags: SKIN_FLAG_IS_SKINNED
                        | SKIN_FLAG_VARIABLE_WEIGHTS
                        | SKIN_FLAG_COMPUTE_BOUNDS,
                    max_bones,
                    bone_count: mats.len() as u32,
                    src_positions: src_pos.as_ptr(),
                    dst_positions: dp,
                    src_normals: src_norm.as_ptr(),
                    dst_normals: dn,
                    src_tangents: src_tan.as_ptr(),
                    dst_tangents: dt,
                    fixed_weights: std::ptr::null(),
                    var_counts: var_counts.as_ptr(),
                    var_counts_len: var_counts.len() as u32,
                    var_influences_len: var_influences.len() as u32,
                    var_offsets: var_offsets.as_ptr(),
                    var_influences: var_influences.as_ptr(),
                    matrices: mats.as_ptr(),
                    normal_matrices: nmats.as_ptr(),
                    fallback,
                    normal_fallback,
                    blend_terms: std::ptr::null(),
                    blend_term_count: 0,
                    _pad: 0,
                    out_bounds: std::ptr::null_mut(),
                };
            let pjob = make_vjob(
                port_pos.as_mut_ptr(),
                port_norm.as_mut_ptr(),
                port_tan.as_mut_ptr(),
            );
            let njob = make_vjob(
                neon_pos.as_mut_ptr(),
                neon_norm.as_mut_ptr(),
                neon_tan.as_mut_ptr(),
            );
            let (pv, nv) = unsafe {
                (
                    skin_variable_portable::<true, true, false>(
                        &pjob,
                        src_pos.as_ptr(),
                        src_norm.as_ptr(),
                        src_tan.as_ptr(),
                        0,
                        count,
                    ),
                    neon::skin_variable::<true, true, false>(
                        &njob,
                        src_pos.as_ptr(),
                        src_norm.as_ptr(),
                        src_tan.as_ptr(),
                        0,
                        count,
                    ),
                )
            };
            for c in 0..3 {
                assert_close(nv.min[c], pv.min[c], "var.min");
                assert_close(nv.max[c], pv.max[c], "var.max");
            }
            for i in 0..count {
                for c in 0..3 {
                    assert_close(neon_pos[i][c], port_pos[i][c], "var.pos");
                    assert_close(neon_norm[i][c], port_norm[i][c], "var.norm");
                }
                for c in 0..4 {
                    assert_close(neon_tan[i][c], port_tan[i][c], "var.tan");
                }
            }
        }
    }

    #[cfg(target_arch = "aarch64")]
    #[test]
    #[ignore]
    fn bench_neon_vs_portable_skin_fixed4() {
        const VERTS: usize = 32_768;
        const ITERS: usize = 400;

        let mats: Vec<[f32; 16]> = (0..64)
            .map(|i| {
                let a = i as f32 * 0.21;
                let (s, c) = a.sin_cos();
                [
                    c,
                    s,
                    0.0,
                    0.0,
                    -s,
                    c,
                    0.0,
                    0.0,
                    0.0,
                    0.0,
                    1.0,
                    0.0,
                    (i % 8) as f32 * 0.5,
                    (i / 8) as f32 * 0.25,
                    -0.5,
                    1.0,
                ]
            })
            .collect();
        let src_pos: Vec<[f32; 3]> = (0..VERTS)
            .map(|i| {
                [
                    (i as f32 * 0.01).sin(),
                    (i as f32 * 0.02).cos(),
                    (i % 100) as f32 * 0.01,
                ]
            })
            .collect();
        let src_norm: Vec<[f32; 3]> = vec![[0.0, 1.0, 0.0]; VERTS];
        let src_tan: Vec<[f32; 4]> = vec![[1.0, 0.0, 0.0, 1.0]; VERTS];
        let weights: Vec<NativeBoneWeight> = (0..VERTS)
            .map(|i| NativeBoneWeight {
                weight0: 0.45,
                weight1: 0.30,
                weight2: 0.15,
                weight3: 0.10,
                bone_index0: (i % 64) as i32,
                bone_index1: ((i + 7) % 64) as i32,
                bone_index2: ((i + 19) % 64) as i32,
                bone_index3: ((i + 37) % 64) as i32,
            })
            .collect();
        let mut dst_pos = vec![[0.0f32; 3]; VERTS];
        let mut dst_norm = vec![[0.0f32; 3]; VERTS];
        let mut dst_tan = vec![[0.0f32; 4]; VERTS];
        let fallback = identity_mat();

        let job = NativeSkinJob {
            vertex_count: VERTS as u32,
            flags: SKIN_FLAG_IS_SKINNED | SKIN_FLAG_COMPUTE_BOUNDS | SKIN_FLAG_SAME_NORMAL_MAT,
            max_bones: 4,
            bone_count: mats.len() as u32,
            src_positions: src_pos.as_ptr(),
            dst_positions: dst_pos.as_mut_ptr(),
            src_normals: src_norm.as_ptr(),
            dst_normals: dst_norm.as_mut_ptr(),
            src_tangents: src_tan.as_ptr(),
            dst_tangents: dst_tan.as_mut_ptr(),
            fixed_weights: weights.as_ptr(),
            var_counts: std::ptr::null(),
            var_counts_len: 0,
            var_influences_len: 0,
            var_offsets: std::ptr::null(),
            var_influences: std::ptr::null(),
            matrices: mats.as_ptr(),
            normal_matrices: mats.as_ptr(),
            fallback,
            normal_fallback: fallback,
            blend_terms: std::ptr::null(),
            blend_term_count: 0,
            _pad: 0,
            out_bounds: std::ptr::null_mut(),
        };

        // Warmup
        for _ in 0..10 {
            std::hint::black_box(unsafe {
                skin_fixed4_portable::<true, true, true>(
                    &job,
                    src_pos.as_ptr(),
                    src_norm.as_ptr(),
                    src_tan.as_ptr(),
                    0,
                    VERTS,
                )
            });
            std::hint::black_box(unsafe {
                neon::skin_fixed4::<true, true, true>(
                    &job,
                    src_pos.as_ptr(),
                    src_norm.as_ptr(),
                    src_tan.as_ptr(),
                    0,
                    VERTS,
                )
            });
        }

        let t0 = std::time::Instant::now();
        for _ in 0..ITERS {
            std::hint::black_box(unsafe {
                skin_fixed4_portable::<true, true, true>(
                    &job,
                    src_pos.as_ptr(),
                    src_norm.as_ptr(),
                    src_tan.as_ptr(),
                    0,
                    VERTS,
                )
            });
        }
        let portable_s = t0.elapsed().as_secs_f64();

        let t1 = std::time::Instant::now();
        for _ in 0..ITERS {
            std::hint::black_box(unsafe {
                neon::skin_fixed4::<true, true, true>(
                    &job,
                    src_pos.as_ptr(),
                    src_norm.as_ptr(),
                    src_tan.as_ptr(),
                    0,
                    VERTS,
                )
            });
        }
        let neon_s = t1.elapsed().as_secs_f64();

        let total_verts = (VERTS * ITERS) as f64;
        eprintln!(
            "skin_fixed4 (pos+norm+tan, 4 bones): portable={:.2}ms ({:.1} Mv/s), neon={:.2}ms ({:.1} Mv/s), speedup={:.2}x",
            portable_s * 1e3,
            total_verts / portable_s / 1e6,
            neon_s * 1e3,
            total_verts / neon_s / 1e6,
            portable_s / neon_s,
        );
    }
}
