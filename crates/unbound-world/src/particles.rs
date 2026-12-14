//! Native Rust particle simulation and curl/Perlin noise kernels.
//!
//! Operates zero-copy on pinned `ParticleSystem.Particle` arrays (matching Unity 6000.0.71f1
//! deterministic RNG, curve, noise, velocity, force, limit-velocity, and rotation semantics)
//! with 4-lane-aligned parallel batching over `unbound-jobs`.

use crate::particle_mesh::{self, ParticleMeshApi};
use std::cell::RefCell;
use std::sync::atomic::{AtomicU32, Ordering};

/// Version of [`ParticleApi`]; both Rust and managed sides verify this before installing.
pub const PARTICLE_API_VERSION: u32 = 3;

// Particle flag bits (mirrored in `managed/UnityEngine/Particles/ParticleTypes.cs`).
pub const FLAG_FLIP_ROTATION: u32 = 2;
pub const FLAG_AGE_INITIALIZED: u32 = 16;
pub const FLAG_ORPHAN_TRAIL: u32 = 32;
pub const FLAG_KILLED: u32 = 64;

// Slot mark bits (mirrored in `managed/UnityEngine/Particles/ParticleSystem.cs`).
pub const SLOT_MARK_DEAD: u8 = 1;
pub const SLOT_MARK_SKIP_BIRTH: u8 = 2;

// Return bitmask from `step_particles`.
pub const STEP_RESULT_ANY_DEAD: u32 = 1 << 0;
pub const STEP_RESULT_ANY_TRAIL_CARRIER: u32 = 1 << 1;

// Config feature flags (`NativeStepConfig.flags`).
pub const CFG_HAS_GRAVITY: u32 = 1 << 0;
pub const CFG_FORCE_ENABLED: u32 = 1 << 1;
pub const CFG_FORCE_RANDOMIZED: u32 = 1 << 2;
pub const CFG_FORCE_RANDOM_MODE: u32 = 1 << 3;
pub const CFG_VELOCITY_ENABLED: u32 = 1 << 4;
pub const CFG_VEL_LIN_VALID: u32 = 1 << 5;
pub const CFG_VEL_ORB_VALID: u32 = 1 << 6;
pub const CFG_NOISE_ENABLED: u32 = 1 << 7;
pub const CFG_NOISE_SEPARATE_AXES: u32 = 1 << 8;
pub const CFG_NOISE_DAMPING: u32 = 1 << 9;
pub const CFG_NOISE_REMAP_ENABLED: u32 = 1 << 10;
pub const CFG_NOISE_SUM_ENABLED: u32 = 1 << 11;
pub const CFG_HAS_3D_ROTATIONS: u32 = 1 << 12;
pub const CFG_HAS_NON_UNIFORM_SIZES: u32 = 1 << 13;
pub const CFG_INHERIT_CURRENT: u32 = 1 << 14;
pub const CFG_INHERIT_INITIAL_OVER_LIFETIME: u32 = 1 << 15;
pub const CFG_LIMIT_VELOCITY_ENABLED: u32 = 1 << 16;
pub const CFG_LIMIT_SEPARATE_AXES: u32 = 1 << 17;
pub const CFG_LIMIT_CONVERT: u32 = 1 << 18;
pub const CFG_LIMIT_DRAG_BY_SIZE: u32 = 1 << 19;
pub const CFG_LIMIT_DRAG_BY_VELOCITY: u32 = 1 << 20;
pub const CFG_SIZE_ENABLED: u32 = 1 << 21;
pub const CFG_SIZE_SEPARATE_AXES: u32 = 1 << 22;
pub const CFG_SIZE_BY_SPEED_ENABLED: u32 = 1 << 23;
pub const CFG_SIZE_BY_SPEED_SEPARATE_AXES: u32 = 1 << 24;
pub const CFG_ROTATION_ENABLED: u32 = 1 << 25;
pub const CFG_ROTATION_SEPARATE_AXES: u32 = 1 << 26;
pub const CFG_ROTATION_BY_SPEED_ENABLED: u32 = 1 << 27;
pub const CFG_ROTATION_BY_SPEED_SEPARATE_AXES: u32 = 1 << 28;
pub const CFG_DEATH_SUBS: u32 = 1 << 29;
pub const CFG_STORAGE_3D_SIZE: u32 = 1 << 30;
pub const CFG_SAVE_PRE_STEP: u32 = 1 << 31;

// Curve mode enum values (`ParticleSystemCurveMode`).
pub const CURVE_MODE_CONSTANT: u8 = 0;
pub const CURVE_MODE_CURVE: u8 = 1;
pub const CURVE_MODE_TWO_CURVES: u8 = 2;
pub const CURVE_MODE_TWO_CONSTANTS: u8 = 3;

// Wrap mode values packed from `UnityEngine.WrapMode`.
pub const WRAP_CLAMP_FOREVER: u8 = 0;
pub const WRAP_LOOP: u8 = 1;
pub const WRAP_PING_PONG: u8 = 2;

// WeightedMode bits (`UnityEngine.WeightedMode`).
const WEIGHTED_IN: i32 = 1;
const WEIGHTED_OUT: i32 = 2;

// Simulation space values (`ParticleSystemSimulationSpace`).
pub const SIM_SPACE_LOCAL: u8 = 0;
pub const SIM_SPACE_WORLD: u8 = 1;
pub const SIM_SPACE_CUSTOM: u8 = 2;

// Ring buffer modes (`ParticleSystemRingBufferMode`).
pub const RING_DISABLED: u8 = 0;
pub const RING_PAUSE_UNTIL_REPLACED: u8 = 1;
pub const RING_LOOP_UNTIL_REPLACED: u8 = 2;

// Noise quality (`ParticleSystemNoiseQuality`).
pub const NOISE_QUALITY_LOW: i32 = 0;
pub const NOISE_QUALITY_MEDIUM: i32 = 1;
pub const NOISE_QUALITY_HIGH: i32 = 2;

// Module salts matching Unity 6000.0.71f1 (`tests/projects/particlerandom`, `particlenoise`).
const GRAVITY_SALT: u32 = 3803694019;
const FORCE_SALT: u32 = 306581307;
const VEL_LINEAR_SALT: u32 = 3774601268;
const VEL_SPEED_MOD_SALT: u32 = 3129089844;
const VEL_ORBITAL_SALT: u32 = 3509140396;
const VEL_RADIAL_SALT: u32 = 3400765981;
const NOISE_STRENGTH_SALT: u32 = 0x3edc_ba94;
const NOISE_ROTATION_SALT: u32 = 0xa92b_edcb;
const NOISE_POSITION_SALT: u32 = 0xb77c_e39a;
const NOISE_SIZE_SALT: u32 = 0x3868_3aaf;
const INHERIT_VELOCITY_SALT: u32 = 3401255;
const LIMIT_VEL_SALT: u32 = 322376503;
const LIMIT_DRAG_SALT: u32 = 2792948374;
const SIZE_OVER_LIFETIME_SALT: u32 = 2368504881;
const SIZE_BY_SPEED_SALT: u32 = 4085612399;
const ROTATION_OVER_LIFETIME_SALT: u32 = 1793934638;
const ROTATION_BY_SPEED_SALT: u32 = 3737431713;

/// Age percent ceiling matching Unity's stored percent clock (`100.00000762939453f`).
const AGE_PERCENT_CAP: f32 = 100.00000762939453_f32;
/// Noise rotation factor (`0.5 * Deg2Rad`).
const NOISE_ROT_FACTOR: f32 = 0.008726646192371845_f32;
const DEG_TO_RAD: f32 = std::f32::consts::PI / 180.0_f32;
const RAD_TO_DEG: f32 = 180.0_f32 / std::f32::consts::PI;
const VEC3_EPSILON: f32 = 0.00001_f32;
const DEFAULT_WEIGHT: f64 = (1.0_f32 / 3.0_f32) as f64;
const SQRT2_F32_AS_F64: f64 = 1.4142135381698608_f64;

/// Fixed curve slot indices inside `curves[curve_base + slot]`.
pub const CURVE_GRAVITY: usize = 0;
pub const CURVE_FORCE_X: usize = 1;
pub const CURVE_FORCE_Y: usize = 2;
pub const CURVE_FORCE_Z: usize = 3;
pub const CURVE_VEL_X: usize = 4;
pub const CURVE_VEL_Y: usize = 5;
pub const CURVE_VEL_Z: usize = 6;
pub const CURVE_VEL_SPEED_MOD: usize = 7;
pub const CURVE_VEL_ORB_X: usize = 8;
pub const CURVE_VEL_ORB_Y: usize = 9;
pub const CURVE_VEL_ORB_Z: usize = 10;
pub const CURVE_VEL_ORB_OFF_X: usize = 11;
pub const CURVE_VEL_ORB_OFF_Y: usize = 12;
pub const CURVE_VEL_ORB_OFF_Z: usize = 13;
pub const CURVE_VEL_RADIAL: usize = 14;
pub const CURVE_NOISE_STRENGTH_X: usize = 15;
pub const CURVE_NOISE_STRENGTH_Y: usize = 16;
pub const CURVE_NOISE_STRENGTH_Z: usize = 17;
pub const CURVE_NOISE_REMAP_X: usize = 18;
pub const CURVE_NOISE_REMAP_Y: usize = 19;
pub const CURVE_NOISE_REMAP_Z: usize = 20;
pub const CURVE_NOISE_POS_AMOUNT: usize = 21;
pub const CURVE_NOISE_ROT_AMOUNT: usize = 22;
pub const CURVE_NOISE_SIZE_AMOUNT: usize = 23;
pub const CURVE_INHERIT_VELOCITY: usize = 24;
pub const CURVE_LIMIT_SCALAR: usize = 25;
pub const CURVE_LIMIT_X: usize = 26;
pub const CURVE_LIMIT_Y: usize = 27;
pub const CURVE_LIMIT_Z: usize = 28;
pub const CURVE_LIMIT_DRAG: usize = 29;
pub const CURVE_SIZE_X: usize = 30;
pub const CURVE_SIZE_Y: usize = 31;
pub const CURVE_SIZE_Z: usize = 32;
pub const CURVE_SIZE_BY_SPEED_X: usize = 33;
pub const CURVE_SIZE_BY_SPEED_Y: usize = 34;
pub const CURVE_SIZE_BY_SPEED_Z: usize = 35;
pub const CURVE_ROT_X: usize = 36;
pub const CURVE_ROT_Y: usize = 37;
pub const CURVE_ROT_Z: usize = 38;
pub const CURVE_ROT_BY_SPEED_X: usize = 39;
pub const CURVE_ROT_BY_SPEED_Y: usize = 40;
pub const CURVE_ROT_BY_SPEED_Z: usize = 41;
pub const CURVE_SLOTS_PER_SYSTEM: usize = 42;

/// Zero-copy mirror of `UnityEngine.ParticleSystem.Particle` (176 bytes).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeParticle {
    pub position: [f32; 3],
    pub velocity: [f32; 3],
    pub animated_velocity: [f32; 3],
    pub inherited_velocity: [f32; 3],
    pub noise_impulse: [f32; 3],
    pub noise_sum: [f32; 3],
    pub axis_of_rotation: [f32; 3],
    pub rotation: [f32; 3],
    pub angular_velocity: [f32; 3],
    pub start_size: [f32; 3],
    pub start_color: [u8; 4],
    pub random_seed: u32,
    pub parent_random_seed: u32,
    pub lifetime: f32,
    pub start_lifetime: f32,
    pub age_percent: f32,
    pub inv_start_lifetime: f32,
    pub mesh_index: i32,
    pub emit_accumulator0: f32,
    pub emit_accumulator1: f32,
    pub flags: u32,
    pub trail_id: i32,
    pub custom_run: u32,
    pub custom_age: f32,
}

/// Mirror of `UnityEngine.Random.State` (xorshift128).
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct UnityRng {
    pub s0: u32,
    pub s1: u32,
    pub s2: u32,
    pub s3: u32,
}

impl UnityRng {
    #[inline]
    pub fn from_seed(seed: u32) -> Self {
        let x = seed;
        let y = x.wrapping_mul(1812433253).wrapping_add(1);
        let z = y.wrapping_mul(1812433253).wrapping_add(1);
        let w = z.wrapping_mul(1812433253).wrapping_add(1);
        Self {
            s0: x,
            s1: y,
            s2: z,
            s3: w,
        }
    }

    #[inline]
    pub fn next_value(&mut self) -> f32 {
        let t = self.s0 ^ (self.s0 << 11);
        let w = self.s3 ^ (self.s3 >> 19) ^ t ^ (t >> 8);
        self.s0 = self.s1;
        self.s1 = self.s2;
        self.s2 = self.s3;
        self.s3 = w;
        ((w & 0x007F_FFFF) as f32) * (1.0_f32 / 8388607.0_f32)
    }

    #[inline]
    pub fn next_vector(&mut self) -> [f32; 3] {
        [self.next_value(), self.next_value(), self.next_value()]
    }
}

#[inline]
fn module_value(seed: u32, salt: u32) -> f32 {
    let mut rng = UnityRng::from_seed(seed.wrapping_add(salt));
    rng.next_value()
}

#[inline]
fn module_vector(seed: u32, salt: u32) -> [f32; 3] {
    let mut rng = UnityRng::from_seed(seed.wrapping_add(salt));
    rng.next_vector()
}

/// Packed `UnityEngine.Keyframe` for native `AnimationCurve` evaluation.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeKeyframe {
    pub time: f32,
    pub value: f32,
    pub in_tangent: f32,
    pub out_tangent: f32,
    pub in_weight: f32,
    pub out_weight: f32,
    pub weighted_mode: i32,
}

/// Packed `ParticleSystem.ModuleCurve` referencing slices in a flat `NativeKeyframe` buffer.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeCurve {
    pub scalar: f32,
    pub min_scalar: f32,
    pub max_offset: u32,
    pub max_count: u32,
    pub min_offset: u32,
    pub min_count: u32,
    pub mode: u8,
    pub max_pre_wrap: u8,
    pub max_post_wrap: u8,
    pub min_pre_wrap: u8,
    pub min_post_wrap: u8,
    pub _pad0: u8,
    pub _pad1: u8,
    pub _pad2: u8,
}

/// Per-step system parameters passed from managed `ParticleSystem` to native Rust.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeStepConfig {
    pub flags: u32,
    pub dt: f32,
    pub nt: f32,
    pub max_particles: i32,
    pub curve_base: u32,
    pub sim_space: u8,
    pub force_space: u8,
    pub velocity_space: u8,
    pub ring_mode: u8,
    pub ring_loop_start: f32,
    pub ring_loop_end: f32,
    pub gravity: [f32; 3],
    pub center: [f32; 3],
    pub emitter_velocity: [f32; 3],
    pub world_to_sim: [f32; 4],
    pub emitter_rotation: [f32; 4],
    pub limit_to_module: [f32; 4],
    pub limit_from_module: [f32; 4],
    pub limit_dampen: f32,
    pub noise_offset: [f32; 3],
    pub noise_scroll: f32,
    pub noise_frequency: f32,
    pub noise_quality: i32,
    pub noise_octave_count: i32,
    pub noise_octave_scale: f32,
    pub noise_octave_multiplier: f32,
    pub size_by_speed_range: [f32; 2],
    pub rot_by_speed_range: [f32; 2],
}

/// Descriptor for one particle system step inside a cross-system parallel simulation batch.
/// Mirrored in `managed/UnityEngine/Particles/ParticleNative.cs`.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeParticleStepBatchJob {
    pub particles: *mut NativeParticle,
    pub marks: *mut u8,
    pub slot_points: *mut [f32; 3],
    pub force_random: *mut UnityRng,
    pub pre_step_ages: *mut f32,
    pub count: u32,
    pub cfg_index: u32,
}

/// Request payload for stepping a batch of active particle systems in parallel across `unbound-jobs`.
/// Mirrored in `managed/UnityEngine/Particles/ParticleNative.cs`.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeParticleStepBatchRequest {
    pub struct_size: u32,
    pub job_size: u32,
    pub jobs: *const NativeParticleStepBatchJob,
    pub job_count: u32,
    pub cfg_count: u32,
    pub cfgs: *const NativeStepConfig,
    pub curves: *const NativeCurve,
    pub curve_count: u32,
    pub key_count: u32,
    pub keys: *const NativeKeyframe,
    pub out_results: *mut u32,
}

/// C API table for native particle simulation (`WorldApi.particle_api`).
#[repr(C)]
pub struct ParticleApi {
    pub version: u32,
    pub particle_size: u32,
    pub step_config_size: u32,
    pub curve_size: u32,
    pub keyframe_size: u32,
    pub noise_field: extern "C" fn(
        qx: f32,
        qy: f32,
        qz: f32,
        scroll: f32,
        frequency: f32,
        quality: i32,
        octave_count: i32,
        octave_scale: f32,
        octave_multiplier: f32,
        out_field: *mut f32,
    ),
    pub step_particles: extern "C" fn(
        particles: *mut NativeParticle,
        count: u32,
        config: *const NativeStepConfig,
        curves: *const NativeCurve,
        curve_count: u32,
        keys: *const NativeKeyframe,
        key_count: u32,
        force_random: *mut UnityRng,
        slot_marks: *mut u8,
        slot_points: *mut [f32; 3],
        pre_step_ages: *mut f32,
    ) -> u32,
    pub mesh_api: extern "C" fn() -> *const ParticleMeshApi,
    pub step_particles_batch: extern "C" fn(request: *const NativeParticleStepBatchRequest) -> u32,
}

extern "C" fn ffi_mesh_api() -> *const ParticleMeshApi {
    particle_mesh::api()
}

static PARTICLE_API: ParticleApi = ParticleApi {
    version: PARTICLE_API_VERSION,
    particle_size: std::mem::size_of::<NativeParticle>() as u32,
    step_config_size: std::mem::size_of::<NativeStepConfig>() as u32,
    curve_size: std::mem::size_of::<NativeCurve>() as u32,
    keyframe_size: std::mem::size_of::<NativeKeyframe>() as u32,
    noise_field: ffi_noise_field,
    step_particles: ffi_step_particles,
    mesh_api: ffi_mesh_api,
    step_particles_batch: ffi_step_particles_batch,
};

pub fn api() -> &'static ParticleApi {
    &PARTICLE_API
}

// ---------------------------------------------------------------------------
// Math helpers (matching UnityEngine.Mathf / Vector3 / Quaternion)
// ---------------------------------------------------------------------------

#[inline]
pub(crate) fn clamp01(x: f32) -> f32 {
    if x < 0.0 {
        0.0
    } else if x > 1.0 {
        1.0
    } else {
        x
    }
}

#[inline]
pub(crate) fn clamp(x: f32, min: f32, max: f32) -> f32 {
    if x < min {
        min
    } else if x > max {
        max
    } else {
        x
    }
}

#[inline]
pub(crate) fn lerp(a: f32, b: f32, t: f32) -> f32 {
    a + (b - a) * clamp01(t)
}

#[inline]
pub(crate) fn inverse_lerp(a: f32, b: f32, value: f32) -> f32 {
    if a != b {
        clamp01((value - a) / (b - a))
    } else {
        0.0
    }
}

#[inline]
fn unity_sign(f: f32) -> f32 {
    if f >= 0.0 { 1.0 } else { -1.0 }
}

#[inline]
fn repeat(t: f32, length: f32) -> f32 {
    clamp(t - (t / length).floor() * length, 0.0, length)
}

#[inline]
fn ping_pong(t: f32, length: f32) -> f32 {
    let t = repeat(t, length * 2.0);
    length - (t - length).abs()
}

#[inline]
pub(crate) fn vec3_add(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] + b[0], a[1] + b[1], a[2] + b[2]]
}

#[inline]
pub(crate) fn vec3_sub(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
}

#[inline]
pub(crate) fn vec3_scale_scalar(a: [f32; 3], s: f32) -> [f32; 3] {
    [a[0] * s, a[1] * s, a[2] * s]
}

#[inline]
pub(crate) fn vec3_scale(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] * b[0], a[1] * b[1], a[2] * b[2]]
}

#[inline]
pub(crate) fn vec3_sqr_mag(a: [f32; 3]) -> f32 {
    a[0] * a[0] + a[1] * a[1] + a[2] * a[2]
}

#[inline]
pub(crate) fn vec3_mag(a: [f32; 3]) -> f32 {
    (vec3_sqr_mag(a) as f64).sqrt() as f32
}

#[inline]
pub(crate) fn vec3_normalize(a: [f32; 3]) -> [f32; 3] {
    let mag = vec3_mag(a);
    if mag > VEC3_EPSILON {
        [a[0] / mag, a[1] / mag, a[2] / mag]
    } else {
        [0.0, 0.0, 0.0]
    }
}

/// Exact mirror of `Quaternion.operator *(Quaternion, Vector3)` with f64 accumulation.
#[inline]
pub(crate) fn quat_mul_vec3(q: [f32; 4], point: [f32; 3]) -> [f32; 3] {
    let x2 = q[0] * 2.0_f32;
    let y2 = q[1] * 2.0_f32;
    let z2 = q[2] * 2.0_f32;
    let xx = q[0] * x2;
    let yy = q[1] * y2;
    let zz = q[2] * z2;
    let xy = q[0] * y2;
    let xz = q[0] * z2;
    let yz = q[1] * z2;
    let wx = q[3] * x2;
    let wy = q[3] * y2;
    let wz = q[3] * z2;

    let px = point[0] as f64;
    let py = point[1] as f64;
    let pz = point[2] as f64;

    let rx = (1.0 - (yy as f64 + zz as f64)) * px
        + (xy as f64 - wz as f64) * py
        + (xz as f64 + wy as f64) * pz;
    let ry = (xy as f64 + wz as f64) * px
        + (1.0 - (xx as f64 + zz as f64)) * py
        + (yz as f64 - wx as f64) * pz;
    let rz = (xz as f64 - wy as f64) * px
        + (yz as f64 + wx as f64) * py
        + (1.0 - (xx as f64 + yy as f64)) * pz;
    [rx as f32, ry as f32, rz as f32]
}

/// Exact mirror of `Quaternion.FromEulerRad` (`q = qY * qX * qZ`).
#[inline]
pub(crate) fn quat_from_euler_rad(euler: [f32; 3]) -> [f32; 4] {
    let hx = euler[0] * 0.5_f32;
    let hy = euler[1] * 0.5_f32;
    let hz = euler[2] * 0.5_f32;
    let (sx, cx) = hx.sin_cos();
    let (sy, cy) = hy.sin_cos();
    let (sz, cz) = hz.sin_cos();
    [
        cy * sx * cz + sy * cx * sz,
        sy * cx * cz - cy * sx * sz,
        cy * cx * sz - sy * sx * cz,
        cy * cx * cz + sy * sx * sz,
    ]
}

#[inline]
fn module_to_simulation(
    v: [f32; 3],
    space: u8,
    sim_space: u8,
    world_to_sim: [f32; 4],
    emitter_rot: [f32; 4],
) -> [f32; 3] {
    let sim_world = sim_space == SIM_SPACE_WORLD;
    if space == SIM_SPACE_WORLD {
        if sim_world {
            v
        } else {
            quat_mul_vec3(world_to_sim, v)
        }
    } else if sim_world {
        quat_mul_vec3(emitter_rot, v)
    } else if sim_space == SIM_SPACE_LOCAL {
        v
    } else {
        quat_mul_vec3(world_to_sim, quat_mul_vec3(emitter_rot, v))
    }
}

// ---------------------------------------------------------------------------
// Exact AnimationCurve & ModuleCurve evaluation
// ---------------------------------------------------------------------------

#[inline]
fn clamp01_f64(f: f32) -> f64 {
    if f < 0.0 {
        0.0
    } else if f > 1.0 {
        1.0
    } else {
        f as f64
    }
}

fn solve_bezier_x(x1: f64, x2: f64, x: f64) -> f64 {
    if x <= 0.0 {
        return 0.0;
    }
    if x >= 1.0 {
        return 1.0;
    }
    let mut lo = 0.0_f64;
    let mut hi = 1.0_f64;
    let mut u = x;
    for _ in 0..32 {
        let v = 1.0 - u;
        let bx = 3.0 * v * v * u * x1 + 3.0 * v * u * u * x2 + u * u * u;
        let err = bx - x;
        if err.abs() < 1e-9 {
            return u;
        }
        if err > 0.0 {
            hi = u;
        } else {
            lo = u;
        }
        let d = 3.0 * v * v * x1 + 6.0 * v * u * (x2 - x1) + 3.0 * u * u * (1.0 - x2);
        let mut next = if d > 1e-12 {
            u - err / d
        } else {
            0.5 * (lo + hi)
        };
        if next <= lo || next >= hi {
            next = 0.5 * (lo + hi);
        }
        u = next;
    }
    u
}

#[inline]
fn evaluate_segment(k0: &NativeKeyframe, k1: &NativeKeyframe, time: f32) -> f32 {
    let dx = k1.time - k0.time;
    if dx <= 0.0 {
        return k0.value;
    }
    if k0.out_tangent == f32::INFINITY || k1.in_tangent == f32::INFINITY {
        return k0.value;
    }
    if k0.out_tangent == f32::NEG_INFINITY || k1.in_tangent == f32::NEG_INFINITY {
        return k1.value;
    }

    let s = (time - k0.time) / dx;
    let out_weighted = (k0.weighted_mode & WEIGHTED_OUT) != 0;
    let in_weighted = (k1.weighted_mode & WEIGHTED_IN) != 0;
    if !out_weighted && !in_weighted {
        let m0 = k0.out_tangent * dx;
        let m1 = k1.in_tangent * dx;
        let s2 = s * s;
        let s3 = s2 * s;
        let h00 = 2.0 * s3 - 3.0 * s2 + 1.0;
        let h10 = s3 - 2.0 * s2 + s;
        let h01 = -2.0 * s3 + 3.0 * s2;
        let h11 = s3 - s2;
        return h00 * k0.value + h10 * m0 + h01 * k1.value + h11 * m1;
    }

    let w_out = if out_weighted {
        clamp01_f64(k0.out_weight)
    } else {
        DEFAULT_WEIGHT
    };
    let w_in = if in_weighted {
        clamp01_f64(k1.in_weight)
    } else {
        DEFAULT_WEIGHT
    };
    let x1 = w_out;
    let x2 = 1.0 - w_in;
    let y0 = k0.value as f64;
    let y1 = y0 + w_out * (dx as f64) * (k0.out_tangent as f64);
    let y2 = (k1.value as f64) - w_in * (dx as f64) * (k1.in_tangent as f64);
    let y3 = k1.value as f64;
    let u = solve_bezier_x(x1, x2, s as f64);
    let v = 1.0 - u;
    (v * v * v * y0 + 3.0 * v * v * u * y1 + 3.0 * v * u * u * y2 + u * u * u * y3) as f32
}

#[inline]
pub fn evaluate_animation_curve(
    keys: &[NativeKeyframe],
    pre_wrap: u8,
    post_wrap: u8,
    mut time: f32,
) -> f32 {
    let count = keys.len();
    if count == 0 {
        return 0.0;
    }
    if count == 1 {
        return keys[0].value;
    }
    if time.is_nan() {
        return f32::NAN;
    }

    let first = keys[0].time;
    let last = keys[count - 1].time;
    let duration = last - first;

    if time < first || time > last {
        let before = time < first;
        let mode = if before { pre_wrap } else { post_wrap };
        let no_wrap = time.is_infinite() || !(duration > 0.0);
        match mode {
            WRAP_PING_PONG if no_wrap => return keys[count - 1].value,
            WRAP_LOOP if no_wrap => {
                return if !before && !time.is_infinite() {
                    keys[0].value
                } else {
                    f32::NAN
                };
            }
            WRAP_LOOP => {
                time = first + repeat(time - first, duration);
            }
            WRAP_PING_PONG => {
                time = first + ping_pong(time - first, duration);
            }
            _ => {
                return if time.is_infinite() {
                    f32::NAN
                } else if before {
                    keys[0].value
                } else {
                    keys[count - 1].value
                };
            }
        }
    }

    if time >= last {
        return keys[count - 1].value;
    }
    let mut lo = 0usize;
    let mut hi = count - 2;
    while lo < hi {
        let mid = (lo + hi + 1) >> 1;
        if keys[mid].time <= time {
            lo = mid;
        } else {
            hi = mid - 1;
        }
    }
    evaluate_segment(&keys[lo], &keys[lo + 1], time)
}

#[inline]
fn curve_slice<'a>(keys: &'a [NativeKeyframe], offset: u32, count: u32) -> &'a [NativeKeyframe] {
    if count == 0 {
        return &[];
    }
    let start = offset as usize;
    let end = start.saturating_add(count as usize);
    if end <= keys.len() {
        &keys[start..end]
    } else {
        &[]
    }
}

#[inline(always)]
fn curve_is_random(curve: &NativeCurve) -> bool {
    curve.mode == CURVE_MODE_TWO_CONSTANTS || curve.mode == CURVE_MODE_TWO_CURVES
}

#[inline(always)]
fn eval_module_curve(
    curve: &NativeCurve,
    keys: &[NativeKeyframe],
    time: f32,
    seed: u32,
    salt: u32,
) -> f32 {
    match curve.mode {
        CURVE_MODE_CONSTANT => curve.scalar,
        CURVE_MODE_TWO_CONSTANTS => lerp(curve.min_scalar, curve.scalar, module_value(seed, salt)),
        CURVE_MODE_TWO_CURVES => {
            let min_v = evaluate_animation_curve(
                curve_slice(keys, curve.min_offset, curve.min_count),
                curve.min_pre_wrap,
                curve.min_post_wrap,
                time,
            );
            let max_v = evaluate_animation_curve(
                curve_slice(keys, curve.max_offset, curve.max_count),
                curve.max_pre_wrap,
                curve.max_post_wrap,
                time,
            );
            lerp(min_v, max_v, module_value(seed, salt)) * curve.scalar
        }
        _ => {
            let max_v = evaluate_animation_curve(
                curve_slice(keys, curve.max_offset, curve.max_count),
                curve.max_pre_wrap,
                curve.max_post_wrap,
                time,
            );
            max_v * curve.scalar
        }
    }
}

#[inline]
pub fn evaluate_curve(
    curve: &NativeCurve,
    keys: &[NativeKeyframe],
    time: f32,
    lerp_factor: f32,
) -> f32 {
    match curve.mode {
        CURVE_MODE_CONSTANT => curve.scalar,
        CURVE_MODE_TWO_CONSTANTS => lerp(curve.min_scalar, curve.scalar, lerp_factor),
        CURVE_MODE_TWO_CURVES => {
            let min_v = evaluate_animation_curve(
                curve_slice(keys, curve.min_offset, curve.min_count),
                curve.min_pre_wrap,
                curve.min_post_wrap,
                time,
            );
            let max_v = evaluate_animation_curve(
                curve_slice(keys, curve.max_offset, curve.max_count),
                curve.max_pre_wrap,
                curve.max_post_wrap,
                time,
            );
            lerp(min_v, max_v, lerp_factor) * curve.scalar
        }
        _ => {
            let max_v = evaluate_animation_curve(
                curve_slice(keys, curve.max_offset, curve.max_count),
                curve.max_pre_wrap,
                curve.max_post_wrap,
                time,
            );
            max_v * curve.scalar
        }
    }
}

// ---------------------------------------------------------------------------
// Analytical Perlin / Curl Noise Derivatives (unrolled 1D, 2D, 3D)
// ---------------------------------------------------------------------------

const NOISE_PERM: [u8; 256] = [
    151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225, 140, 36, 103, 30, 69,
    142, 8, 99, 37, 240, 21, 10, 23, 190, 6, 148, 247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219,
    203, 117, 35, 11, 32, 57, 177, 33, 88, 237, 149, 56, 87, 174, 20, 125, 136, 171, 168, 68, 175,
    74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122, 60, 211, 133, 230,
    220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54, 65, 25, 63, 161, 1, 216, 80, 73, 209, 76,
    132, 187, 208, 89, 18, 169, 200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173,
    186, 3, 64, 52, 217, 226, 250, 124, 123, 5, 202, 38, 147, 118, 126, 255, 82, 85, 212, 207, 206,
    59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213, 119, 248, 152, 2, 44, 154, 163,
    70, 221, 153, 101, 155, 167, 43, 172, 9, 129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232,
    178, 185, 112, 104, 218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162,
    241, 81, 51, 145, 235, 249, 14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157, 184, 84, 204,
    176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93, 222, 114, 67, 29, 24, 72, 243, 141,
    128, 195, 78, 66, 215, 61, 156, 180,
];

// Matches `s_NoiseGradients2` in `ParticleSystem.Noise.cs` (f32 constants promoted to f64).
const NOISE_GRAD2: [[f64; 2]; 8] = [
    [1.0, 0.0],
    [-1.0, 0.0],
    [0.0, 1.0],
    [0.0, -1.0],
    [0.7071067690849304_f32 as f64, 0.7071067690849304_f32 as f64],
    [
        -0.7071067690849304_f32 as f64,
        0.7071067690849304_f32 as f64,
    ],
    [
        0.7071067690849304_f32 as f64,
        -0.7071067690849304_f32 as f64,
    ],
    [
        -0.7071067690849304_f32 as f64,
        -0.7071067690849304_f32 as f64,
    ],
];

// Matches `s_NoiseGradients3` in `ParticleSystem.Noise.cs`.
const NOISE_GRAD3: [[f64; 3]; 16] = [
    [1.0, 1.0, 0.0],
    [-1.0, 1.0, 0.0],
    [1.0, -1.0, 0.0],
    [-1.0, -1.0, 0.0],
    [1.0, 0.0, 1.0],
    [-1.0, 0.0, 1.0],
    [1.0, 0.0, -1.0],
    [-1.0, 0.0, -1.0],
    [0.0, 1.0, 1.0],
    [0.0, -1.0, 1.0],
    [0.0, 1.0, -1.0],
    [0.0, -1.0, -1.0],
    [1.0, 1.0, 0.0],
    [-1.0, 1.0, 0.0],
    [0.0, -1.0, 1.0],
    [0.0, -1.0, -1.0],
];

#[inline(always)]
fn noise_hash(x: i32) -> i32 {
    NOISE_PERM[(x & 255) as usize] as i32
}

/// 1D analytical Perlin derivative (Quality = Low). Matches `ParticleSystem.Noise.cs` bit-for-bit.
#[inline(always)]
pub fn perlin_derivative_1d(qx: f32, frequency: f32) -> f32 {
    let coordinate = qx * frequency;
    let cell = coordinate.floor() as i32;
    let x = coordinate - (cell as f32);
    let g0 = if (noise_hash(cell) & 1) == 0 {
        1.0_f32
    } else {
        -1.0_f32
    };
    let g1 = if (noise_hash(cell.wrapping_add(1)) & 1) == 0 {
        1.0_f32
    } else {
        -1.0_f32
    };
    let df = ((x - 2.0) * x + 1.0) * ((30.0 * x) * x);
    let f = ((6.0 * x - 15.0) * x + 10.0) * ((x * x) * x);
    let delta = (x - 1.0) * g1 - x * g0;
    let d = (df * delta + g0) + (g1 - g0) * f;
    (frequency + frequency) * d
}

/// 2D analytical Perlin derivative `(dx, dy)` (Quality = Medium).
/// Unrolled bilinear interpolation of 4 corner gradient dot products in `f64`.
#[inline(always)]
pub fn perlin_derivative_2d_xy(qx: f32, qy: f32, frequency: f32) -> (f32, f32) {
    let sx = qx * frequency;
    let sy = qy * frequency;
    let lx = sx.floor() as i32;
    let ly = sy.floor() as i32;
    let tx = (sx as f64) - (lx as f64);
    let ty = (sy as f64) - (ly as f64);

    let fx = tx * tx * tx * (tx * (tx * 6.0 - 15.0) + 10.0);
    let fy = ty * ty * ty * (ty * (ty * 6.0 - 15.0) + 10.0);
    let dfx = 30.0 * tx * tx * (tx * (tx - 2.0) + 1.0);
    let dfy = 30.0 * ty * ty * (ty * (ty - 2.0) + 1.0);

    let px0 = noise_hash(lx);
    let px1 = noise_hash(lx.wrapping_add(1));
    let ly1 = ly.wrapping_add(1);

    let g00 = NOISE_GRAD2[(noise_hash(px0.wrapping_add(ly)) & 7) as usize];
    let g10 = NOISE_GRAD2[(noise_hash(px1.wrapping_add(ly)) & 7) as usize];
    let g01 = NOISE_GRAD2[(noise_hash(px0.wrapping_add(ly1)) & 7) as usize];
    let g11 = NOISE_GRAD2[(noise_hash(px1.wrapping_add(ly1)) & 7) as usize];

    let tx1 = tx - 1.0;
    let ty1 = ty - 1.0;

    let d00 = g00[0] * tx + g00[1] * ty;
    let d10 = g10[0] * tx1 + g10[1] * ty;
    let d01 = g01[0] * tx + g01[1] * ty1;
    let d11 = g11[0] * tx1 + g11[1] * ty1;

    let wx0 = 1.0 - fx;
    let wy0 = 1.0 - fy;

    let gx_y0 = g00[0] * wx0 + g10[0] * fx;
    let gx_y1 = g01[0] * wx0 + g11[0] * fx;
    let gy_y0 = g00[1] * wx0 + g10[1] * fx;
    let gy_y1 = g01[1] * wx0 + g11[1] * fx;

    let rx = (gx_y0 * wy0 + gx_y1 * fy) + dfx * ((d10 - d00) * wy0 + (d11 - d01) * fy);
    let ry = (gy_y0 * wy0 + gy_y1 * fy) + dfy * ((d01 - d00) * wx0 + (d11 - d10) * fx);

    let scale = (frequency as f64) * SQRT2_F32_AS_F64;
    ((rx * scale) as f32, (ry * scale) as f32)
}

/// 3D analytical Perlin derivative `(dx, dy)` (Quality = High).
/// Curl noise only reads `.x` and `.y` of each of the 3 scalar potentials (`c.x - b.y, a.x - c.y, b.x - a.y`),
/// so computing only `(dx, dy)` saves 1/3 of the derivative work with zero precision loss.
#[inline(always)]
pub fn perlin_derivative_3d_xy(qx: f32, qy: f32, qz: f32, frequency: f32) -> (f32, f32) {
    let sx = qx * frequency;
    let sy = qy * frequency;
    let sz = qz * frequency;
    let lx = sx.floor() as i32;
    let ly = sy.floor() as i32;
    let lz = sz.floor() as i32;
    let tx = (sx as f64) - (lx as f64);
    let ty = (sy as f64) - (ly as f64);
    let tz = (sz as f64) - (lz as f64);

    let fx = tx * tx * tx * (tx * (tx * 6.0 - 15.0) + 10.0);
    let fy = ty * ty * ty * (ty * (ty * 6.0 - 15.0) + 10.0);
    let fz = tz * tz * tz * (tz * (tz * 6.0 - 15.0) + 10.0);
    let dfx = 30.0 * tx * tx * (tx * (tx - 2.0) + 1.0);
    let dfy = 30.0 * ty * ty * (ty * (ty - 2.0) + 1.0);

    let px0 = noise_hash(lx);
    let px1 = noise_hash(lx.wrapping_add(1));
    let ly1 = ly.wrapping_add(1);
    let lz1 = lz.wrapping_add(1);

    let py00 = noise_hash(px0.wrapping_add(ly));
    let py10 = noise_hash(px1.wrapping_add(ly));
    let py01 = noise_hash(px0.wrapping_add(ly1));
    let py11 = noise_hash(px1.wrapping_add(ly1));

    let g000 = NOISE_GRAD3[(noise_hash(py00.wrapping_add(lz)) & 15) as usize];
    let g100 = NOISE_GRAD3[(noise_hash(py10.wrapping_add(lz)) & 15) as usize];
    let g010 = NOISE_GRAD3[(noise_hash(py01.wrapping_add(lz)) & 15) as usize];
    let g110 = NOISE_GRAD3[(noise_hash(py11.wrapping_add(lz)) & 15) as usize];
    let g001 = NOISE_GRAD3[(noise_hash(py00.wrapping_add(lz1)) & 15) as usize];
    let g101 = NOISE_GRAD3[(noise_hash(py10.wrapping_add(lz1)) & 15) as usize];
    let g011 = NOISE_GRAD3[(noise_hash(py01.wrapping_add(lz1)) & 15) as usize];
    let g111 = NOISE_GRAD3[(noise_hash(py11.wrapping_add(lz1)) & 15) as usize];

    let tx1 = tx - 1.0;
    let ty1 = ty - 1.0;
    let tz1 = tz - 1.0;

    let d000 = g000[0] * tx + g000[1] * ty + g000[2] * tz;
    let d100 = g100[0] * tx1 + g100[1] * ty + g100[2] * tz;
    let d010 = g010[0] * tx + g010[1] * ty1 + g010[2] * tz;
    let d110 = g110[0] * tx1 + g110[1] * ty1 + g110[2] * tz;
    let d001 = g001[0] * tx + g001[1] * ty + g001[2] * tz1;
    let d101 = g101[0] * tx1 + g101[1] * ty + g101[2] * tz1;
    let d011 = g011[0] * tx + g011[1] * ty1 + g011[2] * tz1;
    let d111 = g111[0] * tx1 + g111[1] * ty1 + g111[2] * tz1;

    let wz0 = 1.0 - fz;
    let wx0 = 1.0 - fx;
    let wy0 = 1.0 - fy;

    // Interpolate along Z first.
    let d00 = d000 * wz0 + d001 * fz;
    let d10 = d100 * wz0 + d101 * fz;
    let d01 = d010 * wz0 + d011 * fz;
    let d11 = d110 * wz0 + d111 * fz;

    let gx00 = g000[0] * wz0 + g001[0] * fz;
    let gx10 = g100[0] * wz0 + g101[0] * fz;
    let gx01 = g010[0] * wz0 + g011[0] * fz;
    let gx11 = g110[0] * wz0 + g111[0] * fz;

    let gy00 = g000[1] * wz0 + g001[1] * fz;
    let gy10 = g100[1] * wz0 + g101[1] * fz;
    let gy01 = g010[1] * wz0 + g011[1] * fz;
    let gy11 = g110[1] * wz0 + g111[1] * fz;

    // Bilinear in X, Y.
    let gx_y0 = gx00 * wx0 + gx10 * fx;
    let gx_y1 = gx01 * wx0 + gx11 * fx;
    let gy_y0 = gy00 * wx0 + gy10 * fx;
    let gy_y1 = gy01 * wx0 + gy11 * fx;

    let rx = (gx_y0 * wy0 + gx_y1 * fy) + dfx * ((d10 - d00) * wy0 + (d11 - d01) * fy);
    let ry = (gy_y0 * wy0 + gy_y1 * fy) + dfy * ((d01 - d00) * wx0 + (d11 - d10) * fx);

    let scale = frequency as f64;
    ((rx * scale) as f32, (ry * scale) as f32)
}

#[inline]
fn noise_derivative_1d(
    qx: f32,
    mut frequency: f32,
    octave_count: i32,
    octave_scale: f32,
    octave_multiplier: f32,
) -> f32 {
    if octave_count == 1 {
        return perlin_derivative_1d(qx, frequency);
    }
    let mut sum = 0.0_f32;
    let mut amp = 1.0_f32;
    let mut norm = 0.0_f32;
    for _ in 0..octave_count {
        sum += perlin_derivative_1d(qx, frequency) * amp;
        norm += amp;
        frequency *= octave_scale;
        amp *= octave_multiplier;
    }
    sum / norm
}

#[inline]
fn noise_derivative_2d_xy(
    qx: f32,
    qy: f32,
    mut frequency: f32,
    octave_count: i32,
    octave_scale: f32,
    octave_multiplier: f32,
) -> (f32, f32) {
    if octave_count == 1 {
        return perlin_derivative_2d_xy(qx, qy, frequency);
    }
    let mut sum_x = 0.0_f32;
    let mut sum_y = 0.0_f32;
    let mut amp = 1.0_f32;
    let mut norm = 0.0_f32;
    for _ in 0..octave_count {
        let (dx, dy) = perlin_derivative_2d_xy(qx, qy, frequency);
        sum_x += dx * amp;
        sum_y += dy * amp;
        norm += amp;
        frequency *= octave_scale;
        amp *= octave_multiplier;
    }
    (sum_x / norm, sum_y / norm)
}

#[inline]
fn noise_derivative_3d_xy(
    qx: f32,
    qy: f32,
    qz: f32,
    mut frequency: f32,
    octave_count: i32,
    octave_scale: f32,
    octave_multiplier: f32,
) -> (f32, f32) {
    if octave_count == 1 {
        return perlin_derivative_3d_xy(qx, qy, qz, frequency);
    }
    let mut sum_x = 0.0_f32;
    let mut sum_y = 0.0_f32;
    let mut amp = 1.0_f32;
    let mut norm = 0.0_f32;
    for _ in 0..octave_count {
        let (dx, dy) = perlin_derivative_3d_xy(qx, qy, qz, frequency);
        sum_x += dx * amp;
        sum_y += dy * amp;
        norm += amp;
        frequency *= octave_scale;
        amp *= octave_multiplier;
    }
    (sum_x / norm, sum_y / norm)
}

/// Evaluates the raw 3D curl / 1D derivative noise field for offset-shifted position `q`.
#[inline]
pub fn evaluate_noise_field(
    q: [f32; 3],
    scroll: f32,
    frequency: f32,
    quality: i32,
    octave_count: i32,
    octave_scale: f32,
    octave_multiplier: f32,
) -> [f32; 3] {
    let u = q[0] + 100.0_f32;
    if quality == NOISE_QUALITY_LOW {
        [
            noise_derivative_1d(
                q[1] + scroll,
                frequency,
                octave_count,
                octave_scale,
                octave_multiplier,
            ),
            noise_derivative_1d(
                q[2] + scroll,
                frequency,
                octave_count,
                octave_scale,
                octave_multiplier,
            ),
            noise_derivative_1d(
                u + scroll,
                frequency,
                octave_count,
                octave_scale,
                octave_multiplier,
            ),
        ]
    } else if quality == NOISE_QUALITY_HIGH {
        let a = noise_derivative_3d_xy(
            q[2],
            q[1],
            q[0] + scroll,
            frequency,
            octave_count,
            octave_scale,
            octave_multiplier,
        );
        let b = noise_derivative_3d_xy(
            u,
            q[2],
            q[1] + scroll,
            frequency,
            octave_count,
            octave_scale,
            octave_multiplier,
        );
        let c = noise_derivative_3d_xy(
            q[1],
            u,
            q[2] + scroll,
            frequency,
            octave_count,
            octave_scale,
            octave_multiplier,
        );
        [c.0 - b.1, a.0 - c.1, b.0 - a.1]
    } else {
        let a = noise_derivative_2d_xy(
            q[2],
            q[1] + scroll,
            frequency,
            octave_count,
            octave_scale,
            octave_multiplier,
        );
        let b = noise_derivative_2d_xy(
            u,
            q[2] + scroll,
            frequency,
            octave_count,
            octave_scale,
            octave_multiplier,
        );
        let c = noise_derivative_2d_xy(
            q[1],
            u + scroll,
            frequency,
            octave_count,
            octave_scale,
            octave_multiplier,
        );
        [c.0 - b.1, a.0 - c.1, b.0 - a.1]
    }
}

// ---------------------------------------------------------------------------
// Per-particle simulation step (exact mirror of ParticleSystem.Simulation.cs)
// ---------------------------------------------------------------------------

#[inline]
fn particle_age01(p: &NativeParticle) -> f32 {
    if (p.flags & FLAG_AGE_INITIALIZED) != 0 {
        clamp01(p.age_percent * 0.01_f32)
    } else if p.start_lifetime > 0.0 {
        clamp01(1.0_f32 - p.lifetime / p.start_lifetime)
    } else {
        1.0_f32
    }
}

#[inline]
fn export_lifetime(p: &mut NativeParticle) {
    p.start_lifetime = 1.0_f32 / p.inv_start_lifetime;
    p.lifetime = (1.0_f32 + p.age_percent * -0.01_f32) * p.start_lifetime;
}

#[inline]
fn initialize_age(p: &mut NativeParticle) {
    p.inv_start_lifetime = 1.0_f32 / p.start_lifetime;
    p.age_percent = if p.start_lifetime == 0.0 || p.start_lifetime == f32::INFINITY {
        0.0
    } else if p.lifetime <= 0.0 {
        AGE_PERCENT_CAP
    } else {
        ((p.start_lifetime - p.lifetime) / p.start_lifetime) * 100.0_f32
    };
    p.flags |= FLAG_AGE_INITIALIZED;
    export_lifetime(p);
}

#[inline]
fn current_size_3d(
    p: &NativeParticle,
    cfg: &NativeStepConfig,
    curves: &[NativeCurve],
    keys: &[NativeKeyframe],
) -> [f32; 3] {
    let f = cfg.flags;
    let mut size = if (f & CFG_STORAGE_3D_SIZE) != 0 {
        p.start_size
    } else {
        [p.start_size[0], p.start_size[0], p.start_size[0]]
    };
    let seed = p.random_seed;
    if (f & CFG_SIZE_ENABLED) != 0 {
        let age = particle_age01(p);
        let r = module_value(seed, SIZE_OVER_LIFETIME_SALT);
        if (f & CFG_SIZE_SEPARATE_AXES) != 0 {
            let sx = evaluate_curve(&curves[CURVE_SIZE_X], keys, age, r);
            let sy = evaluate_curve(&curves[CURVE_SIZE_Y], keys, age, r);
            let sz = evaluate_curve(&curves[CURVE_SIZE_Z], keys, age, r);
            size = vec3_scale(size, [sx, sy, sz]);
        } else {
            let s = evaluate_curve(&curves[CURVE_SIZE_X], keys, age, r);
            size = vec3_scale_scalar(size, s);
        }
    }
    if (f & CFG_SIZE_BY_SPEED_ENABLED) != 0 {
        let speed = vec3_mag(vec3_add(p.velocity, p.animated_velocity));
        let s = inverse_lerp(
            cfg.size_by_speed_range[0],
            cfg.size_by_speed_range[1],
            speed,
        );
        let r = module_value(seed, SIZE_BY_SPEED_SALT);
        if (f & CFG_SIZE_BY_SPEED_SEPARATE_AXES) != 0 {
            let sx = evaluate_curve(&curves[CURVE_SIZE_BY_SPEED_X], keys, s, r);
            let sy = evaluate_curve(&curves[CURVE_SIZE_BY_SPEED_Y], keys, s, r);
            let sz = evaluate_curve(&curves[CURVE_SIZE_BY_SPEED_Z], keys, s, r);
            size = vec3_scale(size, [sx, sy, sz]);
        } else {
            let sv = evaluate_curve(&curves[CURVE_SIZE_BY_SPEED_X], keys, s, r);
            size = vec3_scale_scalar(size, sv);
        }
    }
    if (f & CFG_NOISE_ENABLED) != 0 {
        let amount = 0.5_f32
            * evaluate_curve(
                &curves[CURVE_NOISE_SIZE_AMOUNT],
                keys,
                particle_age01(p),
                module_value(seed, NOISE_SIZE_SALT),
            );
        let n = p.noise_impulse;
        if (f & CFG_HAS_NON_UNIFORM_SIZES) != 0 {
            size = vec3_scale(
                size,
                [
                    (1.0_f32 + amount * n[0]).max(0.0_f32),
                    (1.0_f32 + amount * n[1]).max(0.0_f32),
                    (1.0_f32 + amount * n[2]).max(0.0_f32),
                ],
            );
        } else {
            let factor = (1.0_f32 + amount * n[0]).max(0.0_f32);
            size = vec3_scale_scalar(size, factor);
        }
    }
    size
}

#[inline]
fn noise_velocity(
    p: &mut NativeParticle,
    age: f32,
    cfg: &NativeStepConfig,
    curves: &[NativeCurve],
    keys: &[NativeKeyframe],
) -> [f32; 3] {
    let f = cfg.flags;
    let frequency = cfg.noise_frequency;
    let q = vec3_add(p.position, cfg.noise_offset);
    let mut field = evaluate_noise_field(
        q,
        cfg.noise_scroll,
        frequency,
        cfg.noise_quality,
        cfg.noise_octave_count,
        cfg.noise_octave_scale,
        cfg.noise_octave_multiplier,
    );
    if (f & CFG_NOISE_REMAP_ENABLED) != 0 {
        let denom4f = 4.0_f32 * frequency;
        let sep = (f & CFG_NOISE_SEPARATE_AXES) != 0;
        let rx = &curves[CURVE_NOISE_REMAP_X];
        let ry = if sep {
            &curves[CURVE_NOISE_REMAP_Y]
        } else {
            rx
        };
        let rz = if sep {
            &curves[CURVE_NOISE_REMAP_Z]
        } else {
            rx
        };
        let scale2f = 2.0_f32 * frequency;
        field[0] =
            scale2f * evaluate_curve(rx, keys, clamp01(field[0] / denom4f + 0.5_f32), 1.0_f32);
        field[1] =
            scale2f * evaluate_curve(ry, keys, clamp01(field[1] / denom4f + 0.5_f32), 1.0_f32);
        field[2] =
            scale2f * evaluate_curve(rz, keys, clamp01(field[2] / denom4f + 0.5_f32), 1.0_f32);
    }
    let sep = (f & CFG_NOISE_SEPARATE_AXES) != 0;
    let c_sx = &curves[CURVE_NOISE_STRENGTH_X];
    let strength = if sep {
        let c_sy = &curves[CURVE_NOISE_STRENGTH_Y];
        let c_sz = &curves[CURVE_NOISE_STRENGTH_Z];
        if curve_is_random(c_sx) || curve_is_random(c_sy) || curve_is_random(c_sz) {
            let mut rng = UnityRng::from_seed(p.random_seed.wrapping_add(NOISE_STRENGTH_SALT));
            [
                evaluate_curve(c_sx, keys, age, rng.next_value()),
                evaluate_curve(c_sy, keys, age, rng.next_value()),
                evaluate_curve(c_sz, keys, age, rng.next_value()),
            ]
        } else {
            [
                evaluate_curve(c_sx, keys, age, 0.0),
                evaluate_curve(c_sy, keys, age, 0.0),
                evaluate_curve(c_sz, keys, age, 0.0),
            ]
        }
    } else {
        let sx = eval_module_curve(c_sx, keys, age, p.random_seed, NOISE_STRENGTH_SALT);
        [sx, sx, sx]
    };
    field = vec3_scale(field, strength);
    if (f & CFG_NOISE_DAMPING) != 0 {
        field = [
            field[0] / frequency,
            field[1] / frequency,
            field[2] / frequency,
        ];
    }
    p.noise_impulse = field;
    if (f & CFG_NOISE_SUM_ENABLED) != 0 {
        p.noise_sum = vec3_add(p.noise_sum, vec3_scale_scalar(field, cfg.dt));
    }
    let rot_amount = eval_module_curve(
        &curves[CURVE_NOISE_ROT_AMOUNT],
        keys,
        age,
        p.random_seed,
        NOISE_ROTATION_SALT,
    );
    if rot_amount != 0.0 {
        let rot_scale = rot_amount * cfg.dt * NOISE_ROT_FACTOR;
        if (f & CFG_HAS_3D_ROTATIONS) != 0 {
            p.rotation[0] += field[0] * rot_scale;
            p.rotation[1] += field[1] * rot_scale;
            p.rotation[2] += field[2] * rot_scale;
        } else {
            p.rotation[2] += field[2] * rot_scale;
        }
    }
    let pos_amount = eval_module_curve(
        &curves[CURVE_NOISE_POS_AMOUNT],
        keys,
        age,
        p.random_seed,
        NOISE_POSITION_SALT,
    );
    vec3_scale_scalar(field, pos_amount)
}

#[inline]
#[allow(clippy::too_many_arguments)]
fn limit_velocity(
    v: &mut [f32; 3],
    animated: [f32; 3],
    p: &NativeParticle,
    age: f32,
    keep: f32,
    cfg: &NativeStepConfig,
    curves: &[NativeCurve],
    keys: &[NativeKeyframe],
) {
    let f = cfg.flags;
    let seed = p.random_seed;
    let mut total = vec3_add(*v, animated);
    if (f & CFG_LIMIT_SEPARATE_AXES) != 0 {
        let random = module_vector(seed, LIMIT_VEL_SALT);
        let limits = [
            evaluate_curve(&curves[CURVE_LIMIT_X], keys, age, random[0]),
            evaluate_curve(&curves[CURVE_LIMIT_Y], keys, age, random[1]),
            evaluate_curve(&curves[CURVE_LIMIT_Z], keys, age, random[2]),
        ];
        let convert = (f & CFG_LIMIT_CONVERT) != 0;
        let mut local = if convert {
            quat_mul_vec3(cfg.limit_to_module, total)
        } else {
            total
        };
        for a in 0..3 {
            let lim = limits[a].abs();
            let comp = local[a];
            let abs_c = comp.abs();
            if abs_c > lim {
                local[a] = unity_sign(comp) * (lim + (abs_c - lim) * keep);
            }
        }
        total = if convert {
            quat_mul_vec3(cfg.limit_from_module, local)
        } else {
            local
        };
    } else {
        let r = module_value(seed, LIMIT_VEL_SALT);
        let lim = evaluate_curve(&curves[CURVE_LIMIT_SCALAR], keys, age, r).abs();
        let speed = vec3_mag(total);
        if speed > lim && speed > 0.0_f32 {
            total = vec3_scale_scalar(total, (lim + (speed - lim) * keep) / speed);
        }
    }
    let mut drag = evaluate_curve(
        &curves[CURVE_LIMIT_DRAG],
        keys,
        age,
        module_value(seed, LIMIT_DRAG_SALT),
    );
    if drag > 0.0_f32 {
        if (f & CFG_LIMIT_DRAG_BY_SIZE) != 0 {
            let size = current_size_3d(p, cfg, curves, keys);
            let radius = size[0].max(size[1].max(size[2])) * 0.5_f32;
            drag *= std::f32::consts::PI * radius * radius;
        }
        if (f & CFG_LIMIT_DRAG_BY_VELOCITY) != 0 {
            drag *= vec3_mag(total);
        }
        total = vec3_scale_scalar(total, (1.0_f32 - drag * cfg.dt).max(0.0_f32));
    }
    *v = vec3_sub(total, animated);
}

#[inline]
#[allow(clippy::too_many_arguments)]
fn move_particle(
    p: &mut NativeParticle,
    age: f32,
    group_seed: u32,
    force_sample: [f32; 3],
    limit_keep: f32,
    cfg: &NativeStepConfig,
    curves: &[NativeCurve],
    keys: &[NativeKeyframe],
) -> (f32, [f32; 3]) {
    let f = cfg.flags;
    let dt = cfg.dt;
    let seed = p.random_seed;
    let mut v = p.velocity;

    if (f & CFG_HAS_GRAVITY) != 0 {
        let gmod = evaluate_curve(
            &curves[CURVE_GRAVITY],
            keys,
            cfg.nt,
            module_value(seed, GRAVITY_SALT),
        );
        let scale = gmod * dt;
        v[0] += cfg.gravity[0] * scale;
        v[1] += cfg.gravity[1] * scale;
        v[2] += cfg.gravity[2] * scale;
    }

    if (f & CFG_FORCE_ENABLED) != 0 {
        let random = if (f & CFG_FORCE_RANDOMIZED) != 0 {
            force_sample
        } else {
            module_vector(seed, FORCE_SALT)
        };
        let force = [
            evaluate_curve(&curves[CURVE_FORCE_X], keys, age, random[0]),
            evaluate_curve(&curves[CURVE_FORCE_Y], keys, age, random[1]),
            evaluate_curve(&curves[CURVE_FORCE_Z], keys, age, random[2]),
        ];
        let sim_force = module_to_simulation(
            force,
            cfg.force_space,
            cfg.sim_space,
            cfg.world_to_sim,
            cfg.emitter_rotation,
        );
        v[0] += sim_force[0] * dt;
        v[1] += sim_force[1] * dt;
        v[2] += sim_force[2] * dt;
    }

    let mut animated = [0.0_f32; 3];
    let mut speed_modifier = 1.0_f32;
    if (f & CFG_VELOCITY_ENABLED) != 0 {
        if (f & CFG_VEL_LIN_VALID) != 0 {
            let random = module_vector(seed, VEL_LINEAR_SALT);
            let lin = [
                evaluate_curve(&curves[CURVE_VEL_X], keys, age, random[0]),
                evaluate_curve(&curves[CURVE_VEL_Y], keys, age, random[1]),
                evaluate_curve(&curves[CURVE_VEL_Z], keys, age, random[2]),
            ];
            if lin[0] != 0.0 || lin[1] != 0.0 || lin[2] != 0.0 {
                let sim_lin = module_to_simulation(
                    lin,
                    cfg.velocity_space,
                    cfg.sim_space,
                    cfg.world_to_sim,
                    cfg.emitter_rotation,
                );
                animated = vec3_add(animated, sim_lin);
            }
        }
        speed_modifier = evaluate_curve(
            &curves[CURVE_VEL_SPEED_MOD],
            keys,
            age,
            module_value(group_seed, VEL_SPEED_MOD_SALT),
        );
        let orbit_random = module_vector(seed, VEL_ORBITAL_SALT);
        let orbital = if (f & CFG_VEL_ORB_VALID) != 0 {
            [
                evaluate_curve(&curves[CURVE_VEL_ORB_X], keys, age, orbit_random[0]),
                evaluate_curve(&curves[CURVE_VEL_ORB_Y], keys, age, orbit_random[1]),
                evaluate_curve(&curves[CURVE_VEL_ORB_Z], keys, age, orbit_random[2]),
            ]
        } else {
            [0.0; 3]
        };
        let radial = evaluate_curve(
            &curves[CURVE_VEL_RADIAL],
            keys,
            age,
            module_value(seed, VEL_RADIAL_SALT),
        );
        let has_orbital = orbital[0] != 0.0 || orbital[1] != 0.0 || orbital[2] != 0.0;
        if (has_orbital || radial != 0.0) && dt > 1e-5_f32 {
            let offset = [
                evaluate_curve(&curves[CURVE_VEL_ORB_OFF_X], keys, age, orbit_random[0]),
                evaluate_curve(&curves[CURVE_VEL_ORB_OFF_Y], keys, age, orbit_random[1]),
                evaluate_curve(&curves[CURVE_VEL_ORB_OFF_Z], keys, age, orbit_random[2]),
            ];
            let rel = vec3_sub(p.position, vec3_add(cfg.center, offset));
            let scaled = dt * speed_modifier;
            let mut turned = if has_orbital {
                // Match `Quaternion.Euler(orbital * (scaled * Rad2Deg))` -> `FromEulerRad(deg * Deg2Rad)`.
                let deg_scale = scaled * RAD_TO_DEG;
                let euler_deg = vec3_scale_scalar(orbital, deg_scale);
                let euler_rad = vec3_scale_scalar(euler_deg, DEG_TO_RAD);
                quat_mul_vec3(quat_from_euler_rad(euler_rad), rel)
            } else {
                rel
            };
            if radial != 0.0 && vec3_sqr_mag(turned) > 1e-12_f32 {
                let norm = vec3_normalize(turned);
                turned = vec3_add(turned, vec3_scale_scalar(norm, radial * scaled));
            }
            if speed_modifier != 0.0 {
                let delta = vec3_sub(turned, rel);
                animated[0] += delta[0] / scaled;
                animated[1] += delta[1] / scaled;
                animated[2] += delta[2] / scaled;
            }
        }
    }

    if (f & CFG_NOISE_ENABLED) != 0 {
        let nv = noise_velocity(p, age, cfg, curves, keys);
        animated = vec3_add(animated, nv);
    }

    if (f & CFG_INHERIT_CURRENT) != 0 {
        let factor = evaluate_curve(
            &curves[CURVE_INHERIT_VELOCITY],
            keys,
            age,
            module_value(seed, INHERIT_VELOCITY_SALT),
        );
        animated = vec3_add(animated, vec3_scale_scalar(cfg.emitter_velocity, factor));
    } else if (f & CFG_INHERIT_INITIAL_OVER_LIFETIME) != 0 {
        let factor = evaluate_curve(
            &curves[CURVE_INHERIT_VELOCITY],
            keys,
            age,
            module_value(seed, INHERIT_VELOCITY_SALT),
        );
        animated = vec3_add(animated, vec3_scale_scalar(p.inherited_velocity, factor));
    }

    if (f & CFG_LIMIT_VELOCITY_ENABLED) != 0 {
        limit_velocity(&mut v, animated, p, age, limit_keep, cfg, curves, keys);
    }

    p.velocity = v;
    p.animated_velocity = animated;
    let moving = vec3_add(v, animated);
    let step_scale = speed_modifier * dt;
    p.position[0] += moving[0] * step_scale;
    p.position[1] += moving[1] * step_scale;
    p.position[2] += moving[2] * step_scale;
    (speed_modifier, moving)
}

#[inline]
fn angular_velocity(
    p: &NativeParticle,
    age: f32,
    moving: [f32; 3],
    cfg: &NativeStepConfig,
    curves: &[NativeCurve],
    keys: &[NativeKeyframe],
) -> [f32; 3] {
    let f = cfg.flags;
    let seed = p.random_seed;
    let mut w = [0.0_f32; 3];
    if (f & CFG_ROTATION_ENABLED) != 0 {
        let r = module_value(seed, ROTATION_OVER_LIFETIME_SALT);
        if (f & CFG_ROTATION_SEPARATE_AXES) != 0 {
            w[0] += evaluate_curve(&curves[CURVE_ROT_X], keys, age, r);
            w[1] += evaluate_curve(&curves[CURVE_ROT_Y], keys, age, r);
            w[2] += evaluate_curve(&curves[CURVE_ROT_Z], keys, age, r);
        } else {
            w[2] += evaluate_curve(&curves[CURVE_ROT_Z], keys, age, r);
        }
    }
    if (f & CFG_ROTATION_BY_SPEED_ENABLED) != 0 {
        let s = inverse_lerp(
            cfg.rot_by_speed_range[0],
            cfg.rot_by_speed_range[1],
            vec3_mag(moving),
        );
        let r = module_value(seed, ROTATION_BY_SPEED_SALT);
        if (f & CFG_ROTATION_BY_SPEED_SEPARATE_AXES) != 0 {
            w[0] += evaluate_curve(&curves[CURVE_ROT_BY_SPEED_X], keys, s, r);
            w[1] += evaluate_curve(&curves[CURVE_ROT_BY_SPEED_Y], keys, s, r);
            w[2] += evaluate_curve(&curves[CURVE_ROT_BY_SPEED_Z], keys, s, r);
        } else {
            w[2] += evaluate_curve(&curves[CURVE_ROT_BY_SPEED_Z], keys, s, r);
        }
    }
    if (p.flags & FLAG_FLIP_ROTATION) != 0 {
        [-w[0], -w[1], -w[2]]
    } else {
        w
    }
}

/// Steps one 4-lane-aligned slice `[base_idx .. base_idx + particles.len())`.
/// When `inline_force_rng` is `Some`, draws each 4-lane group's randomized force samples
/// directly on the stack with zero heap allocation (single-threaded path). Otherwise reads
/// pre-generated samples from `force_samples` (parallel path).
/// Returns `(any_dead, any_trail_carrier)`.
fn step_chunk(
    base_idx: usize,
    particles: &mut [NativeParticle],
    marks: &mut [u8],
    mut slot_points: Option<&mut [[f32; 3]]>,
    mut pre_step_ages: Option<&mut [f32]>,
    force_samples: Option<&[[f32; 3]]>,
    mut inline_force_rng: Option<&mut [UnityRng; 4]>,
    cfg: &NativeStepConfig,
    curves: &[NativeCurve],
    keys: &[NativeKeyframe],
) -> (bool, bool) {
    debug_assert_eq!(base_idx & 3, 0);
    let flags = cfg.flags;
    let death_subs = (flags & CFG_DEATH_SUBS) != 0;
    let save_pre_step = (flags & CFG_SAVE_PRE_STEP) != 0;
    let has_rot = (flags & (CFG_ROTATION_ENABLED | CFG_ROTATION_BY_SPEED_ENABLED)) != 0;
    let dt = cfg.dt;
    let limit_keep = if (flags & CFG_LIMIT_VELOCITY_ENABLED) != 0 {
        let dampen = clamp01(cfg.limit_dampen);
        if dampen >= 1.0_f32 {
            0.0_f32
        } else {
            ((1.0_f32 - dampen) as f64).powf((dt * 30.0_f32) as f64) as f32
        }
    } else {
        1.0_f32
    };
    let mut any_dead = false;
    let mut any_trail_carrier = false;
    let mut group_seed = 0u32;
    let mut inline_samples = [[0.0_f32; 3]; 4];

    for local_i in 0..particles.len() {
        let p = &mut particles[local_i];
        let global_i = base_idx + local_i;
        let lane = local_i & 3;
        if lane == 0 {
            group_seed = p.random_seed;
            if let Some(ref mut rng) = inline_force_rng {
                for l in 0..4 {
                    inline_samples[l] = rng[l].next_vector();
                }
            }
        }
        if (p.flags & FLAG_ORPHAN_TRAIL) != 0 {
            any_trail_carrier = true;
            continue;
        }

        let killed = (p.flags & FLAG_KILLED) != 0;
        let age_before = if death_subs {
            if !killed && (p.flags & FLAG_AGE_INITIALIZED) == 0 {
                initialize_age(p);
            }
            particle_age01(p)
        } else {
            0.0_f32
        };

        let force_sample = if inline_force_rng.is_some() {
            inline_samples[lane]
        } else if let Some(samples) = force_samples {
            samples[global_i]
        } else {
            [0.0; 3]
        };

        if killed {
            marks[local_i] = SLOT_MARK_DEAD;
            any_dead = true;
            if death_subs {
                let mut end = *p;
                move_particle(
                    &mut end,
                    age_before,
                    group_seed,
                    force_sample,
                    limit_keep,
                    cfg,
                    curves,
                    keys,
                );
                if let Some(ref mut pts) = slot_points {
                    pts[local_i] = end.position;
                }
            }
            continue;
        }

        // Integrate existing particle.
        if (p.flags & FLAG_AGE_INITIALIZED) == 0 {
            initialize_age(p);
        }
        let age = particle_age01(p);
        p.custom_age = age;
        let pre_age_seconds = if save_pre_step {
            p.start_lifetime - p.lifetime
        } else {
            0.0_f32
        };

        if p.age_percent <= 100.0_f32 {
            p.age_percent =
                (p.age_percent + p.inv_start_lifetime * (dt * 100.0_f32)).min(AGE_PERCENT_CAP);
        }
        export_lifetime(p);

        if cfg.ring_mode == RING_LOOP_UNTIL_REPLACED
            && p.start_lifetime > 0.0_f32
            && (global_i as i32) < cfg.max_particles
            && cfg.ring_loop_end > cfg.ring_loop_start
            && particle_age01(p) >= cfg.ring_loop_end
        {
            p.age_percent = cfg.ring_loop_start * 100.0_f32;
            export_lifetime(p);
        }

        if p.age_percent > 100.0_f32 {
            if cfg.ring_mode == RING_PAUSE_UNTIL_REPLACED {
                p.age_percent = 100.0_f32;
                p.lifetime = 0.0_f32;
                if save_pre_step {
                    marks[local_i] = SLOT_MARK_SKIP_BIRTH;
                }
                continue;
            }
            marks[local_i] = SLOT_MARK_DEAD;
            any_dead = true;
            if death_subs {
                let mut end = *p;
                move_particle(
                    &mut end,
                    age_before,
                    group_seed,
                    force_sample,
                    limit_keep,
                    cfg,
                    curves,
                    keys,
                );
                if let Some(ref mut pts) = slot_points {
                    pts[local_i] = end.position;
                }
            }
            continue;
        }

        if save_pre_step {
            if let Some(ref mut pts) = slot_points {
                pts[local_i] = p.position;
            }
            if let Some(ref mut ages) = pre_step_ages {
                ages[local_i] = pre_age_seconds;
            }
        }

        let (_speed_mod, moving) = move_particle(
            p,
            age,
            group_seed,
            force_sample,
            limit_keep,
            cfg,
            curves,
            keys,
        );
        if has_rot {
            p.angular_velocity = angular_velocity(p, age, moving, cfg, curves, keys);
        }
        p.rotation[0] += p.angular_velocity[0] * dt;
        p.rotation[1] += p.angular_velocity[1] * dt;
        p.rotation[2] += p.angular_velocity[2] * dt;
    }

    (any_dead, any_trail_carrier)
}

thread_local! {
    /// Reusable per-thread scratch buffer for pre-generated 4-lane randomized force samples
    /// on the parallel path (avoids per-step Rust heap allocations in steady state).
    static FORCE_SAMPLES_SCRATCH: RefCell<Vec<[f32; 3]>> = const { RefCell::new(Vec::new()) };
}

/// Guard that returns a rented scratch `Vec` to `FORCE_SAMPLES_SCRATCH` on drop.
struct ForceSamplesGuard(Vec<[f32; 3]>);

impl Drop for ForceSamplesGuard {
    fn drop(&mut self) {
        let buf = std::mem::take(&mut self.0);
        FORCE_SAMPLES_SCRATCH.with(|cell| {
            if let Ok(mut slot) = cell.try_borrow_mut() {
                if buf.capacity() > slot.capacity() {
                    *slot = buf;
                }
            }
        });
    }
}

/// Pre-generates randomized 4-lane force samples sequentially into a reused scratch buffer so
/// parallel chunks remain 100% deterministic and steady-state stepping performs zero allocations.
fn generate_force_samples(count: usize, force_random: &mut [UnityRng; 4]) -> ForceSamplesGuard {
    let groups = count.div_ceil(4);
    let total = groups * 4;
    let mut samples = FORCE_SAMPLES_SCRATCH.with(|cell| {
        cell.try_borrow_mut()
            .map(|mut v| std::mem::take(&mut *v))
            .unwrap_or_default()
    });
    samples.clear();
    if samples.capacity() < total {
        samples.reserve(total - samples.len());
    }
    for _ in 0..groups {
        for lane in 0..4 {
            samples.push(force_random[lane].next_vector());
        }
    }
    ForceSamplesGuard(samples)
}

#[inline(always)]
fn work_per_particle(cfg: &NativeStepConfig) -> usize {
    if (cfg.flags & CFG_NOISE_ENABLED) != 0 {
        let oct = cfg.noise_octave_count.max(1) as usize;
        match cfg.noise_quality {
            NOISE_QUALITY_HIGH => oct * 12,
            NOISE_QUALITY_MEDIUM => oct * 6,
            _ => oct * 3,
        }
    } else {
        1
    }
}

/// Steps `particles[..count]` using `cfg`, `curves`, `keys`, parallelizing over 4-lane-aligned
/// chunks on `unbound-jobs` when the workload exceeds the parallel dispatch threshold.
pub fn step_particles_slice(
    particles: &mut [NativeParticle],
    cfg: &NativeStepConfig,
    all_curves: &[NativeCurve],
    keys: &[NativeKeyframe],
    force_random: Option<&mut [UnityRng; 4]>,
    marks: &mut [u8],
    slot_points: Option<&mut [[f32; 3]]>,
    pre_step_ages: Option<&mut [f32]>,
    allow_parallel: bool,
) -> u32 {
    let count = particles.len();
    if count == 0 {
        return 0;
    }
    let curve_base = cfg.curve_base as usize;
    if curve_base + CURVE_SLOTS_PER_SYSTEM > all_curves.len() {
        return 0;
    }
    let curves = &all_curves[curve_base..curve_base + CURVE_SLOTS_PER_SYSTEM];

    let need_force_samples = (cfg.flags & CFG_FORCE_ENABLED) != 0
        && (cfg.flags & CFG_FORCE_RANDOMIZED) != 0
        && (cfg.flags & CFG_FORCE_RANDOM_MODE) != 0;

    let noise_enabled = (cfg.flags & CFG_NOISE_ENABLED) != 0;
    // Dispatch to `unbound-jobs` only when single-core work exceeds ~120-150us so small systems
    // stay on-thread with zero thread-pool wakeup or scheduling latency.
    let total_work = count.saturating_mul(work_per_particle(cfg));
    if !allow_parallel || total_work < 12_000 {
        let inline_rng = if need_force_samples {
            force_random
        } else {
            None
        };
        let (any_dead, any_carrier) = step_chunk(
            0,
            particles,
            marks,
            slot_points,
            pre_step_ages,
            None,
            inline_rng,
            cfg,
            curves,
            keys,
        );
        return (if any_dead { STEP_RESULT_ANY_DEAD } else { 0 })
            | (if any_carrier {
                STEP_RESULT_ANY_TRAIL_CARRIER
            } else {
                0
            });
    }

    let force_samples_guard = if need_force_samples {
        force_random.map(|rng| generate_force_samples(count, rng))
    } else {
        None
    };

    // Chunk size is a multiple of 4 so every chunk aligns cleanly on 4-lane group boundaries.
    let raw_chunk = if noise_enabled {
        (count / 16).max(128)
    } else {
        (count / 16).max(512)
    };
    let chunk_size: usize = (raw_chunk + 3) & !3;
    let result_bits = AtomicU32::new(0);
    let force_samples_ref = force_samples_guard.as_ref().map(|g| g.0.as_slice());

    let num_chunks = count.div_ceil(chunk_size);
    #[derive(Clone, Copy)]
    struct MutPtr<T>(*mut T);
    impl<T> MutPtr<T> {
        #[inline(always)]
        fn get(self) -> *mut T {
            self.0
        }
    }
    unsafe impl<T> Send for MutPtr<T> {}
    unsafe impl<T> Sync for MutPtr<T> {}
    let p_ptr = MutPtr(particles.as_mut_ptr());
    let m_ptr = MutPtr(marks.as_mut_ptr());
    let pt_ptr = slot_points.map(|pts| MutPtr(pts.as_mut_ptr()));
    let age_ptr = pre_step_ages.map(|ages| MutPtr(ages.as_mut_ptr()));

    unbound_jobs::parallel_for(num_chunks, |chunk_idx| {
        let start = chunk_idx * chunk_size;
        let len = (count - start).min(chunk_size);
        // SAFETY: each `chunk_idx` operates on a disjoint `[start..start+len)` range.
        let p_chunk = unsafe { std::slice::from_raw_parts_mut(p_ptr.get().add(start), len) };
        let m_chunk = unsafe { std::slice::from_raw_parts_mut(m_ptr.get().add(start), len) };
        let pt_chunk =
            pt_ptr.map(|ptr| unsafe { std::slice::from_raw_parts_mut(ptr.get().add(start), len) });
        let age_chunk =
            age_ptr.map(|ptr| unsafe { std::slice::from_raw_parts_mut(ptr.get().add(start), len) });
        let (dead, carrier) = step_chunk(
            start,
            p_chunk,
            m_chunk,
            pt_chunk,
            age_chunk,
            force_samples_ref,
            None,
            cfg,
            curves,
            keys,
        );
        let bits = (if dead { STEP_RESULT_ANY_DEAD } else { 0 })
            | (if carrier {
                STEP_RESULT_ANY_TRAIL_CARRIER
            } else {
                0
            });
        if bits != 0 {
            result_bits.fetch_or(bits, Ordering::Relaxed);
        }
    });

    result_bits.load(Ordering::Relaxed)
}

thread_local! {
    static BATCH_SIM_ORDER: RefCell<Vec<usize>> = const { RefCell::new(Vec::new()) };
}

/// Steps all systems in `req` in parallel across `unbound-jobs`, returning `1` on success or `0`
/// on ABI/pointer validation failure.
///
/// # Safety
/// All per-job mutable slices (`particles`, `marks`, `slot_points`, `force_random`,
/// `pre_step_ages`) must be disjoint across jobs and valid for the duration of this call; all
/// shared read-only slices (`jobs`, `cfgs`, `curves`, `keys`) must remain valid and immutable.
pub unsafe fn step_particles_batch_parallel(req: &NativeParticleStepBatchRequest) -> u32 {
    if req.struct_size as usize != std::mem::size_of::<NativeParticleStepBatchRequest>()
        || req.job_size as usize != std::mem::size_of::<NativeParticleStepBatchJob>()
    {
        return 0;
    }
    let job_count = req.job_count as usize;
    if job_count == 0 {
        return 1;
    }
    if req.jobs.is_null() || req.cfgs.is_null() || req.curves.is_null() || req.out_results.is_null()
    {
        return 0;
    }

    #[derive(Clone, Copy)]
    struct SyncReq(*const NativeParticleStepBatchRequest);
    impl SyncReq {
        #[inline(always)]
        fn get(self) -> *const NativeParticleStepBatchRequest {
            self.0
        }
    }
    unsafe impl Send for SyncReq {}
    unsafe impl Sync for SyncReq {}

    let jobs = unsafe { std::slice::from_raw_parts(req.jobs, job_count) };
    let cfgs = unsafe { std::slice::from_raw_parts(req.cfgs, req.cfg_count as usize) };
    let total_curves = req.curve_count as usize;
    for job in jobs {
        let Some(cfg) = cfgs.get(job.cfg_index as usize) else {
            return 0;
        };
        if (cfg.curve_base as usize)
            .checked_add(CURVE_SLOTS_PER_SYSTEM)
            .is_none_or(|end| end > total_curves)
        {
            return 0;
        }
        if job.count > 0 && (job.particles.is_null() || job.marks.is_null()) {
            return 0;
        }
    }

    let sync_req = SyncReq(req as *const NativeParticleStepBatchRequest);
    let run_one = |job_idx: usize, allow_inner_parallel: bool| {
        let req = unsafe { &*sync_req.get() };
        let job = unsafe { &*req.jobs.add(job_idx) };
        let n = job.count as usize;
        if n == 0 {
            unsafe {
                *req.out_results.add(job_idx) = 0;
            }
            return;
        }
        let cfg = unsafe { &*req.cfgs.add(job.cfg_index as usize) };
        let curves = unsafe { std::slice::from_raw_parts(req.curves, req.curve_count as usize) };
        let keys = if req.keys.is_null() || req.key_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(req.keys, req.key_count as usize) }
        };
        let p_slice = unsafe { std::slice::from_raw_parts_mut(job.particles, n) };
        let marks_slice = unsafe { std::slice::from_raw_parts_mut(job.marks, n) };
        let points_opt = if job.slot_points.is_null() {
            None
        } else {
            Some(unsafe { std::slice::from_raw_parts_mut(job.slot_points, n) })
        };
        let ages_opt = if job.pre_step_ages.is_null() {
            None
        } else {
            Some(unsafe { std::slice::from_raw_parts_mut(job.pre_step_ages, n) })
        };
        let force_rng_opt = if job.force_random.is_null() {
            None
        } else {
            Some(unsafe { &mut *(job.force_random as *mut [UnityRng; 4]) })
        };
        let res = step_particles_slice(
            p_slice,
            cfg,
            curves,
            keys,
            force_rng_opt,
            marks_slice,
            points_opt,
            ages_opt,
            allow_inner_parallel,
        );
        unsafe {
            *req.out_results.add(job_idx) = res;
        }
    };

    if job_count == 1 {
        run_one(0, true);
        return 1;
    }

    let mut total_work: usize = 0;
    for job in jobs {
        let cfg = &cfgs[job.cfg_index as usize];
        total_work =
            total_work.saturating_add((job.count as usize).saturating_mul(work_per_particle(cfg)));
    }
    if total_work < 1_024 {
        for j in 0..job_count {
            run_one(j, false);
        }
        return 1;
    }

    // Schedule heaviest systems first so long noise/large-count systems overlap with smaller ones.
    let mut order = BATCH_SIM_ORDER.with(|cell| {
        cell.try_borrow_mut()
            .map(|mut v| std::mem::take(&mut *v))
            .unwrap_or_default()
    });
    order.clear();
    order.extend(0..job_count);
    order.sort_unstable_by(|&a, &b| {
        let wa = (jobs[a].count as usize)
            .saturating_mul(work_per_particle(&cfgs[jobs[a].cfg_index as usize]));
        let wb = (jobs[b].count as usize)
            .saturating_mul(work_per_particle(&cfgs[jobs[b].cfg_index as usize]));
        wb.cmp(&wa)
    });
    let order_slice = order.as_slice();
    unbound_jobs::parallel_for(job_count, |ord_idx| {
        run_one(order_slice[ord_idx], false);
    });
    BATCH_SIM_ORDER.with(|cell| {
        if let Ok(mut slot) = cell.try_borrow_mut()
            && order.capacity() > slot.capacity()
        {
            *slot = order;
        }
    });
    1
}

// ---------------------------------------------------------------------------
// FFI entry points
// ---------------------------------------------------------------------------

extern "C" fn ffi_noise_field(
    qx: f32,
    qy: f32,
    qz: f32,
    scroll: f32,
    frequency: f32,
    quality: i32,
    octave_count: i32,
    octave_scale: f32,
    octave_multiplier: f32,
    out_field: *mut f32,
) {
    if out_field.is_null() {
        return;
    }
    let field = evaluate_noise_field(
        [qx, qy, qz],
        scroll,
        frequency,
        quality,
        octave_count,
        octave_scale,
        octave_multiplier,
    );
    // SAFETY: caller passes a valid pointer to 3 writable floats.
    unsafe {
        *out_field = field[0];
        *out_field.add(1) = field[1];
        *out_field.add(2) = field[2];
    }
}

extern "C" fn ffi_step_particles(
    particles: *mut NativeParticle,
    count: u32,
    config: *const NativeStepConfig,
    curves: *const NativeCurve,
    curve_count: u32,
    keys: *const NativeKeyframe,
    key_count: u32,
    force_random: *mut UnityRng,
    slot_marks: *mut u8,
    slot_points: *mut [f32; 3],
    pre_step_ages: *mut f32,
) -> u32 {
    if count == 0
        || particles.is_null()
        || config.is_null()
        || curves.is_null()
        || slot_marks.is_null()
    {
        return 0;
    }
    let n = count as usize;
    // SAFETY: caller pins all slices for the duration of this synchronous FFI call.
    unsafe {
        let p_slice = std::slice::from_raw_parts_mut(particles, n);
        let cfg = &*config;
        let curve_slice = std::slice::from_raw_parts(curves, curve_count as usize);
        let key_slice = if keys.is_null() || key_count == 0 {
            &[]
        } else {
            std::slice::from_raw_parts(keys, key_count as usize)
        };
        let marks_slice = std::slice::from_raw_parts_mut(slot_marks, n);
        let points_opt = if slot_points.is_null() {
            None
        } else {
            Some(std::slice::from_raw_parts_mut(slot_points, n))
        };
        let ages_opt = if pre_step_ages.is_null() {
            None
        } else {
            Some(std::slice::from_raw_parts_mut(pre_step_ages, n))
        };
        let force_rng_opt = if force_random.is_null() {
            None
        } else {
            Some(&mut *(force_random as *mut [UnityRng; 4]))
        };
        step_particles_slice(
            p_slice,
            cfg,
            curve_slice,
            key_slice,
            force_rng_opt,
            marks_slice,
            points_opt,
            ages_opt,
            true,
        )
    }
}

extern "C" fn ffi_step_particles_batch(request: *const NativeParticleStepBatchRequest) -> u32 {
    crate::ffi::ffi_guard!("ffi_step_particles_batch", 0, {
        if request.is_null() {
            return 0;
        }
        unsafe { step_particles_batch_parallel(&*request) }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::{offset_of, size_of};

    /// Direct reference transcription of `ParticleSystem.Noise.cs::PerlinDerivative` (3-loop form).
    fn reference_perlin_derivative(q: [f32; 3], frequency: f32, dimensions: i32) -> [f32; 3] {
        if dimensions == 1 {
            return [perlin_derivative_1d(q[0], frequency), 0.0, 0.0];
        }
        let qs = [q[0] * frequency, q[1] * frequency, q[2] * frequency];
        let mut lattice = [0i32; 3];
        let mut t = [0.0f64; 3];
        let mut fade = [0.0f64; 3];
        let mut derivative = [0.0f64; 3];
        for j in 0..(dimensions as usize) {
            lattice[j] = qs[j].floor() as i32;
            let v = (qs[j] as f64) - (lattice[j] as f64);
            t[j] = v;
            fade[j] = v * v * v * (v * (v * 6.0 - 15.0) + 10.0);
            derivative[j] = 30.0 * v * v * (v * (v - 2.0) + 1.0);
        }
        let mut result = [0.0f64; 3];
        let mut weight = [0.0f64; 3];
        for corner in 0..(1 << dimensions) {
            let mut hash = noise_hash(lattice[0].wrapping_add(corner & 1));
            for j in 1..(dimensions as usize) {
                hash = noise_hash(
                    hash.wrapping_add(lattice[j])
                        .wrapping_add((corner >> j) & 1),
                );
            }
            let grad = if dimensions == 2 {
                let g = NOISE_GRAD2[(hash & 7) as usize];
                [g[0], g[1], 0.0]
            } else {
                NOISE_GRAD3[(hash & 15) as usize]
            };
            let mut dot = 0.0f64;
            let mut product = 1.0f64;
            for j in 0..(dimensions as usize) {
                let bit = (corner >> j) & 1;
                dot += grad[j] * (t[j] - (bit as f64));
                weight[j] = if bit != 0 { fade[j] } else { 1.0 - fade[j] };
                product *= weight[j];
            }
            for j in 0..(dimensions as usize) {
                let mut other = 1.0f64;
                for k in 0..(dimensions as usize) {
                    if k != j {
                        other *= weight[k];
                    }
                }
                let d_sign = if ((corner >> j) & 1) != 0 {
                    derivative[j]
                } else {
                    -derivative[j]
                };
                result[j] += grad[j] * product + dot * d_sign * other;
            }
        }
        let scale = (frequency as f64)
            * if dimensions == 2 {
                SQRT2_F32_AS_F64
            } else {
                1.0
            };
        [
            (result[0] * scale) as f32,
            (result[1] * scale) as f32,
            (result[2] * scale) as f32,
        ]
    }

    #[test]
    fn native_particle_layout_matches_managed() {
        assert_eq!(size_of::<NativeParticle>(), 176);
        assert_eq!(offset_of!(NativeParticle, position), 0);
        assert_eq!(offset_of!(NativeParticle, velocity), 12);
        assert_eq!(offset_of!(NativeParticle, animated_velocity), 24);
        assert_eq!(offset_of!(NativeParticle, inherited_velocity), 36);
        assert_eq!(offset_of!(NativeParticle, noise_impulse), 48);
        assert_eq!(offset_of!(NativeParticle, noise_sum), 60);
        assert_eq!(offset_of!(NativeParticle, axis_of_rotation), 72);
        assert_eq!(offset_of!(NativeParticle, rotation), 84);
        assert_eq!(offset_of!(NativeParticle, angular_velocity), 96);
        assert_eq!(offset_of!(NativeParticle, start_size), 108);
        assert_eq!(offset_of!(NativeParticle, start_color), 120);
        assert_eq!(offset_of!(NativeParticle, random_seed), 124);
        assert_eq!(offset_of!(NativeParticle, parent_random_seed), 128);
        assert_eq!(offset_of!(NativeParticle, lifetime), 132);
        assert_eq!(offset_of!(NativeParticle, start_lifetime), 136);
        assert_eq!(offset_of!(NativeParticle, age_percent), 140);
        assert_eq!(offset_of!(NativeParticle, inv_start_lifetime), 144);
        assert_eq!(offset_of!(NativeParticle, mesh_index), 148);
        assert_eq!(offset_of!(NativeParticle, emit_accumulator0), 152);
        assert_eq!(offset_of!(NativeParticle, emit_accumulator1), 156);
        assert_eq!(offset_of!(NativeParticle, flags), 160);
        assert_eq!(offset_of!(NativeParticle, trail_id), 164);
        assert_eq!(offset_of!(NativeParticle, custom_run), 168);
        assert_eq!(offset_of!(NativeParticle, custom_age), 172);

        // NativeKeyframe layout
        assert_eq!(size_of::<NativeKeyframe>(), 28);
        assert_eq!(offset_of!(NativeKeyframe, time), 0);
        assert_eq!(offset_of!(NativeKeyframe, value), 4);
        assert_eq!(offset_of!(NativeKeyframe, in_tangent), 8);
        assert_eq!(offset_of!(NativeKeyframe, out_tangent), 12);
        assert_eq!(offset_of!(NativeKeyframe, in_weight), 16);
        assert_eq!(offset_of!(NativeKeyframe, out_weight), 20);
        assert_eq!(offset_of!(NativeKeyframe, weighted_mode), 24);

        // NativeCurve layout
        assert_eq!(size_of::<NativeCurve>(), 32);
        assert_eq!(offset_of!(NativeCurve, scalar), 0);
        assert_eq!(offset_of!(NativeCurve, min_scalar), 4);
        assert_eq!(offset_of!(NativeCurve, max_offset), 8);
        assert_eq!(offset_of!(NativeCurve, max_count), 12);
        assert_eq!(offset_of!(NativeCurve, min_offset), 16);
        assert_eq!(offset_of!(NativeCurve, min_count), 20);
        assert_eq!(offset_of!(NativeCurve, mode), 24);
        assert_eq!(offset_of!(NativeCurve, max_pre_wrap), 25);
        assert_eq!(offset_of!(NativeCurve, max_post_wrap), 26);
        assert_eq!(offset_of!(NativeCurve, min_pre_wrap), 27);
        assert_eq!(offset_of!(NativeCurve, min_post_wrap), 28);

        // NativeStepConfig layout
        assert_eq!(size_of::<NativeStepConfig>(), 188);
        assert_eq!(offset_of!(NativeStepConfig, flags), 0);
        assert_eq!(offset_of!(NativeStepConfig, dt), 4);
        assert_eq!(offset_of!(NativeStepConfig, nt), 8);
        assert_eq!(offset_of!(NativeStepConfig, max_particles), 12);
        assert_eq!(offset_of!(NativeStepConfig, curve_base), 16);
        assert_eq!(offset_of!(NativeStepConfig, sim_space), 20);
        assert_eq!(offset_of!(NativeStepConfig, force_space), 21);
        assert_eq!(offset_of!(NativeStepConfig, velocity_space), 22);
        assert_eq!(offset_of!(NativeStepConfig, ring_mode), 23);
        assert_eq!(offset_of!(NativeStepConfig, ring_loop_start), 24);
        assert_eq!(offset_of!(NativeStepConfig, ring_loop_end), 28);
        assert_eq!(offset_of!(NativeStepConfig, gravity), 32);
        assert_eq!(offset_of!(NativeStepConfig, center), 44);
        assert_eq!(offset_of!(NativeStepConfig, emitter_velocity), 56);
        assert_eq!(offset_of!(NativeStepConfig, world_to_sim), 68);
        assert_eq!(offset_of!(NativeStepConfig, emitter_rotation), 84);
        assert_eq!(offset_of!(NativeStepConfig, limit_to_module), 100);
        assert_eq!(offset_of!(NativeStepConfig, limit_from_module), 116);
        assert_eq!(offset_of!(NativeStepConfig, limit_dampen), 132);
        assert_eq!(offset_of!(NativeStepConfig, noise_offset), 136);
        assert_eq!(offset_of!(NativeStepConfig, noise_scroll), 148);
        assert_eq!(offset_of!(NativeStepConfig, noise_frequency), 152);
        assert_eq!(offset_of!(NativeStepConfig, noise_quality), 156);
        assert_eq!(offset_of!(NativeStepConfig, noise_octave_count), 160);
        assert_eq!(offset_of!(NativeStepConfig, noise_octave_scale), 164);
        assert_eq!(offset_of!(NativeStepConfig, noise_octave_multiplier), 168);
        assert_eq!(offset_of!(NativeStepConfig, size_by_speed_range), 172);
        assert_eq!(offset_of!(NativeStepConfig, rot_by_speed_range), 180);
    }

    #[test]
    fn unrolled_perlin_derivative_matches_reference_within_1_ulp() {
        let mut rng = UnityRng::from_seed(0x1234_5678);
        let freqs = [0.001_f32, 0.25, 0.5, 1.37, 4.2, 13.7];
        for &freq in &freqs {
            for _ in 0..500 {
                let q = [
                    (rng.next_value() - 0.5) * 400.0,
                    (rng.next_value() - 0.5) * 400.0,
                    (rng.next_value() - 0.5) * 400.0,
                ];
                // 2D parity (exact to <=1 ULP or <1e-12 near zero cancellation)
                let r2 = reference_perlin_derivative(q, freq, 2);
                let (f2x, f2y) = perlin_derivative_2d_xy(q[0], q[1], freq);
                assert!(
                    (r2[0].to_bits() as i64 - f2x.to_bits() as i64).abs() <= 1
                        || (r2[0] - f2x).abs() < 1e-12,
                    "2D x mismatch at q={q:?} freq={freq}: ref={} fast={f2x}",
                    r2[0]
                );
                assert!(
                    (r2[1].to_bits() as i64 - f2y.to_bits() as i64).abs() <= 1
                        || (r2[1] - f2y).abs() < 1e-12,
                    "2D y mismatch at q={q:?} freq={freq}: ref={} fast={f2y}",
                    r2[1]
                );
                // 3D parity
                let r3 = reference_perlin_derivative(q, freq, 3);
                let (f3x, f3y) = perlin_derivative_3d_xy(q[0], q[1], q[2], freq);
                assert!(
                    (r3[0].to_bits() as i64 - f3x.to_bits() as i64).abs() <= 1
                        || (r3[0] - f3x).abs() < 1e-12,
                    "3D x mismatch at q={q:?} freq={freq}: ref={} fast={f3x}",
                    r3[0]
                );
                assert!(
                    (r3[1].to_bits() as i64 - f3y.to_bits() as i64).abs() <= 1
                        || (r3[1] - f3y).abs() < 1e-12,
                    "3D y mismatch at q={q:?} freq={freq}: ref={} fast={f3y}",
                    r3[1]
                );
            }
        }
    }

    #[test]
    fn animation_curve_hermite_bezier_stepped_and_wrap_modes() {
        // Linear 2-key curve: (0, 0) -> (1, 2)
        let linear = [
            NativeKeyframe {
                time: 0.0,
                value: 0.0,
                in_tangent: 0.0,
                out_tangent: 2.0,
                in_weight: 1.0 / 3.0,
                out_weight: 1.0 / 3.0,
                weighted_mode: 0,
            },
            NativeKeyframe {
                time: 1.0,
                value: 2.0,
                in_tangent: 2.0,
                out_tangent: 0.0,
                in_weight: 1.0 / 3.0,
                out_weight: 1.0 / 3.0,
                weighted_mode: 0,
            },
        ];
        assert!(
            (evaluate_animation_curve(&linear, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, 0.25) - 0.5)
                .abs()
                < 1e-6
        );
        assert_eq!(
            evaluate_animation_curve(&linear, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, -1.0),
            0.0
        );
        assert_eq!(
            evaluate_animation_curve(&linear, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, 2.0),
            2.0
        );
        assert!((evaluate_animation_curve(&linear, WRAP_LOOP, WRAP_LOOP, 1.25) - 0.5).abs() < 1e-6);
        assert!(
            (evaluate_animation_curve(&linear, WRAP_PING_PONG, WRAP_PING_PONG, 1.25) - 1.5).abs()
                < 1e-6
        );
        assert!(
            evaluate_animation_curve(&linear, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, f32::NAN)
                .is_nan()
        );

        // Stepped curve (+inf holds k0, -inf holds k1)
        let stepped_pos = [
            NativeKeyframe {
                time: 0.0,
                value: 3.0,
                in_tangent: 0.0,
                out_tangent: f32::INFINITY,
                in_weight: 0.0,
                out_weight: 0.0,
                weighted_mode: 0,
            },
            NativeKeyframe {
                time: 1.0,
                value: 7.0,
                in_tangent: 0.0,
                out_tangent: 0.0,
                in_weight: 0.0,
                out_weight: 0.0,
                weighted_mode: 0,
            },
        ];
        assert_eq!(
            evaluate_animation_curve(&stepped_pos, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, 0.5),
            3.0
        );

        // Weighted Bezier with weights (1/3, 1/3) matches unweighted Hermite
        let unweighted = [
            NativeKeyframe {
                time: 0.0,
                value: 0.0,
                in_tangent: 0.0,
                out_tangent: 3.0,
                in_weight: 1.0 / 3.0,
                out_weight: 1.0 / 3.0,
                weighted_mode: 0,
            },
            NativeKeyframe {
                time: 1.0,
                value: 1.0,
                in_tangent: -1.0,
                out_tangent: 0.0,
                in_weight: 1.0 / 3.0,
                out_weight: 1.0 / 3.0,
                weighted_mode: 0,
            },
        ];
        let mut weighted = unweighted;
        weighted[0].weighted_mode = WEIGHTED_OUT;
        weighted[1].weighted_mode = WEIGHTED_IN;
        for step in 1..10 {
            let t = step as f32 * 0.1;
            let a =
                evaluate_animation_curve(&unweighted, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, t);
            let b = evaluate_animation_curve(&weighted, WRAP_CLAMP_FOREVER, WRAP_CLAMP_FOREVER, t);
            assert!(
                (a - b).abs() < 1e-5,
                "weighted/unweighted mismatch at t={t}: {a} vs {b}"
            );
        }
    }

    #[test]
    fn parallel_step_is_bit_exact_with_single_threaded_step() {
        let n = 1024usize;
        let mut rng = UnityRng::from_seed(42);
        let mut base = Vec::with_capacity(n);
        for i in 0..n {
            let mut p = NativeParticle {
                position: [
                    (rng.next_value() - 0.5) * 20.0,
                    (rng.next_value() - 0.5) * 20.0,
                    (rng.next_value() - 0.5) * 20.0,
                ],
                velocity: [
                    rng.next_value() * 3.0,
                    rng.next_value() * 3.0,
                    rng.next_value() * 3.0,
                ],
                animated_velocity: [0.0; 3],
                inherited_velocity: [0.5, -0.25, 0.75],
                noise_impulse: [0.0; 3],
                noise_sum: [0.0; 3],
                axis_of_rotation: [0.0, 0.0, 1.0],
                rotation: [0.1, 0.2, 0.3],
                angular_velocity: [0.0; 3],
                start_size: [1.0, 1.2, 0.8],
                start_color: [255, 200, 150, 255],
                random_seed: (i as u32).wrapping_mul(2654435761).wrapping_add(17),
                parent_random_seed: 0,
                lifetime: 0.01 + (i % 20) as f32 * 0.1,
                start_lifetime: 2.0,
                age_percent: 0.0,
                inv_start_lifetime: 0.0,
                mesh_index: 0,
                emit_accumulator0: 0.0,
                emit_accumulator1: 0.0,
                flags: (if i % 7 == 0 { FLAG_FLIP_ROTATION } else { 0 })
                    | (if i == 11 { FLAG_KILLED } else { 0 })
                    | (if i == 23 { FLAG_ORPHAN_TRAIL } else { 0 }),
                trail_id: 0,
                custom_run: 0,
                custom_age: 0.0,
            };
            initialize_age(&mut p);
            base.push(p);
        }

        let mut curves = [NativeCurve::default(); CURVE_SLOTS_PER_SYSTEM];
        curves[CURVE_GRAVITY] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 1.0,
            ..Default::default()
        };
        curves[CURVE_FORCE_X] = NativeCurve {
            mode: CURVE_MODE_TWO_CONSTANTS,
            min_scalar: -1.0,
            scalar: 1.0,
            ..Default::default()
        };
        curves[CURVE_FORCE_Y] = NativeCurve {
            mode: CURVE_MODE_TWO_CONSTANTS,
            min_scalar: 0.0,
            scalar: 2.0,
            ..Default::default()
        };
        curves[CURVE_FORCE_Z] = NativeCurve {
            mode: CURVE_MODE_TWO_CONSTANTS,
            min_scalar: -0.5,
            scalar: 0.5,
            ..Default::default()
        };
        curves[CURVE_VEL_X] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.2,
            ..Default::default()
        };
        curves[CURVE_VEL_SPEED_MOD] = NativeCurve {
            mode: CURVE_MODE_TWO_CONSTANTS,
            min_scalar: 0.8,
            scalar: 1.2,
            ..Default::default()
        };
        curves[CURVE_VEL_ORB_Y] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.4,
            ..Default::default()
        };
        curves[CURVE_VEL_RADIAL] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.15,
            ..Default::default()
        };
        curves[CURVE_NOISE_STRENGTH_X] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 1.5,
            ..Default::default()
        };
        curves[CURVE_NOISE_POS_AMOUNT] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 1.0,
            ..Default::default()
        };
        curves[CURVE_NOISE_ROT_AMOUNT] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.5,
            ..Default::default()
        };
        curves[CURVE_NOISE_SIZE_AMOUNT] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.25,
            ..Default::default()
        };
        curves[CURVE_INHERIT_VELOCITY] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.3,
            ..Default::default()
        };
        curves[CURVE_LIMIT_SCALAR] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 5.0,
            ..Default::default()
        };
        curves[CURVE_LIMIT_DRAG] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.2,
            ..Default::default()
        };
        curves[CURVE_SIZE_X] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 1.1,
            ..Default::default()
        };
        curves[CURVE_ROT_Z] = NativeCurve {
            mode: CURVE_MODE_CONSTANT,
            scalar: 0.75,
            ..Default::default()
        };

        let cfg = NativeStepConfig {
            flags: CFG_HAS_GRAVITY
                | CFG_FORCE_ENABLED
                | CFG_FORCE_RANDOMIZED
                | CFG_FORCE_RANDOM_MODE
                | CFG_VELOCITY_ENABLED
                | CFG_VEL_LIN_VALID
                | CFG_VEL_ORB_VALID
                | CFG_NOISE_ENABLED
                | CFG_NOISE_DAMPING
                | CFG_NOISE_SUM_ENABLED
                | CFG_HAS_3D_ROTATIONS
                | CFG_INHERIT_INITIAL_OVER_LIFETIME
                | CFG_LIMIT_VELOCITY_ENABLED
                | CFG_LIMIT_DRAG_BY_SIZE
                | CFG_LIMIT_DRAG_BY_VELOCITY
                | CFG_SIZE_ENABLED
                | CFG_ROTATION_ENABLED
                | CFG_DEATH_SUBS,
            dt: 0.025,
            nt: 0.3,
            max_particles: 2000,
            curve_base: 0,
            sim_space: SIM_SPACE_LOCAL,
            force_space: SIM_SPACE_LOCAL,
            velocity_space: SIM_SPACE_LOCAL,
            ring_mode: RING_DISABLED,
            ring_loop_start: 0.0,
            ring_loop_end: 1.0,
            gravity: [0.0, -9.81, 0.0],
            center: [0.0, 0.0, 0.0],
            emitter_velocity: [0.0; 3],
            world_to_sim: [0.0, 0.0, 0.0, 1.0],
            emitter_rotation: [0.0, 0.0, 0.0, 1.0],
            limit_to_module: [0.0, 0.0, 0.0, 1.0],
            limit_from_module: [0.0, 0.0, 0.0, 1.0],
            limit_dampen: 0.5,
            noise_offset: [12.3, 45.6, 78.9],
            noise_scroll: 0.5,
            noise_frequency: 0.75,
            noise_quality: NOISE_QUALITY_HIGH,
            noise_octave_count: 3,
            noise_octave_scale: 2.0,
            noise_octave_multiplier: 0.5,
            size_by_speed_range: [0.0, 1.0],
            rot_by_speed_range: [0.0, 1.0],
        };

        let mut single = base.clone();
        let mut parallel = base;
        let mut marks_s = vec![0u8; n];
        let mut marks_p = vec![0u8; n];
        let mut pts_s = vec![[0.0_f32; 3]; n];
        let mut pts_p = vec![[0.0_f32; 3]; n];
        let mut frng_s = [
            UnityRng::from_seed(100),
            UnityRng::from_seed(200),
            UnityRng::from_seed(300),
            UnityRng::from_seed(400),
        ];
        let mut frng_p = frng_s;

        let res_s = step_particles_slice(
            &mut single,
            &cfg,
            &curves,
            &[],
            Some(&mut frng_s),
            &mut marks_s,
            Some(&mut pts_s),
            None,
            false,
        );
        let res_p = step_particles_slice(
            &mut parallel,
            &cfg,
            &curves,
            &[],
            Some(&mut frng_p),
            &mut marks_p,
            Some(&mut pts_p),
            None,
            true,
        );

        assert_eq!(res_s, res_p);
        assert_eq!(res_s & STEP_RESULT_ANY_DEAD, STEP_RESULT_ANY_DEAD);
        assert_eq!(frng_s, frng_p);
        assert_eq!(marks_s, marks_p);
        for i in 0..n {
            for k in 0..3 {
                assert_eq!(
                    single[i].position[k].to_bits(),
                    parallel[i].position[k].to_bits()
                );
                assert_eq!(
                    single[i].velocity[k].to_bits(),
                    parallel[i].velocity[k].to_bits()
                );
                assert_eq!(
                    single[i].animated_velocity[k].to_bits(),
                    parallel[i].animated_velocity[k].to_bits()
                );
                assert_eq!(
                    single[i].noise_impulse[k].to_bits(),
                    parallel[i].noise_impulse[k].to_bits()
                );
                assert_eq!(
                    single[i].noise_sum[k].to_bits(),
                    parallel[i].noise_sum[k].to_bits()
                );
                assert_eq!(
                    single[i].rotation[k].to_bits(),
                    parallel[i].rotation[k].to_bits()
                );
                assert_eq!(
                    single[i].angular_velocity[k].to_bits(),
                    parallel[i].angular_velocity[k].to_bits()
                );
                assert_eq!(pts_s[i][k].to_bits(), pts_p[i][k].to_bits());
            }
            assert_eq!(single[i].lifetime.to_bits(), parallel[i].lifetime.to_bits());
            assert_eq!(
                single[i].age_percent.to_bits(),
                parallel[i].age_percent.to_bits()
            );
        }
    }

    #[test]
    fn step_particles_batch_parallel_matches_single_system_and_save_pre_step() {
        assert_eq!(size_of::<NativeParticleStepBatchJob>(), 48);

        let sys_count = 6usize;
        let per_sys = 64usize;
        let mut cfgs = Vec::with_capacity(sys_count);
        let mut all_curves = vec![NativeCurve::default(); sys_count * CURVE_SLOTS_PER_SYSTEM];
        let mut seq_particles = Vec::with_capacity(sys_count);
        let mut batch_particles = Vec::with_capacity(sys_count);
        let mut seq_marks = Vec::with_capacity(sys_count);
        let mut batch_marks = Vec::with_capacity(sys_count);
        let mut seq_pts = Vec::with_capacity(sys_count);
        let mut batch_pts = Vec::with_capacity(sys_count);
        let mut seq_ages = Vec::with_capacity(sys_count);
        let mut batch_ages = Vec::with_capacity(sys_count);
        let mut seq_frngs = Vec::with_capacity(sys_count);
        let mut batch_frngs = Vec::with_capacity(sys_count);

        for s in 0..sys_count {
            let base = s * CURVE_SLOTS_PER_SYSTEM;
            all_curves[base + CURVE_GRAVITY].scalar = 1.0;
            all_curves[base + CURVE_FORCE_X].mode = CURVE_MODE_TWO_CONSTANTS;
            all_curves[base + CURVE_FORCE_X].min_scalar = -1.0;
            all_curves[base + CURVE_FORCE_X].scalar = 2.5;
            all_curves[base + CURVE_NOISE_STRENGTH_X].scalar = 1.5;
            all_curves[base + CURVE_NOISE_POS_AMOUNT].scalar = 1.0;
            all_curves[base + CURVE_ROT_Z].scalar = 0.7;

            let save_pre = s % 2 == 0;
            let ring_pause = s == 2;
            let mut flags = CFG_HAS_GRAVITY
                | CFG_FORCE_ENABLED
                | CFG_FORCE_RANDOMIZED
                | CFG_FORCE_RANDOM_MODE
                | CFG_NOISE_ENABLED
                | CFG_ROTATION_ENABLED
                | CFG_DEATH_SUBS;
            if save_pre {
                flags |= CFG_SAVE_PRE_STEP;
            }
            cfgs.push(NativeStepConfig {
                flags,
                dt: 0.02,
                nt: 0.25,
                max_particles: per_sys as i32,
                curve_base: base as u32,
                sim_space: SIM_SPACE_WORLD,
                force_space: SIM_SPACE_WORLD,
                velocity_space: SIM_SPACE_WORLD,
                ring_mode: if ring_pause {
                    RING_PAUSE_UNTIL_REPLACED
                } else {
                    RING_DISABLED
                },
                gravity: [0.0, -9.81, 0.0],
                world_to_sim: [0.0, 0.0, 0.0, 1.0],
                emitter_rotation: [0.0, 0.0, 0.0, 1.0],
                limit_to_module: [0.0, 0.0, 0.0, 1.0],
                limit_from_module: [0.0, 0.0, 0.0, 1.0],
                noise_frequency: 0.8,
                noise_quality: NOISE_QUALITY_HIGH,
                noise_octave_count: 2,
                noise_octave_scale: 2.0,
                noise_octave_multiplier: 0.5,
                ..Default::default()
            });

            let mut ps = Vec::with_capacity(per_sys);
            for i in 0..per_sys {
                let mut p = NativeParticle::default();
                p.position = [(i as f32) * 0.2, (s as f32) * 0.5, -(i as f32) * 0.1];
                p.velocity = [0.4, 0.2, -0.3];
                p.start_lifetime = 1.0;
                p.lifetime = if i % 16 == 0 { 0.005 } else { 0.75 };
                p.age_percent = (1.0 - p.lifetime / p.start_lifetime) * 100.0;
                p.inv_start_lifetime = 1.0;
                p.flags = FLAG_AGE_INITIALIZED;
                if i == 3 {
                    p.flags |= FLAG_ORPHAN_TRAIL;
                }
                p.random_seed = (s as u32 + 1)
                    .wrapping_mul(2654435761)
                    .wrapping_add(i as u32);
                ps.push(p);
            }
            seq_particles.push(ps.clone());
            batch_particles.push(ps);
            seq_marks.push(vec![0u8; per_sys]);
            batch_marks.push(vec![0u8; per_sys]);
            seq_pts.push(vec![[0.0_f32; 3]; per_sys]);
            batch_pts.push(vec![[0.0_f32; 3]; per_sys]);
            seq_ages.push(vec![0.0_f32; per_sys]);
            batch_ages.push(vec![0.0_f32; per_sys]);
            let rng = [
                UnityRng::from_seed(10 + s as u32),
                UnityRng::from_seed(20 + s as u32),
                UnityRng::from_seed(30 + s as u32),
                UnityRng::from_seed(40 + s as u32),
            ];
            seq_frngs.push(rng);
            batch_frngs.push(rng);
        }

        let mut seq_results = vec![0u32; sys_count];
        for s in 0..sys_count {
            let ages_opt = if (cfgs[s].flags & CFG_SAVE_PRE_STEP) != 0 {
                Some(seq_ages[s].as_mut_slice())
            } else {
                None
            };
            seq_results[s] = step_particles_slice(
                &mut seq_particles[s],
                &cfgs[s],
                &all_curves,
                &[],
                Some(&mut seq_frngs[s]),
                &mut seq_marks[s],
                Some(&mut seq_pts[s]),
                ages_opt,
                false,
            );
        }

        let mut jobs = Vec::with_capacity(sys_count);
        for s in 0..sys_count {
            let save_pre = (cfgs[s].flags & CFG_SAVE_PRE_STEP) != 0;
            jobs.push(NativeParticleStepBatchJob {
                particles: batch_particles[s].as_mut_ptr(),
                marks: batch_marks[s].as_mut_ptr(),
                slot_points: batch_pts[s].as_mut_ptr(),
                force_random: batch_frngs[s].as_mut_ptr(),
                pre_step_ages: if save_pre {
                    batch_ages[s].as_mut_ptr()
                } else {
                    std::ptr::null_mut()
                },
                count: per_sys as u32,
                cfg_index: s as u32,
            });
        }
        let mut batch_results = vec![0u32; sys_count];
        let req = NativeParticleStepBatchRequest {
            struct_size: size_of::<NativeParticleStepBatchRequest>() as u32,
            job_size: size_of::<NativeParticleStepBatchJob>() as u32,
            jobs: jobs.as_ptr(),
            job_count: jobs.len() as u32,
            cfg_count: cfgs.len() as u32,
            cfgs: cfgs.as_ptr(),
            curves: all_curves.as_ptr(),
            curve_count: all_curves.len() as u32,
            key_count: 0,
            keys: std::ptr::null(),
            out_results: batch_results.as_mut_ptr(),
        };
        assert_eq!(unsafe { step_particles_batch_parallel(&req) }, 1);
        assert_eq!(seq_results, batch_results);
        for s in 0..sys_count {
            assert_eq!(seq_frngs[s], batch_frngs[s]);
            assert_eq!(seq_marks[s], batch_marks[s]);
            assert_eq!(seq_ages[s], batch_ages[s]);
            for i in 0..per_sys {
                assert_eq!(seq_pts[s][i], batch_pts[s][i]);
                assert_eq!(seq_particles[s][i].position, batch_particles[s][i].position);
                assert_eq!(seq_particles[s][i].velocity, batch_particles[s][i].velocity);
                assert_eq!(seq_particles[s][i].rotation, batch_particles[s][i].rotation);
                assert_eq!(
                    seq_particles[s][i].age_percent.to_bits(),
                    batch_particles[s][i].age_percent.to_bits()
                );
            }
        }
        // System 2 used RING_PAUSE_UNTIL_REPLACED + CFG_SAVE_PRE_STEP: paused particle at i=0 gets SLOT_MARK_SKIP_BIRTH.
        assert_eq!(batch_marks[2][0], SLOT_MARK_SKIP_BIRTH);

        // Out-of-range or overflowing curve_base must be rejected cleanly without panicking.
        let mut bad_cfgs = cfgs.clone();
        bad_cfgs[0].curve_base = all_curves.len() as u32;
        let bad_req = NativeParticleStepBatchRequest {
            cfgs: bad_cfgs.as_ptr(),
            ..req
        };
        assert_eq!(ffi_step_particles_batch(&bad_req), 0);

        bad_cfgs[0].curve_base = u32::MAX;
        let overflow_req = NativeParticleStepBatchRequest {
            cfgs: bad_cfgs.as_ptr(),
            ..req
        };
        assert_eq!(ffi_step_particles_batch(&overflow_req), 0);
        assert_eq!(batch_marks[2][1], 0);
        assert!((batch_ages[2][1] - 0.25).abs() < 1e-6);

        // Bad ABI struct_size returns 0 cleanly.
        let mut bad_req = req;
        bad_req.struct_size = 0;
        assert_eq!(unsafe { step_particles_batch_parallel(&bad_req) }, 0);
    }
}
