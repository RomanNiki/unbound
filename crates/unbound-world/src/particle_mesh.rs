//! Native Rust particle geometry, sorting, mesh-particle, and trail/ribbon builders.
//!
//! Operates zero-copy on pinned `ParticleSystem.Particle` arrays and writes directly into
//! caller-provided pinned vertex/index buffers (including streaming `Mesh` arrays) with zero
//! per-frame heap allocations, reusing thread-local scratch buffers and fanning out large
//! particle counts across `unbound-jobs`.

use crate::ffi::ffi_guard;
use crate::particles::{
    FLAG_AGE_INITIALIZED, FLAG_ORPHAN_TRAIL, NativeCurve, NativeKeyframe, NativeParticle, UnityRng,
    clamp, clamp01, evaluate_curve, inverse_lerp, quat_from_euler_rad, quat_mul_vec3, vec3_add,
    vec3_mag, vec3_normalize, vec3_scale, vec3_scale_scalar, vec3_sqr_mag, vec3_sub,
};
use std::cell::RefCell;
use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};

/// Version of [`ParticleMeshApi`]; both Rust and managed sides verify this before installing.
pub const PARTICLE_MESH_API_VERSION: u32 = 2;

// Particle flag bit for explicit per-particle mesh index (`ParticleTypes.cs`).
const FLAG_MESH_INDEX_SET: u32 = 1;

// Build config bitflags (`NativeParticleBuildConfig.flags`).
pub const BUILD_FLAG_MEASURED: u32 = 1 << 0;
pub const BUILD_FLAG_LINEAR: u32 = 1 << 1;
pub const BUILD_FLAG_BAKING: u32 = 1 << 2;
pub const BUILD_FLAG_HIERARCHY_LOCAL: u32 = 1 << 3;
pub const BUILD_FLAG_FREEFORM_STRETCH: u32 = 1 << 4;
pub const BUILD_FLAG_ROTATE_WITH_STRETCH: u32 = 1 << 5;
pub const BUILD_FLAG_STORAGE_3D_SIZE: u32 = 1 << 6;
pub const BUILD_FLAG_HAS_NON_UNIFORM_SIZES: u32 = 1 << 7;
pub const BUILD_FLAG_HAS_3D_ROTATIONS: u32 = 1 << 8;
pub const BUILD_FLAG_SIZE_ENABLED: u32 = 1 << 9;
pub const BUILD_FLAG_SIZE_SEPARATE_AXES: u32 = 1 << 10;
pub const BUILD_FLAG_SIZE_BY_SPEED_ENABLED: u32 = 1 << 11;
pub const BUILD_FLAG_SIZE_BY_SPEED_SEPARATE_AXES: u32 = 1 << 12;
pub const BUILD_FLAG_NOISE_ENABLED: u32 = 1 << 13;
pub const BUILD_FLAG_COLOR_ENABLED: u32 = 1 << 14;
pub const BUILD_FLAG_COLOR_BY_SPEED_ENABLED: u32 = 1 << 15;
pub const BUILD_FLAG_SHEET_ENABLED: u32 = 1 << 16;
pub const BUILD_FLAG_CUSTOM_START_RUN: u32 = 1 << 17;
pub const BUILD_FLAG_STREAM_NORMALS: u32 = 1 << 18;
pub const BUILD_FLAG_STREAM_TANGENTS: u32 = 1 << 19;
pub const BUILD_FLAG_STREAM_COLORS: u32 = 1 << 20;
pub const BUILD_FLAG_FAST_DEFAULT_UV: u32 = 1 << 21;
pub const BUILD_FLAG_NEED_NEXT_UV: u32 = 1 << 22;
pub const BUILD_FLAG_NEED_CUSTOM1: u32 = 1 << 23;
pub const BUILD_FLAG_NEED_CUSTOM2: u32 = 1 << 24;
pub const BUILD_FLAG_MESH_UV1: u32 = 1 << 25;
pub const BUILD_FLAG_WRITE_BAKE_META: u32 = 1 << 26;

// Trail build config bitflags (`NativeTrailBuildConfig.flags`).
pub const TRAIL_FLAG_MEASURED: u32 = 1 << 0;
pub const TRAIL_FLAG_LINEAR: u32 = 1 << 1;
pub const TRAIL_FLAG_WORLD_SPACE: u32 = 1 << 2;
pub const TRAIL_FLAG_SIM_WORLD: u32 = 1 << 3;
pub const TRAIL_FLAG_SIZE_AFFECTS_WIDTH: u32 = 1 << 4;
pub const TRAIL_FLAG_STREAM_NORMALS: u32 = 1 << 5;
pub const TRAIL_FLAG_STREAM_TANGENTS: u32 = 1 << 6;
pub const TRAIL_FLAG_STREAM_COLORS: u32 = 1 << 7;
pub const TRAIL_FLAG_FAST_DEFAULT_UV: u32 = 1 << 8;

// Per-trail input bitflags (`NativeTrailInput.flags`).
pub const TRAIL_INPUT_RIBBON: u32 = 1 << 0;
pub const TRAIL_INPUT_ORPHAN: u32 = 1 << 1;

// Render mode enum values (`ParticleSystemRenderMode`).
pub const RENDER_MODE_BILLBOARD: u8 = 0;
pub const RENDER_MODE_STRETCH: u8 = 1;
pub const RENDER_MODE_HORIZONTAL: u8 = 2;
pub const RENDER_MODE_VERTICAL: u8 = 3;
pub const RENDER_MODE_MESH: u8 = 4;

// Sort mode enum values (`ParticleSystemSortMode`).
pub const SORT_MODE_NONE: u8 = 0;
pub const SORT_MODE_DISTANCE: u8 = 1;
pub const SORT_MODE_OLDEST_IN_FRONT: u8 = 2;
pub const SORT_MODE_YOUNGEST_IN_FRONT: u8 = 3;
pub const SORT_MODE_DEPTH: u8 = 4;
pub const SORT_MODE_DISTANCE_REVERSE: u8 = 5;
pub const SORT_MODE_DEPTH_REVERSE: u8 = 6;

// Alignment enum values (`ParticleSystemRenderSpace`).
pub const ALIGN_VIEW: u8 = 0;
pub const ALIGN_WORLD: u8 = 1;
pub const ALIGN_LOCAL: u8 = 2;
pub const ALIGN_FACING: u8 = 3;
pub const ALIGN_VELOCITY: u8 = 4;

// Texture sheet enums.
pub const SHEET_MODE_GRID: u8 = 0;
pub const SHEET_MODE_SPRITES: u8 = 1;
pub const SHEET_ANIM_WHOLE_SHEET: u8 = 0;
pub const SHEET_ANIM_SINGLE_ROW: u8 = 1;
pub const SHEET_TIME_LIFETIME: u8 = 0;
pub const SHEET_TIME_SPEED: u8 = 1;
pub const SHEET_TIME_FPS: u8 = 2;
pub const SHEET_ROW_CUSTOM: u8 = 0;
pub const SHEET_ROW_RANDOM: u8 = 1;
pub const SHEET_ROW_MESH_INDEX: u8 = 2;

// Custom data modes (`ParticleSystemCustomDataMode`).
pub const CUSTOM_MODE_DISABLED: u8 = 0;
pub const CUSTOM_MODE_VECTOR: u8 = 1;
pub const CUSTOM_MODE_COLOR: u8 = 2;

// Gradient modes (`ParticleSystemGradientMode` & `GradientMode`).
pub const GRADIENT_MODE_COLOR: u8 = 0;
pub const GRADIENT_MODE_GRADIENT: u8 = 1;
pub const GRADIENT_MODE_TWO_COLORS: u8 = 2;
pub const GRADIENT_MODE_TWO_GRADIENTS: u8 = 3;
pub const GRADIENT_MODE_RANDOM_COLOR: u8 = 4;

pub const GRAD_INTERP_BLEND: u8 = 0;
pub const GRAD_INTERP_FIXED: u8 = 1;
pub const GRAD_INTERP_PERCEPTUAL: u8 = 2;

// Trail texture modes (`ParticleSystemTrailTextureMode`).
pub const TRAIL_TEX_STRETCH: u8 = 0;
pub const TRAIL_TEX_TILE: u8 = 1;
pub const TRAIL_TEX_DISTRIBUTE_PER_SEGMENT: u8 = 2;
pub const TRAIL_TEX_REPEAT_PER_SEGMENT: u8 = 3;

// Curve slot indices for mesh building (`MESH_CURVE_SLOTS = 17`).
pub const MESH_CURVE_SIZE_X: usize = 0;
pub const MESH_CURVE_SIZE_Y: usize = 1;
pub const MESH_CURVE_SIZE_Z: usize = 2;
pub const MESH_CURVE_SIZE_BY_SPEED_X: usize = 3;
pub const MESH_CURVE_SIZE_BY_SPEED_Y: usize = 4;
pub const MESH_CURVE_SIZE_BY_SPEED_Z: usize = 5;
pub const MESH_CURVE_NOISE_SIZE_AMOUNT: usize = 6;
pub const MESH_CURVE_SHEET_FRAME: usize = 7;
pub const MESH_CURVE_SHEET_START_FRAME: usize = 8;
pub const MESH_CURVE_CUSTOM1_BASE: usize = 9; // 9..13
pub const MESH_CURVE_CUSTOM2_BASE: usize = 13; // 13..17
pub const MESH_CURVE_SLOTS: usize = 17;

// Gradient slot indices for mesh building (`MESH_GRADIENT_SLOTS = 4`).
pub const MESH_GRAD_COLOR_OVER_LIFETIME: usize = 0;
pub const MESH_GRAD_COLOR_BY_SPEED: usize = 1;
pub const MESH_GRAD_CUSTOM1_COLOR: usize = 2;
pub const MESH_GRAD_CUSTOM2_COLOR: usize = 3;
pub const MESH_GRADIENT_SLOTS: usize = 4;

// Vertex stream enum IDs (`ParticleSystemVertexStream` in `Enums.Generated.cs`).
const STREAM_POSITION: u8 = 0;
const STREAM_NORMAL: u8 = 1;
const STREAM_TANGENT: u8 = 2;
const STREAM_COLOR: u8 = 3;
const STREAM_UV: u8 = 4;
const STREAM_UV2: u8 = 5;
const STREAM_UV3: u8 = 6;
const STREAM_UV4: u8 = 7;
const STREAM_ANIM_BLEND: u8 = 8;
const STREAM_ANIM_FRAME: u8 = 9;
const STREAM_CENTER: u8 = 10;
const STREAM_VERTEX_ID: u8 = 11;
const STREAM_SIZE_X: u8 = 12;
const STREAM_SIZE_XY: u8 = 13;
const STREAM_SIZE_XYZ: u8 = 14;
const STREAM_ROTATION: u8 = 15;
const STREAM_ROTATION_3D: u8 = 16;
const STREAM_ROTATION_SPEED: u8 = 17;
const STREAM_ROTATION_SPEED_3D: u8 = 18;
const STREAM_VELOCITY: u8 = 19;
const STREAM_SPEED: u8 = 20;
const STREAM_AGE_PERCENT: u8 = 21;
const STREAM_INV_START_LIFETIME: u8 = 22;
const STREAM_STABLE_RANDOM_X: u8 = 23;
const STREAM_VARYING_RANDOM_X: u8 = 27;
const STREAM_VARYING_RANDOM_XYZW: u8 = 30;
const STREAM_CUSTOM1_X: u8 = 31;
const STREAM_CUSTOM1_XYZW: u8 = 34;
const STREAM_CUSTOM2_X: u8 = 35;
const STREAM_CUSTOM2_XYZW: u8 = 38;
const STREAM_NOISE_SUM_X: u8 = 39;
const STREAM_NOISE_SUM_XY: u8 = 40;
const STREAM_NOISE_SUM_XYZ: u8 = 41;
const STREAM_NOISE_IMPULSE_X: u8 = 42;
const STREAM_NOISE_IMPULSE_XY: u8 = 43;
const STREAM_NOISE_IMPULSE_XYZ: u8 = 44;
const STREAM_MESH_INDEX: u8 = 45;
const STREAM_PARTICLE_INDEX: u8 = 46;
const STREAM_COLOR_PACKED_TWO_FLOATS: u8 = 47;
const STREAM_MESH_AXIS_OF_ROTATION: u8 = 48;
const STREAM_NEXT_TRAIL_CENTER: u8 = 49;
const STREAM_PREV_TRAIL_CENTER: u8 = 50;
const STREAM_PERCENTAGE_ALONG_TRAIL: u8 = 51;
const STREAM_TRAIL_WIDTH: u8 = 52;

// Module random salts matching Unity 6000.0.71f1 (`tests/projects/particlerandom`, `particlerender`,
// `particletrailsbake`, `particlestreams`).
const SIZE_OVER_LIFETIME_SALT: u32 = 2368504881;
const SIZE_BY_SPEED_SALT: u32 = 4085612399;
const NOISE_SIZE_SALT: u32 = 0x3868_3aaf;
const COLOR_OVER_LIFETIME_SALT: u32 = 1494990940;
const COLOR_BY_SPEED_SALT: u32 = 1089181156;
const MESH_INDEX_SALT: u32 = 3159510623;
const MESH_FLIP_SALT: u32 = 0xee4f_2bc1;
const BILLBOARD_FLIP_U_SALT: u32 = 0x294f_b5c7;
const BILLBOARD_FLIP_V_SALT: u32 = 0x00d4_cb82;
const SHEET_FRAME_SALT: u32 = 326370691;
const SHEET_START_FRAME_SALT: u32 = 1454627760;
const SHEET_ROW_SALT: u32 = 2941263940;
const STREAM_RANDOM_SALT: u32 = 0x3fb0_9a55;
const CUSTOM_COLOR_SALT_BASE: u32 = 1940387770;
const CUSTOM_VECTOR_SALT_BASE: u32 = 1940387771;

// Unmeasured fallback salts (`ParticleRandom` in `MinMaxCurve.cs`).
const UNMEASURED_FLIP_U: u32 = 21;
const UNMEASURED_FLIP_V: u32 = 22;
const UNMEASURED_FLIP_W: u32 = 23;

const RAD_TO_DEG: f32 = 180.0_f32 / std::f32::consts::PI;
const DEG_TO_RAD: f32 = std::f32::consts::PI / 180.0_f32;
const INV_SQRT2: f32 = 0.70710678_f32;
const HALF_PI: f32 = std::f32::consts::PI * 0.5_f32;
const KEY_STEPS: f32 = 65535.0_f32;
const MIN_KEY_SPAN: f32 = 1e-6_f32;

// Parallel thresholds (keeps small systems strictly single-threaded with zero pool overhead).
const PARALLEL_QUAD_THRESHOLD: usize = 512;
const QUAD_CHUNK_SIZE: usize = 128;
const PARALLEL_MESH_VERTEX_THRESHOLD: usize = 4096;
const MESH_VERTICES_PER_CHUNK: usize = 1024;
const PARALLEL_TRAIL_MIN_TRAILS: usize = 16;
const PARALLEL_TRAIL_MIN_VERTS: usize = 2048;
const TRAIL_CHUNK_SIZE: usize = 16;

// Measured byte-to-linear LUT (`ParticleSystemRenderer.Streams.cs`, `tests/projects/particlestreams`).
const LINEAR_PARTICLE_COLORS: [u8; 256] = [
    0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 4,
    4, 4, 4, 4, 5, 5, 5, 5, 5, 6, 6, 6, 6, 7, 7, 7, 8, 8, 8, 8, 9, 9, 9, 10, 10, 10, 11, 11, 12,
    12, 12, 13, 13, 14, 14, 14, 15, 15, 16, 16, 17, 17, 17, 18, 18, 19, 19, 20, 21, 21, 22, 22, 23,
    23, 24, 24, 25, 26, 26, 27, 27, 28, 29, 29, 30, 30, 31, 32, 32, 33, 34, 34, 35, 36, 37, 37, 38,
    39, 40, 40, 41, 42, 43, 44, 45, 45, 46, 47, 48, 49, 50, 51, 52, 53, 53, 54, 55, 56, 57, 58, 59,
    60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 75, 76, 77, 78, 79, 80, 82, 83, 84, 85,
    86, 88, 89, 90, 91, 93, 94, 95, 97, 98, 99, 101, 102, 103, 105, 106, 107, 109, 110, 111, 113,
    114, 116, 117, 118, 120, 121, 123, 124, 125, 127, 128, 130, 131, 133, 134, 136, 137, 139, 141,
    142, 144, 145, 147, 149, 150, 152, 154, 156, 157, 159, 161, 163, 164, 166, 168, 170, 171, 173,
    175, 177, 179, 181, 183, 184, 186, 188, 190, 192, 194, 196, 198, 200, 202, 204, 206, 208, 210,
    212, 214, 216, 218, 220, 222, 224, 227, 229, 231, 233, 235, 237, 239, 242, 244, 246, 248, 250,
    253, 255,
];

const QUAD_CORNER_UVS: [[f32; 2]; 4] = [[0.0, 1.0], [1.0, 1.0], [1.0, 0.0], [0.0, 0.0]];

// ---------------------------------------------------------------------------
// FFI structs
// ---------------------------------------------------------------------------

/// Mirror of `UnityEngine.GradientColorKey` (20 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeGradientColorKey {
    pub color: [f32; 4],
    pub time: f32,
}

/// Mirror of `UnityEngine.GradientAlphaKey` (8 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeGradientAlphaKey {
    pub alpha: f32,
    pub time: f32,
}

/// Packed `ParticleSystem.MinMaxGradient` referencing slices in flat color/alpha key arrays (72 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeGradient {
    pub color_min: [f32; 4],
    pub color_max: [f32; 4],
    pub max_color_offset: u32,
    pub max_color_count: u32,
    pub max_alpha_offset: u32,
    pub max_alpha_count: u32,
    pub min_color_offset: u32,
    pub min_color_count: u32,
    pub min_alpha_offset: u32,
    pub min_alpha_count: u32,
    pub mode: u8,
    pub max_grad_mode: u8,
    pub min_grad_mode: u8,
    pub max_linear: u8,
    pub min_linear: u8,
    pub _pad: [u8; 3],
}

/// Camera view parameters for particle and trail geometry (80 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeParticleView {
    pub position: [f32; 3],
    pub orthographic: u32,
    pub right: [f32; 3],
    pub orthographic_size: f32,
    pub up: [f32; 3],
    pub tan_half_fov: f32,
    pub forward: [f32; 3],
    pub aspect: f32,
    pub velocity: [f32; 3],
    pub _pad: u32,
}

/// Full configuration for `build_quads` and `build_meshes`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeParticleBuildConfig {
    pub flags: u32,
    pub render_mode: u8,
    pub sort_mode: u8,
    pub alignment: u8,
    pub sheet_mode: u8,
    pub sheet_anim_type: u8,
    pub sheet_time_mode: u8,
    pub sheet_row_mode: u8,
    pub custom1_mode: u8,
    pub custom2_mode: u8,
    pub custom1_comp_count: u8,
    pub custom2_comp_count: u8,
    pub stream_count: u8,
    pub uv_channel_count: u8,
    pub sheet_uv_channel_mask: u8,
    pub _pad0: [u8; 2],
    pub to_world: [f32; 16],
    pub local_frame: [f32; 16],
    pub emitter_scale: [f32; 3],
    pub min_particle_size: f32,
    pub system_rotation: [f32; 4],
    pub output_rotation: [f32; 4],
    pub pivot: [f32; 3],
    pub max_particle_size: f32,
    pub flip: [f32; 3],
    pub length_scale: f32,
    pub velocity_scale: f32,
    pub camera_velocity_scale: f32,
    pub normal_direction: f32,
    pub renderer_mesh_count: i32,
    pub size_by_speed_range: [f32; 2],
    pub color_by_speed_range: [f32; 2],
    pub sheet_speed_range: [f32; 2],
    pub sheet_tiles_x: i32,
    pub sheet_tiles_y: i32,
    pub sheet_cycle_count: i32,
    pub sheet_row_index: i32,
    pub sheet_fps: f32,
    pub custom_run: u32,
    pub view: NativeParticleView,
}

/// Caller-provided pinned vertex/index/metadata output pointers.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeParticleMeshOutputs {
    pub positions: *mut [f32; 3],
    pub normals: *mut [f32; 3],
    pub tangents: *mut [f32; 4],
    pub colors: *mut [u8; 4],
    pub uvs: [*mut [f32; 4]; 8],
    pub indices: *mut i32,
    pub vertex_capacity: u32,
    pub index_capacity: u32,
    pub particle_first: *mut i32,
    pub particle_first_index: *mut i32,
    pub particle_centres: *mut [f32; 3],
    pub particle_transforms: *mut [f32; 16],
    pub particle_capacity: u32,
    pub _pad: u32,
}

/// Summary returned by native particle/trail mesh builds (32 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeParticleMeshResult {
    pub vertex_count: u32,
    pub index_count: u32,
    pub particle_count: u32,
    pub last_vertex_finite: u32,
    pub center: [f32; 3],
    pub _pad: u32,
}

/// Source mesh descriptor for `build_meshes` (pinned per-mesh arrays).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeSourceMesh {
    pub vertices: *const [f32; 3],
    pub normals: *const [f32; 3],
    pub tangents: *const [f32; 4],
    pub colors: *const [u8; 4],
    pub uvs: [*const [f32; 4]; 4],
    pub uv_lens: [u32; 4],
    pub indices: *const i32,
    pub vertex_count: u32,
    pub normal_count: u32,
    pub tangent_count: u32,
    pub color_count: u32,
    pub index_count: u32,
    pub bounds_size: [f32; 3],
}

/// One trail or ribbon input descriptor referencing flat pinned point/time/width/color buffers.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeTrailInput {
    pub head: [f32; 3],
    pub width: f32,
    pub color: [u8; 4],
    pub lifetime: f32,
    pub head_time: f32,
    pub width_random: f32,
    pub color_random: f32,
    pub point_offset: u32,
    pub point_count: u32,
    pub ribbon_offset: u32,
    pub flags: u32,
}

/// Configuration for `build_trails`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeTrailBuildConfig {
    pub flags: u32,
    pub texture_mode: u8,
    pub stream_count: u8,
    pub uv_channel_count: u8,
    pub _pad0: u8,
    pub to_world: [f32; 16],
    pub trail_time: f64,
    pub uniform_scale: f32,
    pub maximum_size: f32,
    pub texture_scale_x: f32,
    pub _pad1: u32,
    pub view: NativeParticleView,
    pub width_over_trail: NativeCurve,
    pub color_over_trail: NativeGradient,
}

/// C API table for native particle sorting, quad/mesh builders, and trail builders.
#[repr(C)]
pub struct ParticleMeshApi {
    pub version: u32,
    pub build_config_size: u32,
    pub outputs_size: u32,
    pub result_size: u32,
    pub gradient_size: u32,
    pub source_mesh_size: u32,
    pub trail_config_size: u32,
    pub trail_input_size: u32,
    pub sort_particles: extern "C" fn(
        particles: *const NativeParticle,
        count: u32,
        sort_mode: u8,
        to_world: *const f32,
        view: *const NativeParticleView,
        out_order: *mut i32,
        out_order_cap: u32,
    ) -> u32,
    pub build_quads: extern "C" fn(
        particles: *const NativeParticle,
        count: u32,
        config: *const NativeParticleBuildConfig,
        curves: *const NativeCurve,
        curve_count: u32,
        keys: *const NativeKeyframe,
        key_count: u32,
        gradients: *const NativeGradient,
        gradient_count: u32,
        color_keys: *const NativeGradientColorKey,
        color_key_count: u32,
        alpha_keys: *const NativeGradientAlphaKey,
        alpha_key_count: u32,
        sprite_rects: *const [f32; 4],
        sprite_rect_count: u32,
        streams: *const u8,
        custom1: *const [f32; 4],
        custom1_len: u32,
        custom2: *const [f32; 4],
        custom2_len: u32,
        outputs: *const NativeParticleMeshOutputs,
        out_result: *mut NativeParticleMeshResult,
    ) -> u32,
    pub build_meshes: extern "C" fn(
        particles: *const NativeParticle,
        count: u32,
        config: *const NativeParticleBuildConfig,
        curves: *const NativeCurve,
        curve_count: u32,
        keys: *const NativeKeyframe,
        key_count: u32,
        gradients: *const NativeGradient,
        gradient_count: u32,
        color_keys: *const NativeGradientColorKey,
        color_key_count: u32,
        alpha_keys: *const NativeGradientAlphaKey,
        alpha_key_count: u32,
        sprite_rects: *const [f32; 4],
        sprite_rect_count: u32,
        streams: *const u8,
        custom1: *const [f32; 4],
        custom1_len: u32,
        custom2: *const [f32; 4],
        custom2_len: u32,
        source_meshes: *const NativeSourceMesh,
        source_mesh_count: u32,
        outputs: *const NativeParticleMeshOutputs,
        out_result: *mut NativeParticleMeshResult,
    ) -> u32,
    pub build_trails: extern "C" fn(
        trails: *const NativeTrailInput,
        trail_count: u32,
        points: *const [f32; 3],
        point_count: u32,
        times: *const f32,
        time_count: u32,
        ribbon_widths: *const f32,
        ribbon_colors: *const [u8; 4],
        ribbon_elem_count: u32,
        config: *const NativeTrailBuildConfig,
        keys: *const NativeKeyframe,
        key_count: u32,
        color_keys: *const NativeGradientColorKey,
        color_key_count: u32,
        alpha_keys: *const NativeGradientAlphaKey,
        alpha_key_count: u32,
        streams: *const u8,
        outputs: *const NativeParticleMeshOutputs,
        out_result: *mut NativeParticleMeshResult,
    ) -> u32,
    // Version 2: Retained native staging mesh buffers avoiding C# array round-trips.
    pub buffer_create: extern "C" fn() -> u64,
    pub buffer_destroy: extern "C" fn(id: u64),
    pub build_quads_native: extern "C" fn(
        buffer_id: u64,
        needed_verts: u32,
        needed_indices: u32,
        uv_channel_mask: u8,
        particles: *const NativeParticle,
        count: u32,
        config: *const NativeParticleBuildConfig,
        curves: *const NativeCurve,
        curve_count: u32,
        keys: *const NativeKeyframe,
        key_count: u32,
        gradients: *const NativeGradient,
        gradient_count: u32,
        color_keys: *const NativeGradientColorKey,
        color_key_count: u32,
        alpha_keys: *const NativeGradientAlphaKey,
        alpha_key_count: u32,
        sprite_rects: *const [f32; 4],
        sprite_rect_count: u32,
        streams: *const u8,
        custom1: *const [f32; 4],
        custom1_len: u32,
        custom2: *const [f32; 4],
        custom2_len: u32,
        out_result: *mut NativeParticleMeshResult,
    ) -> u32,
    pub build_meshes_native: extern "C" fn(
        buffer_id: u64,
        needed_verts: u32,
        needed_indices: u32,
        uv_channel_mask: u8,
        particles: *const NativeParticle,
        count: u32,
        config: *const NativeParticleBuildConfig,
        curves: *const NativeCurve,
        curve_count: u32,
        keys: *const NativeKeyframe,
        key_count: u32,
        gradients: *const NativeGradient,
        gradient_count: u32,
        color_keys: *const NativeGradientColorKey,
        color_key_count: u32,
        alpha_keys: *const NativeGradientAlphaKey,
        alpha_key_count: u32,
        sprite_rects: *const [f32; 4],
        sprite_rect_count: u32,
        streams: *const u8,
        custom1: *const [f32; 4],
        custom1_len: u32,
        custom2: *const [f32; 4],
        custom2_len: u32,
        source_meshes: *const NativeSourceMesh,
        source_mesh_count: u32,
        out_result: *mut NativeParticleMeshResult,
    ) -> u32,
    pub build_trails_native: extern "C" fn(
        buffer_id: u64,
        needed_verts: u32,
        needed_indices: u32,
        uv_channel_mask: u8,
        trails: *const NativeTrailInput,
        trail_count: u32,
        points: *const [f32; 3],
        point_count: u32,
        times: *const f32,
        time_count: u32,
        ribbon_widths: *const f32,
        ribbon_colors: *const [u8; 4],
        ribbon_elem_count: u32,
        config: *const NativeTrailBuildConfig,
        keys: *const NativeKeyframe,
        key_count: u32,
        color_keys: *const NativeGradientColorKey,
        color_key_count: u32,
        alpha_keys: *const NativeGradientAlphaKey,
        alpha_key_count: u32,
        streams: *const u8,
        out_result: *mut NativeParticleMeshResult,
    ) -> u32,
    pub reset_buffers: extern "C" fn(),
}

static PARTICLE_MESH_API: ParticleMeshApi = ParticleMeshApi {
    version: PARTICLE_MESH_API_VERSION,
    build_config_size: std::mem::size_of::<NativeParticleBuildConfig>() as u32,
    outputs_size: std::mem::size_of::<NativeParticleMeshOutputs>() as u32,
    result_size: std::mem::size_of::<NativeParticleMeshResult>() as u32,
    gradient_size: std::mem::size_of::<NativeGradient>() as u32,
    source_mesh_size: std::mem::size_of::<NativeSourceMesh>() as u32,
    trail_config_size: std::mem::size_of::<NativeTrailBuildConfig>() as u32,
    trail_input_size: std::mem::size_of::<NativeTrailInput>() as u32,
    sort_particles: ffi_sort_particles,
    build_quads: ffi_build_quads,
    build_meshes: ffi_build_meshes,
    build_trails: ffi_build_trails,
    buffer_create: ffi_buffer_create,
    buffer_destroy: ffi_buffer_destroy,
    build_quads_native: ffi_build_quads_native,
    build_meshes_native: ffi_build_meshes_native,
    build_trails_native: ffi_build_trails_native,
    reset_buffers: ffi_reset_buffers,
};

pub fn api() -> &'static ParticleMeshApi {
    &PARTICLE_MESH_API
}

// ---------------------------------------------------------------------------
// Thread-local reusable scratch storage (zero per-frame allocations)
// ---------------------------------------------------------------------------

struct MeshScratch {
    order: Vec<i32>,
    sort_keys: Vec<u64>,
    mesh_vert_offsets: Vec<u32>,
    mesh_idx_offsets: Vec<u32>,
    mesh_picks: Vec<u32>,
    trail_points: Vec<[f32; 3]>,
    trail_widths: Vec<f32>,
    trail_colors: Vec<[u8; 4]>,
    trail_distances: Vec<f32>,
    trail_sides: Vec<[f32; 3]>,
}

impl MeshScratch {
    fn new() -> Self {
        Self {
            order: Vec::new(),
            sort_keys: Vec::new(),
            mesh_vert_offsets: Vec::new(),
            mesh_idx_offsets: Vec::new(),
            mesh_picks: Vec::new(),
            trail_points: Vec::new(),
            trail_widths: Vec::new(),
            trail_colors: Vec::new(),
            trail_distances: Vec::new(),
            trail_sides: Vec::new(),
        }
    }
}

#[derive(Default)]
struct TrailParallelScratch {
    v_offsets: Vec<usize>,
    i_offsets: Vec<usize>,
    chunk_bounds: Vec<([f32; 3], [f32; 3])>,
}

thread_local! {
    static SCRATCH: RefCell<MeshScratch> = RefCell::new(MeshScratch::new());
    /// Calling-thread scratch for parallel trail fan-out; never borrowed by worker closures.
    static TRAIL_PARALLEL_SCRATCH: RefCell<TrailParallelScratch> =
        RefCell::new(TrailParallelScratch::default());
}

// ---------------------------------------------------------------------------
// Math & Unity parity helpers
// ---------------------------------------------------------------------------

#[inline(always)]
fn dot3(a: [f32; 3], b: [f32; 3]) -> f32 {
    a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
}

#[inline(always)]
fn cross3(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]
}

#[inline(always)]
fn vec3_neg(a: [f32; 3]) -> [f32; 3] {
    [-a[0], -a[1], -a[2]]
}

#[inline(always)]
fn vec3_min(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0].min(b[0]), a[1].min(b[1]), a[2].min(b[2])]
}

#[inline(always)]
fn vec3_max(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0].max(b[0]), a[1].max(b[1]), a[2].max(b[2])]
}

#[inline(always)]
fn vec3_lerp_unclamped(a: [f32; 3], b: [f32; 3], t: f32) -> [f32; 3] {
    [
        a[0] + (b[0] - a[0]) * t,
        a[1] + (b[1] - a[1]) * t,
        a[2] + (b[2] - a[2]) * t,
    ]
}

#[inline(always)]
fn vec3_is_finite(v: [f32; 3]) -> bool {
    v[0].is_finite() && v[1].is_finite() && v[2].is_finite()
}

#[inline(always)]
fn safe_normalize(v: [f32; 3]) -> [f32; 3] {
    let sqr = vec3_sqr_mag(v);
    if sqr > 1e-30_f32 && sqr.is_finite() {
        let len = sqr.sqrt();
        [v[0] / len, v[1] / len, v[2] / len]
    } else {
        [0.0, 0.0, 0.0]
    }
}

/// Column-major `Matrix4x4.MultiplyPoint3x4`.
#[inline(always)]
fn mat_mul_point3x4(m: &[f32; 16], p: [f32; 3]) -> [f32; 3] {
    [
        m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12],
        m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13],
        m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14],
    ]
}

/// Column-major `Matrix4x4.MultiplyVector` (upper 3x3).
#[inline(always)]
fn mat_mul_vec(m: &[f32; 16], v: [f32; 3]) -> [f32; 3] {
    [
        m[0] * v[0] + m[4] * v[1] + m[8] * v[2],
        m[1] * v[0] + m[5] * v[1] + m[9] * v[2],
        m[2] * v[0] + m[6] * v[1] + m[10] * v[2],
    ]
}

#[inline(always)]
fn mat_mul_4x4(a: &[f32; 16], b: &[f32; 16]) -> [f32; 16] {
    let mut r = [0.0_f32; 16];
    for col in 0..4 {
        let b0 = b[col * 4];
        let b1 = b[col * 4 + 1];
        let b2 = b[col * 4 + 2];
        let b3 = b[col * 4 + 3];
        r[col * 4] = a[0] * b0 + a[4] * b1 + a[8] * b2 + a[12] * b3;
        r[col * 4 + 1] = a[1] * b0 + a[5] * b1 + a[9] * b2 + a[13] * b3;
        r[col * 4 + 2] = a[2] * b0 + a[6] * b1 + a[10] * b2 + a[14] * b3;
        r[col * 4 + 3] = a[3] * b0 + a[7] * b1 + a[11] * b2 + a[15] * b3;
    }
    r
}

#[inline(always)]
fn mat_from_quat(q: [f32; 4]) -> [f32; 16] {
    let x = q[0] * 2.0_f32;
    let y = q[1] * 2.0_f32;
    let z = q[2] * 2.0_f32;
    let xx = q[0] * x;
    let yy = q[1] * y;
    let zz = q[2] * z;
    let xy = q[0] * y;
    let xz = q[0] * z;
    let yz = q[1] * z;
    let wx = q[3] * x;
    let wy = q[3] * y;
    let wz = q[3] * z;
    [
        1.0 - (yy + zz),
        xy + wz,
        xz - wy,
        0.0,
        xy - wz,
        1.0 - (xx + zz),
        yz + wx,
        0.0,
        xz + wy,
        yz - wx,
        1.0 - (xx + yy),
        0.0,
        0.0,
        0.0,
        0.0,
        1.0,
    ]
}

#[inline(always)]
fn mat_scale(s: [f32; 3]) -> [f32; 16] {
    [
        s[0], 0.0, 0.0, 0.0, 0.0, s[1], 0.0, 0.0, 0.0, 0.0, s[2], 0.0, 0.0, 0.0, 0.0, 1.0,
    ]
}

#[inline(always)]
fn quat_mul(lhs: [f32; 4], rhs: [f32; 4]) -> [f32; 4] {
    [
        lhs[3] * rhs[0] + lhs[0] * rhs[3] + lhs[1] * rhs[2] - lhs[2] * rhs[1],
        lhs[3] * rhs[1] + lhs[1] * rhs[3] + lhs[2] * rhs[0] - lhs[0] * rhs[2],
        lhs[3] * rhs[2] + lhs[2] * rhs[3] + lhs[0] * rhs[1] - lhs[1] * rhs[0],
        lhs[3] * rhs[3] - lhs[0] * rhs[0] - lhs[1] * rhs[1] - lhs[2] * rhs[2],
    ]
}

#[inline(always)]
fn quat_inverse(q: [f32; 4]) -> [f32; 4] {
    let len_sq = q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3];
    if len_sq > 0.0 {
        let inv = 1.0 / len_sq;
        [-q[0] * inv, -q[1] * inv, -q[2] * inv, q[3] * inv]
    } else {
        [0.0, 0.0, 0.0, 1.0]
    }
}

/// Exact mirror of `QuaternionMath.AngleAxis(float degrees, Vector3 axis)`.
#[inline]
fn quat_angle_axis(degrees: f32, axis: [f32; 3]) -> [f32; 4] {
    let mag = vec3_mag(axis);
    if mag <= 1e-5_f32 {
        return [0.0, 0.0, 0.0, 1.0];
    }
    let half = (degrees * DEG_TO_RAD) as f64 * 0.5;
    let s = (half.sin() as f32) / mag;
    [axis[0] * s, axis[1] * s, axis[2] * s, half.cos() as f32]
}

/// Exact mirror of `RotationMatrix.ToQuaternion` for 3x3 column-major matrix.
fn rot_mat3_to_quat(m: &[f32; 9]) -> [f32; 4] {
    // m[col * 3 + row]: m00=m[0], m10=m[1], m20=m[2], m01=m[3], m11=m[4], m21=m[5], m02=m[6], m12=m[7], m22=m[8]
    let trace = m[0] + m[4] + m[8];
    let (qx, qy, qz, qw);
    if trace > 0.0 {
        let root = (trace + 1.0).sqrt();
        qw = 0.5 * root;
        let inv = 0.5 / root;
        qx = (m[5] - m[7]) * inv;
        qy = (m[6] - m[2]) * inv;
        qz = (m[1] - m[3]) * inv;
    } else {
        let mut i = 0usize;
        if m[4] > m[0] {
            i = 1;
        }
        if m[8] > m[i * 3 + i] {
            i = 2;
        }
        const NEXT: [usize; 3] = [1, 2, 0];
        let j = NEXT[i];
        let k = NEXT[j];
        let root = (m[i * 3 + i] - m[j * 3 + j] - m[k * 3 + k] + 1.0).sqrt();
        let mut q = [0.0_f32; 4];
        q[i] = 0.5 * root;
        let inv = 0.5 / root;
        q[3] = (m[j * 3 + k] - m[k * 3 + j]) * inv;
        q[j] = (m[i * 3 + j] + m[j * 3 + i]) * inv;
        q[k] = (m[i * 3 + k] + m[k * 3 + i]) * inv;
        qx = q[0];
        qy = q[1];
        qz = q[2];
        qw = q[3];
    }
    let len = (qx * qx + qy * qy + qz * qz + qw * qw).sqrt();
    if len > 0.0 {
        [qx / len, qy / len, qz / len, qw / len]
    } else {
        [0.0, 0.0, 0.0, 1.0]
    }
}

/// Exact mirror of `Quaternion.FromToRotation` (`RotationMatrix.FromTo`).
fn quat_from_to(from_dir: [f32; 3], to_dir: [f32; 3]) -> [f32; 4] {
    let fl =
        (from_dir[0] * from_dir[0] + from_dir[1] * from_dir[1] + from_dir[2] * from_dir[2]).sqrt();
    let tl = (to_dir[0] * to_dir[0] + to_dir[1] * to_dir[1] + to_dir[2] * to_dir[2]).sqrt();
    if fl < 1e-5_f32 || tl < 1e-5_f32 {
        return [0.0, 0.0, 0.0, 1.0];
    }
    let from = [from_dir[0] / fl, from_dir[1] / fl, from_dir[2] / fl];
    let to = [to_dir[0] / tl, to_dir[1] / tl, to_dir[2] / tl];
    const PARALLEL: f64 = 1.0 - (1e-6_f32 as f64);
    let e = from[0] * to[0] + from[1] * to[1] + from[2] * to[2];
    if (e as f64) > PARALLEL {
        return [0.0, 0.0, 0.0, 1.0];
    }
    let mut m = [0.0_f32; 9];
    if (e as f64) < -PARALLEL {
        let (mut lx, mut ly, mut lz) = (0.0_f32, from[2], -from[1]);
        if from[2] * from[2] + from[1] * from[1] < 1e-6_f32 {
            lx = -from[2];
            ly = 0.0;
            lz = from[0];
        }
        let k = 1.0 / (lx * lx + ly * ly + lz * lz).sqrt();
        lx *= k;
        ly *= k;
        lz *= k;
        let ux = from[2] * ly - from[1] * lz;
        let uy = from[0] * lz - from[2] * lx;
        let uz = from[1] * lx - from[0] * ly;
        m[0] = ux * ux - from[0] * from[0] - lx * lx;
        m[1] = ux * uy - from[0] * from[1] - lx * ly;
        m[3] = m[1];
        m[2] = ux * uz - from[0] * from[2] - lx * lz;
        m[6] = m[2];
        m[4] = uy * uy - from[1] * from[1] - ly * ly;
        m[5] = uy * uz - from[2] * from[1] - ly * lz;
        m[7] = m[5];
        m[8] = uz * uz - from[2] * from[2] - lz * lz;
        return rot_mat3_to_quat(&m);
    }
    let vx = from[1] * to[2] - from[2] * to[1];
    let vy = from[2] * to[0] - to[2] * from[0];
    let vz = to[1] * from[0] - from[1] * to[0];
    let h = (1.0 - e) / (vx * vx + vy * vy + vz * vz);
    let hvx = vx * h;
    let hvz = vz * h;
    let hvxy = vy * hvx;
    let hvxz = vz * hvx;
    let hvyz = vy * hvz;
    m[0] = e + vx * hvx;
    m[1] = vz + hvxy;
    m[2] = hvxz - vy;
    m[3] = hvxy - vz;
    m[4] = e + vy * (vy * h);
    m[5] = vx + hvyz;
    m[6] = vy + hvxz;
    m[7] = hvyz - vx;
    m[8] = e + vz * hvz;
    rot_mat3_to_quat(&m)
}

/// Exact mirror of `QuaternionMath.LookRotation(Vector3 forward, Vector3 upwards)`.
fn quat_look_rotation(forward: [f32; 3], upwards: [f32; 3]) -> [f32; 4] {
    let mut fx = forward[0] as f64;
    let mut fy = forward[1] as f64;
    let mut fz = forward[2] as f64;
    let f_mag = (fx * fx + fy * fy + fz * fz).sqrt();
    if f_mag <= 1e-5_f64 {
        return [0.0, 0.0, 0.0, 1.0];
    }
    fx /= f_mag;
    fy /= f_mag;
    fz /= f_mag;
    let mut rx = upwards[1] as f64 * fz - upwards[2] as f64 * fy;
    let mut ry = upwards[2] as f64 * fx - upwards[0] as f64 * fz;
    let mut rz = upwards[0] as f64 * fy - upwards[1] as f64 * fx;
    let r_mag = (rx * rx + ry * ry + rz * rz).sqrt();
    let up_mag = (upwards[0] as f64 * upwards[0] as f64
        + upwards[1] as f64 * upwards[1] as f64
        + upwards[2] as f64 * upwards[2] as f64)
        .sqrt();
    if r_mag <= 1e-5_f64 * up_mag.max(1.0) {
        return quat_from_to([0.0, 0.0, 1.0], [fx as f32, fy as f32, fz as f32]);
    }
    rx /= r_mag;
    ry /= r_mag;
    rz /= r_mag;
    let ux = fy * rz - fz * ry;
    let uy = fz * rx - fx * rz;
    let uz = fx * ry - fy * rx;
    let (m00, m01, m02) = (rx, ux, fx);
    let (m10, m11, m12) = (ry, uy, fy);
    let (m20, m21, m22) = (rz, uz, fz);
    let trace = m00 + m11 + m22;
    let (qx, qy, qz, qw);
    if trace > 0.0 {
        let mut s = (trace + 1.0).sqrt();
        qw = 0.5 * s;
        s = 0.5 / s;
        qx = (m21 - m12) * s;
        qy = (m02 - m20) * s;
        qz = (m10 - m01) * s;
    } else if if m11 > m00 { m22 > m11 } else { m22 > m00 } {
        let mut s = (m22 - m00 - m11 + 1.0).sqrt();
        qz = 0.5 * s;
        s = 0.5 / s;
        qw = (m10 - m01) * s;
        qx = (m02 + m20) * s;
        qy = (m12 + m21) * s;
    } else if m11 > m00 {
        let mut s = (m11 - m22 - m00 + 1.0).sqrt();
        qy = 0.5 * s;
        s = 0.5 / s;
        qw = (m02 - m20) * s;
        qz = (m21 + m12) * s;
        qx = (m01 + m10) * s;
    } else {
        let mut s = (m00 - m11 - m22 + 1.0).sqrt();
        qx = 0.5 * s;
        s = 0.5 / s;
        qw = (m21 - m12) * s;
        qy = (m10 + m01) * s;
        qz = (m20 + m02) * s;
    }
    let n = (qx * qx + qy * qy + qz * qz + qw * qw).sqrt();
    [
        (qx / n) as f32,
        (qy / n) as f32,
        (qz / n) as f32,
        (qw / n) as f32,
    ]
}

#[inline(always)]
fn module_value(seed: u32, salt: u32) -> f32 {
    let mut rng = UnityRng::from_seed(seed.wrapping_add(salt));
    rng.next_value()
}

#[inline(always)]
fn module_word(seed: u32, salt: u32) -> u32 {
    let mut rng = UnityRng::from_seed(seed.wrapping_add(salt));
    let _ = rng.next_value();
    rng.s3
}

#[inline(always)]
fn unmeasured_hash(mut x: u32) -> u32 {
    x ^= x >> 16;
    x = x.wrapping_mul(0x7feb_352d);
    x ^= x >> 15;
    x = x.wrapping_mul(0x846c_a68b);
    x ^= x >> 16;
    x
}

#[inline(always)]
fn unmeasured_random_value(seed: u32, salt: u32) -> f32 {
    let h = unmeasured_hash(
        seed ^ unmeasured_hash(salt.wrapping_mul(0x9e37_79b9).wrapping_add(0x632b_e5ab)),
    );
    ((h >> 8) as f32) * (1.0_f32 / 16_777_216.0_f32)
}

#[inline(always)]
fn particle_age01(p: &NativeParticle) -> f32 {
    if (p.flags & FLAG_AGE_INITIALIZED) != 0 {
        clamp01(p.age_percent * 0.01_f32)
    } else if p.start_lifetime > 0.0 {
        clamp01(1.0 - p.lifetime / p.start_lifetime)
    } else {
        1.0
    }
}

#[inline(always)]
fn mesh_index_of(p: &NativeParticle, mesh_count: i32) -> i32 {
    if (p.flags & FLAG_MESH_INDEX_SET) != 0 {
        p.mesh_index
    } else if mesh_count <= 1 {
        0
    } else {
        (module_word(p.random_seed, MESH_INDEX_SALT) % (mesh_count as u32)) as i32
    }
}

// ---------------------------------------------------------------------------
// Color & Gradient evaluation (exact mirror of Gradient.cs & ParticleColors.cs)
// ---------------------------------------------------------------------------

#[inline(always)]
fn color_to_byte(v: f32) -> u8 {
    (clamp01(v) * 255.0_f32 + 0.5_f32) as u8
}

#[inline(always)]
fn color_to_bytes(c: [f32; 4]) -> [u8; 4] {
    [
        color_to_byte(c[0]),
        color_to_byte(c[1]),
        color_to_byte(c[2]),
        color_to_byte(c[3]),
    ]
}

#[inline(always)]
fn color32_from_color_round_even(c: [f32; 4]) -> [u8; 4] {
    [
        (clamp01(c[0]) * 255.0_f32).round_ties_even() as u8,
        (clamp01(c[1]) * 255.0_f32).round_ties_even() as u8,
        (clamp01(c[2]) * 255.0_f32).round_ties_even() as u8,
        (clamp01(c[3]) * 255.0_f32).round_ties_even() as u8,
    ]
}

#[inline(always)]
fn modulate_color32(c: [u8; 4], factor: [u8; 4]) -> [u8; 4] {
    [
        (((c[0] as u32) * (factor[0] as u32 + 1)) >> 8) as u8,
        (((c[1] as u32) * (factor[1] as u32 + 1)) >> 8) as u8,
        (((c[2] as u32) * (factor[2] as u32 + 1)) >> 8) as u8,
        (((c[3] as u32) * (factor[3] as u32 + 1)) >> 8) as u8,
    ]
}

#[inline(always)]
fn trail_tint(particle: [u8; 4], gradient: [u8; 4]) -> [u8; 4] {
    [
        (((particle[0] as u32 + 1) * (gradient[0] as u32)) >> 8) as u8,
        (((particle[1] as u32 + 1) * (gradient[1] as u32)) >> 8) as u8,
        (((particle[2] as u32 + 1) * (gradient[2] as u32)) >> 8) as u8,
        (((particle[3] as u32 + 1) * (gradient[3] as u32)) >> 8) as u8,
    ]
}

#[inline(always)]
fn lerp_color32_bytes(min: [u8; 4], max: [u8; 4], t: f32) -> [u8; 4] {
    let s = (clamp01(t) * 255.0_f32) as i32;
    let inv = 256 - s;
    [
        (((min[0] as i32) * inv + (max[0] as i32) * s + 128) >> 8) as u8,
        (((min[1] as i32) * inv + (max[1] as i32) * s + 128) >> 8) as u8,
        (((min[2] as i32) * inv + (max[2] as i32) * s + 128) >> 8) as u8,
        (((min[3] as i32) * inv + (max[3] as i32) * s + 128) >> 8) as u8,
    ]
}

#[inline(always)]
fn linear_particle_color(c: [u8; 4]) -> [u8; 4] {
    [
        LINEAR_PARTICLE_COLORS[c[0] as usize],
        LINEAR_PARTICLE_COLORS[c[1] as usize],
        LINEAR_PARTICLE_COLORS[c[2] as usize],
        c[3],
    ]
}

#[inline(always)]
fn gamma_to_linear_space(value: f32) -> f32 {
    if value <= 0.04045_f32 {
        value / 12.92_f32
    } else if value < 1.0_f32 {
        ((value + 0.055_f32) / 1.055_f32).powf(2.4_f32)
    } else if value == 1.0_f32 {
        1.0_f32
    } else {
        value.powf(2.2_f32)
    }
}

/// Bit-exact 256-entry LUT for `gamma_to_linear_space(b as f32 / 255.0_f32)`, avoiding three
/// `powf` calls per trail vertex in linear color space.
#[inline(always)]
fn gamma_u8_to_linear(b: u8) -> f32 {
    static LUT: OnceLock<[f32; 256]> = OnceLock::new();
    let table =
        LUT.get_or_init(|| std::array::from_fn(|i| gamma_to_linear_space(i as f32 / 255.0_f32)));
    table[b as usize]
}

#[inline(always)]
fn grad_srgb_to_linear(c: f32) -> f32 {
    let c = c.max(0.0_f32);
    if c < 0.04045_f32 {
        c * 0.0773993805_f32
    } else if c < 1.0_f32 {
        ((c + 0.055_f32) * 0.947867334_f32).powf(2.4_f32)
    } else {
        c.powf(2.2_f32)
    }
}

#[inline(always)]
fn grad_linear_to_srgb(x: f32) -> f32 {
    let x = x.max(0.0_f32);
    if x > 1.0_f32 {
        return x.powf(0.454545468_f32);
    }
    let srgb = if x <= 0.0031308_f32 {
        x * 12.92_f32
    } else {
        1.055_f32 * x.powf(0.416666687_f32) - 0.055_f32
    };
    (srgb * 255.0_f32 + 0.5_f32).floor() / 255.0_f32
}

#[inline]
fn cube_root_lms(c: [f32; 4], linear: bool) -> [f32; 3] {
    let r = if linear {
        c[0]
    } else {
        grad_srgb_to_linear(c[0])
    };
    let g = if linear {
        c[1]
    } else {
        grad_srgb_to_linear(c[1])
    };
    let b = if linear {
        c[2]
    } else {
        grad_srgb_to_linear(c[2])
    };
    let l = g * 0.536332548_f32 + b * 0.0514459945_f32 + r * 0.412221462_f32;
    let m = g * 0.680699527_f32 + b * 0.10739696_f32 + r * 0.211903498_f32;
    let s = g * 0.28171885_f32 + b * 0.629978716_f32 + r * 0.0883024633_f32;
    [l.cbrt(), m.cbrt(), s.cbrt()]
}

fn perceptual_lerp(a: [f32; 4], b: [f32; 4], t: f32, linear_keys: bool) -> [f32; 4] {
    let la = cube_root_lms(a, linear_keys);
    let lb = cube_root_lms(b, linear_keys);
    let l = la[0] + (lb[0] - la[0]) * t;
    let m = la[1] + (lb[1] - la[1]) * t;
    let s = la[2] + (lb[2] - la[2]) * t;
    let l3 = l * l * l;
    let m3 = m * m * m;
    let s3 = s * s * s;
    let r = s3 * 0.230969936_f32 + m3 * -3.3077116_f32 + l3 * 4.0767417_f32;
    let g = s3 * -0.341319382_f32 + m3 * 2.60975742_f32 + l3 * -1.26843798_f32;
    let bl = s3 * 1.70761466_f32 + m3 * -0.703418612_f32 + l3 * -0.00419608643_f32;
    if linear_keys {
        [r, g, bl, 1.0]
    } else {
        [
            grad_linear_to_srgb(r),
            grad_linear_to_srgb(g),
            grad_linear_to_srgb(bl),
            1.0,
        ]
    }
}

#[inline(always)]
fn key_step(time: f32) -> f32 {
    ((clamp01(time) * KEY_STEPS + 0.5_f32) as i32) as f32
}

#[inline(always)]
fn grad_step(time: f32, first: f32, last: f32) -> f32 {
    let v = time * KEY_STEPS;
    if v.is_nan() {
        return f32::NAN;
    }
    let v = if v < first { first } else { v };
    if v > last { last } else { v }
}

#[inline(always)]
fn grad_fraction(step: f32, from: f32, to: f32) -> f32 {
    let a = key_step(from);
    let b = key_step(to);
    ((step - a) / (b - a).max(MIN_KEY_SPAN)).min(1.0_f32)
}

fn eval_single_gradient(
    grad_mode: u8,
    linear_keys: bool,
    color_keys: &[NativeGradientColorKey],
    alpha_keys: &[NativeGradientAlphaKey],
    time: f32,
) -> [f32; 4] {
    let mut rgb = if color_keys.is_empty() {
        [1.0_f32, 1.0, 1.0, 1.0]
    } else {
        let last = color_keys.len() - 1;
        let (k0, k1, t) = if time <= color_keys[0].time || time >= color_keys[last].time {
            let k = if time <= color_keys[0].time {
                color_keys[0]
            } else {
                color_keys[last]
            };
            (k, k, 0.0_f32)
        } else if last == 1 {
            let k0 = color_keys[0];
            let k1 = color_keys[1];
            if grad_mode == GRAD_INTERP_FIXED {
                (k1, k1, -1.0_f32)
            } else if !time.is_nan()
                && grad_mode != GRAD_INTERP_PERCEPTUAL
                && k0.color[0] == k1.color[0]
                && k0.color[1] == k1.color[1]
                && k0.color[2] == k1.color[2]
                && k0.color[0].is_finite()
                && k0.color[1].is_finite()
                && k0.color[2].is_finite()
            {
                // Alpha-only fade gradients share constant finite RGB across both endpoints.
                (k0, k0, -1.0_f32)
            } else {
                let s0 = key_step(k0.time);
                let s1 = key_step(k1.time);
                let step = grad_step(time, s0, s1);
                let frac = ((step - s0) / (s1 - s0).max(MIN_KEY_SPAN)).min(1.0_f32);
                (k0, k1, frac)
            }
        } else {
            let s0 = key_step(color_keys[0].time);
            let s_last = key_step(color_keys[last].time);
            let step = grad_step(time, s0, s_last);
            let mut i = 1usize;
            while i < last && key_step(color_keys[i].time) < step {
                i += 1;
            }
            let k0 = color_keys[i - 1];
            let k1 = color_keys[i];
            if grad_mode == GRAD_INTERP_FIXED {
                (k1, k1, -1.0_f32)
            } else {
                (k0, k1, grad_fraction(step, k0.time, k1.time))
            }
        };
        if t < 0.0 {
            k1.color
        } else if grad_mode == GRAD_INTERP_PERCEPTUAL {
            perceptual_lerp(k0.color, k1.color, t, linear_keys)
        } else {
            [
                k0.color[0] + (k1.color[0] - k0.color[0]) * t,
                k0.color[1] + (k1.color[1] - k0.color[1]) * t,
                k0.color[2] + (k1.color[2] - k0.color[2]) * t,
                k0.color[3] + (k1.color[3] - k0.color[3]) * t,
            ]
        }
    };

    let alpha = if alpha_keys.is_empty() {
        1.0_f32
    } else if time <= alpha_keys[0].time {
        alpha_keys[0].alpha
    } else {
        let last = alpha_keys.len() - 1;
        if time >= alpha_keys[last].time {
            alpha_keys[last].alpha
        } else if last == 1 {
            let k0 = alpha_keys[0];
            let k1 = alpha_keys[1];
            if grad_mode == GRAD_INTERP_FIXED {
                k1.alpha
            } else if !time.is_nan() && k0.alpha == k1.alpha && k0.alpha.is_finite() {
                k0.alpha
            } else {
                let s0 = key_step(k0.time);
                let s1 = key_step(k1.time);
                let step = grad_step(time, s0, s1);
                let frac = ((step - s0) / (s1 - s0).max(MIN_KEY_SPAN)).min(1.0_f32);
                k0.alpha + (k1.alpha - k0.alpha) * frac
            }
        } else {
            let s0 = key_step(alpha_keys[0].time);
            let s_last = key_step(alpha_keys[last].time);
            let step = grad_step(time, s0, s_last);
            let mut i = 1usize;
            while i < last && key_step(alpha_keys[i].time) < step {
                i += 1;
            }
            let k0 = alpha_keys[i - 1];
            let k1 = alpha_keys[i];
            if grad_mode == GRAD_INTERP_FIXED {
                k1.alpha
            } else {
                k0.alpha + (k1.alpha - k0.alpha) * grad_fraction(step, k0.time, k1.time)
            }
        }
    };

    rgb[3] = alpha;
    rgb
}

#[inline]
fn slice_or_empty<T>(slice: &[T], offset: u32, count: u32) -> &[T] {
    if count == 0 {
        return &[];
    }
    let start = offset as usize;
    let end = start.saturating_add(count as usize);
    if end <= slice.len() {
        &slice[start..end]
    } else {
        &[]
    }
}

fn eval_minmax_gradient_float(
    g: &NativeGradient,
    color_keys: &[NativeGradientColorKey],
    alpha_keys: &[NativeGradientAlphaKey],
    time: f32,
    lerp_factor: f32,
) -> [f32; 4] {
    match g.mode {
        GRADIENT_MODE_GRADIENT => {
            let ck = slice_or_empty(color_keys, g.max_color_offset, g.max_color_count);
            let ak = slice_or_empty(alpha_keys, g.max_alpha_offset, g.max_alpha_count);
            eval_single_gradient(g.max_grad_mode, g.max_linear != 0, ck, ak, time)
        }
        GRADIENT_MODE_TWO_COLORS => {
            let t = clamp01(lerp_factor);
            [
                g.color_min[0] + (g.color_max[0] - g.color_min[0]) * t,
                g.color_min[1] + (g.color_max[1] - g.color_min[1]) * t,
                g.color_min[2] + (g.color_max[2] - g.color_min[2]) * t,
                g.color_min[3] + (g.color_max[3] - g.color_min[3]) * t,
            ]
        }
        GRADIENT_MODE_TWO_GRADIENTS => {
            let c0 = eval_single_gradient(
                g.min_grad_mode,
                g.min_linear != 0,
                slice_or_empty(color_keys, g.min_color_offset, g.min_color_count),
                slice_or_empty(alpha_keys, g.min_alpha_offset, g.min_alpha_count),
                time,
            );
            let c1 = eval_single_gradient(
                g.max_grad_mode,
                g.max_linear != 0,
                slice_or_empty(color_keys, g.max_color_offset, g.max_color_count),
                slice_or_empty(alpha_keys, g.max_alpha_offset, g.max_alpha_count),
                time,
            );
            let t = clamp01(lerp_factor);
            [
                c0[0] + (c1[0] - c0[0]) * t,
                c0[1] + (c1[1] - c0[1]) * t,
                c0[2] + (c1[2] - c0[2]) * t,
                c0[3] + (c1[3] - c0[3]) * t,
            ]
        }
        GRADIENT_MODE_RANDOM_COLOR => {
            let ck = slice_or_empty(color_keys, g.max_color_offset, g.max_color_count);
            let ak = slice_or_empty(alpha_keys, g.max_alpha_offset, g.max_alpha_count);
            eval_single_gradient(g.max_grad_mode, g.max_linear != 0, ck, ak, lerp_factor)
        }
        _ => g.color_max,
    }
}

fn eval_minmax_gradient_particle(
    g: &NativeGradient,
    color_keys: &[NativeGradientColorKey],
    alpha_keys: &[NativeGradientAlphaKey],
    time: f32,
    lerp_factor: f32,
) -> [u8; 4] {
    match g.mode {
        GRADIENT_MODE_GRADIENT => {
            let ck = slice_or_empty(color_keys, g.max_color_offset, g.max_color_count);
            let ak = slice_or_empty(alpha_keys, g.max_alpha_offset, g.max_alpha_count);
            color_to_bytes(eval_single_gradient(
                g.max_grad_mode,
                g.max_linear != 0,
                ck,
                ak,
                time,
            ))
        }
        GRADIENT_MODE_TWO_COLORS => {
            let t = clamp01(lerp_factor);
            color_to_bytes([
                g.color_min[0] + (g.color_max[0] - g.color_min[0]) * t,
                g.color_min[1] + (g.color_max[1] - g.color_min[1]) * t,
                g.color_min[2] + (g.color_max[2] - g.color_min[2]) * t,
                g.color_min[3] + (g.color_max[3] - g.color_min[3]) * t,
            ])
        }
        GRADIENT_MODE_TWO_GRADIENTS => {
            let b0 = color_to_bytes(eval_single_gradient(
                g.min_grad_mode,
                g.min_linear != 0,
                slice_or_empty(color_keys, g.min_color_offset, g.min_color_count),
                slice_or_empty(alpha_keys, g.min_alpha_offset, g.min_alpha_count),
                time,
            ));
            let b1 = color_to_bytes(eval_single_gradient(
                g.max_grad_mode,
                g.max_linear != 0,
                slice_or_empty(color_keys, g.max_color_offset, g.max_color_count),
                slice_or_empty(alpha_keys, g.max_alpha_offset, g.max_alpha_count),
                time,
            ));
            lerp_color32_bytes(b0, b1, lerp_factor)
        }
        GRADIENT_MODE_RANDOM_COLOR => {
            let ck = slice_or_empty(color_keys, g.max_color_offset, g.max_color_count);
            let ak = slice_or_empty(alpha_keys, g.max_alpha_offset, g.max_alpha_count);
            color_to_bytes(eval_single_gradient(
                g.max_grad_mode,
                g.max_linear != 0,
                ck,
                ak,
                lerp_factor,
            ))
        }
        _ => color_to_bytes(g.color_max),
    }
}

// ---------------------------------------------------------------------------
// Per-particle evaluation: size, color, texture sheet, custom data, flip
// ---------------------------------------------------------------------------

struct BuildContext<'a> {
    cfg: &'a NativeParticleBuildConfig,
    curves: &'a [NativeCurve],
    keys: &'a [NativeKeyframe],
    gradients: &'a [NativeGradient],
    color_keys: &'a [NativeGradientColorKey],
    alpha_keys: &'a [NativeGradientAlphaKey],
    sprite_rects: &'a [[f32; 4]],
    streams: &'a [u8],
    custom1: &'a [[f32; 4]],
    custom2: &'a [[f32; 4]],
}

#[inline]
fn current_size_3d(
    ctx: &BuildContext,
    p: &NativeParticle,
    age: f32,
    total_vel: [f32; 3],
) -> [f32; 3] {
    let flags = ctx.cfg.flags;
    let mut size = if (flags & BUILD_FLAG_STORAGE_3D_SIZE) != 0 {
        p.start_size
    } else {
        [p.start_size[0], p.start_size[0], p.start_size[0]]
    };
    let seed = p.random_seed;
    if (flags & BUILD_FLAG_SIZE_ENABLED) != 0 {
        let r = module_value(seed, SIZE_OVER_LIFETIME_SALT);
        if (flags & BUILD_FLAG_SIZE_SEPARATE_AXES) != 0 {
            let sx = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_X], ctx.keys, age, r);
            let sy = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_Y], ctx.keys, age, r);
            let sz = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_Z], ctx.keys, age, r);
            size = [size[0] * sx, size[1] * sy, size[2] * sz];
        } else {
            let s = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_X], ctx.keys, age, r);
            size = vec3_scale_scalar(size, s);
        }
    }
    if (flags & BUILD_FLAG_SIZE_BY_SPEED_ENABLED) != 0 {
        let range = ctx.cfg.size_by_speed_range;
        let s = inverse_lerp(range[0], range[1], vec3_mag(total_vel));
        let r = module_value(seed, SIZE_BY_SPEED_SALT);
        if (flags & BUILD_FLAG_SIZE_BY_SPEED_SEPARATE_AXES) != 0 {
            let sx = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_BY_SPEED_X], ctx.keys, s, r);
            let sy = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_BY_SPEED_Y], ctx.keys, s, r);
            let sz = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_BY_SPEED_Z], ctx.keys, s, r);
            size = [size[0] * sx, size[1] * sy, size[2] * sz];
        } else {
            let sv = evaluate_curve(&ctx.curves[MESH_CURVE_SIZE_BY_SPEED_X], ctx.keys, s, r);
            size = vec3_scale_scalar(size, sv);
        }
    }
    if (flags & BUILD_FLAG_NOISE_ENABLED) != 0 {
        let amount = 0.5_f32
            * evaluate_curve(
                &ctx.curves[MESH_CURVE_NOISE_SIZE_AMOUNT],
                ctx.keys,
                age,
                module_value(seed, NOISE_SIZE_SALT),
            );
        let n = p.noise_impulse;
        if (flags & BUILD_FLAG_HAS_NON_UNIFORM_SIZES) != 0 {
            size = [
                size[0] * (1.0_f32 + amount * n[0]).max(0.0_f32),
                size[1] * (1.0_f32 + amount * n[1]).max(0.0_f32),
                size[2] * (1.0_f32 + amount * n[2]).max(0.0_f32),
            ];
        } else {
            let f = (1.0_f32 + amount * n[0]).max(0.0_f32);
            size = vec3_scale_scalar(size, f);
        }
    }
    size
}

#[inline]
fn current_color(ctx: &BuildContext, p: &NativeParticle, age: f32, total_vel: [f32; 3]) -> [u8; 4] {
    let flags = ctx.cfg.flags;
    let mut c = p.start_color;
    let seed = p.random_seed;
    if (flags & BUILD_FLAG_COLOR_ENABLED) != 0 {
        let g = eval_minmax_gradient_particle(
            &ctx.gradients[MESH_GRAD_COLOR_OVER_LIFETIME],
            ctx.color_keys,
            ctx.alpha_keys,
            age,
            module_value(seed, COLOR_OVER_LIFETIME_SALT),
        );
        c = modulate_color32(c, g);
    }
    if (flags & BUILD_FLAG_COLOR_BY_SPEED_ENABLED) != 0 {
        let range = ctx.cfg.color_by_speed_range;
        let s = inverse_lerp(range[0], range[1], vec3_mag(total_vel));
        let g = eval_minmax_gradient_particle(
            &ctx.gradients[MESH_GRAD_COLOR_BY_SPEED],
            ctx.color_keys,
            ctx.alpha_keys,
            s,
            module_value(seed, COLOR_BY_SPEED_SALT),
        );
        c = modulate_color32(c, g);
    }
    if (flags & BUILD_FLAG_LINEAR) != 0 {
        c = linear_particle_color(c);
    }
    c
}

/// Evaluates Texture Sheet Animation rectangle `[x, y, width, height]` and `anim_frame`.
#[inline]
fn frame_rect(
    ctx: &BuildContext,
    p: &NativeParticle,
    age: f32,
    total_vel: [f32; 3],
    frame_offset: i32,
) -> ([f32; 4], f32) {
    let cfg = ctx.cfg;
    if (cfg.flags & BUILD_FLAG_SHEET_ENABLED) == 0 {
        return ([0.0, 0.0, 1.0, 1.0], 0.0);
    }
    let seed = p.random_seed;
    let frames = if cfg.sheet_mode == SHEET_MODE_SPRITES {
        (ctx.sprite_rects.len() as i32).max(1)
    } else if cfg.sheet_anim_type == SHEET_ANIM_SINGLE_ROW {
        cfg.sheet_tiles_x.max(1)
    } else {
        (cfg.sheet_tiles_x * cfg.sheet_tiles_y).max(1)
    };

    let phase = match cfg.sheet_time_mode {
        SHEET_TIME_SPEED => {
            let s = inverse_lerp(
                cfg.sheet_speed_range[0],
                cfg.sheet_speed_range[1],
                vec3_mag(total_vel),
            );
            evaluate_curve(
                &ctx.curves[MESH_CURVE_SHEET_FRAME],
                ctx.keys,
                s,
                module_value(seed, SHEET_FRAME_SALT),
            )
        }
        SHEET_TIME_FPS => (p.start_lifetime - p.lifetime) * cfg.sheet_fps / (frames as f32),
        _ => {
            let cycles = cfg.sheet_cycle_count.max(1) as f32;
            let mut t = age * cycles;
            t -= t.floor();
            if age >= 1.0_f32 {
                t = 1.0_f32;
            }
            evaluate_curve(
                &ctx.curves[MESH_CURVE_SHEET_FRAME],
                ctx.keys,
                t,
                module_value(seed, SHEET_FRAME_SALT),
            )
        }
    };

    let mut f = evaluate_curve(
        &ctx.curves[MESH_CURVE_SHEET_START_FRAME],
        ctx.keys,
        age,
        module_value(seed, SHEET_START_FRAME_SALT),
    ) + phase;
    f -= f.floor();
    let anim_frame = f * (frames as f32);
    let base_frame = (anim_frame as i32).min(frames - 1);
    let frame = (base_frame + frame_offset) % frames;

    if cfg.sheet_mode == SHEET_MODE_SPRITES {
        let rect = if (frame as usize) < ctx.sprite_rects.len() {
            ctx.sprite_rects[frame as usize]
        } else {
            [0.0, 0.0, 1.0, 1.0]
        };
        return (rect, anim_frame);
    }

    let tiles_x = cfg.sheet_tiles_x.max(1);
    let tiles_y = cfg.sheet_tiles_y.max(1);
    let (column, row) = if cfg.sheet_anim_type == SHEET_ANIM_SINGLE_ROW {
        let r = match cfg.sheet_row_mode {
            SHEET_ROW_RANDOM => {
                ((module_value(seed, SHEET_ROW_SALT) * (tiles_y as f32)) as i32).min(tiles_y - 1)
            }
            SHEET_ROW_MESH_INDEX => mesh_index_of(p, cfg.renderer_mesh_count) % tiles_y,
            _ => cfg.sheet_row_index.clamp(0, tiles_y - 1),
        };
        (frame, r)
    } else {
        (frame % tiles_x, frame / tiles_x)
    };
    let w = 1.0_f32 / (tiles_x as f32);
    let h = 1.0_f32 / (tiles_y as f32);
    (
        [column as f32 * w, 1.0_f32 - (row + 1) as f32 * h, w, h],
        anim_frame,
    )
}

#[inline]
fn eval_custom_data(
    ctx: &BuildContext,
    p: &NativeParticle,
    particle_index: usize,
    stream: usize,
) -> [f32; 4] {
    let stored = if stream == 0 {
        ctx.custom1.get(particle_index).copied().unwrap_or([0.0; 4])
    } else {
        ctx.custom2.get(particle_index).copied().unwrap_or([0.0; 4])
    };
    let mode = if stream == 0 {
        ctx.cfg.custom1_mode
    } else {
        ctx.cfg.custom2_mode
    };
    if mode == CUSTOM_MODE_DISABLED {
        return stored;
    }
    let seed = p.random_seed;
    let mut age = p.custom_age;
    if mode == CUSTOM_MODE_COLOR {
        if (ctx.cfg.flags & BUILD_FLAG_CUSTOM_START_RUN) != 0 && p.custom_run != ctx.cfg.custom_run
        {
            age = particle_age01(p);
        }
        let grad_idx = if stream == 0 {
            MESH_GRAD_CUSTOM1_COLOR
        } else {
            MESH_GRAD_CUSTOM2_COLOR
        };
        let salt = CUSTOM_COLOR_SALT_BASE.wrapping_sub(stream as u32);
        return eval_minmax_gradient_float(
            &ctx.gradients[grad_idx],
            ctx.color_keys,
            ctx.alpha_keys,
            age,
            module_value(seed, salt),
        );
    }
    let comp_count = (if stream == 0 {
        ctx.cfg.custom1_comp_count
    } else {
        ctx.cfg.custom2_comp_count
    } as usize)
        .min(4);
    let base_curve = if stream == 0 {
        MESH_CURVE_CUSTOM1_BASE
    } else {
        MESH_CURVE_CUSTOM2_BASE
    };
    let mut out = stored;
    for k in 0..comp_count {
        let salt = CUSTOM_VECTOR_SALT_BASE.wrapping_add((stream * 4 + k) as u32);
        out[k] = evaluate_curve(
            &ctx.curves[base_curve + k],
            ctx.keys,
            age,
            module_value(seed, salt),
        );
    }
    out
}

#[inline(always)]
fn eval_flip(cfg: &NativeParticleBuildConfig, seed: u32, is_mesh: bool) -> (bool, bool, bool) {
    let flip = cfg.flip;
    if flip[0] == 0.0 && flip[1] == 0.0 && flip[2] == 0.0 {
        return (false, false, false);
    }
    if (cfg.flags & BUILD_FLAG_MEASURED) != 0 {
        if is_mesh {
            let mut st = UnityRng::from_seed(seed.wrapping_add(MESH_FLIP_SALT));
            let fx = st.next_value();
            let fy = st.next_value();
            let fz = st.next_value();
            (
                flip[0] > 0.0 && fx < flip[0],
                flip[1] > 0.0 && fy < flip[1],
                flip[2] > 0.0 && fz < flip[2],
            )
        } else {
            (
                flip[0] > 0.0 && module_value(seed, BILLBOARD_FLIP_U_SALT) < flip[0],
                flip[1] > 0.0 && module_value(seed, BILLBOARD_FLIP_V_SALT) < flip[1],
                false,
            )
        }
    } else {
        (
            flip[0] > 0.0 && unmeasured_random_value(seed, UNMEASURED_FLIP_U) < flip[0],
            flip[1] > 0.0 && unmeasured_random_value(seed, UNMEASURED_FLIP_V) < flip[1],
            flip[2] > 0.0 && unmeasured_random_value(seed, UNMEASURED_FLIP_W) < flip[2],
        )
    }
}

#[inline(always)]
fn apply_flip_uv(mut rect: [f32; 4], flip_u: bool, flip_v: bool) -> [f32; 4] {
    if flip_u {
        rect[0] += rect[2];
        rect[2] = -rect[2];
    }
    if flip_v {
        rect[1] += rect[3];
        rect[3] = -rect[3];
    }
    rect
}

// ---------------------------------------------------------------------------
// Sorting (`Order`)
// ---------------------------------------------------------------------------

#[inline(always)]
fn float_to_sort_key(f: f32) -> u32 {
    if f.is_nan() {
        return 0;
    }
    let bits = if f == 0.0 { 0u32 } else { f.to_bits() };
    let mask = if (bits & 0x8000_0000) != 0 {
        0xFFFF_FFFF
    } else {
        0x8000_0000
    };
    bits ^ mask
}

fn compute_sort_order(
    particles: &[NativeParticle],
    sort_mode: u8,
    to_world: &[f32; 16],
    view: &NativeParticleView,
    out_order: &mut Vec<i32>,
    sort_keys: &mut Vec<u64>,
) -> usize {
    out_order.clear();
    if sort_mode == SORT_MODE_NONE {
        out_order.reserve(particles.len());
        for (i, p) in particles.iter().enumerate() {
            if (p.flags & FLAG_ORPHAN_TRAIL) == 0 {
                out_order.push(i as i32);
            }
        }
        return out_order.len();
    }

    sort_keys.clear();
    sort_keys.reserve(particles.len());
    let ortho = view.orthographic != 0;
    for (i, p) in particles.iter().enumerate() {
        if (p.flags & FLAG_ORPHAN_TRAIL) != 0 {
            continue;
        }
        let key = match sort_mode {
            SORT_MODE_DISTANCE | SORT_MODE_DISTANCE_REVERSE => {
                let w = mat_mul_point3x4(to_world, p.position);
                let d = vec3_sub(w, view.position);
                let k = if ortho {
                    -dot3(d, view.forward)
                } else {
                    -vec3_sqr_mag(d)
                };
                if sort_mode == SORT_MODE_DISTANCE_REVERSE {
                    -k
                } else {
                    k
                }
            }
            SORT_MODE_DEPTH | SORT_MODE_DEPTH_REVERSE => {
                let w = mat_mul_point3x4(to_world, p.position);
                let d = vec3_sub(w, view.position);
                let k = -dot3(d, view.forward);
                if sort_mode == SORT_MODE_DEPTH_REVERSE {
                    -k
                } else {
                    k
                }
            }
            SORT_MODE_OLDEST_IN_FRONT => particle_age01(p),
            SORT_MODE_YOUNGEST_IN_FRONT => -particle_age01(p),
            _ => i as f32,
        };
        let packed = ((float_to_sort_key(key) as u64) << 32) | (i as u32 as u64);
        sort_keys.push(packed);
    }

    sort_keys.sort_unstable();

    out_order.reserve(sort_keys.len());
    for &packed in sort_keys.iter() {
        out_order.push((packed & 0xFFFF_FFFF) as i32);
    }
    out_order.len()
}

// ---------------------------------------------------------------------------
// Quad & Stretched geometry math
// ---------------------------------------------------------------------------

#[inline]
fn clamp_to_screen_with_factor(
    cfg: &NativeParticleBuildConfig,
    position: [f32; 3],
    size: [f32; 3],
) -> ([f32; 3], f32) {
    let extent = size[0].abs().max(size[1].abs());
    if extent <= 0.0 || !(cfg.min_particle_size > 0.0 || cfg.max_particle_size > 0.0) {
        return (size, 1.0_f32);
    }
    let view = &cfg.view;
    let measured = (cfg.flags & BUILD_FLAG_MEASURED) != 0;
    let height = if view.orthographic != 0 {
        2.0_f32 * view.orthographic_size
    } else {
        let depth = dot3(vec3_sub(position, view.position), view.forward);
        if measured && depth <= 0.0 {
            return (size, 1.0_f32);
        }
        2.0_f32 * depth.max(1e-4_f32) * view.tan_half_fov
    };
    let viewport = if measured {
        height * view.aspect
    } else {
        height
    };
    if viewport <= 0.0 {
        return (size, 1.0_f32);
    }
    let fraction = extent / viewport;
    if cfg.max_particle_size > 0.0 && fraction > cfg.max_particle_size {
        let clamped = vec3_scale_scalar(size, cfg.max_particle_size / fraction);
        let factor = if size[0] != 0.0 {
            clamped[0] / size[0]
        } else if size[1] != 0.0 {
            clamped[1] / size[1]
        } else {
            1.0_f32
        };
        return (clamped, factor);
    }
    if cfg.min_particle_size > 0.0 && fraction < cfg.min_particle_size {
        let clamped = vec3_scale_scalar(size, cfg.min_particle_size / fraction);
        let factor = if size[0] != 0.0 {
            clamped[0] / size[0]
        } else if size[1] != 0.0 {
            clamped[1] / size[1]
        } else {
            1.0_f32
        };
        return (clamped, factor);
    }
    (size, 1.0_f32)
}

#[inline]
fn stretched_width(cfg: &NativeParticleBuildConfig, position: [f32; 3], width: f32) -> f32 {
    let extent = width.abs();
    if extent <= 0.0 || !(cfg.min_particle_size > 0.0 || cfg.max_particle_size > 0.0) {
        return width;
    }
    let view = &cfg.view;
    let measured = (cfg.flags & BUILD_FLAG_MEASURED) != 0;
    let height = if view.orthographic != 0 {
        2.0_f32 * view.orthographic_size
    } else {
        let depth = dot3(vec3_sub(position, view.position), view.forward);
        if measured && depth <= 0.0 {
            return width;
        }
        2.0_f32 * depth.max(1e-4_f32) * view.tan_half_fov
    };
    let viewport = height * view.aspect;
    if !(viewport > 0.0) {
        return width;
    }
    let fraction = extent / viewport;
    if cfg.max_particle_size > 0.0 && fraction > cfg.max_particle_size {
        return width * (cfg.max_particle_size / fraction);
    }
    if cfg.min_particle_size > 0.0 && fraction < cfg.min_particle_size {
        return width * (cfg.min_particle_size / fraction);
    }
    width
}

#[inline]
fn screen_side(stretch: [f32; 3], position: [f32; 3], view: &NativeParticleView) -> [f32; 3] {
    let ux = dot3(stretch, view.right);
    let uy = dot3(stretch, view.up);
    let (sx, sy) = if view.orthographic == 0 {
        let rel = vec3_sub(position, view.position);
        let cx = dot3(rel, view.right);
        let cy = dot3(rel, view.up);
        let cz = dot3(rel, view.forward);
        let uz = dot3(stretch, view.forward);
        (ux * cz - cx * uz, uy * cz - cy * uz)
    } else {
        (ux, uy)
    };
    let side = vec3_sub(
        vec3_scale_scalar(view.right, sy),
        vec3_scale_scalar(view.up, sx),
    );
    let length = vec3_mag(side);
    if length > 1e-12_f32 {
        [side[0] / length, side[1] / length, side[2] / length]
    } else {
        [0.0, 0.0, 0.0]
    }
}

#[inline]
fn stretch_angle(stretch: [f32; 3], right: [f32; 3], up: [f32; 3], scale_y: f32) -> f32 {
    let x = dot3(stretch, right);
    let y = dot3(stretch, up);
    let length = (x * x + y * y).sqrt();
    if !(length > 0.0) {
        return 0.0;
    }
    let from_up = clamp((y / length) * scale_y, -1.0_f32, 1.0_f32).acos();
    if x < 0.0 {
        HALF_PI + from_up
    } else {
        HALF_PI - from_up
    }
}

#[inline(always)]
fn quad_frame(offset0: [f32; 3], offset1: [f32; 3]) -> ([f32; 3], [f32; 3]) {
    let normal = cross3(vec3_normalize(offset0), vec3_normalize(offset1));
    let tangent = vec3_normalize(vec3_sub(offset1, offset0));
    (normal, tangent)
}

#[inline]
fn billboard_axes(
    cfg: &NativeParticleBuildConfig,
    to_camera: [f32; 3],
    world_vel: [f32; 3],
) -> ([f32; 3], [f32; 3]) {
    let view = &cfg.view;
    let measured = (cfg.flags & BUILD_FLAG_MEASURED) != 0;
    match cfg.alignment {
        ALIGN_WORLD => ([1.0, 0.0, 0.0], [0.0, 1.0, 0.0]),
        ALIGN_LOCAL => (
            quat_mul_vec3(cfg.system_rotation, [1.0, 0.0, 0.0]),
            quat_mul_vec3(cfg.system_rotation, [0.0, 1.0, 0.0]),
        ),
        ALIGN_FACING => {
            let f = vec3_neg(to_camera);
            let mut right = cross3(view.up, f);
            if vec3_sqr_mag(right) < 1e-8_f32 {
                right = view.right;
            }
            right = vec3_normalize(right);
            let up = vec3_normalize(cross3(f, right));
            (right, up)
        }
        ALIGN_VELOCITY => {
            if measured {
                const MIN_SQR_LEN: f32 = 1e-30_f32;
                let v_sqr = vec3_sqr_mag(world_vel);
                if !(v_sqr > MIN_SQR_LEN) || !v_sqr.is_finite() {
                    return ([1.0, 0.0, 0.0], [0.0, 1.0, 0.0]);
                }
                let v_len = v_sqr.sqrt();
                let f = [
                    world_vel[0] / v_len,
                    world_vel[1] / v_len,
                    world_vel[2] / v_len,
                ];
                let mut right = cross3([0.0, 0.0, 1.0], f);
                let r_sqr = vec3_sqr_mag(right);
                if r_sqr > MIN_SQR_LEN && r_sqr.is_finite() {
                    let r_len = r_sqr.sqrt();
                    right = [right[0] / r_len, right[1] / r_len, right[2] / r_len];
                } else {
                    right = [1.0, 0.0, 0.0];
                }
                let mut up = cross3(f, right);
                let u_sqr = vec3_sqr_mag(up);
                if u_sqr > MIN_SQR_LEN && u_sqr.is_finite() {
                    let u_len = u_sqr.sqrt();
                    up = [up[0] / u_len, up[1] / u_len, up[2] / u_len];
                }
                (right, up)
            } else if vec3_sqr_mag(world_vel) > 1e-10_f32 {
                let q = quat_look_rotation(world_vel, [0.0, 1.0, 0.0]);
                (
                    quat_mul_vec3(q, [1.0, 0.0, 0.0]),
                    quat_mul_vec3(q, [0.0, 1.0, 0.0]),
                )
            } else {
                (view.right, view.up)
            }
        }
        _ => (view.right, view.up),
    }
}

#[inline]
fn stream_width(stream: u8) -> usize {
    match stream {
        STREAM_POSITION | STREAM_NORMAL | STREAM_TANGENT | STREAM_COLOR => 0,
        STREAM_UV
        | STREAM_UV2
        | STREAM_UV3
        | STREAM_UV4
        | STREAM_SIZE_XY
        | 24 // StableRandomXY
        | 28 // VaryingRandomXY
        | 32 // Custom1XY
        | 36 // Custom2XY
        | STREAM_NOISE_SUM_XY
        | STREAM_NOISE_IMPULSE_XY
        | STREAM_COLOR_PACKED_TWO_FLOATS => 2,
        STREAM_CENTER
        | STREAM_SIZE_XYZ
        | STREAM_ROTATION_3D
        | STREAM_ROTATION_SPEED_3D
        | STREAM_VELOCITY
        | 25 // StableRandomXYZ
        | 29 // VaryingRandomXYZ
        | 33 // Custom1XYZ
        | 37 // Custom2XYZ
        | STREAM_NOISE_SUM_XYZ
        | STREAM_NOISE_IMPULSE_XYZ
        | STREAM_MESH_AXIS_OF_ROTATION
        | STREAM_NEXT_TRAIL_CENTER
        | STREAM_PREV_TRAIL_CENTER => 3,
        26 // StableRandomXYZW
        | STREAM_VARYING_RANDOM_XYZW
        | STREAM_CUSTOM1_XYZW
        | STREAM_CUSTOM2_XYZW => 4,
        _ => 1,
    }
}

#[inline(always)]
fn stream_random(seed: u32) -> f32 {
    let mut rng = UnityRng::from_seed(seed.wrapping_add(STREAM_RANDOM_SALT));
    rng.next_value()
}

/// Writes custom packed UV channels for vertices `[first .. first + local_count)`.
/// Only invoked when `BUILD_FLAG_FAST_DEFAULT_UV` is NOT set!
#[allow(clippy::too_many_arguments)]
unsafe fn write_particle_streams(
    ctx: &BuildContext,
    p: &NativeParticle,
    particle_index: usize,
    first: usize,
    local_count: usize,
    position: [f32; 3],
    stream_size: [f32; 3],
    world_vel: [f32; 3],
    age01: f32,
    anim_frame: f32,
    sheet_uv: [f32; 4],
    next_uv: [f32; 4],
    base_uvs: *const [f32; 4],
    colors: *const [u8; 4],
    fallback_color: [u8; 4],
    source_mesh: Option<&NativeSourceMesh>,
    uv_ptrs: &[*mut [f32; 4]; 8],
) {
    let cfg = ctx.cfg;
    let channels = (cfg.uv_channel_count as usize).min(8);
    if channels == 0 && (cfg.flags & BUILD_FLAG_MESH_UV1) == 0 {
        return;
    }

    let custom1 = if (cfg.flags & BUILD_FLAG_NEED_CUSTOM1) != 0 {
        eval_custom_data(ctx, p, particle_index, 0)
    } else {
        [0.0; 4]
    };
    let custom2 = if (cfg.flags & BUILD_FLAG_NEED_CUSTOM2) != 0 {
        eval_custom_data(ctx, p, particle_index, 1)
    } else {
        [0.0; 4]
    };

    // Precompute all per-particle invariant streams ONCE into `base_packed` and record only the
    // small set of per-vertex varying streams (UV, UV2..4, VertexID, per-vertex packed color) so
    // the inner per-vertex loop avoids switching over all streams or re-packing invariant fields.
    let mut stable_rand_ready = false;
    let mut stable_rand = [0.0_f32; 4];
    let mut varying_rand_ready = false;
    let mut varying_rand = [0.0_f32; 4];
    let mut speed_val = -1.0_f32;
    let mut mesh_idx_val = i32::MIN;
    let anim_blend = anim_frame - anim_frame.floor();
    let inv_start_life = 1.0_f32 / p.start_lifetime;
    let mesh_uv1 = (cfg.flags & BUILD_FLAG_MESH_UV1) != 0;
    let write_ch = if mesh_uv1 { channels.max(2) } else { channels };
    let color_varies = !colors.is_null()
        || source_mesh.is_some_and(|sm| !sm.colors.is_null() && sm.color_count > 0);

    // Cache base uv0 for quad vertices before overwriting uv_ptrs[0] in-place!
    let mut quad_base_uv = [[0.0_f32; 4]; 4];
    let is_quad = source_mesh.is_none() && local_count <= 4;
    if is_quad && !base_uvs.is_null() {
        for local in 0..local_count {
            quad_base_uv[local] = unsafe { *base_uvs.add(local) };
        }
    }

    let mut base_packed = [[0.0_f32; 4]; 8];
    let mut varying = [(0u8, 0u8); 32];
    let mut n_varying = 0usize;
    let mut cursor = 0usize;
    for &stream in ctx.streams {
        let width = stream_width(stream);
        if width == 0 {
            continue;
        }
        let per_vertex = matches!(
            stream,
            STREAM_UV | STREAM_UV2 | STREAM_UV3 | STREAM_UV4 | STREAM_VERTEX_ID
        ) || (stream == STREAM_COLOR_PACKED_TWO_FLOATS && color_varies);
        if per_vertex {
            if cursor < 32 && n_varying < varying.len() {
                varying[n_varying] = (stream, cursor as u8);
                n_varying += 1;
            }
            cursor += width;
            continue;
        }
        let value: [f32; 4] = if (STREAM_STABLE_RANDOM_X..=STREAM_VARYING_RANDOM_XYZW)
            .contains(&stream)
        {
            if stream >= STREAM_VARYING_RANDOM_X {
                if !varying_rand_ready {
                    let seed = p
                        .random_seed
                        .wrapping_add(((age01 * 100.0_f32) * 100_000.0_f32) as u32);
                    for c in 0..4u32 {
                        varying_rand[c as usize] = stream_random(seed.wrapping_add(c));
                    }
                    varying_rand_ready = true;
                }
                varying_rand
            } else {
                if !stable_rand_ready {
                    let seed = p.random_seed;
                    for c in 0..4u32 {
                        stable_rand[c as usize] = stream_random(seed.wrapping_add(c));
                    }
                    stable_rand_ready = true;
                }
                stable_rand
            }
        } else if (STREAM_CUSTOM1_X..=STREAM_CUSTOM1_XYZW).contains(&stream) {
            custom1
        } else if (STREAM_CUSTOM2_X..=STREAM_CUSTOM2_XYZW).contains(&stream) {
            custom2
        } else {
            match stream {
                STREAM_ANIM_BLEND => [anim_blend, 0.0, 0.0, 0.0],
                STREAM_ANIM_FRAME => [anim_frame, 0.0, 0.0, 0.0],
                STREAM_CENTER => [position[0], position[1], position[2], 0.0],
                STREAM_SIZE_X | STREAM_SIZE_XY | STREAM_SIZE_XYZ => {
                    [stream_size[0], stream_size[1], stream_size[2], 0.0]
                }
                STREAM_ROTATION => [p.rotation[2], 0.0, 0.0, 0.0],
                STREAM_ROTATION_3D => [p.rotation[0], p.rotation[1], p.rotation[2], 0.0],
                STREAM_ROTATION_SPEED => [p.angular_velocity[2], 0.0, 0.0, 0.0],
                STREAM_ROTATION_SPEED_3D => [
                    p.angular_velocity[0],
                    p.angular_velocity[1],
                    p.angular_velocity[2],
                    0.0,
                ],
                STREAM_VELOCITY => [world_vel[0], world_vel[1], world_vel[2], 0.0],
                STREAM_SPEED => {
                    if speed_val < 0.0 {
                        speed_val = vec3_mag(world_vel);
                    }
                    [speed_val, 0.0, 0.0, 0.0]
                }
                STREAM_AGE_PERCENT => [age01, 0.0, 0.0, 0.0],
                STREAM_INV_START_LIFETIME => [inv_start_life, 0.0, 0.0, 0.0],
                STREAM_MESH_INDEX => {
                    if mesh_idx_val == i32::MIN {
                        mesh_idx_val = mesh_index_of(p, cfg.renderer_mesh_count);
                    }
                    [mesh_idx_val as f32, 0.0, 0.0, 0.0]
                }
                STREAM_PARTICLE_INDEX => [particle_index as f32, 0.0, 0.0, 0.0],
                STREAM_COLOR_PACKED_TWO_FLOATS => [
                    fallback_color[0] as f32 + fallback_color[1] as f32 * (0.999_f32 / 255.0_f32),
                    fallback_color[2] as f32 + fallback_color[3] as f32 * (0.999_f32 / 255.0_f32),
                    0.0,
                    0.0,
                ],
                STREAM_MESH_AXIS_OF_ROTATION => [
                    p.axis_of_rotation[0],
                    p.axis_of_rotation[1],
                    p.axis_of_rotation[2],
                    0.0,
                ],
                STREAM_NOISE_SUM_X | STREAM_NOISE_SUM_XY | STREAM_NOISE_SUM_XYZ => {
                    [p.noise_sum[0], p.noise_sum[1], p.noise_sum[2], 0.0]
                }
                STREAM_NOISE_IMPULSE_X | STREAM_NOISE_IMPULSE_XY | STREAM_NOISE_IMPULSE_XYZ => [
                    p.noise_impulse[0],
                    p.noise_impulse[1],
                    p.noise_impulse[2],
                    0.0,
                ],
                _ => [0.0; 4],
            }
        };
        for c in 0..width {
            let ch = cursor >> 2;
            if ch < 8 {
                base_packed[ch][cursor & 3] = value[c];
            }
            cursor += 1;
        }
    }

    // Fast path 1: every active stream is per-particle constant (no per-vertex variation).
    if n_varying == 0 && !mesh_uv1 {
        for ch in 0..write_ch {
            let dst = uv_ptrs[ch];
            if !dst.is_null() {
                let slice = unsafe { std::slice::from_raw_parts_mut(dst.add(first), local_count) };
                slice.fill(base_packed[ch]);
            }
        }
        return;
    }

    // Fast path 2: only `STREAM_UV` at slot 0 varies per vertex (the dominant custom-stream
    // layout: UV + AnimBlend / Center / Size / AgePercent / Custom1 / StableRandom / etc.).
    if n_varying == 1 && varying[0] == (STREAM_UV, 0) && !mesh_uv1 {
        let dst0 = uv_ptrs[0];
        if !dst0.is_null() {
            let z = base_packed[0][2];
            let w = base_packed[0][3];
            if is_quad {
                for local in 0..local_count {
                    let u = quad_base_uv[local];
                    unsafe { *dst0.add(first + local) = [u[0], u[1], z, w] };
                }
            } else if !base_uvs.is_null() {
                for local in 0..local_count {
                    let u = unsafe { *base_uvs.add(local) };
                    unsafe { *dst0.add(first + local) = [u[0], u[1], z, w] };
                }
            } else {
                let slice = unsafe { std::slice::from_raw_parts_mut(dst0.add(first), local_count) };
                slice.fill([0.0, 0.0, z, w]);
            }
        }
        for ch in 1..write_ch {
            let dst = uv_ptrs[ch];
            if !dst.is_null() {
                let slice = unsafe { std::slice::from_raw_parts_mut(dst.add(first), local_count) };
                slice.fill(base_packed[ch]);
            }
        }
        return;
    }

    let fb_tint = [
        fallback_color[0] as f32 / 255.0_f32,
        fallback_color[1] as f32 / 255.0_f32,
        fallback_color[2] as f32 / 255.0_f32,
        fallback_color[3] as f32 / 255.0_f32,
    ];
    for local in 0..local_count {
        let vertex = first + local;
        let mut packed = base_packed;
        for &(stream, slot) in &varying[..n_varying] {
            let width = stream_width(stream);
            let value: [f32; 4] = match stream {
                STREAM_UV => {
                    if is_quad {
                        quad_base_uv[local]
                    } else if !base_uvs.is_null() {
                        unsafe { *base_uvs.add(local) }
                    } else {
                        [0.0; 4]
                    }
                }
                STREAM_UV2 | STREAM_UV3 | STREAM_UV4 => {
                    let input = (stream - STREAM_UV) as usize;
                    if let Some(sm) = source_mesh {
                        let ptr = sm.uvs[input];
                        let len = sm.uv_lens[input] as usize;
                        if !ptr.is_null() && local < len {
                            let mut u = unsafe { *ptr.add(local) };
                            if (cfg.flags & BUILD_FLAG_SHEET_ENABLED) != 0
                                && (cfg.sheet_uv_channel_mask & (1u8 << input)) != 0
                            {
                                u[0] = sheet_uv[0] + u[0] * sheet_uv[2];
                                u[1] = sheet_uv[1] + u[1] * sheet_uv[3];
                            }
                            u
                        } else {
                            [0.0; 4]
                        }
                    } else if stream == STREAM_UV2 {
                        let c = QUAD_CORNER_UVS[local & 3];
                        [
                            next_uv[0] + c[0] * next_uv[2],
                            next_uv[1] + c[1] * next_uv[3],
                            0.0,
                            0.0,
                        ]
                    } else {
                        [0.0; 4]
                    }
                }
                STREAM_VERTEX_ID => [local as f32, 0.0, 0.0, 0.0],
                STREAM_COLOR_PACKED_TWO_FLOATS => {
                    let col = if !colors.is_null() {
                        unsafe { *colors.add(local) }
                    } else if let Some(sm) = source_mesh {
                        if !sm.colors.is_null() && local < sm.color_count as usize {
                            let sc = unsafe { *sm.colors.add(local) };
                            color32_from_color_round_even([
                                (sc[0] as f32 / 255.0_f32) * fb_tint[0],
                                (sc[1] as f32 / 255.0_f32) * fb_tint[1],
                                (sc[2] as f32 / 255.0_f32) * fb_tint[2],
                                (sc[3] as f32 / 255.0_f32) * fb_tint[3],
                            ])
                        } else {
                            fallback_color
                        }
                    } else {
                        fallback_color
                    };
                    [
                        col[0] as f32 + col[1] as f32 * (0.999_f32 / 255.0_f32),
                        col[2] as f32 + col[3] as f32 * (0.999_f32 / 255.0_f32),
                        0.0,
                        0.0,
                    ]
                }
                _ => [0.0; 4],
            };
            let mut cur = slot as usize;
            for c in 0..width {
                let ch = cur >> 2;
                if ch < 8 {
                    packed[ch][cur & 3] = value[c];
                }
                cur += 1;
            }
        }
        if mesh_uv1 {
            if let Some(sm) = source_mesh {
                let ptr = sm.uvs[1];
                let len = sm.uv_lens[1] as usize;
                packed[1] = if !ptr.is_null() && local < len {
                    let mut u = unsafe { *ptr.add(local) };
                    if (cfg.flags & BUILD_FLAG_SHEET_ENABLED) != 0
                        && (cfg.sheet_uv_channel_mask & (1u8 << 1)) != 0
                    {
                        u[0] = sheet_uv[0] + u[0] * sheet_uv[2];
                        u[1] = sheet_uv[1] + u[1] * sheet_uv[3];
                    }
                    u
                } else {
                    [0.0; 4]
                };
            } else {
                packed[1] = [0.0; 4];
            }
        }
        for ch in 0..write_ch {
            let dst = uv_ptrs[ch];
            if !dst.is_null() {
                unsafe { *dst.add(vertex) = packed[ch] };
            }
        }
    }
}

/// Per-system invariants hoisted out of the per-particle quad loop.
#[derive(Clone, Copy)]
struct QuadPrecomputed {
    spherical: f32,
    /// Constant `(right, up, normal_axis)` when axes do not depend on particle position or velocity
    /// (`HorizontalBillboard`, `VerticalBillboard`, `View`, `World`, `Local`).
    const_axes: Option<([f32; 3], [f32; 3], [f32; 3])>,
}

impl QuadPrecomputed {
    fn of(cfg: &NativeParticleBuildConfig) -> Self {
        let measured = (cfg.flags & BUILD_FLAG_MEASURED) != 0;
        let planar =
            cfg.render_mode == RENDER_MODE_HORIZONTAL || cfg.render_mode == RENDER_MODE_VERTICAL;
        let spherical = if measured {
            (clamp01(cfg.normal_direction) * HALF_PI).cos()
                * (if planar { 1.0_f32 } else { INV_SQRT2 })
        } else {
            (0.5_f32 * (1.0_f32 - clamp01(cfg.normal_direction))).sqrt()
        };
        let view = &cfg.view;
        let const_axes = match cfg.render_mode {
            RENDER_MODE_STRETCH => None,
            RENDER_MODE_HORIZONTAL => {
                let r = [1.0, 0.0, 0.0];
                let u = [0.0, 0.0, 1.0];
                Some((r, u, cross3(r, u)))
            }
            RENDER_MODE_VERTICAL => {
                let u = [0.0, 1.0, 0.0];
                let r = if measured {
                    let view_col2 = [view.right[2], view.up[2], -view.forward[2]];
                    let rv = cross3(view_col2, u);
                    if vec3_sqr_mag(rv) < 1e-8_f32 {
                        [1.0, 0.0, 0.0]
                    } else {
                        vec3_normalize(rv)
                    }
                } else {
                    let mut facing = [-view.forward[0], 0.0, -view.forward[2]];
                    if vec3_sqr_mag(facing) < 1e-8_f32 {
                        facing = [0.0, 0.0, -1.0];
                    }
                    vec3_normalize(cross3(vec3_normalize(facing), u))
                };
                Some((r, u, cross3(r, u)))
            }
            _ => match cfg.alignment {
                ALIGN_FACING | ALIGN_VELOCITY => None,
                ALIGN_WORLD => {
                    let r = [1.0, 0.0, 0.0];
                    let u = [0.0, 1.0, 0.0];
                    Some((r, u, cross3(r, u)))
                }
                ALIGN_LOCAL => {
                    let r = quat_mul_vec3(cfg.system_rotation, [1.0, 0.0, 0.0]);
                    let u = quat_mul_vec3(cfg.system_rotation, [0.0, 1.0, 0.0]);
                    Some((r, u, cross3(r, u)))
                }
                _ => {
                    let r = view.right;
                    let u = view.up;
                    Some((r, u, cross3(r, u)))
                }
            },
        };
        Self {
            spherical,
            const_axes,
        }
    }
}

/// Emits one quad particle (`Billboard`, `Stretch`, `HorizontalBillboard`, `VerticalBillboard`)
/// into vertices `[v0 .. v0 + 4]` and indices `[i0 .. i0 + 6]`. Returns `(min_pt, max_pt)` for bounds.
#[inline]
unsafe fn emit_quad_particle(
    ctx: &BuildContext,
    pre: &QuadPrecomputed,
    p: &NativeParticle,
    particle_index: usize,
    draw_index: usize,
    outputs: &NativeParticleMeshOutputs,
) -> ([f32; 3], [f32; 3]) {
    let cfg = ctx.cfg;
    let flags = cfg.flags;
    let measured = (flags & BUILD_FLAG_MEASURED) != 0;
    let view = &cfg.view;
    let scale = cfg.emitter_scale;
    let age01 = particle_age01(p);
    let local_vel = vec3_add(p.velocity, p.animated_velocity);
    let position = mat_mul_point3x4(&cfg.to_world, p.position);
    let stream_size = current_size_3d(ctx, p, age01, local_vel);
    let mut size = vec3_scale(stream_size, scale);
    let color = current_color(ctx, p, age01, local_vel);
    let (sheet_rect, anim_frame) = frame_rect(ctx, p, age01, local_vel, 0);
    let (flip_u, flip_v, _) = eval_flip(cfg, p.random_seed, false);
    let sheet_enabled = (flags & BUILD_FLAG_SHEET_ENABLED) != 0;
    let sheet_uv = apply_flip_uv(sheet_rect, flip_u, flip_v);
    let uv_rect = if !sheet_enabled || (cfg.sheet_uv_channel_mask & 1) != 0 {
        sheet_uv
    } else {
        apply_flip_uv([0.0, 0.0, 1.0, 1.0], flip_u, flip_v)
    };

    let v0 = draw_index * 4;
    let i0 = draw_index * 6;
    let write_normals = (flags & BUILD_FLAG_STREAM_NORMALS) != 0 && !outputs.normals.is_null();
    let write_tangents = (flags & BUILD_FLAG_STREAM_TANGENTS) != 0 && !outputs.tangents.is_null();
    let write_colors = (flags & BUILD_FLAG_STREAM_COLORS) != 0 && !outputs.colors.is_null();
    let fast_uv = (flags & BUILD_FLAG_FAST_DEFAULT_UV) != 0;

    if (flags & BUILD_FLAG_WRITE_BAKE_META) != 0 {
        if !outputs.particle_first.is_null() {
            unsafe { *outputs.particle_first.add(draw_index) = v0 as i32 };
        }
        if !outputs.particle_first_index.is_null() {
            unsafe { *outputs.particle_first_index.add(draw_index) = i0 as i32 };
        }
        if !outputs.particle_centres.is_null() {
            unsafe { *outputs.particle_centres.add(draw_index) = position };
        }
    }

    let mut world_vel_computed = false;
    let mut world_vel = [0.0_f32; 3];
    let mut get_world_vel = || -> [f32; 3] {
        if !world_vel_computed {
            world_vel = mat_mul_vec(&cfg.to_world, local_vel);
            world_vel_computed = true;
        }
        world_vel
    };

    let mut quad_size = stream_size;
    if cfg.render_mode != RENDER_MODE_STRETCH {
        let (clamped, factor) = clamp_to_screen_with_factor(cfg, position, size);
        if factor != 1.0_f32 {
            quad_size = vec3_scale_scalar(quad_size, factor);
            size = clamped;
        }
    }

    let corner_uvs_buf: [[f32; 4]; 4];
    let corner_colors_buf = [color; 4];

    if cfg.render_mode == RENDER_MODE_STRETCH {
        // Stretched billboard or Freeform stretched billboard
        let (c0, c1, c2, c3, normal, tangent) = if measured {
            let vw = vec3_sub(
                get_world_vel(),
                vec3_scale_scalar(view.velocity, cfg.camera_velocity_scale),
            );
            let world_speed = vec3_mag(vw);
            if (flags & BUILD_FLAG_FREEFORM_STRETCH) != 0 {
                compute_freeform(
                    cfg,
                    position,
                    quad_size,
                    scale,
                    vw,
                    world_speed,
                    p.rotation[2],
                )
            } else {
                let mut m_normal = view.forward;
                let (mc0, mc1, mc2, mc3) = if !(world_speed > 1e-6_f32) {
                    (position, position, position, position)
                } else {
                    let stretch_len = quad_size[1] * scale[0] * cfg.length_scale
                        + world_speed * cfg.velocity_scale;
                    let stretch = vec3_scale_scalar(vw, stretch_len / world_speed);
                    let axis = screen_side(stretch, position, view);
                    let width = stretched_width(cfg, position, quad_size[0]);
                    let half = vec3_scale(vec3_scale_scalar(axis, width * 0.5_f32), scale);
                    let along = if vec3_sqr_mag(stretch) > 0.0 {
                        vec3_normalize(stretch)
                    } else {
                        [0.0, 0.0, 0.0]
                    };
                    let pivot_v = vec3_add(
                        vec3_scale_scalar(along, cfg.pivot[0] * width * scale[0]),
                        vec3_scale_scalar(half, 4.0_f32 * cfg.pivot[1]),
                    );
                    let head = vec3_add(position, pivot_v);
                    let tail_head = vec3_sub(head, stretch);
                    if vec3_sqr_mag(half) > 1e-20_f32 && vec3_sqr_mag(stretch) > 1e-20_f32 {
                        m_normal = cross3(vec3_normalize(stretch), vec3_normalize(half));
                    }
                    (
                        vec3_add(head, half),
                        vec3_add(tail_head, half),
                        vec3_sub(tail_head, half),
                        vec3_sub(head, half),
                    )
                };
                let m_tail = vec3_normalize(vec3_sub(mc1, mc0));
                (
                    mc0,
                    mc1,
                    mc2,
                    mc3,
                    m_normal,
                    [m_tail[0], m_tail[1], m_tail[2], -1.0_f32],
                )
            }
        } else {
            let from_output = quat_inverse(cfg.output_rotation);
            let cam_v = vec3_scale_scalar(
                quat_mul_vec3(from_output, view.velocity),
                cfg.camera_velocity_scale,
            );
            let v = vec3_sub(local_vel, cam_v);
            let speed = vec3_mag(v);
            if (flags & BUILD_FLAG_FREEFORM_STRETCH) != 0 {
                compute_freeform(
                    cfg,
                    position,
                    quad_size,
                    scale,
                    mat_mul_vec(&cfg.to_world, v),
                    speed,
                    p.rotation[2],
                )
            } else {
                let mut normal = view.forward;
                let (c0, c1, c2, c3) = if !(speed > 1e-6_f32) {
                    (position, position, position, position)
                } else {
                    let stretch_len = quad_size[1] * scale[0].abs() * cfg.length_scale
                        + speed * cfg.velocity_scale;
                    let stretch = quat_mul_vec3(
                        cfg.output_rotation,
                        vec3_scale_scalar(v, stretch_len / speed),
                    );
                    let axis = screen_side(stretch, position, view);
                    let width = stretched_width(cfg, position, quad_size[0]);
                    let half = quat_mul_vec3(
                        cfg.output_rotation,
                        vec3_scale(
                            vec3_scale_scalar(quat_mul_vec3(from_output, axis), width * 0.5_f32),
                            scale,
                        ),
                    );
                    let along = if vec3_sqr_mag(stretch) > 0.0 {
                        vec3_normalize(stretch)
                    } else {
                        [0.0, 0.0, 0.0]
                    };
                    let pivot_v = vec3_add(
                        vec3_scale_scalar(along, cfg.pivot[0] * width * scale[0].abs()),
                        vec3_scale_scalar(half, 4.0_f32 * cfg.pivot[1]),
                    );
                    let head = vec3_add(position, pivot_v);
                    let tail_head = vec3_sub(head, stretch);
                    let face = cross3(half, stretch);
                    let to_cam = if view.orthographic != 0 {
                        vec3_neg(view.forward)
                    } else {
                        vec3_sub(view.position, position)
                    };
                    if vec3_sqr_mag(face) > 1e-20_f32 {
                        let oriented = if dot3(face, to_cam) < 0.0 {
                            vec3_neg(face)
                        } else {
                            face
                        };
                        normal = vec3_normalize(oriented);
                    }
                    (
                        vec3_add(head, half),
                        vec3_add(tail_head, half),
                        vec3_sub(tail_head, half),
                        vec3_sub(head, half),
                    )
                };
                let tail = vec3_normalize(vec3_sub(c1, c0));
                (
                    c0,
                    c1,
                    c2,
                    c3,
                    normal,
                    [tail[0], tail[1], tail[2], -1.0_f32],
                )
            }
        };

        let corners = [c0, c1, c2, c3];
        corner_uvs_buf = [
            [uv_rect[0], uv_rect[1] + uv_rect[3], 0.0, 0.0],
            [uv_rect[0] + uv_rect[2], uv_rect[1] + uv_rect[3], 0.0, 0.0],
            [uv_rect[0] + uv_rect[2], uv_rect[1], 0.0, 0.0],
            [uv_rect[0], uv_rect[1], 0.0, 0.0],
        ];
        unsafe {
            let p_out = outputs.positions.add(v0);
            *p_out = corners[0];
            *p_out.add(1) = corners[1];
            *p_out.add(2) = corners[2];
            *p_out.add(3) = corners[3];
            if write_normals {
                let n_out = outputs.normals.add(v0);
                *n_out = normal;
                *n_out.add(1) = normal;
                *n_out.add(2) = normal;
                *n_out.add(3) = normal;
            }
            if write_tangents {
                let t_out = outputs.tangents.add(v0);
                *t_out = tangent;
                *t_out.add(1) = tangent;
                *t_out.add(2) = tangent;
                *t_out.add(3) = tangent;
            }
            if write_colors {
                let c_out = outputs.colors.add(v0);
                *c_out = color;
                *c_out.add(1) = color;
                *c_out.add(2) = color;
                *c_out.add(3) = color;
            }
            if fast_uv && !outputs.uvs[0].is_null() {
                let u_out = outputs.uvs[0].add(v0);
                *u_out = corner_uvs_buf[0];
                *u_out.add(1) = corner_uvs_buf[1];
                *u_out.add(2) = corner_uvs_buf[2];
                *u_out.add(3) = corner_uvs_buf[3];
            }
        }
    } else {
        // Billboard, HorizontalBillboard, or VerticalBillboard
        let (right, up, normal_axis) = if let Some(axes) = pre.const_axes {
            axes
        } else {
            let to_camera = if cfg.alignment == ALIGN_FACING {
                if view.orthographic != 0 {
                    vec3_neg(view.forward)
                } else {
                    vec3_normalize(vec3_sub(view.position, position))
                }
            } else {
                [0.0; 3]
            };
            let wv = if cfg.alignment == ALIGN_VELOCITY {
                get_world_vel()
            } else {
                [0.0; 3]
            };
            let (r, u) = billboard_axes(cfg, to_camera, wv);
            (r, u, cross3(r, u))
        };

        let planar =
            cfg.render_mode == RENDER_MODE_HORIZONTAL || cfg.render_mode == RENDER_MODE_VERTICAL;
        let unscaled_size_x = quad_size[0];
        let qsize = if planar {
            vec3_scale_scalar(quad_size, INV_SQRT2)
        } else {
            quad_size
        };
        let spherical = pre.spherical;

        let (offset0, offset1, pivot_offset) = if !measured {
            let euler = [
                p.rotation[0] * RAD_TO_DEG * DEG_TO_RAD,
                p.rotation[1] * RAD_TO_DEG * DEG_TO_RAD,
                -p.rotation[2] * RAD_TO_DEG * DEG_TO_RAD,
            ];
            let rot = quat_from_euler_rad(euler);
            let eval_off = |local: [f32; 3]| -> [f32; 3] {
                let o = vec3_scale(quat_mul_vec3(rot, local), scale);
                [
                    right[0] * o[0] + up[0] * o[1] + normal_axis[0] * o[2],
                    right[1] * o[0] + up[1] * o[1] + normal_axis[1] * o[2],
                    right[2] * o[0] + up[2] * o[1] + normal_axis[2] * o[2],
                ]
            };
            let o0 = eval_off([-0.5 * qsize[0], 0.5 * qsize[1], 0.0]);
            let o1 = eval_off([0.5 * qsize[0], 0.5 * qsize[1], 0.0]);
            let piv = if cfg.pivot[0] != 0.0 || cfg.pivot[1] != 0.0 || cfg.pivot[2] != 0.0 {
                eval_off([
                    cfg.pivot[0] * qsize[0],
                    cfg.pivot[1] * qsize[1],
                    cfg.pivot[2] * qsize[2],
                ])
            } else {
                [0.0; 3]
            };
            (o0, o1, piv)
        } else if planar {
            let (ps, pc) = if p.rotation[2] == 0.0 {
                (0.0_f32, 1.0_f32)
            } else {
                (-p.rotation[2]).sin_cos()
            };
            let eval_planar = |lx: f32, ly: f32| -> [f32; 3] {
                let rx = (pc * lx - ps * ly) * qsize[0];
                let ry = (ps * lx + pc * ly) * qsize[1];
                vec3_scale(
                    [
                        right[0] * rx + up[0] * ry,
                        right[1] * rx + up[1] * ry,
                        right[2] * rx + up[2] * ry,
                    ],
                    scale,
                )
            };
            let o0 = eval_planar(-0.5, 0.5);
            let o1 = eval_planar(0.5, 0.5);
            let piv = if cfg.pivot[0] != 0.0 || cfg.pivot[1] != 0.0 || cfg.pivot[2] != 0.0 {
                let px = cfg.pivot[0] * (pc + ps) * qsize[0];
                let py = cfg.pivot[1] * (pc - ps) * qsize[1];
                let pz = cfg.pivot[2] * unscaled_size_x;
                vec3_scale(
                    [
                        right[0] * px + up[0] * py - normal_axis[0] * pz,
                        right[1] * px + up[1] * py - normal_axis[1] * pz,
                        right[2] * px + up[2] * py - normal_axis[2] * pz,
                    ],
                    scale,
                )
            } else {
                [0.0; 3]
            };
            (o0, o1, piv)
        } else {
            let z_only = p.rotation[0] == 0.0 && p.rotation[1] == 0.0;
            let (zs, zc) = if z_only {
                if p.rotation[2] == 0.0 {
                    (0.0_f32, 1.0_f32)
                } else {
                    (-p.rotation[2]).sin_cos()
                }
            } else {
                (0.0, 1.0)
            };
            let neg_rot = if z_only {
                [0.0, 0.0, 0.0, 1.0]
            } else {
                quat_from_euler_rad([
                    -p.rotation[0] * RAD_TO_DEG * DEG_TO_RAD,
                    -p.rotation[1] * RAD_TO_DEG * DEG_TO_RAD,
                    -p.rotation[2] * RAD_TO_DEG * DEG_TO_RAD,
                ])
            };
            let hierarchy_local = (flags & BUILD_FLAG_HIERARCHY_LOCAL) != 0;
            let eval_measured = |local: [f32; 3]| -> [f32; 3] {
                let sized = [
                    local[0] * qsize[0],
                    local[1] * qsize[1],
                    local[2] * qsize[0],
                ];
                let r_neg = if z_only {
                    [
                        zc * sized[0] - zs * sized[1],
                        zs * sized[0] + zc * sized[1],
                        sized[2],
                    ]
                } else {
                    quat_mul_vec3(neg_rot, sized)
                };
                match cfg.alignment {
                    ALIGN_VIEW => vec3_scale(
                        [
                            right[0] * r_neg[0] + up[0] * r_neg[1] - view.forward[0] * r_neg[2],
                            right[1] * r_neg[0] + up[1] * r_neg[1] - view.forward[1] * r_neg[2],
                            right[2] * r_neg[0] + up[2] * r_neg[1] - view.forward[2] * r_neg[2],
                        ],
                        scale,
                    ),
                    ALIGN_LOCAL => {
                        if hierarchy_local {
                            mat_mul_vec(&cfg.local_frame, r_neg)
                        } else {
                            vec3_scale(quat_mul_vec3(cfg.system_rotation, r_neg), scale)
                        }
                    }
                    ALIGN_WORLD => vec3_scale(r_neg, scale),
                    _ => {
                        let s = vec3_scale(r_neg, scale);
                        [
                            right[0] * s[0] + up[0] * s[1] + normal_axis[0] * s[2],
                            right[1] * s[0] + up[1] * s[1] + normal_axis[1] * s[2],
                            right[2] * s[0] + up[2] * s[1] + normal_axis[2] * s[2],
                        ]
                    }
                }
            };
            let o0 = eval_measured([-0.5, 0.5, 0.0]);
            let o1 = eval_measured([0.5, 0.5, 0.0]);
            let piv = if cfg.pivot[0] != 0.0 || cfg.pivot[1] != 0.0 || cfg.pivot[2] != 0.0 {
                eval_measured(cfg.pivot)
            } else {
                [0.0; 3]
            };
            (o0, o1, piv)
        };

        let o2 = vec3_neg(offset0);
        let o3 = vec3_neg(offset1);
        let base_pos = vec3_add(position, pivot_offset);
        let p0 = vec3_add(base_pos, offset0);
        let p1 = vec3_add(base_pos, offset1);
        let p2 = vec3_add(base_pos, o2);
        let p3 = vec3_add(base_pos, o3);

        corner_uvs_buf = [
            [uv_rect[0], uv_rect[1] + uv_rect[3], 0.0, 0.0],
            [uv_rect[0] + uv_rect[2], uv_rect[1] + uv_rect[3], 0.0, 0.0],
            [uv_rect[0] + uv_rect[2], uv_rect[1], 0.0, 0.0],
            [uv_rect[0], uv_rect[1], 0.0, 0.0],
        ];

        unsafe {
            let p_out = outputs.positions.add(v0);
            *p_out = p0;
            *p_out.add(1) = p1;
            *p_out.add(2) = p2;
            *p_out.add(3) = p3;

            if write_normals || write_tangents {
                let diag0 = if measured && !planar {
                    vec3_add(offset0, pivot_offset)
                } else {
                    offset0
                };
                let diag1 = if measured && !planar {
                    vec3_add(offset1, pivot_offset)
                } else {
                    offset1
                };
                let (flat, tangent) = quad_frame(diag0, diag1);
                if write_normals {
                    let n_out = outputs.normals.add(v0);
                    if spherical == 0.0 {
                        *n_out = flat;
                        *n_out.add(1) = flat;
                        *n_out.add(2) = flat;
                        *n_out.add(3) = flat;
                    } else {
                        let flat_w = vec3_scale_scalar(flat, 1.0_f32 - spherical);
                        let (sd0, sd1, sd2, sd3) = if measured {
                            let d0 = vec3_normalize(diag0);
                            let d1 = vec3_normalize(diag1);
                            (d0, d1, vec3_neg(d0), vec3_neg(d1))
                        } else {
                            (
                                vec3_normalize(offset0),
                                vec3_normalize(offset1),
                                vec3_normalize(o2),
                                vec3_normalize(o3),
                            )
                        };
                        *n_out = vec3_add(flat_w, vec3_scale_scalar(sd0, spherical));
                        *n_out.add(1) = vec3_add(flat_w, vec3_scale_scalar(sd1, spherical));
                        *n_out.add(2) = vec3_add(flat_w, vec3_scale_scalar(sd2, spherical));
                        *n_out.add(3) = vec3_add(flat_w, vec3_scale_scalar(sd3, spherical));
                    }
                }
                if write_tangents {
                    let t4 = [tangent[0], tangent[1], tangent[2], -1.0_f32];
                    let t_out = outputs.tangents.add(v0);
                    *t_out = t4;
                    *t_out.add(1) = t4;
                    *t_out.add(2) = t4;
                    *t_out.add(3) = t4;
                }
            }
            if write_colors {
                let c_out = outputs.colors.add(v0);
                *c_out = color;
                *c_out.add(1) = color;
                *c_out.add(2) = color;
                *c_out.add(3) = color;
            }
            if fast_uv && !outputs.uvs[0].is_null() {
                let u_out = outputs.uvs[0].add(v0);
                *u_out = corner_uvs_buf[0];
                *u_out.add(1) = corner_uvs_buf[1];
                *u_out.add(2) = corner_uvs_buf[2];
                *u_out.add(3) = corner_uvs_buf[3];
            }
        }
    }

    // Quad indices: (v0, v0+1, v0+2, v0, v0+2, v0+3).
    unsafe {
        let idx_out = outputs.indices.add(i0);
        let s = v0 as i32;
        *idx_out = s;
        *idx_out.add(1) = s + 1;
        *idx_out.add(2) = s + 2;
        *idx_out.add(3) = s;
        *idx_out.add(4) = s + 2;
        *idx_out.add(5) = s + 3;
    }

    if !fast_uv {
        let next_uv = if (flags & BUILD_FLAG_NEED_NEXT_UV) != 0 {
            let (nuv, _) = frame_rect(ctx, p, age01, local_vel, 1);
            let raw = if !sheet_enabled || (cfg.sheet_uv_channel_mask & 2) != 0 {
                nuv
            } else {
                [0.0, 0.0, 1.0, 1.0]
            };
            apply_flip_uv(raw, flip_u, flip_v)
        } else {
            [0.0, 0.0, 1.0, 1.0]
        };
        let wv = get_world_vel();
        unsafe {
            write_particle_streams(
                ctx,
                p,
                particle_index,
                v0,
                4,
                position,
                stream_size,
                wv,
                age01,
                anim_frame,
                sheet_uv,
                next_uv,
                corner_uvs_buf.as_ptr(),
                corner_colors_buf.as_ptr(),
                color,
                None,
                &outputs.uvs,
            );
        }
    }

    let extent = 0.5_f32 * size[0].abs().max(size[1].abs().max(size[2].abs()));
    let ext = [extent, extent, extent];
    (vec3_sub(position, ext), vec3_add(position, ext))
}

fn compute_freeform(
    cfg: &NativeParticleBuildConfig,
    position: [f32; 3],
    size: [f32; 3],
    emitter_scale: [f32; 3],
    stretch_velocity: [f32; 3],
    speed: f32,
    rotation: f32,
) -> ([f32; 3], [f32; 3], [f32; 3], [f32; 3], [f32; 3], [f32; 4]) {
    let view = &cfg.view;
    let measured = (cfg.flags & BUILD_FLAG_MEASURED) != 0;
    let to_camera = if view.orthographic != 0 {
        vec3_neg(view.forward)
    } else {
        vec3_normalize(vec3_sub(view.position, position))
    };
    if !(speed > 0.0) {
        let rest = if (cfg.flags & BUILD_FLAG_BAKING) != 0 {
            [f32::NAN, f32::NAN, f32::NAN]
        } else {
            position
        };
        return (
            rest,
            rest,
            rest,
            rest,
            [0.0, 0.0, 1.0],
            [0.0, 0.0, 0.0, 0.0],
        );
    }
    let right = vec3_normalize(cross3(view.up, to_camera));
    let up = cross3(to_camera, right);
    let mut angle = rotation;
    if (cfg.flags & BUILD_FLAG_ROTATE_WITH_STRETCH) != 0 {
        angle += stretch_angle(stretch_velocity, right, up, emitter_scale[1]);
    }
    let (sin, cos) = angle.sin_cos();
    let sv_mag = vec3_mag(stretch_velocity);
    let direction = [
        stretch_velocity[0] / sv_mag,
        stretch_velocity[1] / sv_mag,
        stretch_velocity[2] / sv_mag,
    ];
    let mut length = size[1]
        * (if measured {
            emitter_scale[0]
        } else {
            emitter_scale[0].abs()
        })
        * cfg.length_scale
        + speed * cfg.velocity_scale;
    if measured {
        length = length.abs();
    }
    let along = if size[1] != 0.0 {
        length / size[1] - 1.0_f32
    } else {
        0.0
    };
    let pivot_depth = vec3_scale_scalar(to_camera, -cfg.pivot[2] * size[0]);
    let offset_fn = |x: f32, y: f32| -> [f32; 3] {
        let lx = (x * 0.5_f32 - cfg.pivot[0]) * size[0];
        let ly = (y * 0.5_f32 + cfg.pivot[1]) * size[1];
        let rx = (cos * lx - sin * ly) * emitter_scale[0];
        let ry = (sin * lx + cos * ly) * emitter_scale[1];
        let off = [
            right[0] * rx + up[0] * ry + pivot_depth[0],
            right[1] * rx + up[1] * ry + pivot_depth[1],
            right[2] * rx + up[2] * ry + pivot_depth[2],
        ];
        vec3_add(
            off,
            vec3_scale_scalar(direction, dot3(direction, off) * along),
        )
    };
    let o0 = offset_fn(1.0, 1.0);
    let o1 = offset_fn(-1.0, 1.0);
    let o2 = offset_fn(-1.0, -1.0);
    let o3 = offset_fn(1.0, -1.0);
    let (normal, tangent) = quad_frame(o0, o1);
    (
        vec3_add(position, o0),
        vec3_add(position, o1),
        vec3_add(position, o2),
        vec3_add(position, o3),
        normal,
        [tangent[0], tangent[1], tangent[2], -1.0_f32],
    )
}

// ---------------------------------------------------------------------------
// Mesh-particle geometry math (PseudoInverseTranspose3x3, CofactorMatrix, AddMesh)
// ---------------------------------------------------------------------------

/// Exact mirror of `ParticleSystemRenderer.Geometry.PseudoInverseTranspose3x3`.
fn pseudo_inverse_transpose_3x3(m: &[f32; 16]) -> [f32; 16] {
    const SINGULAR_REL_TOL: f64 = 1e-6;
    // Row-major mu[r*3 + c] from column-major m[c*4 + r].
    let mut mu = [0.0_f64; 9];
    let mut m_max = 0.0_f64;
    for r in 0..3 {
        for c in 0..3 {
            let v = m[c * 4 + r] as f64;
            mu[r * 3 + c] = v;
            let av = v.abs();
            if av > m_max {
                m_max = av;
            }
        }
    }
    if !(m_max > 0.0) || !m_max.is_finite() {
        return [0.0; 16];
    }
    let inv_max = 1.0 / m_max;
    let mut sum_sq = 0.0_f64;
    for v in mu.iter_mut() {
        let s = *v * inv_max;
        *v = s;
        sum_sq += s * s;
    }
    let rms_scaled = (sum_sq / 3.0).sqrt();
    let rms = m_max * rms_scaled;
    if !(rms > 0.0) || !rms.is_finite() {
        return [0.0; 16];
    }
    let inv_rms_scaled = 1.0 / rms_scaled;
    for v in mu.iter_mut() {
        *v *= inv_rms_scaled;
    }
    let inv_rms = 1.0 / rms;

    let c00 = mu[4] * mu[8] - mu[5] * mu[7];
    let c01 = mu[5] * mu[6] - mu[3] * mu[8];
    let c02 = mu[3] * mu[7] - mu[4] * mu[6];
    let det = mu[0] * c00 + mu[1] * c01 + mu[2] * c02;
    if det.abs() > SINGULAR_REL_TOL && det.is_finite() {
        let c10 = mu[2] * mu[7] - mu[1] * mu[8];
        let c11 = mu[0] * mu[8] - mu[2] * mu[6];
        let c12 = mu[1] * mu[6] - mu[0] * mu[7];
        let c20 = mu[1] * mu[5] - mu[2] * mu[4];
        let c21 = mu[2] * mu[3] - mu[0] * mu[5];
        let c22 = mu[0] * mu[4] - mu[1] * mu[3];
        let scale = inv_rms / det;
        return [
            (c00 * scale) as f32,
            (c10 * scale) as f32,
            (c20 * scale) as f32,
            0.0,
            (c01 * scale) as f32,
            (c11 * scale) as f32,
            (c21 * scale) as f32,
            0.0,
            (c02 * scale) as f32,
            (c12 * scale) as f32,
            (c22 * scale) as f32,
            0.0,
            0.0,
            0.0,
            0.0,
            1.0,
        ];
    }

    // Jacobi SVD fallback on A = Mu^T * Mu.
    let mut a = [0.0_f64; 9];
    for i in 0..3 {
        for j in i..3 {
            let sum = mu[i] * mu[j] + mu[3 + i] * mu[3 + j] + mu[6 + i] * mu[6 + j];
            a[i * 3 + j] = sum;
            a[j * 3 + i] = sum;
        }
    }
    let mut vec = [0.0_f64; 9];
    vec[0] = 1.0;
    vec[4] = 1.0;
    vec[8] = 1.0;
    for _ in 0..12 {
        let (mut p, mut q) = (0usize, 1usize);
        let mut best = a[1].abs();
        let a02 = a[2].abs();
        if a02 > best {
            best = a02;
            p = 0;
            q = 2;
        }
        let a12 = a[5].abs();
        if a12 > best {
            best = a12;
            p = 1;
            q = 2;
        }
        let apq = a[p * 3 + q];
        let app = a[p * 3 + p];
        let aqq = a[q * 3 + q];
        if best <= 1e-15_f64 * (app.abs() + aqq.abs()) {
            break;
        }
        let tau = (aqq - app) / (2.0 * apq);
        let t = if tau >= 0.0 {
            1.0 / (tau + (1.0 + tau * tau).sqrt())
        } else {
            -1.0 / (-tau + (1.0 + tau * tau).sqrt())
        };
        let c = 1.0 / (1.0 + t * t).sqrt();
        let s = t * c;
        a[p * 3 + p] = app - t * apq;
        a[q * 3 + q] = aqq + t * apq;
        a[p * 3 + q] = 0.0;
        a[q * 3 + p] = 0.0;
        let r = 3 - p - q;
        let arp = a[r * 3 + p];
        let arq = a[r * 3 + q];
        let np = c * arp - s * arq;
        let nq = s * arp + c * arq;
        a[r * 3 + p] = np;
        a[p * 3 + r] = np;
        a[r * 3 + q] = nq;
        a[q * 3 + r] = nq;
        for row in 0..3 {
            let vp = vec[row * 3 + p];
            let vq = vec[row * 3 + q];
            vec[row * 3 + p] = c * vp - s * vq;
            vec[row * 3 + q] = s * vp + c * vq;
        }
    }

    const THR2: f64 = SINGULAR_REL_TOL * SINGULAR_REL_TOL;
    let mut res = [0.0_f32; 16];
    res[15] = 1.0;
    for k in 0..3 {
        let vx = vec[k];
        let vy = vec[3 + k];
        let vz = vec[6 + k];
        let mut bx = mu[0] * vx + mu[1] * vy + mu[2] * vz;
        let mut by = mu[3] * vx + mu[4] * vy + mu[5] * vz;
        let mut bz = mu[6] * vx + mu[7] * vy + mu[8] * vz;
        let s2 = bx * bx + by * by + bz * bz;
        if !(s2 > THR2) {
            continue;
        }
        let w = inv_rms / s2;
        bx *= w;
        by *= w;
        bz *= w;
        res[0] += (bx * vx) as f32;
        res[4] += (bx * vy) as f32;
        res[8] += (bx * vz) as f32;
        res[1] += (by * vx) as f32;
        res[5] += (by * vy) as f32;
        res[9] += (by * vz) as f32;
        res[2] += (bz * vx) as f32;
        res[6] += (bz * vy) as f32;
        res[10] += (bz * vz) as f32;
    }
    res
}

fn cofactor_matrix(m: &[f32; 16]) -> [f32; 16] {
    // Column-major: m[col * 4 + row]
    let m00 = m[0];
    let m10 = m[1];
    let m20 = m[2];
    let m01 = m[4];
    let m11 = m[5];
    let m21 = m[6];
    let m02 = m[8];
    let m12 = m[9];
    let m22 = m[10];
    let c00 = m11 * m22 - m12 * m21;
    let c01 = m12 * m20 - m10 * m22;
    let c02 = m10 * m21 - m11 * m20;
    let c10 = m02 * m21 - m01 * m22;
    let c11 = m00 * m22 - m02 * m20;
    let c12 = m01 * m20 - m00 * m21;
    let c20 = m01 * m12 - m02 * m11;
    let c21 = m02 * m10 - m00 * m12;
    let c22 = m00 * m11 - m01 * m10;
    let det = m00 * c00 + m01 * c01 + m02 * c02;
    let sign = if det < 0.0 { -1.0_f32 } else { 1.0_f32 };
    [
        c00 * sign,
        c10 * sign,
        c20 * sign,
        0.0,
        c01 * sign,
        c11 * sign,
        c21 * sign,
        0.0,
        c02 * sign,
        c12 * sign,
        c22 * sign,
        0.0,
        0.0,
        0.0,
        0.0,
        1.0,
    ]
}

#[allow(clippy::too_many_arguments)]
unsafe fn emit_mesh_particle(
    ctx: &BuildContext,
    p: &NativeParticle,
    particle_index: usize,
    draw_index: usize,
    sm: &NativeSourceMesh,
    v0: usize,
    i0: usize,
    outputs: &NativeParticleMeshOutputs,
) -> ([f32; 3], [f32; 3]) {
    let cfg = ctx.cfg;
    let flags = cfg.flags;
    let measured = (flags & BUILD_FLAG_MEASURED) != 0;
    let view = &cfg.view;
    let scale = cfg.emitter_scale;
    let age01 = particle_age01(p);
    let local_vel = vec3_add(p.velocity, p.animated_velocity);
    let world_vel = mat_mul_vec(&cfg.to_world, local_vel);
    let position = mat_mul_point3x4(&cfg.to_world, p.position);
    let stream_size = current_size_3d(ctx, p, age01, local_vel);
    let size = vec3_scale(stream_size, scale);
    let color = current_color(ctx, p, age01, local_vel);
    let (mut sheet_uv, anim_frame) = frame_rect(ctx, p, age01, local_vel, 0);
    let (flip_u, flip_v, flip_w) = eval_flip(cfg, p.random_seed, true);
    let sheet_enabled = (flags & BUILD_FLAG_SHEET_ENABLED) != 0;
    if !measured {
        sheet_uv = apply_flip_uv(sheet_uv, flip_u, flip_v);
    }
    let uv_rect = if !sheet_enabled || (cfg.sheet_uv_channel_mask & 1) != 0 {
        sheet_uv
    } else if !measured {
        apply_flip_uv([0.0, 0.0, 1.0, 1.0], flip_u, flip_v)
    } else {
        [0.0, 0.0, 1.0, 1.0]
    };

    let rotation_3d = (flags & BUILD_FLAG_HAS_3D_ROTATIONS) != 0;
    let mesh_rot = if rotation_3d || p.rotation[0] != 0.0 || p.rotation[1] != 0.0 {
        quat_from_euler_rad([
            p.rotation[0] * RAD_TO_DEG * DEG_TO_RAD,
            p.rotation[1] * RAD_TO_DEG * DEG_TO_RAD,
            p.rotation[2] * RAD_TO_DEG * DEG_TO_RAD,
        ])
    } else {
        quat_angle_axis(p.rotation[2] * RAD_TO_DEG, p.axis_of_rotation)
    };
    let mesh_size = if measured {
        [
            if flip_u {
                -stream_size[0]
            } else {
                stream_size[0]
            },
            if flip_v {
                -stream_size[1]
            } else {
                stream_size[1]
            },
            if flip_w {
                -stream_size[2]
            } else {
                stream_size[2]
            },
        ]
    } else {
        stream_size
    };

    let orientation = match cfg.alignment {
        ALIGN_VIEW => quat_look_rotation(view.forward, view.up),
        ALIGN_LOCAL => [0.0, 0.0, 0.0, 1.0],
        ALIGN_FACING => quat_look_rotation(vec3_sub(position, view.position), view.up),
        ALIGN_VELOCITY if vec3_sqr_mag(world_vel) > 1e-10_f32 => {
            quat_look_rotation(world_vel, [0.0, 1.0, 0.0])
        }
        _ => [0.0, 0.0, 0.0, 1.0],
    };

    let linear = if cfg.alignment == ALIGN_LOCAL {
        mat_mul_4x4(
            &mat_mul_4x4(&cfg.local_frame, &mat_from_quat(mesh_rot)),
            &mat_scale(mesh_size),
        )
    } else if measured {
        let a = mat_mul_4x4(&mat_from_quat(orientation), &mat_scale(scale));
        let b = mat_mul_4x4(&mat_from_quat(mesh_rot), &mat_scale(mesh_size));
        mat_mul_4x4(&a, &b)
    } else {
        let q = quat_mul(orientation, mesh_rot);
        mat_mul_4x4(
            &mat_mul_4x4(&mat_scale(scale), &mat_from_quat(q)),
            &mat_scale(mesh_size),
        )
    };

    if (flags & BUILD_FLAG_WRITE_BAKE_META) != 0 {
        if !outputs.particle_first.is_null() {
            unsafe { *outputs.particle_first.add(draw_index) = v0 as i32 };
        }
        if !outputs.particle_first_index.is_null() {
            unsafe { *outputs.particle_first_index.add(draw_index) = i0 as i32 };
        }
        if !outputs.particle_centres.is_null() {
            unsafe { *outputs.particle_centres.add(draw_index) = position };
        }
        if !outputs.particle_transforms.is_null() {
            unsafe { *outputs.particle_transforms.add(draw_index) = linear };
        }
    }

    let n = sm.vertex_count as usize;
    if n > 0 {
        let normal_mat = if measured {
            pseudo_inverse_transpose_3x3(&linear)
        } else {
            cofactor_matrix(&linear)
        };
        let mut origin = position;
        if measured && (cfg.pivot[0] != 0.0 || cfg.pivot[1] != 0.0 || cfg.pivot[2] != 0.0) {
            let off = [
                cfg.pivot[0] * sm.bounds_size[0],
                cfg.pivot[1] * sm.bounds_size[1],
                -cfg.pivot[2] * sm.bounds_size[2],
            ];
            origin = vec3_add(origin, mat_mul_vec(&linear, off));
        }

        let write_normals = (flags & BUILD_FLAG_STREAM_NORMALS) != 0 && !outputs.normals.is_null();
        let write_tangents =
            (flags & BUILD_FLAG_STREAM_TANGENTS) != 0 && !outputs.tangents.is_null();
        let write_colors = (flags & BUILD_FLAG_STREAM_COLORS) != 0 && !outputs.colors.is_null();
        let fast_uv =
            (flags & BUILD_FLAG_FAST_DEFAULT_UV) != 0 && (flags & BUILD_FLAG_MESH_UV1) == 0;
        let tint = [
            color[0] as f32 / 255.0_f32,
            color[1] as f32 / 255.0_f32,
            color[2] as f32 / 255.0_f32,
            color[3] as f32 / 255.0_f32,
        ];
        let fallback_normal = vec3_neg(view.forward);
        let src_uv0 = sm.uvs[0];
        let src_uv0_len = sm.uv_lens[0] as usize;

        // Split per-attribute loops so every stream is branchless, cache-linear, and
        // auto-vectorizable on ARM64 NEON / x86_64 AVX2.
        let uv0_dst = outputs.uvs[0];
        let src_pos = unsafe { std::slice::from_raw_parts(sm.vertices, n) };
        let dst_pos = unsafe { std::slice::from_raw_parts_mut(outputs.positions.add(v0), n) };
        for (dst, &sv) in dst_pos.iter_mut().zip(src_pos) {
            *dst = vec3_add(origin, mat_mul_vec(&linear, sv));
        }

        if write_normals {
            let dst_nrm = unsafe { std::slice::from_raw_parts_mut(outputs.normals.add(v0), n) };
            let src_len = if sm.normals.is_null() {
                0
            } else {
                (sm.normal_count as usize).min(n)
            };
            if src_len > 0 {
                let src_nrm = unsafe { std::slice::from_raw_parts(sm.normals, src_len) };
                if measured {
                    for (dst, &sn) in dst_nrm[..src_len].iter_mut().zip(src_nrm) {
                        *dst = safe_normalize(mat_mul_vec(&normal_mat, sn));
                    }
                } else {
                    for (dst, &sn) in dst_nrm[..src_len].iter_mut().zip(src_nrm) {
                        *dst = vec3_normalize(mat_mul_vec(&normal_mat, sn));
                    }
                }
            }
            if src_len < n {
                dst_nrm[src_len..].fill(fallback_normal);
            }
        }

        if write_tangents {
            let dst_tan = unsafe { std::slice::from_raw_parts_mut(outputs.tangents.add(v0), n) };
            let src_len = if sm.tangents.is_null() {
                0
            } else {
                (sm.tangent_count as usize).min(n)
            };
            if src_len > 0 {
                let src_tan = unsafe { std::slice::from_raw_parts(sm.tangents, src_len) };
                if measured {
                    for (dst, &tan) in dst_tan[..src_len].iter_mut().zip(src_tan) {
                        let dir =
                            safe_normalize(mat_mul_vec(&normal_mat, [tan[0], tan[1], tan[2]]));
                        *dst = [dir[0], dir[1], dir[2], tan[3]];
                    }
                } else {
                    for (dst, &tan) in dst_tan[..src_len].iter_mut().zip(src_tan) {
                        let dir = vec3_normalize(mat_mul_vec(&linear, [tan[0], tan[1], tan[2]]));
                        *dst = [dir[0], dir[1], dir[2], tan[3]];
                    }
                }
            }
            if src_len < n {
                let fallback_dir = if measured {
                    safe_normalize(mat_mul_vec(&normal_mat, [1.0, 0.0, 0.0]))
                } else {
                    vec3_normalize(mat_mul_vec(&linear, [1.0, 0.0, 0.0]))
                };
                dst_tan[src_len..].fill([fallback_dir[0], fallback_dir[1], fallback_dir[2], -1.0]);
            }
        }

        if write_colors {
            let dst_col = unsafe { std::slice::from_raw_parts_mut(outputs.colors.add(v0), n) };
            let src_len = if sm.colors.is_null() {
                0
            } else {
                (sm.color_count as usize).min(n)
            };
            if src_len == 0 {
                dst_col.fill(color);
            } else {
                let src_col = unsafe { std::slice::from_raw_parts(sm.colors, src_len) };
                for (dst, &sc) in dst_col[..src_len].iter_mut().zip(src_col) {
                    *dst = color32_from_color_round_even([
                        (sc[0] as f32 / 255.0_f32) * tint[0],
                        (sc[1] as f32 / 255.0_f32) * tint[1],
                        (sc[2] as f32 / 255.0_f32) * tint[2],
                        (sc[3] as f32 / 255.0_f32) * tint[3],
                    ]);
                }
                if src_len < n {
                    dst_col[src_len..].fill(color);
                }
            }
        }

        if !uv0_dst.is_null() {
            let dst_uv = unsafe { std::slice::from_raw_parts_mut(uv0_dst.add(v0), n) };
            let src_len = if src_uv0.is_null() {
                0
            } else {
                src_uv0_len.min(n)
            };
            if src_len > 0 {
                let src_u = unsafe { std::slice::from_raw_parts(src_uv0, src_len) };
                let u0 = uv_rect[0];
                let v0_uv = uv_rect[1];
                let su = uv_rect[2];
                let sv = uv_rect[3];
                if u0 == 0.0 && v0_uv == 0.0 && su == 1.0 && sv == 1.0 {
                    for (dst, &t) in dst_uv[..src_len].iter_mut().zip(src_u) {
                        *dst = [t[0], t[1], 0.0, 0.0];
                    }
                } else {
                    for (dst, &t) in dst_uv[..src_len].iter_mut().zip(src_u) {
                        *dst = [u0 + t[0] * su, v0_uv + t[1] * sv, 0.0, 0.0];
                    }
                }
            }
            if src_len < n {
                dst_uv[src_len..].fill([uv_rect[0], uv_rect[1], 0.0, 0.0]);
            }
        }

        // Write indices for this particle's mesh instance.
        let idx_count = sm.index_count as usize;
        if idx_count > 0 && !sm.indices.is_null() {
            let dst_idx = unsafe { outputs.indices.add(i0) };
            let v0_i32 = v0 as i32;
            for k in 0..idx_count {
                unsafe { *dst_idx.add(k) = v0_i32 + *sm.indices.add(k) };
            }
        }

        if !fast_uv {
            let next_uv = if (flags & BUILD_FLAG_NEED_NEXT_UV) != 0 {
                let (nuv, _) = frame_rect(ctx, p, age01, local_vel, 1);
                let raw = if !sheet_enabled || (cfg.sheet_uv_channel_mask & 2) != 0 {
                    nuv
                } else {
                    [0.0, 0.0, 1.0, 1.0]
                };
                if !measured {
                    apply_flip_uv(raw, flip_u, flip_v)
                } else {
                    raw
                }
            } else {
                [0.0, 0.0, 1.0, 1.0]
            };
            // Note: uv0_dst holds mapped base UVs; if uv0_dst is null we pass null.
            let base_uv_ptr = if !uv0_dst.is_null() {
                unsafe { uv0_dst.add(v0) as *const [f32; 4] }
            } else {
                std::ptr::null()
            };
            let col_ptr = if write_colors {
                unsafe { outputs.colors.add(v0) as *const [u8; 4] }
            } else {
                std::ptr::null()
            };
            unsafe {
                write_particle_streams(
                    ctx,
                    p,
                    particle_index,
                    v0,
                    n,
                    position,
                    stream_size,
                    world_vel,
                    age01,
                    anim_frame,
                    sheet_uv,
                    next_uv,
                    base_uv_ptr,
                    col_ptr,
                    color,
                    Some(sm),
                    &outputs.uvs,
                );
            }
        }
    }

    let extent = 0.5_f32 * size[0].abs().max(size[1].abs().max(size[2].abs()));
    let ext = [extent, extent, extent];
    (vec3_sub(position, ext), vec3_add(position, ext))
}

// ---------------------------------------------------------------------------
// Trail & Ribbon geometry builder (`build_trails`)
// ---------------------------------------------------------------------------

#[allow(clippy::too_many_arguments)]
unsafe fn write_trail_streams(
    streams: &[u8],
    uv_channel_count: usize,
    first: usize,
    next: [f32; 3],
    previous: [f32; 3],
    percent: f32,
    width: f32,
    base_uvs: [[f32; 4]; 2],
    color: [u8; 4],
    uv_ptrs: &[*mut [f32; 4]; 8],
) {
    let channels = uv_channel_count.min(8);
    if channels == 0 {
        return;
    }
    for k in 0..2 {
        let vertex = first + k;
        let mut packed = [[0.0_f32; 4]; 8];
        let mut cursor = 0usize;
        for &stream in streams {
            let count = stream_width(stream);
            if count == 0 {
                continue;
            }
            let value = match stream {
                STREAM_UV => base_uvs[k],
                STREAM_NEXT_TRAIL_CENTER => [next[0], next[1], next[2], 0.0],
                STREAM_PREV_TRAIL_CENTER => [previous[0], previous[1], previous[2], 0.0],
                STREAM_PERCENTAGE_ALONG_TRAIL => [percent, 0.0, 0.0, 0.0],
                STREAM_TRAIL_WIDTH => [width, 0.0, 0.0, 0.0],
                STREAM_COLOR_PACKED_TWO_FLOATS => [
                    color[0] as f32 + color[1] as f32 * (0.999_f32 / 255.0_f32),
                    color[2] as f32 + color[3] as f32 * (0.999_f32 / 255.0_f32),
                    0.0,
                    0.0,
                ],
                _ => [0.0; 4],
            };
            for c in 0..count {
                let ch = cursor >> 2;
                if ch < 8 {
                    packed[ch][cursor & 3] = value[c];
                }
                cursor += 1;
            }
        }
        for ch in 0..channels {
            let dst = uv_ptrs[ch];
            if !dst.is_null() {
                unsafe { *dst.add(vertex) = packed[ch] };
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
/// Emits one trail into `outputs` starting at `(*vertex_count, *index_count)`, updating bounds.
/// Returns `false` on bounds/capacity overflow.
#[allow(clippy::too_many_arguments)]
fn emit_single_trail(
    trail: &NativeTrailInput,
    all_points: &[[f32; 3]],
    all_times: &[f32],
    ribbon_widths: &[f32],
    ribbon_colors: &[[u8; 4]],
    cfg: &NativeTrailBuildConfig,
    keys: &[NativeKeyframe],
    color_keys: &[NativeGradientColorKey],
    alpha_keys: &[NativeGradientAlphaKey],
    streams: &[u8],
    outputs: &NativeParticleMeshOutputs,
    s: &mut MeshScratch,
    vertex_count: &mut usize,
    index_count: &mut usize,
    min_pt: &mut [f32; 3],
    max_pt: &mut [f32; 3],
) -> bool {
    let flags = cfg.flags;
    let measured = (flags & TRAIL_FLAG_MEASURED) != 0;
    let linear = (flags & TRAIL_FLAG_LINEAR) != 0;
    let world_space = (flags & TRAIL_FLAG_WORLD_SPACE) != 0;
    let sim_world = (flags & TRAIL_FLAG_SIM_WORLD) != 0;
    let size_affects_width = (flags & TRAIL_FLAG_SIZE_AFFECTS_WIDTH) != 0;
    let write_normals = (flags & TRAIL_FLAG_STREAM_NORMALS) != 0 && !outputs.normals.is_null();
    let write_tangents = (flags & TRAIL_FLAG_STREAM_TANGENTS) != 0 && !outputs.tangents.is_null();
    let write_colors = (flags & TRAIL_FLAG_STREAM_COLORS) != 0 && !outputs.colors.is_null();
    let fast_uv = (flags & TRAIL_FLAG_FAST_DEFAULT_UV) != 0;
    let view = &cfg.view;
    let v_cap = outputs.vertex_capacity as usize;
    let i_cap = outputs.index_capacity as usize;

    let p_cnt = trail.point_count as usize;
    if p_cnt == 0 {
        return true;
    }
    let p_off = trail.point_offset as usize;
    let Some(p_end) = p_off.checked_add(p_cnt) else {
        return false;
    };
    if p_end > all_points.len() {
        return false;
    }
    let t_points = &all_points[p_off..p_end];
    let ribbon = (trail.flags & TRAIL_INPUT_RIBBON) != 0;
    let orphan = (trail.flags & TRAIL_INPUT_ORPHAN) != 0;

    s.trail_points.clear();
    s.trail_widths.clear();
    s.trail_colors.clear();

    let push_pt = |pts: &mut Vec<[f32; 3]>,
                   ws: &mut Vec<f32>,
                   cs: &mut Vec<[u8; 4]>,
                   pt: [f32; 3],
                   w: f32,
                   c: [u8; 4]| {
        if ribbon
            && !pts.is_empty()
            && vec3_sqr_mag(vec3_sub(pt, *pts.last().unwrap())) <= 1e-12_f32
        {
            return;
        }
        pts.push(pt);
        ws.push(w);
        cs.push(c);
    };

    let head_src = if measured && world_space && !sim_world && orphan {
        t_points[p_cnt - 1]
    } else {
        trail.head
    };
    let head = mat_mul_point3x4(&cfg.to_world, head_src);
    push_pt(
        &mut s.trail_points,
        &mut s.trail_widths,
        &mut s.trail_colors,
        head,
        trail.width,
        trail.color,
    );

    if measured && !ribbon {
        for i in (0..p_cnt).rev() {
            let pt = mat_mul_point3x4(&cfg.to_world, t_points[i]);
            push_pt(
                &mut s.trail_points,
                &mut s.trail_widths,
                &mut s.trail_colors,
                pt,
                trail.width,
                trail.color,
            );
        }
        if s.trail_points.len() >= 3 && p_off.saturating_add(2) <= all_times.len() {
            let oldest = all_times[p_off];
            let denom = all_times[p_off + 1] - oldest;
            if denom > 0.0 {
                let lerp_t =
                    clamp01((((cfg.trail_time - oldest as f64) as f32) - trail.lifetime) / denom);
                let last_i = s.trail_points.len() - 1;
                let a = s.trail_points[last_i];
                let b = s.trail_points[last_i - 1];
                s.trail_points[last_i] = vec3_lerp_unclamped(a, b, lerp_t);
            }
        }
    } else {
        let mut newer_time = trail.head_time;
        let cutoff = (cfg.trail_time as f32) - trail.lifetime;
        let r_off = trail.ribbon_offset as usize;
        for i in (0..p_cnt).rev() {
            let pt = mat_mul_point3x4(&cfg.to_world, t_points[i]);
            if !ribbon && p_off + i < all_times.len() && all_times[p_off + i] < cutoff {
                let ti = all_times[p_off + i];
                if newer_time > ti {
                    let prev = *s.trail_points.last().unwrap();
                    let lerped = vec3_lerp_unclamped(pt, prev, (cutoff - ti) / (newer_time - ti));
                    push_pt(
                        &mut s.trail_points,
                        &mut s.trail_widths,
                        &mut s.trail_colors,
                        lerped,
                        trail.width,
                        trail.color,
                    );
                }
                break;
            }
            let (w, c) =
                if ribbon && r_off + i < ribbon_widths.len() && r_off + i < ribbon_colors.len() {
                    (ribbon_widths[r_off + i], ribbon_colors[r_off + i])
                } else {
                    (trail.width, trail.color)
                };
            push_pt(
                &mut s.trail_points,
                &mut s.trail_widths,
                &mut s.trail_colors,
                pt,
                w,
                c,
            );
            if p_off + i < all_times.len() {
                newer_time = all_times[p_off + i];
            }
        }
    }

    let n_pts = s.trail_points.len();
    if n_pts < 2 {
        return true;
    }
    let Some(add_v) = n_pts.checked_mul(2) else {
        return false;
    };
    let Some(add_i) = (n_pts - 1).checked_mul(6) else {
        return false;
    };
    let Some(needed_v) = vertex_count.checked_add(add_v) else {
        return false;
    };
    let Some(needed_i) = index_count.checked_add(add_i) else {
        return false;
    };
    if needed_v > i32::MAX as usize
        || needed_i > i32::MAX as usize
        || needed_v > v_cap
        || needed_i > i_cap
        || outputs.positions.is_null()
        || outputs.indices.is_null()
    {
        return false;
    }

    s.trail_distances.clear();
    let mut total = 0.0_f32;
    s.trail_distances.push(0.0);
    for i in 1..n_pts {
        total += vec3_mag(vec3_sub(s.trail_points[i], s.trail_points[i - 1]));
        s.trail_distances.push(total);
    }

    s.trail_sides.clear();
    if measured {
        let dir_cutoff = if n_pts > 2 { 1e-5_f32 } else { 1e-30_f32 };
        let mut has_prev_dir = false;
        let mut prev_dir = [0.0_f32; 3];
        for i in 0..n_pts - 1 {
            let mut dir = vec3_sub(s.trail_points[i], s.trail_points[i + 1]);
            let mut has_dir = vec3_sqr_mag(dir) >= dir_cutoff;
            if !has_dir && i + 2 < n_pts {
                dir = vec3_sub(s.trail_points[i + 1], s.trail_points[i + 2]);
                has_dir = vec3_sqr_mag(dir) >= dir_cutoff;
            }
            if has_dir {
                has_prev_dir = true;
                prev_dir = dir;
            } else if has_prev_dir {
                dir = prev_dir;
                has_dir = true;
            }
            let (dx, dy, dz) = if has_dir {
                (
                    dot3(dir, view.right),
                    dot3(dir, view.up),
                    -dot3(dir, view.forward),
                )
            } else {
                (1.0_f32, 0.0, 0.0)
            };
            let cam_rel = vec3_sub(s.trail_points[i], view.position);
            let mut cx = dot3(cam_rel, view.right);
            let mut cy = dot3(cam_rel, view.up);
            let mut cz = -dot3(cam_rel, view.forward);
            cx = (if cx < 0.0 { -1.0_f32 } else { 1.0_f32 }) * cx.abs().max(0.01_f32);
            cy = (if cy < 0.0 { -1.0_f32 } else { 1.0_f32 }) * cy.abs().max(0.01_f32);
            cz = (if cz < 0.0 { -1.0_f32 } else { 1.0_f32 }) * cz.abs().max(0.01_f32);
            let sx = cy * dz - cz * dy;
            let sy = cz * dx - cx * dz;
            let slen = (sx * sx + sy * sy).sqrt();
            let side = if slen > 0.0 {
                vec3_add(
                    vec3_scale_scalar(view.right, sx / slen),
                    vec3_scale_scalar(view.up, sy / slen),
                )
            } else {
                vec3_neg(view.up)
            };
            s.trail_sides.push(side);
        }
    } else {
        for i in 0..n_pts - 1 {
            let mut direction = vec3_sub(s.trail_points[i + 1], s.trail_points[i]);
            let mut j = i + 2;
            while vec3_sqr_mag(direction) <= 1e-12_f32 && j < n_pts {
                direction = vec3_sub(s.trail_points[j], s.trail_points[i]);
                j += 1;
            }
            let to_cam = if view.orthographic != 0 {
                vec3_neg(view.forward)
            } else {
                vec3_normalize(vec3_sub(view.position, s.trail_points[i]))
            };
            let mut side = vec3_normalize(cross3(vec3_normalize(direction), to_cam));
            side = vec3_normalize(vec3_sub(
                side,
                vec3_scale_scalar(view.forward, dot3(side, view.forward)),
            ));
            s.trail_sides.push(if vec3_sqr_mag(side) > 0.0 {
                side
            } else {
                view.right
            });
        }
    }

    let ribbon_base_width = if size_affects_width || !measured {
        cfg.maximum_size
    } else {
        1.0_f32
    };
    let smoothing_width = (if ribbon {
        ribbon_base_width * cfg.width_over_trail.scalar
    } else {
        trail.width
    }) * cfg.uniform_scale;

    for i in 1..s.trail_sides.len() {
        let length = s.trail_distances[i + 1] - s.trail_distances[i];
        if smoothing_width <= 0.0 || length >= 2.0_f32 * smoothing_width {
            continue;
        }
        let weight = (length / smoothing_width - 1.0_f32).max(0.0_f32);
        let s_prev = s.trail_sides[i - 1];
        let s_curr = s.trail_sides[i];
        let mean = vec3_scale_scalar(vec3_add(s_prev, s_curr), 0.5_f32);
        s.trail_sides[i - 1] = vec3_normalize(vec3_add(
            mean,
            vec3_scale_scalar(vec3_sub(s_prev, mean), weight),
        ));
        s.trail_sides[i] = vec3_normalize(vec3_add(
            mean,
            vec3_scale_scalar(vec3_sub(s_curr, mean), weight),
        ));
    }

    // Hoist constant width/color modes outside the per-point loop.
    let const_width_eval = if cfg.width_over_trail.mode == crate::particles::CURVE_MODE_CONSTANT {
        Some(cfg.width_over_trail.scalar)
    } else if cfg.width_over_trail.mode == crate::particles::CURVE_MODE_TWO_CONSTANTS {
        Some(evaluate_curve(
            &cfg.width_over_trail,
            keys,
            0.0,
            trail.width_random,
        ))
    } else {
        None
    };
    let const_grad_bytes = if cfg.color_over_trail.mode == GRADIENT_MODE_COLOR
        || cfg.color_over_trail.mode == GRADIENT_MODE_TWO_COLORS
    {
        Some(color_to_bytes(eval_minmax_gradient_float(
            &cfg.color_over_trail,
            color_keys,
            alpha_keys,
            0.0,
            trail.color_random,
        )))
    } else {
        None
    };

    let start = *vertex_count;
    let seg_last = s.trail_sides.len() - 1;
    let inv_total = if total > 0.0 {
        1.0_f32 / total
    } else {
        0.0_f32
    };
    let inv_n_minus_1 = 1.0_f32 / ((n_pts - 1) as f32);
    for i in 0..n_pts {
        let pt = s.trail_points[i];
        let t = if total > 0.0 {
            s.trail_distances[i] * inv_total
        } else {
            0.0
        };
        let prev_pt = s.trail_points[i.saturating_sub(1)];
        let next_pt = s.trail_points[(i + 1).min(n_pts - 1)];
        let to_camera = if measured || view.orthographic != 0 {
            vec3_neg(view.forward)
        } else {
            vec3_normalize(vec3_sub(view.position, pt))
        };
        let mut side = s.trail_sides[i.min(seg_last)];
        let tangent = vec3_normalize(cross3(to_camera, side));
        if i > 0 && i + 1 < n_pts {
            let incoming = s.trail_sides[i - 1];
            let denom = 1.0_f32 + dot3(incoming, side);
            if denom > 1e-6_f32 {
                let d_sub = vec3_sqr_mag(vec3_sub(side, incoming));
                let d_add = vec3_sqr_mag(vec3_add(side, incoming));
                let blend = clamp01(50.0_f32 * d_sub.min(d_add));
                let miter = vec3_scale_scalar(vec3_add(incoming, side), 1.0_f32 / denom);
                side = vec3_lerp_unclamped(incoming, miter, blend);
            }
            let cap_seg = (i - 1).max(1);
            let cap = if smoothing_width > 0.0 {
                (3.0_f32
                    * clamp01(
                        (s.trail_distances[cap_seg] - s.trail_distances[cap_seg - 1])
                            / (2.0_f32 * smoothing_width),
                    ))
                .max(1.0_f32)
            } else {
                3.0_f32
            };
            if vec3_sqr_mag(side) > cap * cap {
                side = vec3_scale_scalar(vec3_normalize(side), cap);
            }
        }

        let width_mult = match const_width_eval {
            Some(w) => w,
            None => evaluate_curve(&cfg.width_over_trail, keys, t, trail.width_random),
        };
        let width = s.trail_widths[i] * cfg.uniform_scale * width_mult;
        let grad_bytes = match const_grad_bytes {
            Some(gb) => gb,
            None => color_to_bytes(eval_minmax_gradient_float(
                &cfg.color_over_trail,
                color_keys,
                alpha_keys,
                t,
                trail.color_random,
            )),
        };
        let tinted = trail_tint(s.trail_colors[i], grad_bytes);
        let c = if linear {
            // Matches `TrailColor(((Color)tinted).linear)` via bit-exact 256-entry LUT.
            color_to_bytes([
                gamma_u8_to_linear(tinted[0]),
                gamma_u8_to_linear(tinted[1]),
                gamma_u8_to_linear(tinted[2]),
                tinted[3] as f32 / 255.0_f32,
            ])
        } else {
            tinted
        };
        let u = match cfg.texture_mode {
            TRAIL_TEX_TILE => s.trail_distances[i] * cfg.texture_scale_x,
            TRAIL_TEX_DISTRIBUTE_PER_SEGMENT => (i as f32) * inv_n_minus_1,
            TRAIL_TEX_REPEAT_PER_SEGMENT => i as f32,
            _ => t,
        };
        let first = *vertex_count;
        let half_side = vec3_scale_scalar(side, width * 0.5_f32);
        let p_top = vec3_add(pt, half_side);
        let p_bot = vec3_sub(pt, half_side);
        let tan4 = [tangent[0], tangent[1], tangent[2], 1.0_f32];
        let uvs2 = [[u, 1.0_f32, 0.0, 0.0], [u, 0.0_f32, 0.0, 0.0]];

        unsafe {
            *outputs.positions.add(first) = p_top;
            *outputs.positions.add(first + 1) = p_bot;
            if write_normals {
                *outputs.normals.add(first) = to_camera;
                *outputs.normals.add(first + 1) = to_camera;
            }
            if write_tangents {
                *outputs.tangents.add(first) = tan4;
                *outputs.tangents.add(first + 1) = tan4;
            }
            if write_colors {
                *outputs.colors.add(first) = c;
                *outputs.colors.add(first + 1) = c;
            }
            if fast_uv {
                if !outputs.uvs[0].is_null() {
                    *outputs.uvs[0].add(first) = uvs2[0];
                    *outputs.uvs[0].add(first + 1) = uvs2[1];
                }
            } else {
                write_trail_streams(
                    streams,
                    cfg.uv_channel_count as usize,
                    first,
                    next_pt,
                    prev_pt,
                    u,
                    width,
                    uvs2,
                    c,
                    &outputs.uvs,
                );
            }
        }
        *vertex_count += 2;
        *min_pt = vec3_min(*min_pt, pt);
        *max_pt = vec3_max(*max_pt, pt);
    }

    for i in 0..n_pts - 1 {
        let a = (start + i * 2) as i32;
        unsafe {
            let dst = outputs.indices.add(*index_count);
            *dst = a;
            *dst.add(1) = a + 2;
            *dst.add(2) = a + 1;
            *dst.add(3) = a + 1;
            *dst.add(4) = a + 2;
            *dst.add(5) = a + 3;
        }
        *index_count += 6;
    }
    true
}

#[allow(clippy::too_many_arguments)]
fn build_trails_impl(
    trails: &[NativeTrailInput],
    all_points: &[[f32; 3]],
    all_times: &[f32],
    ribbon_widths: &[f32],
    ribbon_colors: &[[u8; 4]],
    cfg: &NativeTrailBuildConfig,
    keys: &[NativeKeyframe],
    color_keys: &[NativeGradientColorKey],
    alpha_keys: &[NativeGradientAlphaKey],
    streams: &[u8],
    outputs: &NativeParticleMeshOutputs,
    allow_inner_parallel: bool,
) -> Option<NativeParticleMeshResult> {
    let measured = (cfg.flags & TRAIL_FLAG_MEASURED) != 0;
    let v_cap = outputs.vertex_capacity as usize;
    let i_cap = outputs.index_capacity as usize;

    // For measured PerParticle trails (`!ribbon`), every non-empty trail produces an exact
    // `n_pts = point_count + 1` points (`2 * n_pts` vertices, `6 * (n_pts - 1)` indices), so
    // disjoint output offsets can be precomputed in O(trails.len()) and fanned out across cores.
    let can_parallel = allow_inner_parallel
        && measured
        && trails.len() >= PARALLEL_TRAIL_MIN_TRAILS
        && !outputs.positions.is_null()
        && !outputs.indices.is_null()
        && trails.iter().all(|t| (t.flags & TRAIL_INPUT_RIBBON) == 0);

    if can_parallel {
        // Pre-sum without allocating so short-trail systems stay completely allocation-free.
        let mut total_v = 0usize;
        let mut total_i = 0usize;
        for trail in trails {
            let p_cnt = trail.point_count as usize;
            if p_cnt == 0 {
                continue;
            }
            let p_off = trail.point_offset as usize;
            let p_end = p_off.checked_add(p_cnt)?;
            if p_end > all_points.len() {
                return None;
            }
            let n_pts = p_cnt.checked_add(1)?;
            total_v = total_v.checked_add(n_pts.checked_mul(2)?)?;
            total_i = total_i.checked_add(p_cnt.checked_mul(6)?)?;
        }
        if total_v > i32::MAX as usize
            || total_i > i32::MAX as usize
            || total_v > v_cap
            || total_i > i_cap
        {
            return None;
        }
        if total_v == 0 {
            return Some(NativeParticleMeshResult::default());
        }
        if total_v >= PARALLEL_TRAIL_MIN_VERTS {
            let (min_pt, max_pt) = TRAIL_PARALLEL_SCRATCH.with(|cell| {
                let mut ps = cell.borrow_mut();
                let TrailParallelScratch {
                    v_offsets,
                    i_offsets,
                    chunk_bounds,
                } = &mut *ps;
                v_offsets.clear();
                i_offsets.clear();
                v_offsets.reserve(trails.len());
                i_offsets.reserve(trails.len());
                let mut cur_v = 0usize;
                let mut cur_i = 0usize;
                for trail in trails {
                    v_offsets.push(cur_v);
                    i_offsets.push(cur_i);
                    let p_cnt = trail.point_count as usize;
                    if p_cnt > 0 {
                        cur_v += (p_cnt + 1) * 2;
                        cur_i += p_cnt * 6;
                    }
                }
                let chunks = trails.len().div_ceil(TRAIL_CHUNK_SIZE);
                chunk_bounds.clear();
                chunk_bounds.resize(chunks, ([f32::MAX; 3], [-f32::MAX; 3]));
                let sync_out = SyncOutputs(*outputs);
                #[derive(Clone, Copy)]
                struct MutBoundsPtr(*mut ([f32; 3], [f32; 3]));
                impl MutBoundsPtr {
                    #[inline(always)]
                    fn get(self) -> *mut ([f32; 3], [f32; 3]) {
                        self.0
                    }
                }
                unsafe impl Send for MutBoundsPtr {}
                unsafe impl Sync for MutBoundsPtr {}
                let bounds_ptr = MutBoundsPtr(chunk_bounds.as_mut_ptr());
                let vo_slice = v_offsets.as_slice();
                let io_slice = i_offsets.as_slice();
                unbound_jobs::parallel_for(chunks, |chunk_idx| {
                    let start = chunk_idx * TRAIL_CHUNK_SIZE;
                    let end = (start + TRAIL_CHUNK_SIZE).min(trails.len());
                    let mut cmin = [f32::MAX, f32::MAX, f32::MAX];
                    let mut cmax = [-f32::MAX, -f32::MAX, -f32::MAX];
                    SCRATCH.with(|cell| {
                        let mut guard = cell.borrow_mut();
                        let s = &mut *guard;
                        for ti in start..end {
                            let mut vc = vo_slice[ti];
                            let mut ic = io_slice[ti];
                            let _ = emit_single_trail(
                                &trails[ti],
                                all_points,
                                all_times,
                                ribbon_widths,
                                ribbon_colors,
                                cfg,
                                keys,
                                color_keys,
                                alpha_keys,
                                streams,
                                sync_out.get(),
                                s,
                                &mut vc,
                                &mut ic,
                                &mut cmin,
                                &mut cmax,
                            );
                        }
                    });
                    unsafe { *bounds_ptr.get().add(chunk_idx) = (cmin, cmax) };
                });
                let mut mn = [f32::MAX; 3];
                let mut mx = [-f32::MAX; 3];
                for &(cmin, cmax) in chunk_bounds.iter() {
                    mn = vec3_min(mn, cmin);
                    mx = vec3_max(mx, cmax);
                }
                (mn, mx)
            });
            let last_finite = unsafe { vec3_is_finite(*outputs.positions.add(total_v - 1)) };
            return Some(NativeParticleMeshResult {
                vertex_count: total_v as u32,
                index_count: total_i as u32,
                particle_count: (total_v / 2) as u32,
                last_vertex_finite: if last_finite { 1 } else { 0 },
                center: vec3_scale_scalar(vec3_add(min_pt, max_pt), 0.5_f32),
                _pad: 0,
            });
        }
    }

    let mut vertex_count = 0usize;
    let mut index_count = 0usize;
    let mut min_pt = [f32::MAX, f32::MAX, f32::MAX];
    let mut max_pt = [-f32::MAX, -f32::MAX, -f32::MAX];

    let ok = SCRATCH.with(|cell| {
        let mut guard = cell.borrow_mut();
        let s = &mut *guard;
        for trail in trails {
            if !emit_single_trail(
                trail,
                all_points,
                all_times,
                ribbon_widths,
                ribbon_colors,
                cfg,
                keys,
                color_keys,
                alpha_keys,
                streams,
                outputs,
                s,
                &mut vertex_count,
                &mut index_count,
                &mut min_pt,
                &mut max_pt,
            ) {
                return false;
            }
        }
        true
    });

    if !ok {
        return None;
    }
    if vertex_count == 0 {
        return Some(NativeParticleMeshResult::default());
    }
    let last_finite = unsafe { vec3_is_finite(*outputs.positions.add(vertex_count - 1)) };
    Some(NativeParticleMeshResult {
        vertex_count: vertex_count as u32,
        index_count: index_count as u32,
        particle_count: (vertex_count / 2) as u32,
        last_vertex_finite: if last_finite { 1 } else { 0 },
        center: vec3_scale_scalar(vec3_add(min_pt, max_pt), 0.5_f32),
        _pad: 0,
    })
}

// ---------------------------------------------------------------------------
// Send-safe wrappers for parallel chunk dispatch over disjoint output slices
// ---------------------------------------------------------------------------

#[derive(Clone, Copy)]
struct SyncOutputs(NativeParticleMeshOutputs);
// SAFETY: parallel workers write strictly to disjoint index ranges `[v0..v1]` / `[i0..i1]` / `[d0..d1]`.
unsafe impl Send for SyncOutputs {}
unsafe impl Sync for SyncOutputs {}

impl SyncOutputs {
    #[inline(always)]
    fn get(&self) -> &NativeParticleMeshOutputs {
        &self.0
    }
}

#[derive(Clone, Copy)]
struct SyncPtr<T>(*const T);
unsafe impl<T> Send for SyncPtr<T> {}
unsafe impl<T> Sync for SyncPtr<T> {}

impl<T> SyncPtr<T> {
    #[inline(always)]
    fn get(&self) -> *const T {
        self.0
    }
}

// ---------------------------------------------------------------------------
// FFI entry points
// ---------------------------------------------------------------------------

extern "C" fn ffi_sort_particles(
    particles: *const NativeParticle,
    count: u32,
    sort_mode: u8,
    to_world: *const f32,
    view: *const NativeParticleView,
    out_order: *mut i32,
    out_order_cap: u32,
) -> u32 {
    if particles.is_null()
        || count == 0
        || count > i32::MAX as u32
        || to_world.is_null()
        || view.is_null()
        || out_order.is_null()
    {
        return 0;
    }
    let count_usize = count as usize;
    if (out_order_cap as usize) < count_usize {
        return 0;
    }
    // SAFETY: pointers and lengths validated above; caller keeps arrays pinned for the call.
    let p_slice = unsafe { std::slice::from_raw_parts(particles, count_usize) };
    let mut m = [0.0_f32; 16];
    unsafe { std::ptr::copy_nonoverlapping(to_world, m.as_mut_ptr(), 16) };
    let v = unsafe { *view };
    let written = SCRATCH.with(|cell| {
        let mut s = cell.borrow_mut();
        let MeshScratch {
            order, sort_keys, ..
        } = &mut *s;
        let n = compute_sort_order(p_slice, sort_mode, &m, &v, order, sort_keys);
        unsafe {
            std::ptr::copy_nonoverlapping(order.as_ptr(), out_order, n);
        }
        n
    });
    written as u32
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_build_quads(
    particles: *const NativeParticle,
    count: u32,
    config: *const NativeParticleBuildConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    gradients: *const NativeGradient,
    gradient_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    sprite_rects: *const [f32; 4],
    sprite_rect_count: u32,
    streams: *const u8,
    custom1: *const [f32; 4],
    custom1_len: u32,
    custom2: *const [f32; 4],
    custom2_len: u32,
    outputs: *const NativeParticleMeshOutputs,
    out_result: *mut NativeParticleMeshResult,
) -> u32 {
    build_quads_raw(
        particles,
        count,
        config,
        curves,
        curve_count,
        keys,
        key_count,
        gradients,
        gradient_count,
        color_keys,
        color_key_count,
        alpha_keys,
        alpha_key_count,
        sprite_rects,
        sprite_rect_count,
        streams,
        custom1,
        custom1_len,
        custom2,
        custom2_len,
        outputs,
        out_result,
        true,
    )
}

#[allow(clippy::too_many_arguments)]
fn build_quads_raw(
    particles: *const NativeParticle,
    count: u32,
    config: *const NativeParticleBuildConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    gradients: *const NativeGradient,
    gradient_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    sprite_rects: *const [f32; 4],
    sprite_rect_count: u32,
    streams: *const u8,
    custom1: *const [f32; 4],
    custom1_len: u32,
    custom2: *const [f32; 4],
    custom2_len: u32,
    outputs: *const NativeParticleMeshOutputs,
    out_result: *mut NativeParticleMeshResult,
    allow_inner_parallel: bool,
) -> u32 {
    if out_result.is_null() {
        return 0;
    }
    unsafe { *out_result = NativeParticleMeshResult::default() };
    if particles.is_null()
        || count == 0
        || count > i32::MAX as u32
        || config.is_null()
        || outputs.is_null()
        || curves.is_null()
        || (curve_count as usize) < MESH_CURVE_SLOTS
        || gradients.is_null()
        || (gradient_count as usize) < MESH_GRADIENT_SLOTS
    {
        return 0;
    }

    let cfg = unsafe { &*config };
    let out = unsafe { &*outputs };

    let p_slice = unsafe { std::slice::from_raw_parts(particles, count as usize) };
    let curves_slice = unsafe { std::slice::from_raw_parts(curves, curve_count as usize) };
    let keys_slice = if keys.is_null() || key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(keys, key_count as usize) }
    };
    let grad_slice = unsafe { std::slice::from_raw_parts(gradients, gradient_count as usize) };
    let ck_slice = if color_keys.is_null() || color_key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(color_keys, color_key_count as usize) }
    };
    let ak_slice = if alpha_keys.is_null() || alpha_key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(alpha_keys, alpha_key_count as usize) }
    };
    let sprite_slice = if sprite_rects.is_null() || sprite_rect_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(sprite_rects, sprite_rect_count as usize) }
    };
    let stream_slice = if streams.is_null() || cfg.stream_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(streams, cfg.stream_count as usize) }
    };
    let custom1_slice = if custom1.is_null() || custom1_len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(custom1, custom1_len as usize) }
    };
    let custom2_slice = if custom2.is_null() || custom2_len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(custom2, custom2_len as usize) }
    };

    let ctx = BuildContext {
        cfg,
        curves: curves_slice,
        keys: keys_slice,
        gradients: grad_slice,
        color_keys: ck_slice,
        alpha_keys: ak_slice,
        sprite_rects: sprite_slice,
        streams: stream_slice,
        custom1: custom1_slice,
        custom2: custom2_slice,
    };

    let ok = SCRATCH.with(|cell| {
        let mut s = cell.borrow_mut();
        let MeshScratch {
            order, sort_keys, ..
        } = &mut *s;
        let drawn = compute_sort_order(
            p_slice,
            cfg.sort_mode,
            &cfg.to_world,
            &cfg.view,
            order,
            sort_keys,
        );
        if drawn == 0 {
            return true;
        }
        let Some(needed_v) = drawn.checked_mul(4) else {
            return false;
        };
        let Some(needed_i) = drawn.checked_mul(6) else {
            return false;
        };
        if needed_v > i32::MAX as usize
            || needed_i > i32::MAX as usize
            || needed_v > out.vertex_capacity as usize
            || needed_i > out.index_capacity as usize
            || out.positions.is_null()
            || out.indices.is_null()
        {
            return false;
        }
        if (cfg.flags & BUILD_FLAG_WRITE_BAKE_META) != 0 && drawn > out.particle_capacity as usize {
            return false;
        }

        let pre = QuadPrecomputed::of(cfg);
        let (min_pt, max_pt) = if allow_inner_parallel && drawn >= PARALLEL_QUAD_THRESHOLD {
            let sync_out = SyncOutputs(*out);
            let order_slice = order.as_slice();
            let chunks = drawn.div_ceil(QUAD_CHUNK_SIZE);
            let mut chunk_bounds = vec![([f32::MAX; 3], [-f32::MAX; 3]); chunks];
            #[derive(Clone, Copy)]
            struct MutBoundsPtr(*mut ([f32; 3], [f32; 3]));
            impl MutBoundsPtr {
                #[inline(always)]
                fn get(self) -> *mut ([f32; 3], [f32; 3]) {
                    self.0
                }
            }
            unsafe impl Send for MutBoundsPtr {}
            unsafe impl Sync for MutBoundsPtr {}
            let bounds_ptr = MutBoundsPtr(chunk_bounds.as_mut_ptr());
            unbound_jobs::parallel_for(chunks, |chunk_idx| {
                let start = chunk_idx * QUAD_CHUNK_SIZE;
                let end = (start + QUAD_CHUNK_SIZE).min(drawn);
                let mut cmin = [f32::MAX, f32::MAX, f32::MAX];
                let mut cmax = [-f32::MAX, -f32::MAX, -f32::MAX];
                for draw_idx in start..end {
                    let pi = order_slice[draw_idx] as usize;
                    let (pmin, pmax) = unsafe {
                        emit_quad_particle(&ctx, &pre, &p_slice[pi], pi, draw_idx, sync_out.get())
                    };
                    cmin = vec3_min(cmin, pmin);
                    cmax = vec3_max(cmax, pmax);
                }
                unsafe { *bounds_ptr.get().add(chunk_idx) = (cmin, cmax) };
            });
            let mut mn = [f32::MAX; 3];
            let mut mx = [-f32::MAX; 3];
            for (cmin, cmax) in chunk_bounds {
                mn = vec3_min(mn, cmin);
                mx = vec3_max(mx, cmax);
            }
            (mn, mx)
        } else {
            let mut cmin = [f32::MAX, f32::MAX, f32::MAX];
            let mut cmax = [-f32::MAX, -f32::MAX, -f32::MAX];
            for (draw_idx, &pi_i32) in order.iter().enumerate() {
                let pi = pi_i32 as usize;
                let (pmin, pmax) =
                    unsafe { emit_quad_particle(&ctx, &pre, &p_slice[pi], pi, draw_idx, out) };
                cmin = vec3_min(cmin, pmin);
                cmax = vec3_max(cmax, pmax);
            }
            (cmin, cmax)
        };

        let last_finite = unsafe { vec3_is_finite(*out.positions.add(needed_v - 1)) };
        unsafe {
            *out_result = NativeParticleMeshResult {
                vertex_count: needed_v as u32,
                index_count: needed_i as u32,
                particle_count: drawn as u32,
                last_vertex_finite: if last_finite { 1 } else { 0 },
                center: vec3_scale_scalar(vec3_add(min_pt, max_pt), 0.5_f32),
                _pad: 0,
            };
        }
        true
    });

    if ok { 1 } else { 0 }
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_build_meshes(
    particles: *const NativeParticle,
    count: u32,
    config: *const NativeParticleBuildConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    gradients: *const NativeGradient,
    gradient_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    sprite_rects: *const [f32; 4],
    sprite_rect_count: u32,
    streams: *const u8,
    custom1: *const [f32; 4],
    custom1_len: u32,
    custom2: *const [f32; 4],
    custom2_len: u32,
    source_meshes: *const NativeSourceMesh,
    source_mesh_count: u32,
    outputs: *const NativeParticleMeshOutputs,
    out_result: *mut NativeParticleMeshResult,
) -> u32 {
    build_meshes_raw(
        particles,
        count,
        config,
        curves,
        curve_count,
        keys,
        key_count,
        gradients,
        gradient_count,
        color_keys,
        color_key_count,
        alpha_keys,
        alpha_key_count,
        sprite_rects,
        sprite_rect_count,
        streams,
        custom1,
        custom1_len,
        custom2,
        custom2_len,
        source_meshes,
        source_mesh_count,
        outputs,
        out_result,
        true,
    )
}

#[allow(clippy::too_many_arguments)]
fn build_meshes_raw(
    particles: *const NativeParticle,
    count: u32,
    config: *const NativeParticleBuildConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    gradients: *const NativeGradient,
    gradient_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    sprite_rects: *const [f32; 4],
    sprite_rect_count: u32,
    streams: *const u8,
    custom1: *const [f32; 4],
    custom1_len: u32,
    custom2: *const [f32; 4],
    custom2_len: u32,
    source_meshes: *const NativeSourceMesh,
    source_mesh_count: u32,
    outputs: *const NativeParticleMeshOutputs,
    out_result: *mut NativeParticleMeshResult,
    allow_inner_parallel: bool,
) -> u32 {
    if out_result.is_null() {
        return 0;
    }
    unsafe { *out_result = NativeParticleMeshResult::default() };
    if particles.is_null()
        || count == 0
        || count > i32::MAX as u32
        || config.is_null()
        || outputs.is_null()
        || curves.is_null()
        || (curve_count as usize) < MESH_CURVE_SLOTS
        || gradients.is_null()
        || (gradient_count as usize) < MESH_GRADIENT_SLOTS
        || source_meshes.is_null()
        || source_mesh_count == 0
        || source_mesh_count > i32::MAX as u32
    {
        return 0;
    }

    let cfg = unsafe { &*config };
    let out = unsafe { &*outputs };

    let p_slice = unsafe { std::slice::from_raw_parts(particles, count as usize) };
    let curves_slice = unsafe { std::slice::from_raw_parts(curves, curve_count as usize) };
    let keys_slice = if keys.is_null() || key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(keys, key_count as usize) }
    };
    let grad_slice = unsafe { std::slice::from_raw_parts(gradients, gradient_count as usize) };
    let ck_slice = if color_keys.is_null() || color_key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(color_keys, color_key_count as usize) }
    };
    let ak_slice = if alpha_keys.is_null() || alpha_key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(alpha_keys, alpha_key_count as usize) }
    };
    let sprite_slice = if sprite_rects.is_null() || sprite_rect_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(sprite_rects, sprite_rect_count as usize) }
    };
    let stream_slice = if streams.is_null() || cfg.stream_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(streams, cfg.stream_count as usize) }
    };
    let custom1_slice = if custom1.is_null() || custom1_len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(custom1, custom1_len as usize) }
    };
    let custom2_slice = if custom2.is_null() || custom2_len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(custom2, custom2_len as usize) }
    };
    let meshes_slice =
        unsafe { std::slice::from_raw_parts(source_meshes, source_mesh_count as usize) };
    for sm in meshes_slice {
        if sm.vertex_count > 0 && sm.vertices.is_null() {
            return 0;
        }
        if sm.vertex_count > 0 && sm.index_count > 0 && sm.indices.is_null() {
            return 0;
        }
    }

    let ctx = BuildContext {
        cfg,
        curves: curves_slice,
        keys: keys_slice,
        gradients: grad_slice,
        color_keys: ck_slice,
        alpha_keys: ak_slice,
        sprite_rects: sprite_slice,
        streams: stream_slice,
        custom1: custom1_slice,
        custom2: custom2_slice,
    };

    let ok = SCRATCH.with(|cell| {
        let mut s = cell.borrow_mut();
        let MeshScratch {
            order,
            sort_keys,
            mesh_vert_offsets,
            mesh_idx_offsets,
            mesh_picks,
            ..
        } = &mut *s;
        let drawn = compute_sort_order(
            p_slice,
            cfg.sort_mode,
            &cfg.to_world,
            &cfg.view,
            order,
            sort_keys,
        );
        if drawn == 0 {
            return true;
        }
        if (cfg.flags & BUILD_FLAG_WRITE_BAKE_META) != 0 && drawn > out.particle_capacity as usize {
            return false;
        }

        mesh_vert_offsets.clear();
        mesh_idx_offsets.clear();
        mesh_picks.clear();
        mesh_vert_offsets.reserve(drawn);
        mesh_idx_offsets.reserve(drawn);
        mesh_picks.reserve(drawn);

        let mesh_count_i32 = meshes_slice.len() as i32;
        let mut total_verts = 0usize;
        let mut total_indices = 0usize;
        for &pi_i32 in order.iter() {
            let p = &p_slice[pi_i32 as usize];
            let raw_idx = mesh_index_of(p, cfg.renderer_mesh_count);
            let pick = (raw_idx.min(mesh_count_i32 - 1).rem_euclid(mesh_count_i32)) as usize;
            let sm = &meshes_slice[pick];
            let vc = sm.vertex_count as usize;
            let ic = if vc > 0 { sm.index_count as usize } else { 0 };
            let Some(next_v) = total_verts.checked_add(vc) else {
                return false;
            };
            let Some(next_i) = total_indices.checked_add(ic) else {
                return false;
            };
            if next_v > i32::MAX as usize || next_i > i32::MAX as usize {
                return false;
            }
            mesh_vert_offsets.push(total_verts as u32);
            mesh_idx_offsets.push(total_indices as u32);
            mesh_picks.push(pick as u32);
            total_verts = next_v;
            total_indices = next_i;
        }

        if total_verts > out.vertex_capacity as usize
            || total_indices > out.index_capacity as usize
            || (total_verts > 0 && out.positions.is_null())
            || (total_indices > 0 && out.indices.is_null())
        {
            return false;
        }

        let (min_pt, max_pt) = if allow_inner_parallel
            && total_verts >= PARALLEL_MESH_VERTEX_THRESHOLD
            && drawn >= 2
        {
            let sync_out = SyncOutputs(*out);
            let sync_meshes = SyncPtr(meshes_slice.as_ptr());
            let order_slice = order.as_slice();
            let vo_slice = mesh_vert_offsets.as_slice();
            let io_slice = mesh_idx_offsets.as_slice();
            let picks_slice = mesh_picks.as_slice();
            let avg_verts = (total_verts / drawn).max(1);
            let chunk_size = (MESH_VERTICES_PER_CHUNK / avg_verts).clamp(1, 32);
            let chunks = drawn.div_ceil(chunk_size);
            let mut chunk_bounds = vec![([f32::MAX; 3], [-f32::MAX; 3]); chunks];
            #[derive(Clone, Copy)]
            struct MutBoundsPtr(*mut ([f32; 3], [f32; 3]));
            impl MutBoundsPtr {
                #[inline(always)]
                fn get(self) -> *mut ([f32; 3], [f32; 3]) {
                    self.0
                }
            }
            unsafe impl Send for MutBoundsPtr {}
            unsafe impl Sync for MutBoundsPtr {}
            let bounds_ptr = MutBoundsPtr(chunk_bounds.as_mut_ptr());
            unbound_jobs::parallel_for(chunks, |chunk_idx| {
                let start = chunk_idx * chunk_size;
                let end = (start + chunk_size).min(drawn);
                let mut cmin = [f32::MAX, f32::MAX, f32::MAX];
                let mut cmax = [-f32::MAX, -f32::MAX, -f32::MAX];
                for draw_idx in start..end {
                    let pi = order_slice[draw_idx] as usize;
                    let pick = picks_slice[draw_idx] as usize;
                    let sm = unsafe { &*sync_meshes.get().add(pick) };
                    let (pmin, pmax) = unsafe {
                        emit_mesh_particle(
                            &ctx,
                            &p_slice[pi],
                            pi,
                            draw_idx,
                            sm,
                            vo_slice[draw_idx] as usize,
                            io_slice[draw_idx] as usize,
                            sync_out.get(),
                        )
                    };
                    cmin = vec3_min(cmin, pmin);
                    cmax = vec3_max(cmax, pmax);
                }
                unsafe { *bounds_ptr.get().add(chunk_idx) = (cmin, cmax) };
            });
            let mut mn = [f32::MAX; 3];
            let mut mx = [-f32::MAX; 3];
            for (cmin, cmax) in chunk_bounds {
                mn = vec3_min(mn, cmin);
                mx = vec3_max(mx, cmax);
            }
            (mn, mx)
        } else {
            let mut cmin = [f32::MAX, f32::MAX, f32::MAX];
            let mut cmax = [-f32::MAX, -f32::MAX, -f32::MAX];
            for draw_idx in 0..drawn {
                let pi = order[draw_idx] as usize;
                let pick = mesh_picks[draw_idx] as usize;
                let (pmin, pmax) = unsafe {
                    emit_mesh_particle(
                        &ctx,
                        &p_slice[pi],
                        pi,
                        draw_idx,
                        &meshes_slice[pick],
                        mesh_vert_offsets[draw_idx] as usize,
                        mesh_idx_offsets[draw_idx] as usize,
                        out,
                    )
                };
                cmin = vec3_min(cmin, pmin);
                cmax = vec3_max(cmax, pmax);
            }
            (cmin, cmax)
        };

        let last_finite = if total_verts > 0 {
            unsafe { vec3_is_finite(*out.positions.add(total_verts - 1)) }
        } else {
            true
        };
        unsafe {
            *out_result = NativeParticleMeshResult {
                vertex_count: total_verts as u32,
                index_count: total_indices as u32,
                particle_count: drawn as u32,
                last_vertex_finite: if last_finite { 1 } else { 0 },
                center: vec3_scale_scalar(vec3_add(min_pt, max_pt), 0.5_f32),
                _pad: 0,
            };
        }
        true
    });

    if ok { 1 } else { 0 }
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_build_trails(
    trails: *const NativeTrailInput,
    trail_count: u32,
    points: *const [f32; 3],
    point_count: u32,
    times: *const f32,
    time_count: u32,
    ribbon_widths: *const f32,
    ribbon_colors: *const [u8; 4],
    ribbon_elem_count: u32,
    config: *const NativeTrailBuildConfig,
    keys: *const NativeKeyframe,
    key_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    streams: *const u8,
    outputs: *const NativeParticleMeshOutputs,
    out_result: *mut NativeParticleMeshResult,
) -> u32 {
    build_trails_raw(
        trails,
        trail_count,
        points,
        point_count,
        times,
        time_count,
        ribbon_widths,
        ribbon_colors,
        ribbon_elem_count,
        config,
        keys,
        key_count,
        color_keys,
        color_key_count,
        alpha_keys,
        alpha_key_count,
        streams,
        outputs,
        out_result,
        true,
    )
}

#[allow(clippy::too_many_arguments)]
fn build_trails_raw(
    trails: *const NativeTrailInput,
    trail_count: u32,
    points: *const [f32; 3],
    point_count: u32,
    times: *const f32,
    time_count: u32,
    ribbon_widths: *const f32,
    ribbon_colors: *const [u8; 4],
    ribbon_elem_count: u32,
    config: *const NativeTrailBuildConfig,
    keys: *const NativeKeyframe,
    key_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    streams: *const u8,
    outputs: *const NativeParticleMeshOutputs,
    out_result: *mut NativeParticleMeshResult,
    allow_inner_parallel: bool,
) -> u32 {
    if out_result.is_null() {
        return 0;
    }
    unsafe { *out_result = NativeParticleMeshResult::default() };
    if trails.is_null()
        || trail_count == 0
        || trail_count > i32::MAX as u32
        || config.is_null()
        || outputs.is_null()
    {
        return 0;
    }
    let cfg = unsafe { &*config };
    let out = unsafe { &*outputs };

    let t_slice = unsafe { std::slice::from_raw_parts(trails, trail_count as usize) };
    let pt_slice = if points.is_null() || point_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(points, point_count as usize) }
    };
    let time_slice = if times.is_null() || time_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(times, time_count as usize) }
    };
    let rw_slice = if ribbon_widths.is_null() || ribbon_elem_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(ribbon_widths, ribbon_elem_count as usize) }
    };
    let rc_slice = if ribbon_colors.is_null() || ribbon_elem_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(ribbon_colors, ribbon_elem_count as usize) }
    };
    let keys_slice = if keys.is_null() || key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(keys, key_count as usize) }
    };
    let ck_slice = if color_keys.is_null() || color_key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(color_keys, color_key_count as usize) }
    };
    let ak_slice = if alpha_keys.is_null() || alpha_key_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(alpha_keys, alpha_key_count as usize) }
    };
    let stream_slice = if streams.is_null() || cfg.stream_count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(streams, cfg.stream_count as usize) }
    };

    let Some(res) = build_trails_impl(
        t_slice,
        pt_slice,
        time_slice,
        rw_slice,
        rc_slice,
        cfg,
        keys_slice,
        ck_slice,
        ak_slice,
        stream_slice,
        out,
        allow_inner_parallel,
    ) else {
        return 0;
    };
    unsafe { *out_result = res };
    1
}

// ---------------------------------------------------------------------------
// Retained Native Particle Mesh Staging Store (zero C# output array round-trip)
// ---------------------------------------------------------------------------

/// Borrowed view over a retained native particle/trail mesh staging buffer for direct
/// `unbound-runtime` upload into the render backend.
pub struct NativeParticleMeshSnapshot<'a> {
    pub positions: &'a [[f32; 3]],
    pub normals: &'a [[f32; 3]],
    pub tangents: &'a [[f32; 4]],
    pub colors: &'a [[u8; 4]],
    pub uvs: [&'a [[f32; 4]]; 8],
    pub indices: &'a [i32],
    pub vertex_count: usize,
    pub index_count: usize,
}

struct NativeParticleMeshBuffer {
    positions: Vec<[f32; 3]>,
    normals: Vec<[f32; 3]>,
    tangents: Vec<[f32; 4]>,
    colors: Vec<[u8; 4]>,
    uvs: [Vec<[f32; 4]>; 8],
    indices: Vec<i32>,
    vertex_count: usize,
    index_count: usize,
    has_normals: bool,
    has_tangents: bool,
    has_colors: bool,
    uv_mask: u8,
}

impl NativeParticleMeshBuffer {
    fn new() -> Self {
        Self {
            positions: Vec::new(),
            normals: Vec::new(),
            tangents: Vec::new(),
            colors: Vec::new(),
            uvs: std::array::from_fn(|_| Vec::new()),
            indices: Vec::new(),
            vertex_count: 0,
            index_count: 0,
            has_normals: false,
            has_tangents: false,
            has_colors: false,
            uv_mask: 0,
        }
    }

    fn prepare(
        &mut self,
        needed_verts: usize,
        needed_indices: usize,
        has_normals: bool,
        has_tangents: bool,
        has_colors: bool,
        uv_mask: u8,
    ) -> NativeParticleMeshOutputs {
        self.vertex_count = 0;
        self.index_count = 0;
        self.has_normals = has_normals;
        self.has_tangents = has_tangents;
        self.has_colors = has_colors;
        self.uv_mask = uv_mask;

        if self.positions.len() < needed_verts {
            self.positions.resize(needed_verts, [0.0; 3]);
        }
        if has_normals && self.normals.len() < needed_verts {
            self.normals.resize(needed_verts, [0.0; 3]);
        }
        if has_tangents && self.tangents.len() < needed_verts {
            self.tangents.resize(needed_verts, [0.0; 4]);
        }
        if has_colors && self.colors.len() < needed_verts {
            self.colors.resize(needed_verts, [0; 4]);
        }
        let mut uv_ptrs = [std::ptr::null_mut(); 8];
        for ch in 0..8 {
            if (uv_mask & (1u8 << ch)) != 0 {
                if self.uvs[ch].len() < needed_verts {
                    self.uvs[ch].resize(needed_verts, [0.0; 4]);
                }
                if needed_verts > 0 {
                    uv_ptrs[ch] = self.uvs[ch].as_mut_ptr();
                }
            }
        }
        if self.indices.len() < needed_indices {
            self.indices.resize(needed_indices, 0);
        }

        NativeParticleMeshOutputs {
            positions: if needed_verts > 0 {
                self.positions.as_mut_ptr()
            } else {
                std::ptr::null_mut()
            },
            normals: if has_normals && needed_verts > 0 {
                self.normals.as_mut_ptr()
            } else {
                std::ptr::null_mut()
            },
            tangents: if has_tangents && needed_verts > 0 {
                self.tangents.as_mut_ptr()
            } else {
                std::ptr::null_mut()
            },
            colors: if has_colors && needed_verts > 0 {
                self.colors.as_mut_ptr()
            } else {
                std::ptr::null_mut()
            },
            uvs: uv_ptrs,
            indices: if needed_indices > 0 {
                self.indices.as_mut_ptr()
            } else {
                std::ptr::null_mut()
            },
            vertex_capacity: needed_verts as u32,
            index_capacity: needed_indices as u32,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        }
    }

    fn snapshot(&self) -> NativeParticleMeshSnapshot<'_> {
        let vc = self.vertex_count.min(self.positions.len());
        let ic = self.index_count.min(self.indices.len());
        NativeParticleMeshSnapshot {
            positions: &self.positions[..vc],
            normals: if self.has_normals && self.normals.len() >= vc {
                &self.normals[..vc]
            } else {
                &[]
            },
            tangents: if self.has_tangents && self.tangents.len() >= vc {
                &self.tangents[..vc]
            } else {
                &[]
            },
            colors: if self.has_colors && self.colors.len() >= vc {
                &self.colors[..vc]
            } else {
                &[]
            },
            uvs: std::array::from_fn(|ch| {
                if (self.uv_mask & (1u8 << ch)) != 0 && self.uvs[ch].len() >= vc {
                    &self.uvs[ch][..vc]
                } else {
                    &[]
                }
            }),
            indices: &self.indices[..ic],
            vertex_count: vc,
            index_count: ic,
        }
    }
}

struct ParticleMeshStore {
    next_id: u64,
    buffers: HashMap<u64, NativeParticleMeshBuffer>,
}

static PARTICLE_MESH_STORE: OnceLock<Mutex<ParticleMeshStore>> = OnceLock::new();

fn particle_mesh_store() -> &'static Mutex<ParticleMeshStore> {
    PARTICLE_MESH_STORE.get_or_init(|| {
        Mutex::new(ParticleMeshStore {
            next_id: 1,
            buffers: HashMap::new(),
        })
    })
}

/// Grants `unbound-runtime` direct read access to a retained native particle/trail mesh buffer
/// so `upload_mesh` can upload straight to the render backend without managed copies.
pub fn with_native_mesh<R>(
    buffer_id: u64,
    f: impl FnOnce(&NativeParticleMeshSnapshot<'_>) -> R,
) -> Option<R> {
    if buffer_id == 0 {
        return None;
    }
    let store = particle_mesh_store()
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    let buf = store.buffers.get(&buffer_id)?;
    let snap = buf.snapshot();
    Some(f(&snap))
}

extern "C" fn ffi_buffer_create() -> u64 {
    ffi_guard!("particle_mesh_buffer_create", 0, {
        let mut store = particle_mesh_store()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let id = store.next_id;
        store.next_id = store.next_id.wrapping_add(1).max(1);
        store.buffers.insert(id, NativeParticleMeshBuffer::new());
        id
    })
}

extern "C" fn ffi_buffer_destroy(id: u64) {
    ffi_guard!("particle_mesh_buffer_destroy", (), {
        if id == 0 {
            return;
        }
        let mut store = particle_mesh_store()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        store.buffers.remove(&id);
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_build_quads_native(
    buffer_id: u64,
    needed_verts: u32,
    needed_indices: u32,
    uv_channel_mask: u8,
    particles: *const NativeParticle,
    count: u32,
    config: *const NativeParticleBuildConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    gradients: *const NativeGradient,
    gradient_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    sprite_rects: *const [f32; 4],
    sprite_rect_count: u32,
    streams: *const u8,
    custom1: *const [f32; 4],
    custom1_len: u32,
    custom2: *const [f32; 4],
    custom2_len: u32,
    out_result: *mut NativeParticleMeshResult,
) -> u32 {
    ffi_guard!("particle_build_quads_native", 0, {
        if buffer_id == 0 || config.is_null() || out_result.is_null() {
            return 0;
        }
        let cfg = unsafe { &*config };
        let mut store = particle_mesh_store()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let Some(buf) = store.buffers.get_mut(&buffer_id) else {
            return 0;
        };
        let outputs = buf.prepare(
            needed_verts as usize,
            needed_indices as usize,
            (cfg.flags & BUILD_FLAG_STREAM_NORMALS) != 0,
            (cfg.flags & BUILD_FLAG_STREAM_TANGENTS) != 0,
            (cfg.flags & BUILD_FLAG_STREAM_COLORS) != 0,
            uv_channel_mask,
        );
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_quads(
            particles,
            count,
            config,
            curves,
            curve_count,
            keys,
            key_count,
            gradients,
            gradient_count,
            color_keys,
            color_key_count,
            alpha_keys,
            alpha_key_count,
            sprite_rects,
            sprite_rect_count,
            streams,
            custom1,
            custom1_len,
            custom2,
            custom2_len,
            &outputs,
            &mut res,
        );
        if ok != 0 {
            buf.vertex_count = res.vertex_count as usize;
            buf.index_count = res.index_count as usize;
            unsafe { *out_result = res };
        }
        ok
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_build_meshes_native(
    buffer_id: u64,
    needed_verts: u32,
    needed_indices: u32,
    uv_channel_mask: u8,
    particles: *const NativeParticle,
    count: u32,
    config: *const NativeParticleBuildConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    gradients: *const NativeGradient,
    gradient_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    sprite_rects: *const [f32; 4],
    sprite_rect_count: u32,
    streams: *const u8,
    custom1: *const [f32; 4],
    custom1_len: u32,
    custom2: *const [f32; 4],
    custom2_len: u32,
    source_meshes: *const NativeSourceMesh,
    source_mesh_count: u32,
    out_result: *mut NativeParticleMeshResult,
) -> u32 {
    ffi_guard!("particle_build_meshes_native", 0, {
        if buffer_id == 0 || config.is_null() || out_result.is_null() {
            return 0;
        }
        let cfg = unsafe { &*config };
        let mut store = particle_mesh_store()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let Some(buf) = store.buffers.get_mut(&buffer_id) else {
            return 0;
        };
        let outputs = buf.prepare(
            needed_verts as usize,
            needed_indices as usize,
            (cfg.flags & BUILD_FLAG_STREAM_NORMALS) != 0,
            (cfg.flags & BUILD_FLAG_STREAM_TANGENTS) != 0,
            (cfg.flags & BUILD_FLAG_STREAM_COLORS) != 0,
            uv_channel_mask,
        );
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_meshes(
            particles,
            count,
            config,
            curves,
            curve_count,
            keys,
            key_count,
            gradients,
            gradient_count,
            color_keys,
            color_key_count,
            alpha_keys,
            alpha_key_count,
            sprite_rects,
            sprite_rect_count,
            streams,
            custom1,
            custom1_len,
            custom2,
            custom2_len,
            source_meshes,
            source_mesh_count,
            &outputs,
            &mut res,
        );
        if ok != 0 {
            buf.vertex_count = res.vertex_count as usize;
            buf.index_count = res.index_count as usize;
            unsafe { *out_result = res };
        }
        ok
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn ffi_build_trails_native(
    buffer_id: u64,
    needed_verts: u32,
    needed_indices: u32,
    uv_channel_mask: u8,
    trails: *const NativeTrailInput,
    trail_count: u32,
    points: *const [f32; 3],
    point_count: u32,
    times: *const f32,
    time_count: u32,
    ribbon_widths: *const f32,
    ribbon_colors: *const [u8; 4],
    ribbon_elem_count: u32,
    config: *const NativeTrailBuildConfig,
    keys: *const NativeKeyframe,
    key_count: u32,
    color_keys: *const NativeGradientColorKey,
    color_key_count: u32,
    alpha_keys: *const NativeGradientAlphaKey,
    alpha_key_count: u32,
    streams: *const u8,
    out_result: *mut NativeParticleMeshResult,
) -> u32 {
    ffi_guard!("particle_build_trails_native", 0, {
        if buffer_id == 0 || config.is_null() || out_result.is_null() {
            return 0;
        }
        let cfg = unsafe { &*config };
        let mut store = particle_mesh_store()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let Some(buf) = store.buffers.get_mut(&buffer_id) else {
            return 0;
        };
        let outputs = buf.prepare(
            needed_verts as usize,
            needed_indices as usize,
            (cfg.flags & TRAIL_FLAG_STREAM_NORMALS) != 0,
            (cfg.flags & TRAIL_FLAG_STREAM_TANGENTS) != 0,
            (cfg.flags & TRAIL_FLAG_STREAM_COLORS) != 0,
            uv_channel_mask,
        );
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_trails(
            trails,
            trail_count,
            points,
            point_count,
            times,
            time_count,
            ribbon_widths,
            ribbon_colors,
            ribbon_elem_count,
            config,
            keys,
            key_count,
            color_keys,
            color_key_count,
            alpha_keys,
            alpha_key_count,
            streams,
            &outputs,
            &mut res,
        );
        if ok != 0 {
            buf.vertex_count = res.vertex_count as usize;
            buf.index_count = res.index_count as usize;
            unsafe { *out_result = res };
        }
        ok
    })
}

extern "C" fn ffi_reset_buffers() {
    ffi_guard!("particle_mesh_reset_buffers", (), {
        let mut store = particle_mesh_store()
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        store.buffers.clear();
    })
}

// ---------------------------------------------------------------------------
// Parallel Batched Particle Geometry Build (cross-system fan-out across cores)
// ---------------------------------------------------------------------------

pub const BATCH_JOB_QUADS: u8 = 0;
pub const BATCH_JOB_MESHES: u8 = 1;
pub const BATCH_JOB_TRAILS: u8 = 2;

/// Descriptor for one particle/mesh/trail geometry build inside a parallel camera batch.
/// Mirrored in `managed/UnityEngine/Particles/ParticleMeshNative.cs`.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeParticleMeshBatchJob {
    pub mesh_handle: u64,
    pub particles: *const NativeParticle,
    pub custom1: *const [f32; 4],
    pub custom2: *const [f32; 4],
    pub particle_count: u32,
    pub custom1_len: u32,
    pub custom2_len: u32,
    pub needed_verts: u32,
    pub needed_indices: u32,
    pub cfg_index: u32,
    pub curve_offset: u32,
    pub curve_count: u32,
    pub gradient_offset: u32,
    pub gradient_count: u32,
    pub sprite_rect_offset: u32,
    pub sprite_rect_count: u32,
    pub stream_offset: u32,
    pub source_mesh_offset: u32,
    pub source_mesh_count: u32,
    pub trail_input_offset: u32,
    pub trail_input_count: u32,
    pub kind: u8,
    pub uv_channel_mask: u8,
    pub _pad0: u8,
    pub _pad1: u8,
}

/// Request payload for building and packing a batch of visible particle/trail meshes in parallel.
/// Mirrored in `managed/UnityEngine/Particles/ParticleMeshNative.cs`.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeParticleMeshBatchRequest {
    pub struct_size: u32,
    pub job_size: u32,
    pub jobs: *const NativeParticleMeshBatchJob,
    pub job_count: u32,
    pub quad_cfg_count: u32,
    pub quad_cfgs: *const NativeParticleBuildConfig,
    pub trail_cfgs: *const NativeTrailBuildConfig,
    pub trail_cfg_count: u32,
    pub curve_count: u32,
    pub curves: *const NativeCurve,
    pub keys: *const NativeKeyframe,
    pub key_count: u32,
    pub gradient_count: u32,
    pub gradients: *const NativeGradient,
    pub color_keys: *const NativeGradientColorKey,
    pub color_key_count: u32,
    pub alpha_key_count: u32,
    pub alpha_keys: *const NativeGradientAlphaKey,
    pub sprite_rects: *const [f32; 4],
    pub sprite_rect_count: u32,
    pub stream_count: u32,
    pub streams: *const u8,
    pub source_meshes: *const NativeSourceMesh,
    pub source_mesh_count: u32,
    pub trail_input_count: u32,
    pub trail_inputs: *const NativeTrailInput,
    pub trail_points: *const [f32; 3],
    pub trail_point_count: u32,
    pub trail_time_count: u32,
    pub trail_times: *const f32,
    pub ribbon_widths: *const f32,
    pub ribbon_colors: *const [u8; 4],
    pub ribbon_elem_count: u32,
    pub _pad: u32,
    pub out_results: *mut NativeParticleMeshResult,
    pub out_status: *mut u8,
}

thread_local! {
    static WORKER_MESH_BUF: RefCell<NativeParticleMeshBuffer> = RefCell::new(NativeParticleMeshBuffer::new());
    static BATCH_DISPATCH_ORDER: RefCell<Vec<usize>> = const { RefCell::new(Vec::new()) };
}

/// Builds every job in `req` into thread-local native staging buffers in parallel across
/// `unbound-jobs`, invoking `pack_job` on the worker thread while vertex slices are hot in cache.
///
/// # Safety
/// All non-null pointers in `req` and its `jobs` must remain valid and immutable (outputs disjoint
/// and writable) for the duration of this synchronous call.
pub unsafe fn build_batch_parallel<T: Send>(
    req: &NativeParticleMeshBatchRequest,
    pack_job: impl Fn(usize, u64, &NativeParticleMeshSnapshot<'_>) -> Option<T> + Sync,
) -> Option<Vec<(u64, T)>> {
    if req.struct_size as usize != std::mem::size_of::<NativeParticleMeshBatchRequest>()
        || req.job_size as usize != std::mem::size_of::<NativeParticleMeshBatchJob>()
    {
        return None;
    }
    let job_count = req.job_count as usize;
    if job_count == 0 {
        return Some(Vec::new());
    }
    if req.jobs.is_null() || req.out_results.is_null() || req.out_status.is_null() {
        return None;
    }

    #[derive(Clone, Copy)]
    struct SyncReq(*const NativeParticleMeshBatchRequest);
    impl SyncReq {
        #[inline(always)]
        fn get(self) -> *const NativeParticleMeshBatchRequest {
            self.0
        }
    }
    unsafe impl Send for SyncReq {}
    unsafe impl Sync for SyncReq {}

    struct SyncSlots<U>(*mut Option<(u64, U)>);
    impl<U> Clone for SyncSlots<U> {
        #[inline(always)]
        fn clone(&self) -> Self {
            *self
        }
    }
    impl<U> Copy for SyncSlots<U> {}
    impl<U> SyncSlots<U> {
        #[inline(always)]
        fn get(self) -> *mut Option<(u64, U)> {
            self.0
        }
    }
    unsafe impl<U: Send> Send for SyncSlots<U> {}
    unsafe impl<U: Send> Sync for SyncSlots<U> {}

    let jobs = unsafe { std::slice::from_raw_parts(req.jobs, job_count) };
    let mut slots: Vec<Option<(u64, T)>> = Vec::with_capacity(job_count);
    slots.resize_with(job_count, || None);

    let sync_req = SyncReq(req as *const NativeParticleMeshBatchRequest);
    let sync_slots = SyncSlots(slots.as_mut_ptr());
    let pack_ref = &pack_job;

    let run_one = |job_idx: usize, allow_inner_parallel: bool| {
        let req = unsafe { &*sync_req.get() };
        let job = unsafe { &*req.jobs.add(job_idx) };
        let mut res = NativeParticleMeshResult::default();
        let mut ok: u32 = 0;

        let packed = WORKER_MESH_BUF.with(|cell| {
            let mut buf = cell.borrow_mut();
            let (has_normals, has_tangents, has_colors, job_stream_count) = match job.kind {
                BATCH_JOB_QUADS | BATCH_JOB_MESHES => {
                    if req.quad_cfgs.is_null() || job.cfg_index >= req.quad_cfg_count {
                        return None;
                    }
                    let cfg = unsafe { &*req.quad_cfgs.add(job.cfg_index as usize) };
                    (
                        (cfg.flags & BUILD_FLAG_STREAM_NORMALS) != 0,
                        (cfg.flags & BUILD_FLAG_STREAM_TANGENTS) != 0,
                        (cfg.flags & BUILD_FLAG_STREAM_COLORS) != 0,
                        cfg.stream_count as u32,
                    )
                }
                BATCH_JOB_TRAILS => {
                    if req.trail_cfgs.is_null() || job.cfg_index >= req.trail_cfg_count {
                        return None;
                    }
                    let cfg = unsafe { &*req.trail_cfgs.add(job.cfg_index as usize) };
                    (
                        (cfg.flags & TRAIL_FLAG_STREAM_NORMALS) != 0,
                        (cfg.flags & TRAIL_FLAG_STREAM_TANGENTS) != 0,
                        (cfg.flags & TRAIL_FLAG_STREAM_COLORS) != 0,
                        cfg.stream_count as u32,
                    )
                }
                _ => return None,
            };

            if job_stream_count > 0
                && (req.streams.is_null()
                    || job
                        .stream_offset
                        .checked_add(job_stream_count)
                        .is_none_or(|end| end > req.stream_count))
            {
                return None;
            }

            let outputs = buf.prepare(
                job.needed_verts as usize,
                job.needed_indices as usize,
                has_normals,
                has_tangents,
                has_colors,
                job.uv_channel_mask,
            );

            let streams_ptr = if job_stream_count == 0 || req.streams.is_null() {
                std::ptr::null()
            } else {
                unsafe { req.streams.add(job.stream_offset as usize) }
            };

            ok = match job.kind {
                BATCH_JOB_QUADS => {
                    if req.curves.is_null()
                        || req.gradients.is_null()
                        || job
                            .curve_offset
                            .checked_add(job.curve_count)
                            .is_none_or(|end| end > req.curve_count)
                        || job
                            .gradient_offset
                            .checked_add(job.gradient_count)
                            .is_none_or(|end| end > req.gradient_count)
                        || job
                            .sprite_rect_offset
                            .checked_add(job.sprite_rect_count)
                            .is_none_or(|end| end > req.sprite_rect_count)
                    {
                        0
                    } else {
                        let cfg_ptr = unsafe { req.quad_cfgs.add(job.cfg_index as usize) };
                        let curves_ptr = unsafe { req.curves.add(job.curve_offset as usize) };
                        let grads_ptr = unsafe { req.gradients.add(job.gradient_offset as usize) };
                        let sprites_ptr =
                            if req.sprite_rects.is_null() || job.sprite_rect_count == 0 {
                                std::ptr::null()
                            } else {
                                unsafe { req.sprite_rects.add(job.sprite_rect_offset as usize) }
                            };
                        build_quads_raw(
                            job.particles,
                            job.particle_count,
                            cfg_ptr,
                            curves_ptr,
                            job.curve_count,
                            req.keys,
                            req.key_count,
                            grads_ptr,
                            job.gradient_count,
                            req.color_keys,
                            req.color_key_count,
                            req.alpha_keys,
                            req.alpha_key_count,
                            sprites_ptr,
                            job.sprite_rect_count,
                            streams_ptr,
                            job.custom1,
                            job.custom1_len,
                            job.custom2,
                            job.custom2_len,
                            &outputs,
                            &mut res,
                            allow_inner_parallel,
                        )
                    }
                }
                BATCH_JOB_MESHES => {
                    if req.curves.is_null()
                        || req.gradients.is_null()
                        || req.source_meshes.is_null()
                        || job
                            .curve_offset
                            .checked_add(job.curve_count)
                            .is_none_or(|end| end > req.curve_count)
                        || job
                            .gradient_offset
                            .checked_add(job.gradient_count)
                            .is_none_or(|end| end > req.gradient_count)
                        || job
                            .sprite_rect_offset
                            .checked_add(job.sprite_rect_count)
                            .is_none_or(|end| end > req.sprite_rect_count)
                        || job
                            .source_mesh_offset
                            .checked_add(job.source_mesh_count)
                            .is_none_or(|end| end > req.source_mesh_count)
                    {
                        0
                    } else {
                        let cfg_ptr = unsafe { req.quad_cfgs.add(job.cfg_index as usize) };
                        let curves_ptr = unsafe { req.curves.add(job.curve_offset as usize) };
                        let grads_ptr = unsafe { req.gradients.add(job.gradient_offset as usize) };
                        let sprites_ptr =
                            if req.sprite_rects.is_null() || job.sprite_rect_count == 0 {
                                std::ptr::null()
                            } else {
                                unsafe { req.sprite_rects.add(job.sprite_rect_offset as usize) }
                            };
                        let sm_ptr =
                            unsafe { req.source_meshes.add(job.source_mesh_offset as usize) };
                        build_meshes_raw(
                            job.particles,
                            job.particle_count,
                            cfg_ptr,
                            curves_ptr,
                            job.curve_count,
                            req.keys,
                            req.key_count,
                            grads_ptr,
                            job.gradient_count,
                            req.color_keys,
                            req.color_key_count,
                            req.alpha_keys,
                            req.alpha_key_count,
                            sprites_ptr,
                            job.sprite_rect_count,
                            streams_ptr,
                            job.custom1,
                            job.custom1_len,
                            job.custom2,
                            job.custom2_len,
                            sm_ptr,
                            job.source_mesh_count,
                            &outputs,
                            &mut res,
                            allow_inner_parallel,
                        )
                    }
                }
                BATCH_JOB_TRAILS => {
                    if req.trail_inputs.is_null()
                        || job
                            .trail_input_offset
                            .checked_add(job.trail_input_count)
                            .is_none_or(|end| end > req.trail_input_count)
                    {
                        0
                    } else {
                        let cfg_ptr = unsafe { req.trail_cfgs.add(job.cfg_index as usize) };
                        let ti_ptr =
                            unsafe { req.trail_inputs.add(job.trail_input_offset as usize) };
                        build_trails_raw(
                            ti_ptr,
                            job.trail_input_count,
                            req.trail_points,
                            req.trail_point_count,
                            req.trail_times,
                            req.trail_time_count,
                            req.ribbon_widths,
                            req.ribbon_colors,
                            req.ribbon_elem_count,
                            cfg_ptr,
                            req.keys,
                            req.key_count,
                            req.color_keys,
                            req.color_key_count,
                            req.alpha_keys,
                            req.alpha_key_count,
                            streams_ptr,
                            &outputs,
                            &mut res,
                            allow_inner_parallel,
                        )
                    }
                }
                _ => 0,
            };

            if ok == 0 {
                return None;
            }
            buf.vertex_count = res.vertex_count as usize;
            buf.index_count = res.index_count as usize;
            if res.vertex_count > 0 && job.mesh_handle != 0 {
                let snap = buf.snapshot();
                pack_ref(job_idx, job.mesh_handle, &snap).map(|v| (job.mesh_handle, v))
            } else {
                None
            }
        });

        unsafe {
            *req.out_results.add(job_idx) = res;
            *req.out_status.add(job_idx) = if ok != 0 { 1 } else { 0 };
            if packed.is_some() {
                *sync_slots.get().add(job_idx) = packed;
            }
        }
    };

    if job_count == 1 {
        run_one(0, true);
    } else {
        // Schedule heaviest jobs (by needed vertex count) first so long mesh/trail jobs overlap
        // cleanly with smaller quad jobs across worker cores. Take the scratch `Vec` out before
        // `parallel_for` so no `RefCell` borrow is held across work-stealing execution.
        let mut order = BATCH_DISPATCH_ORDER.with(|cell| {
            cell.try_borrow_mut()
                .map(|mut v| std::mem::take(&mut *v))
                .unwrap_or_default()
        });
        order.clear();
        order.extend(0..job_count);
        order.sort_unstable_by(|&a, &b| jobs[b].needed_verts.cmp(&jobs[a].needed_verts));
        let order_slice = order.as_slice();
        unbound_jobs::parallel_for(job_count, |dispatch_idx| {
            run_one(order_slice[dispatch_idx], false);
        });
        BATCH_DISPATCH_ORDER.with(|cell| {
            if let Ok(mut slot) = cell.try_borrow_mut()
                && order.capacity() > slot.capacity()
            {
                *slot = order;
            }
        });
    }

    let mut uploads = Vec::with_capacity(job_count);
    for slot in slots {
        if let Some(item) = slot {
            uploads.push(item);
        }
    }
    Some(uploads)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn identity_mat() -> [f32; 16] {
        [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ]
    }

    fn default_view() -> NativeParticleView {
        NativeParticleView {
            position: [0.0, 0.0, -10.0],
            orthographic: 0,
            right: [1.0, 0.0, 0.0],
            orthographic_size: 5.0,
            up: [0.0, 1.0, 0.0],
            tan_half_fov: 0.57735026,
            forward: [0.0, 0.0, 1.0],
            aspect: 1.5,
            velocity: [0.0, 0.0, 0.0],
            _pad: 0,
        }
    }

    fn sample_particle(i: usize) -> NativeParticle {
        NativeParticle {
            position: [
                (i as f32) * 0.13 - 5.0,
                ((i * 7) % 19) as f32 * 0.25,
                ((i * 11) % 23) as f32 * 0.3,
            ],
            velocity: [1.5, -0.4 + (i % 5) as f32 * 0.2, 0.8],
            animated_velocity: [0.1, 0.2, -0.1],
            inherited_velocity: [0.0; 3],
            noise_impulse: [0.2, -0.1, 0.3],
            noise_sum: [0.4, 0.5, -0.2],
            axis_of_rotation: [0.0, 1.0, 0.0],
            rotation: [
                0.1 * (i % 7) as f32,
                0.2 * (i % 5) as f32,
                0.3 * (i % 11) as f32,
            ],
            angular_velocity: [0.0, 0.0, 0.5],
            start_size: [0.5 + (i % 4) as f32 * 0.25, 0.6, 0.7],
            start_color: [220, 160, 90, 200],
            random_seed: (i as u32).wrapping_mul(2654435761).wrapping_add(17),
            parent_random_seed: 1,
            lifetime: 2.0,
            start_lifetime: 4.0,
            age_percent: ((i % 99) as f32) + 0.5,
            inv_start_lifetime: 0.25,
            mesh_index: 0,
            emit_accumulator0: 0.0,
            emit_accumulator1: 0.0,
            flags: FLAG_AGE_INITIALIZED,
            trail_id: 0,
            custom_run: 0,
            custom_age: 0.5,
        }
    }

    #[test]
    fn ffi_abi_sizes_and_null_pointer_safety() {
        let a = api();
        assert_eq!(a.version, PARTICLE_MESH_API_VERSION);
        assert_eq!(a.gradient_size, 72);
        assert_eq!(a.result_size, 32);
        assert_eq!(a.trail_input_size, 52);

        // Null pointer safety on every FFI entry point.
        assert_eq!(
            (a.sort_particles)(
                std::ptr::null(),
                4,
                SORT_MODE_DISTANCE,
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null_mut(),
                0
            ),
            0
        );

        let mut res = NativeParticleMeshResult::default();
        assert_eq!(
            (a.build_quads)(
                std::ptr::null(),
                10,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                &mut res
            ),
            0
        );
        assert_eq!(res.vertex_count, 0);

        assert_eq!(
            (a.build_meshes)(
                std::ptr::null(),
                10,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                &mut res
            ),
            0
        );
        assert_eq!(res.vertex_count, 0);

        assert_eq!(
            (a.build_trails)(
                std::ptr::null(),
                2,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                &mut res
            ),
            0
        );
        assert_eq!(res.vertex_count, 0);
    }

    #[test]
    fn parallel_quads_match_sequential_bit_for_bit() {
        let n = PARALLEL_QUAD_THRESHOLD + 257;
        let particles: Vec<NativeParticle> = (0..n).map(sample_particle).collect();
        let curves = [NativeCurve::default(); MESH_CURVE_SLOTS];
        let gradients = [NativeGradient::default(); MESH_GRADIENT_SLOTS];
        let streams = [STREAM_POSITION, STREAM_NORMAL, STREAM_COLOR, STREAM_UV];
        let cfg = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED
                | BUILD_FLAG_STREAM_NORMALS
                | BUILD_FLAG_STREAM_COLORS
                | BUILD_FLAG_FAST_DEFAULT_UV,
            render_mode: RENDER_MODE_BILLBOARD,
            sort_mode: SORT_MODE_DISTANCE,
            alignment: ALIGN_VIEW,
            stream_count: streams.len() as u8,
            uv_channel_count: 1,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.2, 0.8, 1.0],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            max_particle_size: 0.5,
            normal_direction: 0.5,
            length_scale: 2.0,
            view: default_view(),
            ..Default::default()
        };

        let mut par_pos = vec![[0.0_f32; 3]; n * 4];
        let mut par_nrm = vec![[0.0_f32; 3]; n * 4];
        let mut par_col = vec![[0u8; 4]; n * 4];
        let mut par_uv0 = vec![[0.0_f32; 4]; n * 4];
        let mut par_idx = vec![0i32; n * 6];
        let par_out = NativeParticleMeshOutputs {
            positions: par_pos.as_mut_ptr(),
            normals: par_nrm.as_mut_ptr(),
            tangents: std::ptr::null_mut(),
            colors: par_col.as_mut_ptr(),
            uvs: [
                par_uv0.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ],
            indices: par_idx.as_mut_ptr(),
            vertex_capacity: (n * 4) as u32,
            index_capacity: (n * 6) as u32,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let mut par_res = NativeParticleMeshResult::default();
        let ok = ffi_build_quads(
            particles.as_ptr(),
            n as u32,
            &cfg,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            streams.as_ptr(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &par_out,
            &mut par_res,
        );
        assert_eq!(ok, 1);
        assert_eq!(par_res.vertex_count as usize, n * 4);
        assert_eq!(par_res.index_count as usize, n * 6);
        assert_eq!(par_res.particle_count as usize, n);

        // Compute sequential reference via direct emit_quad_particle over the same sorted order.
        let mut order = Vec::new();
        let mut keys = Vec::new();
        let drawn = compute_sort_order(
            &particles,
            cfg.sort_mode,
            &cfg.to_world,
            &cfg.view,
            &mut order,
            &mut keys,
        );
        assert_eq!(drawn, n);
        let mut seq_pos = vec![[0.0_f32; 3]; n * 4];
        let mut seq_nrm = vec![[0.0_f32; 3]; n * 4];
        let mut seq_col = vec![[0u8; 4]; n * 4];
        let mut seq_uv0 = vec![[0.0_f32; 4]; n * 4];
        let mut seq_idx = vec![0i32; n * 6];
        let seq_out = NativeParticleMeshOutputs {
            positions: seq_pos.as_mut_ptr(),
            normals: seq_nrm.as_mut_ptr(),
            tangents: std::ptr::null_mut(),
            colors: seq_col.as_mut_ptr(),
            uvs: [
                seq_uv0.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ],
            indices: seq_idx.as_mut_ptr(),
            vertex_capacity: (n * 4) as u32,
            index_capacity: (n * 6) as u32,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let ctx = BuildContext {
            cfg: &cfg,
            curves: &curves,
            keys: &[],
            gradients: &gradients,
            color_keys: &[],
            alpha_keys: &[],
            sprite_rects: &[],
            streams: &streams,
            custom1: &[],
            custom2: &[],
        };
        let pre = QuadPrecomputed::of(&cfg);
        let mut cmin = [f32::MAX; 3];
        let mut cmax = [-f32::MAX; 3];
        for (draw_idx, &pi_i32) in order.iter().enumerate() {
            let pi = pi_i32 as usize;
            let (mn, mx) =
                unsafe { emit_quad_particle(&ctx, &pre, &particles[pi], pi, draw_idx, &seq_out) };
            cmin = vec3_min(cmin, mn);
            cmax = vec3_max(cmax, mx);
        }
        assert_eq!(par_pos, seq_pos);
        assert_eq!(par_nrm, seq_nrm);
        assert_eq!(par_col, seq_col);
        assert_eq!(par_uv0, seq_uv0);
        assert_eq!(par_idx, seq_idx);
        assert_eq!(par_res.center, vec3_scale_scalar(vec3_add(cmin, cmax), 0.5));
    }

    #[test]
    fn pseudo_inverse_transpose_handles_singular_and_zero_matrices() {
        let zero = [0.0_f32; 16];
        let r0 = pseudo_inverse_transpose_3x3(&zero);
        assert_eq!(r0[0], 0.0);
        assert_eq!(r0[5], 0.0);
        assert_eq!(r0[10], 0.0);

        // Rank-2 degenerate matrix (z-scale collapsed to 0): SVD keeps non-zero singular values.
        let mut flat = identity_mat();
        flat[0] = 2.0;
        flat[5] = 4.0;
        flat[10] = 0.0;
        let r_flat = pseudo_inverse_transpose_3x3(&flat);
        assert!((r_flat[0] - 0.5).abs() < 1e-5);
        assert!((r_flat[5] - 0.25).abs() < 1e-5);
        assert!(r_flat[10].abs() < 1e-5);
    }

    #[test]
    fn capacity_guard_rejects_undersized_buffers() {
        let particles = [sample_particle(0), sample_particle(1)];
        let curves = [NativeCurve::default(); MESH_CURVE_SLOTS];
        let gradients = [NativeGradient::default(); MESH_GRADIENT_SLOTS];
        let cfg = NativeParticleBuildConfig {
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0; 3],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            view: default_view(),
            ..Default::default()
        };
        let mut pos = [[0.0_f32; 3]; 4]; // only fits 1 quad, need 2 (8 verts)
        let mut idx = [0i32; 6];
        let out = NativeParticleMeshOutputs {
            positions: pos.as_mut_ptr(),
            normals: std::ptr::null_mut(),
            tangents: std::ptr::null_mut(),
            colors: std::ptr::null_mut(),
            uvs: [std::ptr::null_mut(); 8],
            indices: idx.as_mut_ptr(),
            vertex_capacity: 4,
            index_capacity: 6,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_quads(
            particles.as_ptr(),
            2,
            &cfg,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &out,
            &mut res,
        );
        assert_eq!(ok, 0);
        assert_eq!(res.vertex_count, 0);
    }

    #[test]
    fn trail_capacity_exhaustion_returns_failure() {
        let trails = [NativeTrailInput {
            head: [0.0, 0.0, 0.0],
            width: 0.5,
            color: [255, 255, 255, 255],
            lifetime: 2.0,
            head_time: 1.0,
            width_random: 0.5,
            color_random: 0.5,
            point_offset: 0,
            point_count: 3,
            ribbon_offset: 0,
            flags: 0,
        }];
        let pts = [[0.0, 0.0, 1.0], [0.0, 0.0, 2.0], [0.0, 0.0, 3.0]];
        let times = [0.2, 0.5, 0.8];
        let cfg = NativeTrailBuildConfig {
            flags: TRAIL_FLAG_MEASURED | TRAIL_FLAG_FAST_DEFAULT_UV,
            to_world: identity_mat(),
            trail_time: 1.0,
            uniform_scale: 1.0,
            maximum_size: 1.0,
            texture_scale_x: 1.0,
            view: default_view(),
            width_over_trail: NativeCurve {
                scalar: 1.0,
                ..Default::default()
            },
            color_over_trail: NativeGradient {
                color_max: [1.0, 1.0, 1.0, 1.0],
                color_min: [1.0, 1.0, 1.0, 1.0],
                ..Default::default()
            },
            ..Default::default()
        };
        // 4 points => needs 8 vertices and 18 indices; provide capacity for only 4 vertices.
        let mut pos = [[0.0_f32; 3]; 4];
        let mut idx = [0i32; 6];
        let out = NativeParticleMeshOutputs {
            positions: pos.as_mut_ptr(),
            normals: std::ptr::null_mut(),
            tangents: std::ptr::null_mut(),
            colors: std::ptr::null_mut(),
            uvs: [std::ptr::null_mut(); 8],
            indices: idx.as_mut_ptr(),
            vertex_capacity: 4,
            index_capacity: 6,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_trails(
            trails.as_ptr(),
            trails.len() as u32,
            pts.as_ptr(),
            pts.len() as u32,
            times.as_ptr(),
            times.len() as u32,
            std::ptr::null(),
            std::ptr::null(),
            0,
            &cfg,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            &out,
            &mut res,
        );
        assert_eq!(ok, 0);
        assert_eq!(res.vertex_count, 0);
    }

    #[test]
    fn mesh_zero_vertex_and_zero_index_edge_cases_and_last_vertex_finite() {
        let mut particles = [sample_particle(0), sample_particle(1)];
        let curves = [NativeCurve::default(); MESH_CURVE_SLOTS];
        let gradients = [NativeGradient::default(); MESH_GRADIENT_SLOTS];
        let cfg = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED | BUILD_FLAG_FAST_DEFAULT_UV,
            render_mode: RENDER_MODE_MESH,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0; 3],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            view: default_view(),
            ..Default::default()
        };

        // Case 1: 0-vertex source mesh with non-empty index array must produce 0 vertices & 0 indices.
        let orphan_indices = [0i32, 1, 2];
        let empty_v_mesh = NativeSourceMesh {
            vertices: std::ptr::null(),
            normals: std::ptr::null(),
            tangents: std::ptr::null(),
            colors: std::ptr::null(),
            uvs: [std::ptr::null(); 4],
            uv_lens: [0; 4],
            indices: orphan_indices.as_ptr(),
            vertex_count: 0,
            normal_count: 0,
            tangent_count: 0,
            color_count: 0,
            index_count: orphan_indices.len() as u32,
            bounds_size: [0.0; 3],
        };
        let empty_out = NativeParticleMeshOutputs {
            positions: std::ptr::null_mut(),
            normals: std::ptr::null_mut(),
            tangents: std::ptr::null_mut(),
            colors: std::ptr::null_mut(),
            uvs: [std::ptr::null_mut(); 8],
            indices: std::ptr::null_mut(),
            vertex_capacity: 0,
            index_capacity: 0,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_meshes(
            particles.as_ptr(),
            particles.len() as u32,
            &cfg,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &empty_v_mesh,
            1,
            &empty_out,
            &mut res,
        );
        assert_eq!(ok, 1);
        assert_eq!(res.vertex_count, 0);
        assert_eq!(res.index_count, 0);

        // Case 2: Vertices with 0 triangle indices must succeed even when out.indices is null,
        // and last_vertex_finite reflects finite vs NaN output vertices.
        let src_verts = [[0.0_f32, 0.0, 0.0], [1.0, 0.0, 0.0], [0.0, 1.0, 0.0]];
        let no_idx_mesh = NativeSourceMesh {
            vertices: src_verts.as_ptr(),
            normals: std::ptr::null(),
            tangents: std::ptr::null(),
            colors: std::ptr::null(),
            uvs: [std::ptr::null(); 4],
            uv_lens: [0; 4],
            indices: std::ptr::null(),
            vertex_count: src_verts.len() as u32,
            normal_count: 0,
            tangent_count: 0,
            color_count: 0,
            index_count: 0,
            bounds_size: [1.0, 1.0, 0.0],
        };
        let mut out_pos = [[0.0_f32; 3]; 6];
        let no_idx_out = NativeParticleMeshOutputs {
            positions: out_pos.as_mut_ptr(),
            normals: std::ptr::null_mut(),
            tangents: std::ptr::null_mut(),
            colors: std::ptr::null_mut(),
            uvs: [std::ptr::null_mut(); 8],
            indices: std::ptr::null_mut(),
            vertex_capacity: 6,
            index_capacity: 0,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let ok2 = ffi_build_meshes(
            particles.as_ptr(),
            particles.len() as u32,
            &cfg,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &no_idx_mesh,
            1,
            &no_idx_out,
            &mut res,
        );
        assert_eq!(ok2, 1);
        assert_eq!(res.vertex_count, 6);
        assert_eq!(res.index_count, 0);
        assert_eq!(res.last_vertex_finite, 1);

        // Non-finite last particle position sets last_vertex_finite = 0.
        particles[1].position = [f32::NAN, 0.0, 0.0];
        let ok3 = ffi_build_meshes(
            particles.as_ptr(),
            particles.len() as u32,
            &cfg,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &no_idx_mesh,
            1,
            &no_idx_out,
            &mut res,
        );
        assert_eq!(ok3, 1);
        assert_eq!(res.last_vertex_finite, 0);

        // grad_step propagates NaN like C# Math.Min(Math.Max(...)).
        assert!(grad_step(f32::NAN, 0.0, KEY_STEPS).is_nan());
    }

    #[test]
    fn native_staging_buffers_build_quads_meshes_and_trails_and_reset() {
        let particles = [sample_particle(0), sample_particle(1)];
        let curves = [NativeCurve::default(); MESH_CURVE_SLOTS];
        let gradients = [NativeGradient::default(); MESH_GRADIENT_SLOTS];

        let buf_id = ffi_buffer_create();
        assert_ne!(buf_id, 0);

        // 1. Quads native build + snapshot inspection.
        let quad_cfg = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED
                | BUILD_FLAG_FAST_DEFAULT_UV
                | BUILD_FLAG_STREAM_NORMALS
                | BUILD_FLAG_STREAM_COLORS,
            render_mode: RENDER_MODE_BILLBOARD,
            uv_channel_count: 1,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0; 3],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            view: default_view(),
            ..Default::default()
        };
        let mut res = NativeParticleMeshResult::default();
        assert_eq!(
            ffi_build_quads_native(
                buf_id,
                8,
                12,
                1,
                particles.as_ptr(),
                particles.len() as u32,
                &quad_cfg,
                curves.as_ptr(),
                curves.len() as u32,
                std::ptr::null(),
                0,
                gradients.as_ptr(),
                gradients.len() as u32,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &mut res,
            ),
            1
        );
        assert_eq!(res.vertex_count, 8);
        assert_eq!(res.index_count, 12);
        let snap_ok = with_native_mesh(buf_id, |snap| {
            assert_eq!(snap.positions.len(), 8);
            assert_eq!(snap.normals.len(), 8);
            assert_eq!(snap.colors.len(), 8);
            assert_eq!(snap.uvs[0].len(), 8);
            assert_eq!(snap.indices.len(), 12);
            true
        });
        assert_eq!(snap_ok, Some(true));

        // 2. Meshes native build reusing the same staging buffer.
        let src_verts = [[0.0_f32, 0.0, 0.0], [1.0, 0.0, 0.0], [0.0, 1.0, 0.0]];
        let src_indices = [0i32, 1, 2];
        let src_mesh = NativeSourceMesh {
            vertices: src_verts.as_ptr(),
            normals: std::ptr::null(),
            tangents: std::ptr::null(),
            colors: std::ptr::null(),
            uvs: [std::ptr::null(); 4],
            uv_lens: [0; 4],
            indices: src_indices.as_ptr(),
            vertex_count: 3,
            normal_count: 0,
            tangent_count: 0,
            color_count: 0,
            index_count: 3,
            bounds_size: [1.0, 1.0, 0.0],
        };
        let mut mesh_cfg = quad_cfg;
        mesh_cfg.render_mode = RENDER_MODE_MESH;
        assert_eq!(
            ffi_build_meshes_native(
                buf_id,
                6,
                6,
                1,
                particles.as_ptr(),
                particles.len() as u32,
                &mesh_cfg,
                curves.as_ptr(),
                curves.len() as u32,
                std::ptr::null(),
                0,
                gradients.as_ptr(),
                gradients.len() as u32,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &src_mesh,
                1,
                &mut res,
            ),
            1
        );
        assert_eq!(res.vertex_count, 6);
        assert_eq!(res.index_count, 6);
        let mesh_ok = with_native_mesh(buf_id, |snap| {
            assert_eq!(snap.positions.len(), 6);
            assert_eq!(snap.indices.len(), 6);
            true
        });
        assert_eq!(mesh_ok, Some(true));

        // 3. Trails native build reusing the same staging buffer.
        let trails = [NativeTrailInput {
            head: [0.0, 0.0, 0.0],
            width: 0.5,
            color: [255, 255, 255, 255],
            lifetime: 2.0,
            head_time: 1.0,
            width_random: 0.5,
            color_random: 0.5,
            point_offset: 0,
            point_count: 2,
            ribbon_offset: 0,
            flags: 0,
        }];
        let pts = [[0.0, 0.0, 1.0], [0.0, 0.0, 2.0]];
        let times = [0.2, 0.8];
        let trail_cfg = NativeTrailBuildConfig {
            flags: TRAIL_FLAG_MEASURED | TRAIL_FLAG_FAST_DEFAULT_UV | TRAIL_FLAG_STREAM_COLORS,
            uv_channel_count: 1,
            to_world: identity_mat(),
            trail_time: 1.0,
            uniform_scale: 1.0,
            maximum_size: 1.0,
            texture_scale_x: 1.0,
            view: default_view(),
            width_over_trail: NativeCurve {
                scalar: 1.0,
                ..Default::default()
            },
            color_over_trail: NativeGradient {
                color_max: [1.0, 1.0, 1.0, 1.0],
                color_min: [1.0, 1.0, 1.0, 1.0],
                ..Default::default()
            },
            ..Default::default()
        };
        assert_eq!(
            ffi_build_trails_native(
                buf_id,
                6,
                12,
                1,
                trails.as_ptr(),
                trails.len() as u32,
                pts.as_ptr(),
                pts.len() as u32,
                times.as_ptr(),
                times.len() as u32,
                std::ptr::null(),
                std::ptr::null(),
                0,
                &trail_cfg,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                &mut res,
            ),
            1
        );
        assert_eq!(res.vertex_count, 6);
        assert_eq!(res.index_count, 12);
        let trail_ok = with_native_mesh(buf_id, |snap| {
            assert_eq!(snap.positions.len(), 6);
            assert_eq!(snap.indices.len(), 12);
            true
        });
        assert_eq!(trail_ok, Some(true));

        // 4. Destroy removes the buffer cleanly.
        ffi_buffer_destroy(buf_id);
        assert_eq!(with_native_mesh(buf_id, |_| true), None);
    }

    #[test]
    fn gamma_u8_to_linear_lut_matches_scalar_exact() {
        for b in 0u8..=255 {
            assert_eq!(
                gamma_u8_to_linear(b).to_bits(),
                gamma_to_linear_space(b as f32 / 255.0_f32).to_bits(),
                "mismatch at byte {b}"
            );
        }
    }

    #[test]
    fn eval_single_gradient_two_key_and_constant_shortcuts_match_general_path() {
        let color_const = [
            NativeGradientColorKey {
                color: [0.4, 0.6, 0.8, 1.0],
                time: 0.0,
            },
            NativeGradientColorKey {
                color: [0.4, 0.6, 0.8, 1.0],
                time: 1.0,
            },
        ];
        let color_const_3 = [
            color_const[0],
            NativeGradientColorKey {
                color: [0.4, 0.6, 0.8, 1.0],
                time: 0.5,
            },
            color_const[1],
        ];
        let alpha_fade = [
            NativeGradientAlphaKey {
                alpha: 1.0,
                time: 0.0,
            },
            NativeGradientAlphaKey {
                alpha: 0.0,
                time: 1.0,
            },
        ];
        let alpha_fade_3 = [
            alpha_fade[0],
            NativeGradientAlphaKey {
                alpha: 0.5,
                time: 0.5,
            },
            alpha_fade[1],
        ];
        let alpha_const = [
            NativeGradientAlphaKey {
                alpha: 0.75,
                time: 0.0,
            },
            NativeGradientAlphaKey {
                alpha: 0.75,
                time: 1.0,
            },
        ];
        for i in 0..=20 {
            let t = i as f32 / 20.0_f32;
            let a = eval_single_gradient(GRAD_INTERP_BLEND, false, &color_const, &alpha_fade, t);
            let b =
                eval_single_gradient(GRAD_INTERP_BLEND, false, &color_const_3, &alpha_fade_3, t);
            assert_eq!(a[0], b[0]);
            assert_eq!(a[1], b[1]);
            assert_eq!(a[2], b[2]);
            assert!((a[3] - b[3]).abs() <= 1e-4);

            let c = eval_single_gradient(GRAD_INTERP_BLEND, false, &color_const, &alpha_const, t);
            assert_eq!(c, [0.4, 0.6, 0.8, 0.75]);
        }
        // NaN time must not take the 2-key constant shortcut (must match general path NaN propagation).
        let nan_2 = eval_single_gradient(
            GRAD_INTERP_BLEND,
            false,
            &color_const,
            &alpha_const,
            f32::NAN,
        );
        let alpha_const_3 = [
            alpha_const[0],
            NativeGradientAlphaKey {
                alpha: 0.75,
                time: 0.5,
            },
            alpha_const[1],
        ];
        let nan_3 = eval_single_gradient(
            GRAD_INTERP_BLEND,
            false,
            &color_const_3,
            &alpha_const_3,
            f32::NAN,
        );
        for ch in 0..4 {
            assert_eq!(nan_2[ch].is_nan(), nan_3[ch].is_nan());
        }
    }

    #[test]
    fn parallel_trails_match_sequential_bit_for_bit() {
        let mut trails = Vec::new();
        let mut all_points = Vec::new();
        let mut all_times = Vec::new();
        // Mix empty, 1-point, and long trails to exceed both PARALLEL_TRAIL_MIN_TRAILS (16)
        // and PARALLEL_TRAIL_MIN_VERTS (2048).
        for t in 0..24usize {
            let p_off = all_points.len() as u32;
            let p_cnt: usize = match t % 4 {
                0 => 0,
                1 => 1,
                _ => 90,
            };
            for j in 0..p_cnt {
                let fj = j as f32;
                let ft = t as f32;
                all_points.push([ft * 0.5 + fj * 0.1, (fj * 0.2).sin(), ft * 0.3 + fj * 0.05]);
                all_times.push(fj * 0.01);
            }
            trails.push(NativeTrailInput {
                head: [t as f32 * 0.5 + p_cnt as f32 * 0.1, 0.5, t as f32 * 0.3],
                width: 0.2 + (t % 5) as f32 * 0.05,
                color: [200, 120, 80, 255],
                lifetime: 1.0,
                head_time: 1.0,
                width_random: 0.5,
                color_random: 0.5,
                point_offset: p_off,
                point_count: p_cnt as u32,
                ribbon_offset: 0,
                flags: 0,
            });
        }
        let total_v: usize = trails
            .iter()
            .filter(|t| t.point_count > 0)
            .map(|t| (t.point_count as usize + 1) * 2)
            .sum();
        let total_i: usize = trails
            .iter()
            .filter(|t| t.point_count > 0)
            .map(|t| t.point_count as usize * 6)
            .sum();
        assert!(total_v >= PARALLEL_TRAIL_MIN_VERTS);

        let color_keys = [
            NativeGradientColorKey {
                color: [1.0, 0.5, 0.25, 1.0],
                time: 0.0,
            },
            NativeGradientColorKey {
                color: [0.25, 0.75, 1.0, 1.0],
                time: 1.0,
            },
        ];
        let alpha_keys = [
            NativeGradientAlphaKey {
                alpha: 1.0,
                time: 0.0,
            },
            NativeGradientAlphaKey {
                alpha: 0.0,
                time: 1.0,
            },
        ];
        let mut cfg = NativeTrailBuildConfig {
            flags: TRAIL_FLAG_MEASURED
                | TRAIL_FLAG_LINEAR
                | TRAIL_FLAG_STREAM_NORMALS
                | TRAIL_FLAG_STREAM_TANGENTS
                | TRAIL_FLAG_STREAM_COLORS
                | TRAIL_FLAG_FAST_DEFAULT_UV,
            uv_channel_count: 1,
            to_world: identity_mat(),
            trail_time: 1.0,
            uniform_scale: 1.0,
            maximum_size: 1.0,
            texture_scale_x: 1.0,
            view: default_view(),
            width_over_trail: NativeCurve {
                scalar: 1.0,
                ..Default::default()
            },
            color_over_trail: NativeGradient {
                mode: GRADIENT_MODE_GRADIENT,
                color_max: [1.0; 4],
                color_min: [1.0; 4],
                max_color_offset: 0,
                max_color_count: 2,
                max_alpha_offset: 0,
                max_alpha_count: 2,
                ..Default::default()
            },
            ..Default::default()
        };
        let streams = [STREAM_UV];
        cfg.stream_count = streams.len() as u8;

        // Parallel run via build_trails_impl.
        let mut par_pos = vec![[0.0_f32; 3]; total_v];
        let mut par_nrm = vec![[0.0_f32; 3]; total_v];
        let mut par_tan = vec![[0.0_f32; 4]; total_v];
        let mut par_col = vec![[0u8; 4]; total_v];
        let mut par_uv0 = vec![[0.0_f32; 4]; total_v];
        let mut par_idx = vec![0i32; total_i];
        let par_out = NativeParticleMeshOutputs {
            positions: par_pos.as_mut_ptr(),
            normals: par_nrm.as_mut_ptr(),
            tangents: par_tan.as_mut_ptr(),
            colors: par_col.as_mut_ptr(),
            uvs: [
                par_uv0.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ],
            indices: par_idx.as_mut_ptr(),
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            vertex_capacity: total_v as u32,
            index_capacity: total_i as u32,
            particle_capacity: 0,
            _pad: 0,
        };
        let par_res = build_trails_impl(
            &trails,
            &all_points,
            &all_times,
            &[],
            &[],
            &cfg,
            &[],
            &color_keys,
            &alpha_keys,
            &streams,
            &par_out,
            true,
        )
        .expect("parallel trails build");

        // Sequential reference via direct emit_single_trail over all trails.
        let mut seq_pos = vec![[0.0_f32; 3]; total_v];
        let mut seq_nrm = vec![[0.0_f32; 3]; total_v];
        let mut seq_tan = vec![[0.0_f32; 4]; total_v];
        let mut seq_col = vec![[0u8; 4]; total_v];
        let mut seq_uv0 = vec![[0.0_f32; 4]; total_v];
        let mut seq_idx = vec![0i32; total_i];
        let seq_out = NativeParticleMeshOutputs {
            positions: seq_pos.as_mut_ptr(),
            normals: seq_nrm.as_mut_ptr(),
            tangents: seq_tan.as_mut_ptr(),
            colors: seq_col.as_mut_ptr(),
            uvs: [
                seq_uv0.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ],
            indices: seq_idx.as_mut_ptr(),
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            vertex_capacity: total_v as u32,
            index_capacity: total_i as u32,
            particle_capacity: 0,
            _pad: 0,
        };
        let mut s = MeshScratch::new();
        let mut vc = 0usize;
        let mut ic = 0usize;
        let mut cmin = [f32::MAX; 3];
        let mut cmax = [-f32::MAX; 3];
        for trail in &trails {
            assert!(emit_single_trail(
                trail,
                &all_points,
                &all_times,
                &[],
                &[],
                &cfg,
                &[],
                &color_keys,
                &alpha_keys,
                &streams,
                &seq_out,
                &mut s,
                &mut vc,
                &mut ic,
                &mut cmin,
                &mut cmax,
            ));
        }
        assert_eq!(par_res.vertex_count as usize, vc);
        assert_eq!(par_res.index_count as usize, ic);
        assert_eq!(par_pos, seq_pos);
        assert_eq!(par_nrm, seq_nrm);
        assert_eq!(par_tan, seq_tan);
        assert_eq!(par_col, seq_col);
        assert_eq!(par_uv0, seq_uv0);
        assert_eq!(par_idx, seq_idx);
        assert_eq!(par_res.center, vec3_scale_scalar(vec3_add(cmin, cmax), 0.5));
    }

    #[test]
    fn write_particle_streams_fast_paths_match_expected_layout() {
        let cfg = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED,
            uv_channel_count: 1,
            ..Default::default()
        };
        let mut p = sample_particle(0);
        p.position = [1.0, 2.0, 3.0];
        p.start_lifetime = 2.0;
        p.lifetime = 1.5;
        p.start_size = [2.0, 3.0, 4.0];
        p.rotation = [0.1, 0.2, 0.3];
        p.random_seed = 42;
        p.start_color = [255, 128, 64, 255];
        let corner_uvs = [
            [0.0, 1.0, 0.0, 0.0],
            [1.0, 1.0, 0.0, 0.0],
            [1.0, 0.0, 0.0, 0.0],
            [0.0, 0.0, 0.0, 0.0],
        ];
        let corner_colors = [[255u8, 128, 64, 255]; 4];

        // Fast Path 1: n_varying == 0 (all invariant streams: Center + AgePercent -> packed into UV0).
        let streams_inv = [STREAM_CENTER, STREAM_AGE_PERCENT];
        let ctx_inv = BuildContext {
            cfg: &cfg,
            curves: &[],
            keys: &[],
            gradients: &[],
            color_keys: &[],
            alpha_keys: &[],
            sprite_rects: &[],
            streams: &streams_inv,
            custom1: &[],
            custom2: &[],
        };
        let mut uv0_inv = [[0.0_f32; 4]; 4];
        let ptrs_inv = [
            uv0_inv.as_mut_ptr(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        ];
        unsafe {
            write_particle_streams(
                &ctx_inv,
                &p,
                0,
                0,
                4,
                [1.0, 2.0, 3.0],
                [2.0, 3.0, 4.0],
                [0.5, 0.0, 0.0],
                0.25,
                0.0,
                [0.0, 0.0, 1.0, 1.0],
                [0.0, 0.0, 1.0, 1.0],
                corner_uvs.as_ptr(),
                corner_colors.as_ptr(),
                [255, 128, 64, 255],
                None,
                &ptrs_inv,
            );
        }
        for v in 0..4 {
            assert_eq!(uv0_inv[v], [1.0, 2.0, 3.0, 0.25]);
        }

        // Fast Path 2: single STREAM_UV at slot 0 + invariant AgePercent + InvStartLifetime -> UV0.xy + zw.
        let streams_uv_inv = [STREAM_UV, STREAM_AGE_PERCENT, STREAM_INV_START_LIFETIME];
        let ctx_uv_inv = BuildContext {
            streams: &streams_uv_inv,
            ..ctx_inv
        };
        let mut uv0_fast2 = [[0.0_f32; 4]; 4];
        let ptrs_fast2 = [
            uv0_fast2.as_mut_ptr(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        ];
        unsafe {
            write_particle_streams(
                &ctx_uv_inv,
                &p,
                0,
                0,
                4,
                [1.0, 2.0, 3.0],
                [2.0, 3.0, 4.0],
                [0.5, 0.0, 0.0],
                0.25,
                0.0,
                [0.0, 0.0, 1.0, 1.0],
                [0.0, 0.0, 1.0, 1.0],
                corner_uvs.as_ptr(),
                corner_colors.as_ptr(),
                [255, 128, 64, 255],
                None,
                &ptrs_fast2,
            );
        }
        for v in 0..4 {
            assert_eq!(
                uv0_fast2[v],
                [corner_uvs[v][0], corner_uvs[v][1], 0.25, 0.5]
            );
        }
    }

    #[test]
    fn parallel_batch_matches_single_system_quads_and_trails() {
        use crate::particles::CURVE_MODE_CONSTANT;
        use std::mem::size_of;
        assert_eq!(size_of::<NativeParticleMeshBatchJob>(), 104);

        let particles: Vec<NativeParticle> = (0..16usize)
            .map(|i| {
                let mut p = sample_particle(i + 100);
                p.position = [i as f32 * 0.5, (i % 4) as f32 * 0.25, -(i as f32)];
                p.rotation = [0.0, 0.0, if i % 2 == 0 { 0.0 } else { 0.35 * i as f32 }];
                p
            })
            .collect();

        let curves = vec![NativeCurve::default(); MESH_CURVE_SLOTS * 2];
        let gradients = vec![NativeGradient::default(); MESH_GRADIENT_SLOTS * 2];
        let streams = [
            STREAM_POSITION,
            STREAM_NORMAL,
            STREAM_COLOR,
            STREAM_UV,
            STREAM_POSITION,
            STREAM_COLOR,
            STREAM_UV,
        ];

        let cfg_quad = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED
                | BUILD_FLAG_STREAM_NORMALS
                | BUILD_FLAG_STREAM_COLORS
                | BUILD_FLAG_FAST_DEFAULT_UV,
            render_mode: RENDER_MODE_BILLBOARD,
            sort_mode: SORT_MODE_DISTANCE,
            stream_count: 4,
            uv_channel_count: 1,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0, 1.0, 1.0],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            min_particle_size: 0.0,
            max_particle_size: 0.5,
            normal_direction: 1.0,
            view: default_view(),
            ..Default::default()
        };

        let mut cfg_trail = NativeTrailBuildConfig {
            flags: TRAIL_FLAG_MEASURED | TRAIL_FLAG_STREAM_COLORS | TRAIL_FLAG_FAST_DEFAULT_UV,
            texture_mode: TRAIL_TEX_STRETCH,
            stream_count: 3,
            uv_channel_count: 1,
            _pad0: 0,
            to_world: identity_mat(),
            trail_time: 1.0,
            uniform_scale: 1.0,
            maximum_size: 1.0,
            texture_scale_x: 1.0,
            _pad1: 0,
            view: default_view(),
            width_over_trail: NativeCurve {
                mode: CURVE_MODE_CONSTANT,
                scalar: 1.0,
                ..Default::default()
            },
            color_over_trail: NativeGradient {
                mode: GRADIENT_MODE_COLOR,
                color_max: [1.0, 1.0, 1.0, 1.0],
                ..Default::default()
            },
        };
        let trail_pts = [[0.0_f32, 0.0, 0.0], [1.0, 0.0, 0.0], [2.0, 0.5, 0.0]];
        let trail_times = [0.2_f32, 0.5, 0.8];
        let trail_inputs = [NativeTrailInput {
            head: [3.0, 1.0, 0.0],
            width: 0.5,
            color: [255, 200, 150, 255],
            lifetime: 1.0,
            head_time: 1.0,
            width_random: 0.5,
            color_random: 0.5,
            point_offset: 0,
            point_count: 3,
            ribbon_offset: 0,
            flags: 0,
        }];

        // Reference single-system quad build
        let mut ref_quad_buf = NativeParticleMeshBuffer::new();
        let ref_quad_out = ref_quad_buf.prepare(64, 96, true, false, true, 1);
        let mut ref_quad_res = NativeParticleMeshResult::default();
        assert_eq!(
            ffi_build_quads(
                particles.as_ptr(),
                particles.len() as u32,
                &cfg_quad,
                curves.as_ptr(),
                MESH_CURVE_SLOTS as u32,
                std::ptr::null(),
                0,
                gradients.as_ptr(),
                MESH_GRADIENT_SLOTS as u32,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                streams.as_ptr(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &ref_quad_out,
                &mut ref_quad_res,
            ),
            1
        );
        ref_quad_buf.vertex_count = ref_quad_res.vertex_count as usize;
        ref_quad_buf.index_count = ref_quad_res.index_count as usize;

        // Reference single-system trail build
        let mut ref_trail_buf = NativeParticleMeshBuffer::new();
        let ref_trail_out = ref_trail_buf.prepare(8, 18, false, false, true, 1);
        let mut ref_trail_res = NativeParticleMeshResult::default();
        assert_eq!(
            ffi_build_trails(
                trail_inputs.as_ptr(),
                1,
                trail_pts.as_ptr(),
                trail_pts.len() as u32,
                trail_times.as_ptr(),
                trail_times.len() as u32,
                std::ptr::null(),
                std::ptr::null(),
                0,
                &mut cfg_trail,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                unsafe { streams.as_ptr().add(4) },
                &ref_trail_out,
                &mut ref_trail_res,
            ),
            1
        );
        ref_trail_buf.vertex_count = ref_trail_res.vertex_count as usize;
        ref_trail_buf.index_count = ref_trail_res.index_count as usize;

        // Parallel batch: 2 quad jobs + 1 trail job
        let quad_cfgs = [cfg_quad, cfg_quad];
        let trail_cfgs = [cfg_trail];
        let jobs = [
            NativeParticleMeshBatchJob {
                mesh_handle: 101,
                particles: particles.as_ptr(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: particles.len() as u32,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: 64,
                needed_indices: 96,
                cfg_index: 0,
                curve_offset: 0,
                curve_count: MESH_CURVE_SLOTS as u32,
                gradient_offset: 0,
                gradient_count: MESH_GRADIENT_SLOTS as u32,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 0,
                source_mesh_offset: 0,
                source_mesh_count: 0,
                trail_input_offset: 0,
                trail_input_count: 0,
                kind: BATCH_JOB_QUADS,
                uv_channel_mask: 1,
                _pad0: 0,
                _pad1: 0,
            },
            NativeParticleMeshBatchJob {
                mesh_handle: 102,
                particles: std::ptr::null(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: 0,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: 8,
                needed_indices: 18,
                cfg_index: 0,
                curve_offset: 0,
                curve_count: 0,
                gradient_offset: 0,
                gradient_count: 0,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 4,
                source_mesh_offset: 0,
                source_mesh_count: 0,
                trail_input_offset: 0,
                trail_input_count: 1,
                kind: BATCH_JOB_TRAILS,
                uv_channel_mask: 1,
                _pad0: 0,
                _pad1: 0,
            },
            NativeParticleMeshBatchJob {
                mesh_handle: 103,
                particles: particles.as_ptr(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: particles.len() as u32,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: 64,
                needed_indices: 96,
                cfg_index: 1,
                curve_offset: MESH_CURVE_SLOTS as u32,
                curve_count: MESH_CURVE_SLOTS as u32,
                gradient_offset: MESH_GRADIENT_SLOTS as u32,
                gradient_count: MESH_GRADIENT_SLOTS as u32,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 0,
                source_mesh_offset: 0,
                source_mesh_count: 0,
                trail_input_offset: 0,
                trail_input_count: 0,
                kind: BATCH_JOB_QUADS,
                uv_channel_mask: 1,
                _pad0: 0,
                _pad1: 0,
            },
        ];
        let mut out_results = [NativeParticleMeshResult::default(); 3];
        let mut out_status = [0u8; 3];
        let req = NativeParticleMeshBatchRequest {
            struct_size: size_of::<NativeParticleMeshBatchRequest>() as u32,
            job_size: size_of::<NativeParticleMeshBatchJob>() as u32,
            jobs: jobs.as_ptr(),
            job_count: jobs.len() as u32,
            quad_cfg_count: quad_cfgs.len() as u32,
            quad_cfgs: quad_cfgs.as_ptr(),
            trail_cfgs: trail_cfgs.as_ptr(),
            trail_cfg_count: trail_cfgs.len() as u32,
            curve_count: curves.len() as u32,
            curves: curves.as_ptr(),
            keys: std::ptr::null(),
            key_count: 0,
            gradient_count: gradients.len() as u32,
            gradients: gradients.as_ptr(),
            color_keys: std::ptr::null(),
            color_key_count: 0,
            alpha_key_count: 0,
            alpha_keys: std::ptr::null(),
            sprite_rects: std::ptr::null(),
            sprite_rect_count: 0,
            stream_count: streams.len() as u32,
            streams: streams.as_ptr(),
            source_meshes: std::ptr::null(),
            source_mesh_count: 0,
            trail_input_count: trail_inputs.len() as u32,
            trail_inputs: trail_inputs.as_ptr(),
            trail_points: trail_pts.as_ptr(),
            trail_point_count: trail_pts.len() as u32,
            trail_time_count: trail_times.len() as u32,
            trail_times: trail_times.as_ptr(),
            ribbon_widths: std::ptr::null(),
            ribbon_colors: std::ptr::null(),
            ribbon_elem_count: 0,
            _pad: 0,
            out_results: out_results.as_mut_ptr(),
            out_status: out_status.as_mut_ptr(),
        };

        let packed = unsafe {
            build_batch_parallel(&req, |_, _, snap| {
                Some((
                    snap.positions.to_vec(),
                    snap.normals.to_vec(),
                    snap.colors.to_vec(),
                    snap.uvs[0].to_vec(),
                    snap.indices.to_vec(),
                ))
            })
        }
        .expect("batch build succeeded");

        assert_eq!(out_status, [1, 1, 1]);
        assert_eq!(packed.len(), 3);
        assert_eq!(out_results[0].vertex_count, ref_quad_res.vertex_count);
        assert_eq!(out_results[0].index_count, ref_quad_res.index_count);
        assert_eq!(out_results[1].vertex_count, ref_trail_res.vertex_count);
        assert_eq!(out_results[1].index_count, ref_trail_res.index_count);
        assert_eq!(out_results[2].vertex_count, ref_quad_res.vertex_count);

        let ref_q = ref_quad_buf.snapshot();
        assert_eq!(packed[0].0, 101);
        assert_eq!(packed[0].1.0, ref_q.positions);
        assert_eq!(packed[0].1.1, ref_q.normals);
        assert_eq!(packed[0].1.2, ref_q.colors);
        assert_eq!(packed[0].1.3, ref_q.uvs[0]);
        assert_eq!(packed[0].1.4, ref_q.indices);
        assert_eq!(packed[2].0, 103);
        assert_eq!(packed[2].1, packed[0].1);

        let ref_t = ref_trail_buf.snapshot();
        assert_eq!(packed[1].0, 102);
        assert_eq!(packed[1].1.0, ref_t.positions);
        assert_eq!(packed[1].1.2, ref_t.colors);
        assert_eq!(packed[1].1.3, ref_t.uvs[0]);
        assert_eq!(packed[1].1.4, ref_t.indices);

        // Bad ABI struct size returns None cleanly.
        let mut bad_req = req;
        bad_req.struct_size = 0;
        assert!(unsafe { build_batch_parallel(&bad_req, |_, _, _| Some(())) }.is_none());
    }

    #[test]
    fn parallel_batch_covers_meshes_mixed_streams_and_large_quad_counts() {
        let make_particle = |i: usize| NativeParticle {
            position: [(i % 25) as f32 * 0.4, (i / 25) as f32 * 0.3, 1.0],
            velocity: [0.2, 1.0, 0.0],
            start_size: [0.5, 0.5, 0.5],
            start_color: [(i as u8).wrapping_mul(17), 180, 90, 255],
            random_seed: (i as u32 + 1).wrapping_mul(2654435761),
            lifetime: 0.75,
            start_lifetime: 1.0,
            age_percent: 0.25,
            inv_start_lifetime: 1.0,
            ..Default::default()
        };

        // Job 0: large quad system (>= PARALLEL_QUAD_THRESHOLD) with full normals+tangents+colors+UV0+UV1
        let large_count = PARALLEL_QUAD_THRESHOLD + 88;
        let large_particles: Vec<NativeParticle> = (0..large_count).map(make_particle).collect();
        // Job 1: Mesh mode system with source mesh (normals + tangents + UV0 + UV1)
        let mesh_particles: Vec<NativeParticle> = (0..12).map(make_particle).collect();
        // Job 2: minimal quad system (positions + colors + UV0 only — no normals/tangents/UV1)
        let min_particles: Vec<NativeParticle> = (0..10).map(make_particle).collect();

        let src_verts = [[0.0f32, 0.0, 0.0], [1.0, 0.0, 0.0], [0.0, 1.0, 0.0]];
        let src_norms = [[0.0f32, 0.0, 1.0]; 3];
        let src_tans = [[1.0f32, 0.0, 0.0, 1.0]; 3];
        let src_cols = [[255u8, 255, 255, 255]; 3];
        let src_uv0 = [
            [0.0f32, 0.0, 0.0, 0.0],
            [1.0, 0.0, 0.0, 0.0],
            [0.0, 1.0, 0.0, 0.0],
        ];
        let src_uv1 = [
            [0.25f32, 0.25, 0.0, 0.0],
            [0.75, 0.25, 0.0, 0.0],
            [0.25, 0.75, 0.0, 0.0],
        ];
        let src_idx = [0i32, 1, 2];
        let source_meshes = [NativeSourceMesh {
            vertices: src_verts.as_ptr(),
            normals: src_norms.as_ptr(),
            tangents: src_tans.as_ptr(),
            colors: src_cols.as_ptr(),
            uvs: [
                src_uv0.as_ptr(),
                src_uv1.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
            ],
            uv_lens: [3, 3, 0, 0],
            indices: src_idx.as_ptr(),
            vertex_count: 3,
            normal_count: 3,
            tangent_count: 3,
            color_count: 3,
            index_count: 3,
            bounds_size: [1.0, 1.0, 0.0],
        }];

        // Stream sets:
        // [0..6]: Pos, Normal, Tangent, Color, UV, UV2 (full)
        // [6..9]: Pos, Color, UV (minimal)
        let streams = [
            STREAM_POSITION,
            STREAM_NORMAL,
            STREAM_TANGENT,
            STREAM_COLOR,
            STREAM_UV,
            STREAM_UV2,
            STREAM_POSITION,
            STREAM_COLOR,
            STREAM_UV,
        ];
        let curves = vec![NativeCurve::default(); MESH_CURVE_SLOTS * 3];
        let gradients = vec![NativeGradient::default(); MESH_GRADIENT_SLOTS * 3];

        let cfg_large_quad = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED
                | BUILD_FLAG_STREAM_NORMALS
                | BUILD_FLAG_STREAM_TANGENTS
                | BUILD_FLAG_STREAM_COLORS,
            render_mode: RENDER_MODE_BILLBOARD,
            stream_count: 6,
            uv_channel_count: 2,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0, 1.0, 1.0],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            max_particle_size: 1.0,
            normal_direction: 1.0,
            view: default_view(),
            ..Default::default()
        };
        let cfg_mesh = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED
                | BUILD_FLAG_STREAM_NORMALS
                | BUILD_FLAG_STREAM_TANGENTS
                | BUILD_FLAG_STREAM_COLORS
                | BUILD_FLAG_MESH_UV1,
            render_mode: RENDER_MODE_MESH,
            stream_count: 6,
            uv_channel_count: 2,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0, 1.0, 1.0],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            max_particle_size: 1.0,
            normal_direction: 1.0,
            renderer_mesh_count: 1,
            view: default_view(),
            ..Default::default()
        };
        let cfg_min_quad = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED | BUILD_FLAG_STREAM_COLORS | BUILD_FLAG_FAST_DEFAULT_UV,
            render_mode: RENDER_MODE_BILLBOARD,
            stream_count: 3,
            uv_channel_count: 1,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0, 1.0, 1.0],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            max_particle_size: 1.0,
            normal_direction: 1.0,
            view: default_view(),
            ..Default::default()
        };

        // Single-system references
        let mut ref_large_buf = NativeParticleMeshBuffer::new();
        let ref_large_out =
            ref_large_buf.prepare(large_count * 4, large_count * 6, true, true, true, 0b11);
        let mut ref_large_res = NativeParticleMeshResult::default();
        assert_eq!(
            ffi_build_quads(
                large_particles.as_ptr(),
                large_particles.len() as u32,
                &cfg_large_quad,
                curves.as_ptr(),
                MESH_CURVE_SLOTS as u32,
                std::ptr::null(),
                0,
                gradients.as_ptr(),
                MESH_GRADIENT_SLOTS as u32,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                streams.as_ptr(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &ref_large_out,
                &mut ref_large_res,
            ),
            1
        );
        ref_large_buf.vertex_count = ref_large_res.vertex_count as usize;
        ref_large_buf.index_count = ref_large_res.index_count as usize;

        let mut ref_mesh_buf = NativeParticleMeshBuffer::new();
        let ref_mesh_out = ref_mesh_buf.prepare(
            mesh_particles.len() * 3,
            mesh_particles.len() * 3,
            true,
            true,
            true,
            0b11,
        );
        let mut ref_mesh_res = NativeParticleMeshResult::default();
        assert_eq!(
            ffi_build_meshes(
                mesh_particles.as_ptr(),
                mesh_particles.len() as u32,
                &cfg_mesh,
                curves.as_ptr(),
                MESH_CURVE_SLOTS as u32,
                std::ptr::null(),
                0,
                gradients.as_ptr(),
                MESH_GRADIENT_SLOTS as u32,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                streams.as_ptr(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                source_meshes.as_ptr(),
                1,
                &ref_mesh_out,
                &mut ref_mesh_res,
            ),
            1
        );
        ref_mesh_buf.vertex_count = ref_mesh_res.vertex_count as usize;
        ref_mesh_buf.index_count = ref_mesh_res.index_count as usize;

        let quad_cfgs = [cfg_large_quad, cfg_mesh, cfg_min_quad];
        // Include an extra job (idx 3) with u32::MAX curve_offset to prove checked_add rejects overflow cleanly.
        let jobs = [
            NativeParticleMeshBatchJob {
                mesh_handle: 201,
                particles: large_particles.as_ptr(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: large_particles.len() as u32,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: (large_count * 4) as u32,
                needed_indices: (large_count * 6) as u32,
                cfg_index: 0,
                curve_offset: 0,
                curve_count: MESH_CURVE_SLOTS as u32,
                gradient_offset: 0,
                gradient_count: MESH_GRADIENT_SLOTS as u32,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 0,
                source_mesh_offset: 0,
                source_mesh_count: 0,
                trail_input_offset: 0,
                trail_input_count: 0,
                kind: BATCH_JOB_QUADS,
                uv_channel_mask: 0b11,
                _pad0: 0,
                _pad1: 0,
            },
            NativeParticleMeshBatchJob {
                mesh_handle: 202,
                particles: mesh_particles.as_ptr(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: mesh_particles.len() as u32,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: (mesh_particles.len() * 3) as u32,
                needed_indices: (mesh_particles.len() * 3) as u32,
                cfg_index: 1,
                curve_offset: MESH_CURVE_SLOTS as u32,
                curve_count: MESH_CURVE_SLOTS as u32,
                gradient_offset: MESH_GRADIENT_SLOTS as u32,
                gradient_count: MESH_GRADIENT_SLOTS as u32,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 0,
                source_mesh_offset: 0,
                source_mesh_count: 1,
                trail_input_offset: 0,
                trail_input_count: 0,
                kind: BATCH_JOB_MESHES,
                uv_channel_mask: 0b11,
                _pad0: 0,
                _pad1: 0,
            },
            NativeParticleMeshBatchJob {
                mesh_handle: 203,
                particles: min_particles.as_ptr(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: min_particles.len() as u32,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: (min_particles.len() * 4) as u32,
                needed_indices: (min_particles.len() * 6) as u32,
                cfg_index: 2,
                curve_offset: (MESH_CURVE_SLOTS * 2) as u32,
                curve_count: MESH_CURVE_SLOTS as u32,
                gradient_offset: (MESH_GRADIENT_SLOTS * 2) as u32,
                gradient_count: MESH_GRADIENT_SLOTS as u32,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 6,
                source_mesh_offset: 0,
                source_mesh_count: 0,
                trail_input_offset: 0,
                trail_input_count: 0,
                kind: BATCH_JOB_QUADS,
                uv_channel_mask: 0b01,
                _pad0: 0,
                _pad1: 0,
            },
            NativeParticleMeshBatchJob {
                mesh_handle: 204,
                particles: min_particles.as_ptr(),
                custom1: std::ptr::null(),
                custom2: std::ptr::null(),
                particle_count: min_particles.len() as u32,
                custom1_len: 0,
                custom2_len: 0,
                needed_verts: (min_particles.len() * 4) as u32,
                needed_indices: (min_particles.len() * 6) as u32,
                cfg_index: 2,
                curve_offset: u32::MAX,
                curve_count: MESH_CURVE_SLOTS as u32,
                gradient_offset: 0,
                gradient_count: MESH_GRADIENT_SLOTS as u32,
                sprite_rect_offset: 0,
                sprite_rect_count: 0,
                stream_offset: 6,
                source_mesh_offset: 0,
                source_mesh_count: 0,
                trail_input_offset: 0,
                trail_input_count: 0,
                kind: BATCH_JOB_QUADS,
                uv_channel_mask: 0b01,
                _pad0: 0,
                _pad1: 0,
            },
        ];

        let mut out_results = [NativeParticleMeshResult::default(); 4];
        let mut out_status = [0u8; 4];
        let req = NativeParticleMeshBatchRequest {
            struct_size: size_of::<NativeParticleMeshBatchRequest>() as u32,
            job_size: size_of::<NativeParticleMeshBatchJob>() as u32,
            jobs: jobs.as_ptr(),
            job_count: jobs.len() as u32,
            quad_cfg_count: quad_cfgs.len() as u32,
            quad_cfgs: quad_cfgs.as_ptr(),
            trail_cfgs: std::ptr::null(),
            trail_cfg_count: 0,
            curve_count: curves.len() as u32,
            curves: curves.as_ptr(),
            keys: std::ptr::null(),
            key_count: 0,
            gradient_count: gradients.len() as u32,
            gradients: gradients.as_ptr(),
            color_keys: std::ptr::null(),
            color_key_count: 0,
            alpha_key_count: 0,
            alpha_keys: std::ptr::null(),
            sprite_rects: std::ptr::null(),
            sprite_rect_count: 0,
            stream_count: streams.len() as u32,
            streams: streams.as_ptr(),
            source_meshes: source_meshes.as_ptr(),
            source_mesh_count: source_meshes.len() as u32,
            trail_input_count: 0,
            trail_inputs: std::ptr::null(),
            trail_points: std::ptr::null(),
            trail_point_count: 0,
            trail_time_count: 0,
            trail_times: std::ptr::null(),
            ribbon_widths: std::ptr::null(),
            ribbon_colors: std::ptr::null(),
            ribbon_elem_count: 0,
            _pad: 0,
            out_results: out_results.as_mut_ptr(),
            out_status: out_status.as_mut_ptr(),
        };

        let packed = unsafe {
            build_batch_parallel(&req, |_, _, snap| {
                Some((
                    snap.positions.to_vec(),
                    snap.normals.to_vec(),
                    snap.tangents.to_vec(),
                    snap.colors.to_vec(),
                    snap.uvs[0].to_vec(),
                    snap.uvs[1].to_vec(),
                    snap.indices.to_vec(),
                ))
            })
        }
        .expect("mixed batch build succeeded");

        assert_eq!(out_status, [1, 1, 1, 0]);
        assert_eq!(packed.len(), 3);

        // Large quad job (>= PARALLEL_QUAD_THRESHOLD) matches single-system parallel reference byte-for-byte.
        let ref_l = ref_large_buf.snapshot();
        assert_eq!(packed[0].0, 201);
        assert_eq!(packed[0].1.0, ref_l.positions);
        assert_eq!(packed[0].1.1, ref_l.normals);
        assert_eq!(packed[0].1.2, ref_l.tangents);
        assert_eq!(packed[0].1.3, ref_l.colors);
        assert_eq!(packed[0].1.4, ref_l.uvs[0]);
        assert_eq!(packed[0].1.5, ref_l.uvs[1]);
        assert_eq!(packed[0].1.6, ref_l.indices);

        // Mesh mode job matches single-system ffi_build_meshes byte-for-byte.
        let ref_m = ref_mesh_buf.snapshot();
        assert_eq!(packed[1].0, 202);
        assert_eq!(packed[1].1.0, ref_m.positions);
        assert_eq!(packed[1].1.1, ref_m.normals);
        assert_eq!(packed[1].1.2, ref_m.tangents);
        assert_eq!(packed[1].1.3, ref_m.colors);
        assert_eq!(packed[1].1.4, ref_m.uvs[0]);
        assert_eq!(packed[1].1.5, ref_m.uvs[1]);
        assert_eq!(packed[1].1.6, ref_m.indices);

        // Minimal quad job reusing WORKER_MESH_BUF does NOT leak normals/tangents/UV1 from earlier jobs.
        assert_eq!(packed[2].0, 203);
        assert_eq!(packed[2].1.0.len(), min_particles.len() * 4);
        assert!(
            packed[2].1.1.is_empty(),
            "minimal stream job must not emit stale normals"
        );
        assert!(
            packed[2].1.2.is_empty(),
            "minimal stream job must not emit stale tangents"
        );
        assert_eq!(packed[2].1.3.len(), min_particles.len() * 4);
        assert_eq!(packed[2].1.4.len(), min_particles.len() * 4);
        assert!(
            packed[2].1.5.is_empty(),
            "minimal stream job must not emit stale UV1"
        );
    }

    #[test]
    fn sheet_uv_channel_mask_gates_quad_and_mesh_uv_channels() {
        let mut curves = [NativeCurve::default(); MESH_CURVE_SLOTS];
        // Constant frame index 1 in a 2x2 sheet -> top-right tile u=[0.5, 1.0], v=[0.5, 1.0].
        curves[MESH_CURVE_SHEET_FRAME] = NativeCurve {
            mode: 0,
            scalar: 0.25,
            ..Default::default()
        };
        let gradients = [NativeGradient::default(); MESH_GRADIENT_SLOTS];
        let p = sample_particle(0);
        let particles = [p];
        let streams = [STREAM_POSITION, STREAM_UV, STREAM_UV2];
        let base_cfg = NativeParticleBuildConfig {
            flags: BUILD_FLAG_MEASURED | BUILD_FLAG_SHEET_ENABLED | BUILD_FLAG_NEED_NEXT_UV,
            render_mode: RENDER_MODE_BILLBOARD,
            sheet_mode: SHEET_MODE_GRID,
            sheet_anim_type: SHEET_ANIM_WHOLE_SHEET,
            sheet_time_mode: SHEET_TIME_LIFETIME,
            sheet_tiles_x: 2,
            sheet_tiles_y: 2,
            sheet_cycle_count: 1,
            stream_count: streams.len() as u8,
            uv_channel_count: 1,
            to_world: identity_mat(),
            local_frame: identity_mat(),
            emitter_scale: [1.0, 1.0, 1.0],
            system_rotation: [0.0, 0.0, 0.0, 1.0],
            output_rotation: [0.0, 0.0, 0.0, 1.0],
            view: default_view(),
            ..Default::default()
        };

        // Quad with UV0 only masked: UV0 (xy) gets tile [0.5..1.0], UV2 (zw) stays full [0..1].
        let cfg_uv0_only = NativeParticleBuildConfig {
            sheet_uv_channel_mask: 0b0001,
            ..base_cfg
        };
        let mut pos = [[0.0_f32; 3]; 4];
        let mut uv0 = [[0.0_f32; 4]; 4];
        let mut idx = [0i32; 6];
        let mut out = NativeParticleMeshOutputs {
            positions: pos.as_mut_ptr(),
            normals: std::ptr::null_mut(),
            tangents: std::ptr::null_mut(),
            colors: std::ptr::null_mut(),
            uvs: [
                uv0.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ],
            indices: idx.as_mut_ptr(),
            vertex_capacity: 4,
            index_capacity: 6,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let mut res = NativeParticleMeshResult::default();
        let ok = ffi_build_quads(
            particles.as_ptr(),
            1,
            &cfg_uv0_only,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            streams.as_ptr(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &mut out,
            &mut res,
        );
        assert_eq!(ok, 1);
        // Corner 0 has quad corner (0, 1): UV0 -> (0.5, 1.0), UV2 (unmasked) -> (0.0, 1.0).
        assert!(
            (uv0[0][0] - 0.5).abs() < 1e-5,
            "UV0 should be tiled: {:?}",
            uv0[0]
        );
        assert!((uv0[0][1] - 1.0).abs() < 1e-5);
        assert!(
            (uv0[0][2] - 0.0).abs() < 1e-5,
            "UV2 should stay full quad: {:?}",
            uv0[0]
        );
        assert!((uv0[0][3] - 1.0).abs() < 1e-5);

        // Quad with UV1 only masked: UV0 stays full [0..1], UV2 gets next frame tile [0..0.5, 0..0.5].
        let cfg_uv1_only = NativeParticleBuildConfig {
            sheet_uv_channel_mask: 0b0010,
            ..base_cfg
        };
        let ok2 = ffi_build_quads(
            particles.as_ptr(),
            1,
            &cfg_uv1_only,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            streams.as_ptr(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &mut out,
            &mut res,
        );
        assert_eq!(ok2, 1);
        assert!(
            (uv0[0][0] - 0.0).abs() < 1e-5,
            "UV0 should stay full quad: {:?}",
            uv0[0]
        );
        assert!((uv0[0][1] - 1.0).abs() < 1e-5);
        // Next frame after frame 1 in 2x2 is frame 2 -> bottom-left tile u=[0, 0.5], v=[0, 0.5].
        assert!(
            (uv0[0][2] - 0.0).abs() < 1e-5,
            "UV2 should be tiled: {:?}",
            uv0[0]
        );
        assert!(
            (uv0[0][3] - 0.5).abs() < 1e-5,
            "UV2 v should be 0.5: {:?}",
            uv0[0]
        );

        // Mesh particle with UV0 + UV1: mask = 0b0010 leaves UV0 raw and tiles UV1.
        let m_verts = [[0.0_f32, 0.0, 0.0], [1.0, 0.0, 0.0], [0.0, 1.0, 0.0]];
        let m_uv0 = [
            [0.0_f32, 0.0, 0.0, 0.0],
            [1.0, 0.0, 0.0, 0.0],
            [0.0, 1.0, 0.0, 0.0],
        ];
        let m_uv1 = [
            [0.0_f32, 0.0, 0.0, 0.0],
            [1.0, 0.0, 0.0, 0.0],
            [0.0, 1.0, 0.0, 0.0],
        ];
        let m_idx = [0i32, 1, 2];
        let src_mesh = NativeSourceMesh {
            vertices: m_verts.as_ptr(),
            normals: std::ptr::null(),
            tangents: std::ptr::null(),
            colors: std::ptr::null(),
            uvs: [
                m_uv0.as_ptr(),
                m_uv1.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
            ],
            uv_lens: [3, 3, 0, 0],
            indices: m_idx.as_ptr(),
            vertex_count: 3,
            normal_count: 0,
            tangent_count: 0,
            color_count: 0,
            index_count: 3,
            bounds_size: [1.0, 1.0, 0.0],
        };
        let cfg_mesh = NativeParticleBuildConfig {
            render_mode: RENDER_MODE_MESH,
            renderer_mesh_count: 1,
            sheet_uv_channel_mask: 0b0010,
            ..base_cfg
        };
        let mut m_out_pos = [[0.0_f32; 3]; 3];
        let mut m_out_uv0 = [[0.0_f32; 4]; 3];
        let mut m_out_idx = [0i32; 3];
        let mut m_out = NativeParticleMeshOutputs {
            positions: m_out_pos.as_mut_ptr(),
            normals: std::ptr::null_mut(),
            tangents: std::ptr::null_mut(),
            colors: std::ptr::null_mut(),
            uvs: [
                m_out_uv0.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ],
            indices: m_out_idx.as_mut_ptr(),
            vertex_capacity: 3,
            index_capacity: 3,
            particle_first: std::ptr::null_mut(),
            particle_first_index: std::ptr::null_mut(),
            particle_centres: std::ptr::null_mut(),
            particle_transforms: std::ptr::null_mut(),
            particle_capacity: 0,
            _pad: 0,
        };
        let ok_m = ffi_build_meshes(
            particles.as_ptr(),
            1,
            &cfg_mesh,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            streams.as_ptr(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &src_mesh,
            1,
            &mut m_out,
            &mut res,
        );
        assert_eq!(ok_m, 1);
        // Vertex 0 (uv=(0,0)): UV0 stays (0,0), UV1 gets tile origin (0.5, 0.5).
        assert!(
            (m_out_uv0[0][0] - 0.0).abs() < 1e-5,
            "mesh UV0 must remain raw: {:?}",
            m_out_uv0[0]
        );
        assert!((m_out_uv0[0][1] - 0.0).abs() < 1e-5);
        assert!(
            (m_out_uv0[0][2] - 0.5).abs() < 1e-5,
            "mesh UV1 must be tiled: {:?}",
            m_out_uv0[0]
        );
        assert!((m_out_uv0[0][3] - 0.5).abs() < 1e-5);
    }
}
