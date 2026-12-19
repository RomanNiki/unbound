//! The "Specular (Glossy Reflection)" convolution of an imported cubemap (`cubemapConvolution: 1`),
//! as the Unity 6000.0.71f1 Editor computes it (tests/projects/reflectionprobes `import.*`).
//!
//! Mip 0 is the image. Mip `i` of the first `n = min(mip count, 7)` levels is the image filtered
//! with a GGX lobe of perceptual roughness `i / (n - 1)` around each texel's direction (the view
//! along the normal, so the lobe is centred on it); the levels past `n` are box-filtered from the
//! last convolved one. Each convolved texel either
//!
//! * averages `N = min(256·2^i, 4096)` directions drawn from the lobe (filtered importance
//!   sampling): stratified in azimuth and, through a fixed permutation, in the lobe's polar
//!   coordinate, each stratum jittered by fixed pseudo-random tables and the whole set turned per
//!   texel; every direction reads a box-filtered level of the image chosen from the lobe's density
//!   there (trilinear, bilinear within a face, faces joined through a one-texel border), or
//! * when a small enough level resolves the lobe and this is not the roughest level, sums that
//!   whole level weighted by the lobe and each texel's solid angle.
//!
//! The pseudo-random tables come from a fixed xorshift128 sequence, so the result is the same on
//! every run. Only the solid-angle weights of the second path differ by a fraction of a percent:
//! they use an exact reciprocal square root.
use anyhow::{ensure, Result};
#[cfg(feature = "parallel")]
use rayon::prelude::*;
use std::sync::OnceLock;

/// Levels convolved at most: their roughness runs from 0 to 1 in equal steps.
const MAX_CONVOLVED_LEVELS: u32 = 7;
/// Directions averaged for level 1; each further level doubles them up to [`MAX_SAMPLES`].
const BASE_SAMPLES: u32 = 256;
const MAX_SAMPLES: u32 = 4096;
/// Entries of each pseudo-random table (indices wrap at this power of two).
const TABLE_LEN: usize = 4096;
const TABLE_MASK: u32 = TABLE_LEN as u32 - 1;
/// The xorshift128 state the tables start from.
const XORSHIFT_SEED: [u32; 4] = [0x8707_42b3, 0x7f74_1ba0, 0xacf7_8621, 0xadb8_e840];
/// A table entry as a fraction of one stratum.
const UNIT_FRACTION: f32 = 1.0 / 65536.0;
const TAU: f32 = std::f32::consts::TAU;
const INV_TAU: f32 = 1.0 / std::f32::consts::TAU;
const PI: f32 = std::f32::consts::PI;
/// The smallest density/extent a logarithm or a division sees (one float epsilon).
const EPSILON: f32 = f32::EPSILON;
/// Levels below this many (`mip count - 6`) are never summed whole.
const WHOLE_LEVEL_FLOOR: i32 = 6;

/// The fixed pseudo-random tables: the first 4096 outputs of the generator (its seed's last word
/// first) and the next 4096, each as its low 16 bits.
struct Tables {
    first: [u16; TABLE_LEN],
    second: [u16; TABLE_LEN],
}

fn tables() -> &'static Tables {
    static TABLES: OnceLock<Tables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let [mut x, mut y, mut z, mut w] = XORSHIFT_SEED;
        let mut next = || {
            let t = x ^ (x << 11);
            (x, y, z) = (y, z, w);
            w = w ^ (w >> 19) ^ t ^ (t >> 8);
            w as u16
        };
        let mut first = [0u16; TABLE_LEN];
        first[0] = XORSHIFT_SEED[3] as u16;
        first[1..].iter_mut().for_each(|v| *v = next());
        let second = std::array::from_fn(|_| next());
        Tables { first, second }
    })
}

fn sample_count(level: u32) -> u32 {
    (BASE_SAMPLES << level).min(MAX_SAMPLES)
}

/// The two stratum permutations of a sample count (0..n shuffled by each table).
struct Strata {
    polar: Vec<u16>,
    order: Vec<u16>,
}

fn strata(level: u32) -> &'static Strata {
    static STRATA: OnceLock<Vec<Strata>> = OnceLock::new();
    let all = STRATA.get_or_init(|| {
        let t = tables();
        let shuffled = |n: usize, table: &[u16; TABLE_LEN]| {
            let mut p: Vec<u16> = (0..n as u16).collect();
            for j in 0..n {
                let k = j + table[j] as usize % (n - j);
                p.swap(j, k);
            }
            p
        };
        (0..MAX_CONVOLVED_LEVELS)
            .map(|level| {
                let n = sample_count(level) as usize;
                Strata {
                    polar: shuffled(n, &t.first),
                    order: shuffled(n, &t.second),
                }
            })
            .collect()
    });
    &all[level as usize]
}

/// The unnormalised direction of a face position (`sc`, `tc` in -1..1 from the face's top-left),
/// the major axis ±1 (Unity's cube layout).
fn face_vector<T: Copy + std::ops::Neg<Output = T> + From<i8>>(
    face: usize,
    sc: T,
    tc: T,
) -> [T; 3] {
    let one = T::from(1);
    match face {
        0 => [one, -tc, -sc],
        1 => [-one, -tc, sc],
        2 => [sc, one, tc],
        3 => [sc, -one, -tc],
        4 => [sc, -tc, one],
        _ => [-sc, -tc, -one],
    }
}

/// A level of every face with a one-texel border taken from the neighbouring faces, so that
/// bilinear reads at a face's edge see across it.
struct Level {
    size: usize,
    faces: [Vec<[f32; 4]>; 6],
}

impl Level {
    fn stride(&self) -> usize {
        self.size + 2
    }

    fn at(&self, face: usize, x: usize, y: usize) -> [f32; 4] {
        self.faces[face][y * self.stride() + x]
    }

    fn bordered(texels: &[Vec<[f32; 4]>; 6], size: usize) -> Level {
        let stride = size + 2;
        let faces = std::array::from_fn(|face| {
            let mut out = vec![[0.0f32; 4]; stride * stride];
            for y in 0..size {
                out[(y + 1) * stride + 1..(y + 1) * stride + 1 + size]
                    .copy_from_slice(&texels[face][y * size..(y + 1) * size]);
            }
            let border = |i: isize| -> f64 {
                if i < 0 {
                    -1.0 - 1e-3 / size as f64
                } else if i >= size as isize {
                    1.0 + 1e-3 / size as f64
                } else {
                    (i as f64 + 0.5) / size as f64 * 2.0 - 1.0
                }
            };
            let edge = (0..size as isize)
                .flat_map(|i| [(i, -1), (i, size as isize), (-1, i), (size as isize, i)]);
            for (x, y) in edge {
                let (f, nx, ny) = texel_of(face_vector(face, border(x), border(y)), size);
                out[((y + 1) as usize) * stride + (x + 1) as usize] = texels[f][ny * size + nx];
            }
            // A corner: the mean of the two border texels beside it.
            for (cx, cy) in [(0, 0), (size + 1, 0), (0, size + 1), (size + 1, size + 1)] {
                let ax = if cx == 0 { 1 } else { size };
                let ay = if cy == 0 { 1 } else { size };
                let (a, b) = (out[cy * stride + ax], out[ay * stride + cx]);
                out[cy * stride + cx] = std::array::from_fn(|c| (a[c] + b[c]) * 0.5);
            }
            out
        });
        Level { size, faces }
    }
}

/// The face texel a direction lands on.
fn texel_of(d: [f64; 3], size: usize) -> (usize, usize, usize) {
    let [x, y, z] = d;
    let (ax, ay, az) = (x.abs(), y.abs(), z.abs());
    let (face, sc, tc, ma) = if ay >= ax && ay >= az {
        if y > 0.0 {
            (2, x, z, ay)
        } else {
            (3, x, -z, ay)
        }
    } else if az >= ax {
        if z > 0.0 {
            (4, x, -y, az)
        } else {
            (5, -x, -y, az)
        }
    } else if x > 0.0 {
        (0, -z, -y, ax)
    } else {
        (1, z, -y, ax)
    };
    let index = |c: f64| (((c / ma + 1.0) * 0.5 * size as f64) as usize).min(size - 1);
    (face, index(sc), index(tc))
}

/// The box-filtered chain of the faces, mip 0 first (each level the mean of 2x2 texels).
fn box_chain(faces: [Vec<[f32; 4]>; 6], size: usize) -> Vec<([Vec<[f32; 4]>; 6], usize)> {
    let mut chain = vec![(faces, size)];
    while chain.last().unwrap().1 > 1 {
        let (prev, s) = chain.last().unwrap();
        let half = s / 2;
        let next = std::array::from_fn(|f| downsample(&prev[f], *s));
        chain.push((next, half));
    }
    chain
}

fn downsample(texels: &[[f32; 4]], size: usize) -> Vec<[f32; 4]> {
    let half = size / 2;
    let mut out = Vec::with_capacity(half * half);
    for y in 0..half {
        for x in 0..half {
            let mut sum = [0.0f32; 4];
            for (dx, dy) in [(0, 0), (1, 0), (0, 1), (1, 1)] {
                let p = texels[(2 * y + dy) * size + 2 * x + dx];
                (0..4).for_each(|c| sum[c] += p[c] * 0.25);
            }
            out.push(sum);
        }
    }
    out
}

/// What every texel of one convolved level shares.
struct LevelParameters {
    /// α² of the GGX lobe.
    a2: f32,
    samples: u32,
    /// Half the log₂ of a texel's share of the samples' solid angle at mip 0.
    lod_bias: f32,
    /// The finest mip a sample reads (where the lobe's core spans about one texel).
    min_lod: f32,
    /// The level summed whole instead of sampled, if any.
    whole_level: Option<usize>,
}

impl LevelParameters {
    fn new(level: u32, convolved: u32, size: u32, mip_count: u32) -> Self {
        let samples = sample_count(level);
        let t = level as f32 / (convolved - 1) as f32;
        let alpha = t * t;
        let a2 = alpha * alpha;
        // The polar angle holding all but the outermost of the sqrt(N)/2 polar strata.
        let k = ((samples as f32).sqrt() * 0.5) as i32 as f32;
        let c = (k - 0.5) / k;
        let cos_core = (c / (c * (1.0 - a2) + a2)).sqrt();
        let sin_core = (1.0 - cos_core * cos_core).max(0.0).sqrt();
        let extent = (2.0 * (sin_core / cos_core)).max(EPSILON);
        let min_lod = ((1.0 / extent).ln() * -std::f32::consts::LOG2_E + mip_count as f32).max(0.0);
        // Integer division, as the Editor computes it (a large sample count gives -inf: every
        // sample then reads the finest level the lobe allows).
        let share = (size * size) / (samples * 4);
        let lod_bias = 0.5 * ((share as f32).ln() * std::f32::consts::LOG2_E);
        let finest = mip_count as i32 - WHOLE_LEVEL_FLOOR;
        let pick = (min_lod.floor() as i32 - 1).clamp(0, finest.max(0));
        let whole_texels = 6 * (size as i64 >> pick).pow(2);
        let whole_level =
            (finest >= 0 && whole_texels <= 8 * samples as i64 && level < convolved - 1)
                .then_some(pick as usize);
        Self {
            a2,
            samples,
            lod_bias,
            min_lod,
            whole_level,
        }
    }
}

/// `log2(v)` as the convolution approximates it (a quadratic over the mantissa).
fn approx_log2(v: f32) -> f32 {
    let v = v.max(EPSILON);
    let bits = v.to_bits() as i32;
    let m = f32::from_bits(((bits & 0x807f_ffff_u32 as i32) | 0x3f80_0000) as u32) - 1.0;
    m * 1.437_907_1 + (bits >> 23) as f32 - 127.0 + (m * 0.194_381_13 - 0.632_288_2) * m * m
}

/// `sin(2πx)` for |x| ≤ 1/4 as the convolution approximates it (an odd polynomial).
fn approx_sin_turns(x: f32) -> f32 {
    let x2 = x * x;
    let x4 = x2 * x2;
    (x4 * x4 * 39.657_032 + (x2 * -76.568_62 + 81.601_82) * x4 + x2 * -41.341_66 + 6.283_185) * x
}

/// The face, normalised `[0, 1]` face coordinates `(u, v)`, and the major axis magnitude `m`.
#[inline]
fn locate_uv(d: [f32; 3]) -> (usize, f32, f32, f32) {
    let [x, y, z] = d;
    let (ax, ay, az) = (x.abs(), y.abs(), z.abs());
    let z_major = ax <= az && ay <= az;
    let y_major = az <= ay && ax <= ay;
    let (major, base) = if y_major {
        (y, 2)
    } else if z_major {
        (z, 4)
    } else {
        (x, 0)
    };
    let face = base + (major < 0.0) as usize;
    let sign = if major >= 0.0 { -1.0 } else { 1.0 };
    let (u, v) = if y_major {
        (x, sign * z)
    } else if z_major {
        (-(x * sign), y)
    } else {
        (sign * z, y)
    };
    let abs_major = major.abs();
    let m = abs_major.max(EPSILON);
    let u = ((u / m) * 0.5 + 0.5).clamp(0.0, 1.0);
    let v = ((v / m) * -0.5 + 0.5).clamp(0.0, 1.0);
    (face, u, v, abs_major)
}

#[inline]
fn bilinear(level: &Level, face: usize, px: f32, py: f32) -> [f32; 4] {
    // Bordered coordinates: texel i sits at i + 1.
    let ix = (px + 1.0) as usize;
    let iy = (py + 1.0) as usize;
    let fx = px - (ix as f32 - 1.0);
    let fy = py - (iy as f32 - 1.0);
    let stride = level.stride();
    let base = iy * stride + ix;
    let face_buf = &level.faces[face];
    let p00 = face_buf[base];
    let p10 = face_buf[base + 1];
    let p01 = face_buf[base + stride];
    let p11 = face_buf[base + stride + 1];
    let w00 = (1.0 - fx) * (1.0 - fy);
    let w10 = fx * (1.0 - fy);
    let w01 = (1.0 - fx) * fy;
    let w11 = fx * fy;
    // A texel of zero weight is left out (an infinite one would make the read NaN).
    let mut out = [0.0f32; 4];
    for (p, w) in [(p00, w00), (p10, w10), (p01, w01), (p11, w11)] {
        if w != 0.0 {
            out[0] += p[0] * w;
            out[1] += p[1] * w;
            out[2] += p[2] * w;
            out[3] += p[3] * w;
        }
    }
    out
}

/// A unit vector orthogonal to `n`, from the axis `n` leans on least.
fn tangent(n: [f32; 3]) -> [f32; 3] {
    let (ax, ay, az) = (n[0].abs(), n[1].abs(), n[2].abs());
    let t = if ay >= ax && az >= ax {
        [0.0, -n[2], n[1]]
    } else if az >= ay {
        [n[2], 0.0, -n[0]]
    } else {
        [-n[1], n[0], 0.0]
    };
    let l = (t[0] * t[0] + t[1] * t[1] + t[2] * t[2]).sqrt();
    t.map(|c| c / l)
}

fn cross(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]
}

/// The lobe's average around `n` from importance-sampled directions (texel `x`, `y` of its face).
fn sampled(
    chain: &[Level],
    p: &LevelParameters,
    level: u32,
    n: [f32; 3],
    x: u32,
    y: u32,
) -> [f32; 4] {
    let t = tables();
    let strata = strata(level);
    let samples = p.samples;
    let inv_samples = 1.0 / samples as f32;
    let tau_over_samples = TAU / samples as f32;
    let samples_mask = samples - 1;
    let a2 = p.a2;
    let one_minus_a2 = 1.0 - a2;
    let a2_minus_1 = a2 - 1.0;
    let top_idx = chain.len() - 1;
    let top = top_idx as f32;
    let tan = tangent(n);
    let bit = cross(tan, n);
    // The texel's turn of the whole set, within one azimuth stratum.
    let turn = t.second[((t.first[(y & TABLE_MASK) as usize] as u32 + x) & TABLE_MASK) as usize]
        as f32
        * UNIT_FRACTION
        * tau_over_samples;
    let (sr, cr) = (turn.sin(), turn.cos());
    let rotated = [
        tan[0] * cr - bit[0] * sr,
        tan[1] * cr - bit[1] * sr,
        tan[2] * cr - bit[2] * sr,
    ];
    let across = [
        tan[0] * sr + bit[0] * cr,
        tan[1] * sr + bit[1] * cr,
        tan[2] * sr + bit[2] * cr,
    ];
    let offset =
        t.second[((t.first[(x & TABLE_MASK) as usize] as u32 + y) & TABLE_MASK) as usize] as u32;
    let mut sum = [0.0f32; 4];
    for k in 0..samples {
        let index = strata.order[k as usize] as u32 + offset;
        let jitter = (index & TABLE_MASK) as usize;
        let azimuth =
            ((t.first[jitter] as f32 * UNIT_FRACTION + k as f32) * tau_over_samples) * INV_TAU;
        let polar = (t.second[jitter] as f32 * UNIT_FRACTION
            + strata.polar[(index & samples_mask) as usize] as f32)
            * inv_samples;
        let cos2 = polar / (one_minus_a2 * polar + a2);
        let cos_t = cos2.sqrt();
        let sin_t = (1.0 - cos_t * cos_t).sqrt();
        let along = approx_sin_turns(0.25 - (azimuth - azimuth.round_ties_even()).abs()) * sin_t;
        let shifted = azimuth - 0.25;
        let side = approx_sin_turns(0.25 - (shifted - shifted.round_ties_even()).abs()) * sin_t;
        let d = [
            n[0] * cos_t + rotated[0] * side + across[0] * along,
            n[1] * cos_t + rotated[1] * side + across[1] * along,
            n[2] * cos_t + rotated[2] * side + across[2] * along,
        ];
        let denom = cos_t * cos_t * a2_minus_1 + 1.0;
        let density = (cos_t * a2) / (denom * PI * denom);
        let (face, u, v, major) = locate_uv(d);
        let lod = p.lod_bias - approx_log2(density * major * major * major) * 0.5;
        let lod = lod.max(p.min_lod).max(0.0).min(top);
        let l0 = lod as usize;
        let f = lod - l0 as f32;
        let c0 = &chain[l0];
        let s0 = c0.size as f32;
        // A level of zero weight is not read (an infinite texel would make it NaN).
        let a = bilinear(c0, face, u * s0 - 0.5, v * s0 - 0.5);
        if f > 0.0 {
            let l1 = (l0 + 1).min(top_idx);
            let c1 = &chain[l1];
            let s1 = c1.size as f32;
            let b = bilinear(c1, face, u * s1 - 0.5, v * s1 - 0.5);
            let one_minus_f = 1.0 - f;
            sum[0] += a[0] * one_minus_f + b[0] * f;
            sum[1] += a[1] * one_minus_f + b[1] * f;
            sum[2] += a[2] * one_minus_f + b[2] * f;
            sum[3] += a[3] * one_minus_f + b[3] * f;
        } else {
            sum[0] += a[0];
            sum[1] += a[1];
            sum[2] += a[2];
            sum[3] += a[3];
        }
    }
    [
        sum[0] / samples as f32,
        sum[1] / samples as f32,
        sum[2] / samples as f32,
        sum[3] / samples as f32,
    ]
}

/// Precomputed source texel of a cubemap level summed whole by [`whole_prepared`]: direction
/// vector `v`, its inverse length `r`, solid-angle weight `r³`, and colour `p`.
struct WholeTexel {
    v: [f32; 3],
    r: f32,
    r3: f32,
    p: [f32; 4],
}

fn prepare_whole_level(level: &Level) -> Vec<WholeTexel> {
    let s = level.size;
    let inv = 1.0 / s as f32;
    let mut out = Vec::with_capacity(6 * s * s);
    for face in 0..6 {
        for y in 0..s {
            let tc = -(1.0 - ((y as f32 + 0.5) * inv) * 2.0);
            for x in 0..s {
                let sc = ((x as f32 + 0.5) * inv) * 2.0 - 1.0;
                let v = face_vector(face, sc, tc);
                let r = 1.0 / (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt();
                let r3 = r * r * r;
                let p = level.at(face, x + 1, y + 1);
                out.push(WholeTexel { v, r, r3, p });
            }
        }
    }
    out
}

/// The lobe's average around `n` over every precomputed texel of one level, weighted by the lobe
/// and each texel's solid angle (bit-exact with computing `face_vector` and `r` inline).
fn whole_prepared(texels: &[WholeTexel], a2: f32, n: [f32; 3]) -> [f32; 4] {
    let a2_minus_1 = a2 - 1.0;
    let mut sum = [0.0f32; 4];
    let mut weights = 0.0f32;
    for t in texels {
        let c = (n[0] * t.v[0] + n[1] * t.v[1] + n[2] * t.v[2]) * t.r;
        if c <= 0.0 {
            continue;
        }
        let denom = c * c * a2_minus_1 + 1.0;
        let w = (a2 * c) / (denom * PI * denom) * t.r3;
        sum[0] += t.p[0] * w;
        sum[1] += t.p[1] * w;
        sum[2] += t.p[2] * w;
        sum[3] += t.p[3] * w;
        weights += w;
    }
    [
        sum[0] / weights,
        sum[1] / weights,
        sum[2] / weights,
        sum[3] / weights,
    ]
}

/// Maximum finite value representable in IEEE-754 binary16.
const MAX_HALF_FLOAT: f32 = 65504.0;

/// Clamps one HDR radiance channel to `[0.0, MAX_HALF_FLOAT]`, mapping NaN and non-positive values
/// to `0.0` and `+Inf` / out-of-range values to `65504.0` so default-reflection convolution and
/// `RGBAHalf` packing never emit non-finite or overflowing binary16 texels.
#[inline]
pub fn clamp_hdr_channel(v: f32) -> f32 {
    if v.is_nan() || v <= 0.0 {
        0.0
    } else if v >= MAX_HALF_FLOAT {
        MAX_HALF_FLOAT
    } else {
        v
    }
}

/// Encodes one linear radiance channel to gamma space as the Unity 6000.0.71f1 Editor encodes
/// HDR reflection cubemaps in Gamma color space projects (exact sRGB curve below 1.0,
/// `v^(1/2.2)` above 1.0).
#[inline]
pub fn linear_to_gamma_channel(v: f32) -> f32 {
    if v.is_nan() || v <= 0.0 {
        0.0
    } else if v <= 0.003_130_8 {
        v * 12.92
    } else if v < 1.0 {
        1.055 * v.powf(0.416_666_67) - 0.055
    } else if v == 1.0 {
        1.0
    } else {
        v.powf(0.454_545_45)
    }
}

/// Each face's mip chain, glossy-convolved. `texels`: six square faces of `size` texels a side
/// in linear RGBA floats (Unity's order `+X,-X,+Y,-Y,+Z,-Z` and orientation, top-down). Every
/// level down to 1x1 is returned as `out[face][level][texel]`.
pub fn convolve_faces(size: u32, texels: [Vec<[f32; 4]>; 6]) -> [Vec<Vec<[f32; 4]>>; 6] {
    if size == 0 {
        return std::array::from_fn(|_| Vec::new());
    }
    let mip_count = 32 - size.leading_zeros();
    let convolved = mip_count.min(MAX_CONVOLVED_LEVELS);
    let chain: Vec<Level> = box_chain(texels.clone(), size as usize)
        .iter()
        .map(|(t, s)| Level::bordered(t, *s))
        .collect();
    let mut out: [Vec<Vec<[f32; 4]>>; 6] = texels.map(|t| vec![t]);
    let mut prepared_whole: Vec<Option<Vec<WholeTexel>>> = (0..chain.len()).map(|_| None).collect();
    for level in 1..mip_count {
        let s = (size >> level) as usize;
        let next: Vec<Vec<[f32; 4]>> = if level < convolved {
            let p = LevelParameters::new(level, convolved, size, mip_count);
            let whole_texels: Option<&[WholeTexel]> = p.whole_level.map(|l| {
                prepared_whole[l]
                    .get_or_insert_with(|| prepare_whole_level(&chain[l]))
                    .as_slice()
            });
            let face_len = s * s;
            let eval_texel = |idx: usize| {
                let face = idx / face_len;
                let i = idx - face * face_len;
                let (x, y) = ((i % s) as u32, (i / s) as u32);
                let sc = ((x as f32 + 0.5) / s as f32) * 2.0 - 1.0;
                let tc = -(1.0 - ((y as f32 + 0.5) / s as f32) * 2.0);
                let v = face_vector(face, sc, tc);
                let inv = 1.0 / (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt();
                let n = [v[0] * inv, v[1] * inv, v[2] * inv];
                match whole_texels {
                    Some(texels) => whole_prepared(texels, p.a2, n),
                    None => sampled(&chain, &p, level, n, x, y),
                }
            };
            #[cfg(feature = "parallel")]
            let all: Vec<[f32; 4]> = (0..6 * face_len).into_par_iter().map(eval_texel).collect();
            #[cfg(not(feature = "parallel"))]
            let all: Vec<[f32; 4]> = {
                let total = 6 * face_len;
                let threads = if total >= 256 {
                    std::thread::available_parallelism()
                        .map(|n| n.get().clamp(1, 4))
                        .unwrap_or(1)
                } else {
                    1
                };
                if threads <= 1 {
                    (0..total).map(eval_texel).collect()
                } else {
                    let mut buf = vec![[0.0f32; 4]; total];
                    let chunk = total.div_ceil(threads);
                    std::thread::scope(|scope| {
                        for (t, slice) in buf.chunks_mut(chunk).enumerate() {
                            let start = t * chunk;
                            let eval = &eval_texel;
                            scope.spawn(move || {
                                for (offset, slot) in slice.iter_mut().enumerate() {
                                    *slot = eval(start + offset);
                                }
                            });
                        }
                    });
                    buf
                }
            };
            all.chunks_exact(face_len).map(|c| c.to_vec()).collect()
        } else {
            let above = (size >> (level - 1)) as usize;
            out.iter()
                .map(|chain| downsample(chain.last().unwrap(), above))
                .collect()
        };
        for (f, texels) in next.into_iter().enumerate() {
            out[f].push(texels);
        }
    }
    out
}

/// Convolves a skybox's six linear RGB float faces (`size` texels a side, Unity face order
/// `+X,-X,+Y,-Y,+Z,-Z`, top-down rows) into a glossy default reflection cubemap packed as
/// little-endian RGBA16F bytes, level by level and face by face within each level.
///
/// Matches the Unity 6000.0.71f1 Editor (`tests/projects/bakeenvironment` in Linear color space
/// and Gamma HDR cubemap encoding when `gamma` is true): each source RGB channel is rounded
/// through binary16 (matching EXR half-float storage) with alpha 1, convolved in linear light,
/// and gamma-encoded across every mip level when `gamma` is true.
pub fn convolve_default_reflection_rgba16f(
    size: u32,
    rgb_faces: &[f32],
    gamma: bool,
) -> Result<(usize, Vec<u8>)> {
    ensure!(
        size > 0 && size.is_power_of_two(),
        "a default reflection of {size} texels a side: its levels halve down to one texel, so its size is a power of two"
    );
    let texels = (size as usize)
        .checked_mul(size as usize)
        .ok_or_else(|| anyhow::anyhow!("default reflection size {size} overflows"))?;
    let expected = 6usize
        .checked_mul(texels)
        .and_then(|v| v.checked_mul(3))
        .ok_or_else(|| anyhow::anyhow!("default reflection size {size} overflows"))?;
    ensure!(
        rgb_faces.len() == expected,
        "the default reflection's faces have {} values for 6 faces of {size} texels a side",
        rgb_faces.len()
    );
    let stored =
        |v: f32| crate::astc_hdr::f16_to_f32(crate::astc_hdr::f32_to_f16(clamp_hdr_channel(v)));
    let faces: [Vec<[f32; 4]>; 6] = std::array::from_fn(|face| {
        rgb_faces[face * texels * 3..(face + 1) * texels * 3]
            .chunks_exact(3)
            .map(|c| [stored(c[0]), stored(c[1]), stored(c[2]), 1.0])
            .collect()
    });
    let chains = convolve_faces(size, faces);
    let levels = chains[0].len();
    let total_texels: usize = (0..levels)
        .map(|l| {
            let s = (size >> l).max(1) as usize;
            6 * s * s
        })
        .sum();
    let mut bytes = Vec::with_capacity(total_texels * 8);
    for level in 0..levels {
        for face in &chains {
            for px in &face[level] {
                let rgb = if gamma {
                    [
                        clamp_hdr_channel(linear_to_gamma_channel(px[0])),
                        clamp_hdr_channel(linear_to_gamma_channel(px[1])),
                        clamp_hdr_channel(linear_to_gamma_channel(px[2])),
                    ]
                } else {
                    [
                        clamp_hdr_channel(px[0]),
                        clamp_hdr_channel(px[1]),
                        clamp_hdr_channel(px[2]),
                    ]
                };
                for c in [rgb[0], rgb[1], rgb[2], px[3]] {
                    bytes.extend_from_slice(&crate::astc_hdr::f32_to_f16(c).to_le_bytes());
                }
            }
        }
    }
    Ok((levels, bytes))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_tables_follow_the_generator() {
        let t = tables();
        assert_eq!(t.first[0], 0xe840);
        // The generator's next word, by hand: t = x ^ x << 11, w ^ w >> 19 ^ t ^ t >> 8.
        let (x, w) = (XORSHIFT_SEED[0], XORSHIFT_SEED[3]);
        let tt = x ^ (x << 11);
        assert_eq!(t.first[1], (w ^ (w >> 19) ^ tt ^ (tt >> 8)) as u16);
        for level in 1..MAX_CONVOLVED_LEVELS {
            let s = strata(level);
            let n = sample_count(level) as usize;
            let mut sorted = s.polar.clone();
            sorted.sort_unstable();
            assert_eq!(sorted, (0..n as u16).collect::<Vec<_>>(), "a permutation");
            assert_ne!(s.polar, s.order);
        }
    }

    /// A face texel's centre direction lands on that texel (the cube layout both ways).
    #[test]
    fn a_face_texels_direction_lands_on_it() {
        let size = 8;
        for face in 0..6 {
            for (x, y) in [(0, 0), (7, 0), (3, 5), (7, 7)] {
                let c = |i: usize| (i as f64 + 0.5) / size as f64 * 2.0 - 1.0;
                let d = face_vector(face, c(x), c(y));
                assert_eq!(texel_of(d, size), (face, x, y), "face {face} texel {x},{y}");
            }
        }
    }

    /// A border texel is the neighbouring face's edge texel: +Z's left column continues on -X's
    /// right column, row for row.
    #[test]
    fn borders_continue_on_the_neighbouring_face() {
        let size = 4;
        let texels: [Vec<[f32; 4]>; 6] = std::array::from_fn(|f| {
            (0..size * size)
                .map(|i| [f as f32, (i % size) as f32, (i / size) as f32, 1.0])
                .collect()
        });
        let level = Level::bordered(&texels, size);
        for y in 0..size {
            assert_eq!(
                level.at(4, 0, y + 1),
                [1.0, (size - 1) as f32, y as f32, 1.0]
            );
        }
    }

    /// An odd level's box mean reads the top-left 2x2 texels of each pair (NPOT faces).
    #[test]
    fn an_odd_level_downsamples_from_its_top_left() {
        let texels: Vec<[f32; 4]> = (0..9).map(|i| [i as f32; 4]).collect();
        assert_eq!(
            downsample(&texels, 3),
            vec![[(0.0 + 1.0 + 3.0 + 4.0) / 4.0; 4]]
        );
    }

    #[test]
    fn sample_counts_double_up_to_4096() {
        let counts: Vec<u32> = (1..7).map(sample_count).collect();
        assert_eq!(counts, [512, 1024, 2048, 4096, 4096, 4096]);
    }

    #[test]
    fn the_approximations_stay_close() {
        for i in 0..=100 {
            let x = -0.25 + 0.5 * i as f32 / 100.0;
            assert!(
                (approx_sin_turns(x) - (TAU * x).sin()).abs() < 2e-4,
                "sin {x}"
            );
            let v = 0.01 + i as f32 * 3.7;
            assert!((approx_log2(v) - v.log2()).abs() < 1e-2, "log2 {v}");
        }
    }

    fn uniform(size: u32, value: [f32; 4]) -> [Vec<[f32; 4]>; 6] {
        std::array::from_fn(|_| vec![value; (size * size) as usize])
    }

    /// A constant environment stays constant at every level (sampled, whole-level and boxed),
    /// for a size whose roughness steps are not sixths (16: five convolved levels).
    #[test]
    fn a_uniform_cube_stays_uniform() {
        for size in [16, 64] {
            let chains = convolve_faces(size, uniform(size, [0.25, 0.5, 2.0, 1.0]));
            assert_eq!(chains.len(), 6);
            for chain in &chains {
                assert_eq!(chain.len(), (32 - size.leading_zeros()) as usize);
                for level in chain {
                    for &v in level {
                        for (got, want) in v.iter().zip([0.25, 0.5, 2.0, 1.0]) {
                            assert!((got - want).abs() <= want * 1e-5, "{size}: {v:?}");
                        }
                    }
                }
            }
        }
    }

    #[test]
    fn default_reflection_rgba16f_supports_linear_and_gamma_encoding() {
        let size = 4u32;
        let texels = (size * size) as usize;
        // Exercise linear toe (<= 0.0031308), mid-tone (0.25), and HDR (> 1.0) in R, G, B.
        let mut faces = Vec::with_capacity(6 * texels * 3);
        for _ in 0..6 * texels {
            faces.extend_from_slice(&[0.002f32, 0.25f32, 2.0f32]);
        }
        let (lin_levels, lin_bytes) =
            convolve_default_reflection_rgba16f(size, &faces, false).unwrap();
        let (gam_levels, gam_bytes) =
            convolve_default_reflection_rgba16f(size, &faces, true).unwrap();
        assert_eq!(lin_levels, 3);
        assert_eq!(gam_levels, 3);
        assert_eq!(lin_bytes.len(), 6 * (16 + 4 + 1) * 8);
        assert_eq!(gam_bytes.len(), lin_bytes.len());
        let decode_at = |buf: &[u8], offset: usize| -> [f32; 4] {
            std::array::from_fn(|c| {
                crate::astc_hdr::f16_to_f32(u16::from_le_bytes([
                    buf[offset + c * 2],
                    buf[offset + c * 2 + 1],
                ]))
            })
        };
        let want_r = linear_to_gamma_channel(0.002);
        let want_g = linear_to_gamma_channel(0.25);
        let want_b = linear_to_gamma_channel(2.0);
        // Verify mip 0, mip 1, and mip 2 (1x1) all carry exact linear vs gamma encoding.
        for (mip_name, offset) in [("mip0", 0usize), ("mip1", 6 * 16 * 8), ("mip2", 6 * 20 * 8)] {
            let lin = decode_at(&lin_bytes, offset);
            let gam = decode_at(&gam_bytes, offset);
            assert!(
                (lin[0] - 0.002).abs() < 1e-4
                    && (lin[1] - 0.25).abs() < 1e-3
                    && (lin[2] - 2.0).abs() < 5e-3
                    && (lin[3] - 1.0).abs() < 1e-3,
                "{mip_name}: lin={lin:?}"
            );
            assert!(
                (gam[0] - want_r).abs() < 1e-3
                    && (gam[1] - want_g).abs() < 2e-3
                    && (gam[2] - want_b).abs() < 5e-3
                    && (gam[3] - 1.0).abs() < 1e-3,
                "{mip_name}: gam={gam:?} want=({want_r},{want_g},{want_b})"
            );
        }
        // Negative/zero/NaN/Inf channels clamp cleanly in clamp_hdr_channel and linear_to_gamma_channel.
        assert_eq!(clamp_hdr_channel(f32::NAN), 0.0);
        assert_eq!(clamp_hdr_channel(f32::NEG_INFINITY), 0.0);
        assert_eq!(clamp_hdr_channel(-0.5), 0.0);
        assert_eq!(clamp_hdr_channel(0.0), 0.0);
        assert_eq!(clamp_hdr_channel(f32::INFINITY), MAX_HALF_FLOAT);
        assert_eq!(clamp_hdr_channel(100_000.0), MAX_HALF_FLOAT);
        assert_eq!(linear_to_gamma_channel(f32::NAN), 0.0);
        assert_eq!(linear_to_gamma_channel(-0.5), 0.0);
        assert_eq!(linear_to_gamma_channel(0.0), 0.0);
        assert_eq!(linear_to_gamma_channel(1.0), 1.0);
        // Out-of-range HDR / NaN / Inf inputs must stay finite across every convolved mip level.
        let mut extreme = vec![0.0f32; 6 * (size as usize) * (size as usize) * 3];
        for (idx, px) in extreme.chunks_exact_mut(3).enumerate() {
            match idx % 4 {
                0 => {
                    px[0] = f32::NAN;
                    px[1] = f32::NEG_INFINITY;
                    px[2] = -2.0;
                }
                1 => {
                    px[0] = f32::INFINITY;
                    px[1] = 120_000.0;
                    px[2] = 0.5;
                }
                _ => {
                    px[0] = 0.25;
                    px[1] = 1.0;
                    px[2] = 4.0;
                }
            }
        }
        for gamma in [false, true] {
            let (lv, out) = convolve_default_reflection_rgba16f(size, &extreme, gamma).unwrap();
            assert_eq!(lv, 3);
            for pair in out.chunks_exact(2) {
                let val = crate::astc_hdr::f16_to_f32(u16::from_le_bytes([pair[0], pair[1]]));
                assert!(
                    val.is_finite() && val >= 0.0,
                    "gamma={gamma} non-finite val={val}"
                );
            }
        }
        // Reject zero, non-power-of-two, and wrong buffer lengths.
        assert!(convolve_default_reflection_rgba16f(0, &[], false).is_err());
        assert!(convolve_default_reflection_rgba16f(3, &faces, false).is_err());
        assert!(convolve_default_reflection_rgba16f(4, &faces[..12], false).is_err());
    }

    #[test]
    fn levels_pick_sampling_or_the_whole_level() {
        // 64: mip 1 samples, mips 2-5 sum level 1 whole, the roughest samples again.
        let picks: Vec<Option<usize>> = (1..7)
            .map(|level| LevelParameters::new(level, 7, 64, 7).whole_level)
            .collect();
        assert_eq!(picks, [None, Some(1), Some(1), Some(1), Some(1), None]);
        // Small cubes (fewer than six mips) always sample.
        assert!((1..4).all(|l| LevelParameters::new(l, 4, 8, 4).whole_level.is_none()));
    }

    #[test]
    fn whole_prepared_is_bit_exact_with_inline_summation() {
        let size = 8usize;
        let faces: [Vec<[f32; 4]>; 6] = std::array::from_fn(|f| {
            (0..size * size)
                .map(|i| {
                    let h = ((f * 97 + i * 31 + 7) % 251) as f32 / 100.0;
                    [h, h * 0.5 + 0.1, (2.5 - h).max(0.0), 1.0]
                })
                .collect()
        });
        let level = Level::bordered(&faces, size);
        let prepared = prepare_whole_level(&level);
        let inv = 1.0 / size as f32;
        for a2 in [0.05f32, 0.25, 0.75] {
            for raw_n in [
                [1.0f32, 0.2, -0.3],
                [-0.4, 0.9, 0.1],
                [0.0, -0.6, 0.8],
                [0.577, -0.577, -0.577],
            ] {
                let len = (raw_n[0] * raw_n[0] + raw_n[1] * raw_n[1] + raw_n[2] * raw_n[2]).sqrt();
                let n = raw_n.map(|c| c / len);
                let mut sum = [0.0f32; 4];
                let mut weights = 0.0f32;
                for face in 0..6 {
                    for y in 0..size {
                        let tc = -(1.0 - ((y as f32 + 0.5) * inv) * 2.0);
                        for x in 0..size {
                            let sc = ((x as f32 + 0.5) * inv) * 2.0 - 1.0;
                            let v = face_vector(face, sc, tc);
                            let r = 1.0 / (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt();
                            let c = (n[0] * v[0] + n[1] * v[1] + n[2] * v[2]) * r;
                            if c <= 0.0 {
                                continue;
                            }
                            let denom = c * c * (a2 - 1.0) + 1.0;
                            let w = (a2 * c) / (denom * PI * denom) * (r * r * r);
                            let p = level.at(face, x + 1, y + 1);
                            (0..4).for_each(|i| sum[i] += p[i] * w);
                            weights += w;
                        }
                    }
                }
                let expected = sum.map(|c| c / weights);
                let actual = whole_prepared(&prepared, a2, n);
                assert_eq!(
                    actual.map(f32::to_bits),
                    expected.map(f32::to_bits),
                    "a2={a2} n={n:?}"
                );
            }
        }
    }
}
